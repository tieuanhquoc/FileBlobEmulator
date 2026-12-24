using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Table;

/// <summary>
/// Reads the entities of a table in key order. Rows are fetched only as far as the caller enumerates. Keys that were
/// cut to fit an index are not in order among each other, so their partitions are read one by one, see
/// <see cref="KeyCodec"/>. All other rows come in large pages.
/// </summary>
internal static class EntityScan
{
    private static readonly Comparer<EntityRow> RowKeyOrder = Comparer<EntityRow>.Create((x, y) => Utf8Order.Instance.Compare(x.RowKey, y.RowKey));

    /// <summary>Entities from a position on, which itself is included.</summary>
    public static IEnumerable<EntityRow> EntitiesFrom(this Db db, long tableId, string partitionKey, string rowKey, int pageSize)
    {
        foreach (var partition in db.SameBeginning(tableId, partitionKey).Where(key => Utf8Order.Instance.Compare(key, partitionKey) >= 0))
        {
            var start = partition.Equals(partitionKey, StringComparison.Ordinal) ? rowKey : "";
            foreach (var row in db.Partition(tableId, partition, start, pageSize))
                yield return row;
        }

        var after = db.EntityKeys.Ceiling(partitionKey);
        while (true)
        {
            var rows = db.Query(
                $"SELECT {EntityRow.Columns} FROM entities WHERE table_id = ?1 AND partition_key > ?2 ORDER BY partition_key, row_key LIMIT ?3",
                EntityRow.Map, tableId, after, (long)pageSize);
            // The last partition of a full page may continue, and one with cut keys has to be sorted.
            var special = rows.Find(row => db.EntityKeys.IsCut(row.PartitionKey) || db.EntityKeys.IsCut(row.RowKey))?.PartitionKey
                          ?? (rows.Count == pageSize ? rows[^1].PartitionKey : null);
            foreach (var row in rows.TakeWhile(row => !row.PartitionKey.Equals(special, StringComparison.Ordinal)))
                yield return row;
            if (special is null)
                yield break;

            foreach (var partition in db.SameBeginning(tableId, special))
            {
                foreach (var row in db.Partition(tableId, partition, "", pageSize))
                    yield return row;
            }

            after = db.EntityKeys.Ceiling(special);
        }
    }

    /// <summary>One partition in the order of its row keys.</summary>
    private static IEnumerable<EntityRow> Partition(this Db db, long tableId, string partitionKey, string rowKey, int pageSize) =>
        KeyOrder.Pages<EntityRow>((last, count) => db.Query(
            $"""
             SELECT {EntityRow.Columns} FROM entities
             WHERE table_id = ?1 AND partition_key = ?2 AND row_key >= ?3 AND (?4 = 1 OR row_key > ?3) ORDER BY row_key LIMIT ?5
             """, EntityRow.Map, tableId, db.EntityKeys.Key(partitionKey),
            last is null ? db.EntityKeys.Floor(rowKey) : db.EntityKeys.Key(last.RowKey), last is null ? 1L : 0L, (long)count), pageSize)
        .Sorted(db.EntityKeys, row => row.RowKey, RowKeyOrder)
        .SkipWhile(row => Utf8Order.Instance.Compare(row.RowKey, rowKey) < 0);

    /// <summary>
    /// The partitions whose keys were cut at the same place, sorted by their real keys. For a key that was not cut,
    /// just the key itself.
    /// </summary>
    private static List<string> SameBeginning(this Db db, long tableId, string partitionKey)
    {
        if (!db.EntityKeys.IsCut(partitionKey))
            return [partitionKey];
        var found = new List<string>();
        var end = db.EntityKeys.Ceiling(partitionKey);
        var after = db.EntityKeys.Floor(partitionKey);
        while (db.First(
                   """
                   SELECT partition_key, full_partition FROM entities
                   WHERE table_id = ?1 AND partition_key > ?2 AND partition_key < ?3 ORDER BY partition_key LIMIT ?4
                   """, row => KeyCodec.Read(row, 0, 1), tableId, after, end, 1L) is { } next)
        {
            found.Add(next);
            after = db.EntityKeys.Key(next);
        }

        found.Sort(Utf8Order.Instance);
        return found;
    }
}
