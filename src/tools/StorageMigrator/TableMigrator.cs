using Azure;
using Azure.Data.Tables;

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
            if (options.Includes(table.Name))
                await report.GuardAsync("table " + table.Name, () => CopyTableAsync(table.Name));
        }
    }

    private async Task CopyTableAsync(string name)
    {
        var from = source.GetTableClient(name);
        var to = target.GetTableClient(name);
        // The reply is a conflict when the table exists already.
        if (!options.DryRun && (await to.CreateIfNotExistsAsync())?.GetRawResponse().Status is 201 or 204)
            await report.GuardAsync($"stored policies of table {name}", async () => await to.SetAccessPolicyAsync((await from.GetAccessPoliciesAsync()).Value));
        report.Count("tables");
        await Parallel.ForEachAsync(from.QueryAsync<TableEntity>(), new ParallelOptions { MaxDegreeOfParallelism = ParallelEntities }, async (entity, _) =>
        {
            if (options.DryRun)
                report.Count("entities");
            else
                await report.GuardAsync(Key(name, entity), () => CopyEntityAsync(to, name, entity));
        });
        foreach (var key in journal.Missing(Prefix(name)))
            MigrationReport.Note($"{key} is no longer in the source, a copy in the target was kept");
    }

    private static string Prefix(string table) => $"entity {table}(";
    private static string Key(string table, TableEntity entity) => $"{Prefix(table)}PartitionKey='{entity.PartitionKey}',RowKey='{entity.RowKey}')";

    private async Task CopyEntityAsync(TableClient to, string table, TableEntity entity)
    {
        var key = Key(table, entity);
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
                throw new InvalidDataException("the target has a different entity with these keys, use --overwrite to replace it");
        }

        journal.Begin(key);
        await to.UpsertEntityAsync(entity, TableUpdateMode.Replace);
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
