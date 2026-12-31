using System.Data.Common;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Table;

/// <param name="Id">Key of the entities.</param>
/// <param name="Key">Has the spelling the table was created with. Lookups ignore case.</param>
/// <param name="Policies">Stored access policies.</param>
internal sealed record TableRow(long Id, ResourceKey Key, List<AccessPolicy> Policies)
{
    public const string Columns = "id, label, acl";

    public string Name => Key.Name;

    public static TableRow Map(DbDataReader row) =>
        new(row.GetInt64(0), ResourceKey.Load(row.GetString(1)), AccessPolicies.Load(row.GetString(2)));
}

internal sealed record EntityRow(string PartitionKey, string RowKey, long Timestamp, Dictionary<string, EdmValue> Properties)
{
    public const string Columns = "partition_key, full_partition, row_key, full_row, \"timestamp\", properties";

    public static EntityRow Map(DbDataReader row) => new(
        KeyCodec.Read(row, 0, 1), KeyCodec.Read(row, 2, 3), row.GetInt64(4), Json.Load<Dictionary<string, EdmValue>>(row.GetString(5)));

    public EdmValue? Find(string name) => name switch
    {
        "PartitionKey" => new EdmValue(EdmType.String, PartitionKey),
        "RowKey" => new EdmValue(EdmType.String, RowKey),
        "Timestamp" => EdmValue.FromTime(new DateTimeOffset(Timestamp, TimeSpan.Zero)),
        _ => Properties.GetValueOrDefault(name)
    };

    /// <summary>The ETag is the timestamp. Every change gets a timestamp that was never used before.</summary>
    public string ETag => $"W/\"datetime'{Uri.EscapeDataString(XmlBody.Iso8601(new DateTimeOffset(Timestamp, TimeSpan.Zero)))}'\"";
}

/// <summary>SQL for tables and entities. <see cref="EntityScan"/> reads many entities in order.</summary>
internal static class TableRepository
{
    public static TableRow? FindTable(this Db db, ResourceKey key) =>
        db.First($"SELECT {TableRow.Columns} FROM tables WHERE name = ?1", TableRow.Map, db.TableKey(key.Stored));

    public static TableRow GetTable(this Db db, ResourceKey key) => db.FindTable(key) ??
        throw new StorageException(404, "TableNotFound", "The table specified does not exist.");

    /// <summary>Tables of a store from a name on, which itself is included. Fetched only as far as the caller enumerates.</summary>
    public static IEnumerable<TableRow> TablesFrom(this Db db, StoreScope store, string name) => KeyOrder.Pages<TableRow>((last, size) => db.Query(
            $"SELECT {TableRow.Columns} FROM tables WHERE name >= ?1 AND (?2 = 1 OR name > ?1) ORDER BY name LIMIT ?3",
            TableRow.Map, db.TableKey(last?.Key.Stored ?? store.Prefix + name), last is null ? 1L : 0L, (long)size))
        .TakeWhile(row => row.Key.Stored.StartsWith(store.Prefix, StringComparison.Ordinal)).Where(row => row.Key.Store == store);

    public static void InsertTable(this WriteDb db, ResourceKey key)
    {
        db.RequireStore(key.Store);
        db.Execute("INSERT INTO tables(name, label, acl) VALUES(?1, ?2, ?3)", db.TableKey(key.Stored), key.Stored, AccessPolicies.Empty);
    }

    public static void SaveTable(this WriteDb db, TableRow row) =>
        db.Execute("UPDATE tables SET acl = ?2 WHERE id = ?1", row.Id, AccessPolicies.Save(row.Policies));

    public static void DeleteTable(this WriteDb db, long id)
    {
        db.Execute("DELETE FROM entities WHERE table_id = ?1", id);
        db.Execute("DELETE FROM tables WHERE id = ?1", id);
    }

    public static EntityRow? FindEntity(this Db db, long tableId, string partitionKey, string rowKey) => db.First(
        $"SELECT {EntityRow.Columns} FROM entities WHERE table_id = ?1 AND partition_key = ?2 AND row_key = ?3",
        EntityRow.Map, tableId, db.EntityKeys.Key(partitionKey), db.EntityKeys.Key(rowKey));

    public static EntityRow GetEntity(this Db db, long tableId, string partitionKey, string rowKey) =>
        db.FindEntity(tableId, partitionKey, rowKey) ?? throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.");

    /// <param name="db">The running transaction.</param>
    /// <param name="tableId">Table of the entity.</param>
    /// <param name="row">The new state.</param>
    /// <param name="exists">Whether the same transaction has found an entity with these keys.</param>
    public static void SaveEntity(this WriteDb db, long tableId, EntityRow row, bool exists)
    {
        var (partition, key) = (db.EntityKeys.Key(row.PartitionKey), db.EntityKeys.Key(row.RowKey));
        if (exists)
        {
            db.Execute(
                """UPDATE entities SET "timestamp" = ?4, properties = ?5 WHERE table_id = ?1 AND partition_key = ?2 AND row_key = ?3""",
                tableId, partition, key, row.Timestamp, Json.Save(row.Properties));
            return;
        }

        db.Execute(
            """
            INSERT INTO entities(table_id, partition_key, full_partition, row_key, full_row, "timestamp", properties)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)
            """, tableId, partition, db.EntityKeys.Full(row.PartitionKey), key, db.EntityKeys.Full(row.RowKey), row.Timestamp, Json.Save(row.Properties));
    }

    public static void DeleteEntity(this WriteDb db, long tableId, EntityRow row) => db.Execute(
        "DELETE FROM entities WHERE table_id = ?1 AND partition_key = ?2 AND row_key = ?3",
        tableId, db.EntityKeys.Key(row.PartitionKey), db.EntityKeys.Key(row.RowKey));

    // Table names consist of ASCII letters and digits, so lower case is the same in every culture.
    internal static object TableKey(this Db db, string name) => db.Key(name.ToLowerInvariant());
}
