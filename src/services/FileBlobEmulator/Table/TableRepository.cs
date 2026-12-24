using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using Microsoft.Data.Sqlite;

namespace FileBlobEmulator.Table;

internal sealed record TableRow(long Id, string Name, List<AccessPolicy> Policies)
{
    public const string Columns = "id, name, acl";

    public static TableRow Map(SqliteDataReader row) => new(row.GetInt64(0), row.GetString(1), AccessPolicies.Load(row.GetString(2)));
}

internal sealed record EntityRow(string PartitionKey, string RowKey, long Timestamp, Dictionary<string, EdmValue> Properties)
{
    public const string Columns = "partition_key, row_key, timestamp, properties";

    public static EntityRow Map(SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), row.GetInt64(2), Json.Load<Dictionary<string, EdmValue>>(row.GetString(3)));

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

/// <summary>SQL for tables and entities.</summary>
internal static class TableRepository
{
    public static TableRow? FindTable(this Db db, string name) =>
        db.First($"SELECT {TableRow.Columns} FROM tables WHERE name = ?1", TableRow.Map, name);

    public static TableRow GetTable(this Db db, string name) => db.FindTable(name) ??
        throw new StorageException(404, "TableNotFound", "The table specified does not exist.");

    public static void InsertTable(this WriteDb db, string name) =>
        db.Execute("INSERT INTO tables(name, acl) VALUES(?1, ?2)", name, AccessPolicies.Empty);

    public static void SaveTable(this WriteDb db, TableRow row) =>
        db.Execute("UPDATE tables SET acl = ?2 WHERE id = ?1", row.Id, AccessPolicies.Save(row.Policies));

    public static void DeleteTable(this WriteDb db, long id)
    {
        db.Execute("DELETE FROM entities WHERE table_id = ?1", id);
        db.Execute("DELETE FROM tables WHERE id = ?1", id);
    }

    public static EntityRow? FindEntity(this Db db, long tableId, string partitionKey, string rowKey) => db.First(
        $"SELECT {EntityRow.Columns} FROM entities WHERE table_id = ?1 AND partition_key = ?2 AND row_key = ?3",
        EntityRow.Map, tableId, partitionKey, rowKey);

    public static EntityRow GetEntity(this Db db, long tableId, string partitionKey, string rowKey) =>
        db.FindEntity(tableId, partitionKey, rowKey) ?? throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.");

    public static void SaveEntity(this WriteDb db, long tableId, EntityRow row) => db.Execute(
        """
        INSERT INTO entities VALUES(?1, ?2, ?3, ?4, ?5)
        ON CONFLICT DO UPDATE SET timestamp = excluded.timestamp, properties = excluded.properties
        """, tableId, row.PartitionKey, row.RowKey, row.Timestamp, Json.Save(row.Properties));

    public static void DeleteEntity(this WriteDb db, long tableId, EntityRow row) => db.Execute(
        "DELETE FROM entities WHERE table_id = ?1 AND partition_key = ?2 AND row_key = ?3", tableId, row.PartitionKey, row.RowKey);

    /// <summary>Reads entities in key order from a position on, until <paramref name="visit"/> returns false.</summary>
    public static void ScanEntities(this Db db, long tableId, string partitionKey, string rowKey, Func<EntityRow, bool> visit) => db.Scan(
        $"""
         SELECT {EntityRow.Columns} FROM entities WHERE table_id = ?1 AND (partition_key, row_key) >= (?2, ?3)
         ORDER BY partition_key, row_key
         """, row => visit(EntityRow.Map(row)), tableId, partitionKey, rowKey);
}
