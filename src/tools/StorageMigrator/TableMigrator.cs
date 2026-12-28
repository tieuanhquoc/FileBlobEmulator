using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;

namespace StorageMigrator;

/// <summary>Copies tables and entities. Timestamps and ETags are new in the target.</summary>
internal sealed class TableMigrator(TableServiceClient source, TableServiceClient target, MigrationReport report, Journal journal, MigrationOptions options)
{
    private const int ParallelEntities = 8;
    private static readonly string[] SystemProperties = ["odata.etag", "Timestamp"];

    public async Task RunAsync()
    {
        await foreach (var table in source.QueryAsync())
        {
            if (options.Selection.Find(ItemKind.Table, table.Name) is { } destination)
                await report.CopyItemAsync(ItemKind.Table, "table", table.Name, () => CopyTableAsync(table.Name, destination));
        }
    }

    private async Task CopyTableAsync(string name, Destination destination)
    {
        var from = source.GetTableClient(name);
        var to = target.GetTableClient(destination.Name);
        var place = destination.KeyFrom(name);
        if (!options.DryRun)
        {
            // The reply is a conflict when the table exists already.
            var isNew = (await to.CreateIfNotExistsAsync())?.GetRawResponse().Status is 201 or 204;
            await report.GuardAsync($"stored policies of table {name}", () => CopyPoliciesAsync(from, to, place, isNew));
        }

        report.Count("tables");
        await Parallel.ForEachAsync(from.QueryAsync<TableEntity>(), report.AtOnce(ParallelEntities), async (entity, _) =>
        {
            if (options.DryRun)
                report.Count("entities");
            else
                await report.GuardAsync(Key(name, entity), () => CopyEntityAsync(to, Key(place, entity), entity));
        });
        // A dry run does not look at the entities one by one.
        foreach (var key in options.DryRun ? [] : journal.Missing(Prefix(place)))
            report.Note($"{key} is no longer in the source, a copy in the target was kept");
    }

    private async Task CopyPoliciesAsync(TableClient from, TableClient to, string place, bool isNew)
    {
        var (settings, key) = (new Settings(journal, options), $"policies of table {place}");
        async Task<string> StoredAsync() => Describe((await to.GetAccessPoliciesAsync()).Value);
        if (isNew)
            await settings.OwnAsync(key, StoredAsync);
        var policies = (await from.GetAccessPoliciesAsync()).Value;
        await settings.CopyAsync(key, Describe(policies), StoredAsync, () => to.SetAccessPolicyAsync(policies));

        static string Describe(IEnumerable<TableSignedIdentifier> policies) => Settings.Describe(policies.Select(policy =>
            (policy.Id, policy.AccessPolicy?.StartsOn, policy.AccessPolicy?.ExpiresOn, policy.AccessPolicy?.Permission)));
    }

    private static string Prefix(string table) => $"entity {table}(";
    private static string Key(string table, TableEntity entity) => $"{Prefix(table)}PartitionKey='{entity.PartitionKey}',RowKey='{entity.RowKey}')";

    private async Task CopyEntityAsync(TableClient to, string key, TableEntity entity)
    {
        var signature = entity.ETag.ToString("H");
        var existing = await to.GetEntityIfExistsAsync<TableEntity>(entity.PartitionKey, entity.RowKey);
        var stored = existing.HasValue ? existing.Value : null;
        switch (journal.Decide(key, signature, stored?.ETag.ToString("H")))
        {
            case Decision.Unchanged:
                report.Count("entities unchanged since the last run");
                return;
            case Decision.Compare when IsSame(entity, stored!):
                journal.Finish(key, signature, stored!.ETag.ToString("H"));
                report.Count("entities already there");
                return;
            case Decision.Compare when !options.Overwrite:
                throw new InvalidDataException($"the target has a different entity with these keys, {options.Advice.Replace}");
        }

        try
        {
            // Not an upsert, because others use the target at the same time.
            if (stored is null)
                await to.AddEntityAsync(entity);
            else
                await to.UpdateEntityAsync(entity, stored.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException ex) when (ex.Status == 412 || ex.ErrorCode is "EntityAlreadyExists")
        {
            throw new InvalidDataException("somebody else has written to these keys in the target during the copy, and that was kept. Run it again to compare both", ex);
        }

        var copy = (await to.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value;
        if (!IsSame(entity, copy))
            throw new InvalidDataException("the copy differs from the source after writing");
        journal.Finish(key, signature, copy.ETag.ToString("H"));
        report.Count("entities");
    }

    private static bool IsSame(TableEntity left, TableEntity right)
    {
        var names = Names(left);
        return names.SetEquals(Names(right)) && names.All(name => (left[name], right[name]) switch
        {
            (byte[] first, byte[] second) => first.AsSpan().SequenceEqual(second),
            var (first, second) => Equals(first, second)
        });
    }

    // Null values are not stored, some servers return them and others leave them out.
    private static HashSet<string> Names(TableEntity entity) => entity
        .Where(pair => pair.Value is not null && !SystemProperties.Contains(pair.Key, StringComparer.Ordinal))
        .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
}
