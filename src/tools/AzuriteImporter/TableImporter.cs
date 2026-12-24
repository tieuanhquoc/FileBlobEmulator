using Azure;
using Azure.Data.Tables;

namespace AzuriteImporter;

/// <summary>Copies tables and entities. Timestamps and ETags are new in the target.</summary>
internal sealed class TableImporter(TableServiceClient source, TableServiceClient target, ImportReport report, bool overwrite)
{
    private static readonly string[] SystemProperties = ["odata.etag", "Timestamp"];

    public async Task RunAsync()
    {
        await foreach (var table in source.QueryAsync())
            await report.GuardAsync("table " + table.Name, () => CopyTableAsync(table.Name));
    }

    private async Task CopyTableAsync(string name)
    {
        var from = source.GetTableClient(name);
        var to = target.GetTableClient(name);
        // The reply is a conflict when the table exists already.
        if ((await to.CreateIfNotExistsAsync())?.GetRawResponse().Status is 201 or 204)
        {
            await to.SetAccessPolicyAsync((await from.GetAccessPoliciesAsync()).Value);
            report.Copied("tables");
        }

        await foreach (var entity in from.QueryAsync<TableEntity>())
            await report.GuardAsync($"entity {name}(PartitionKey='{entity.PartitionKey}',RowKey='{entity.RowKey}')", () => CopyEntityAsync(to, entity));
    }

    private async Task CopyEntityAsync(TableClient to, TableEntity entity)
    {
        var existing = await to.GetEntityIfExistsAsync<TableEntity>(entity.PartitionKey, entity.RowKey);
        if (existing.HasValue)
        {
            if (IsSame(entity, existing.Value!))
            {
                report.Copied("entities already there");
                return;
            }

            if (!overwrite)
                throw new InvalidDataException("the target has a different entity with these keys, use --overwrite to replace it");
        }

        await to.UpsertEntityAsync(entity, TableUpdateMode.Replace);
        if (!IsSame(entity, (await to.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value))
            throw new InvalidDataException("the copy differs from the source after writing");
        report.Copied("entities");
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
