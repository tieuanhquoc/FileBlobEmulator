using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>How a value is written to a backup, and what a restore turns it into.</summary>
internal enum ColumnKind
{
    Number,
    Text,

    /// <summary>The id that the database gave this row. Other rows refer to it, and a restore gives out a new one.</summary>
    Id,

    /// <summary>A name in a key column, see <see cref="KeyCodec"/>.</summary>
    Name,

    /// <summary>A name with a second column for what the key had to cut.</summary>
    LongName,

    /// <inheritdoc cref="LongName"/>
    EntityKey,

    /// <summary>What the client called a table. The restore makes the key from it.</summary>
    TableLabel,

    /// <summary>What the client called a file or directory in a share. The restore makes the key from it.</summary>
    ItemLabel,

    /// <summary>The id of a piece of content.</summary>
    Chunk,

    /// <summary>The id of a row in the table <see cref="StoreColumn.Target"/>.</summary>
    Reference
}

/// <param name="Name">Name in the backup and in the database.</param>
/// <param name="Kind">How its value is converted.</param>
/// <param name="Target">Table that a reference points to.</param>
internal sealed record StoreColumn(string Name, ColumnKind Kind, string? Target = null)
{
    /// <summary>Names with a value of <see cref="KeyCodec.Full"/> take two columns in every statement.</summary>
    public bool IsPair => Kind is ColumnKind.LongName or ColumnKind.EntityKey;
}

/// <param name="Name">Name of the table, and of its file in a backup.</param>
/// <param name="Columns">In the order of both statements.</param>
/// <param name="Select">Reads all rows. The order matters where ids or sequences tell what came first.</param>
/// <param name="Insert">Leaves out the id. Labels take two parameters, the key and the label.</param>
/// <param name="Count">Number of rows.</param>
[SuppressMessage("Performance", "CA1857:A constant is expected for the parameter", Justification = "StoreTables creates every instance, from constants.")]
internal sealed record StoreTable(string Name, StoreColumn[] Columns, string Select, string Insert, string Count)
{
    public void ForEachRow(Db db, Action<DbDataReader> read) => db.ForEach(Select, read);

    public bool HasRows(Db db) => db.Scalar<long>(Count) > 0;

    public void Add(WriteDb db, List<object?> values) => db.Execute(Insert, [.. values]);

    /// <summary>For a table with a column of <see cref="ColumnKind.Id"/>. Returns the new id.</summary>
    public long AddWithId(WriteDb db, List<object?> values) => db.Insert(Insert, [.. values]);
}

/// <summary>
/// Everything a backup contains, in an order in which each table comes after those it refers to. Not in it: the tables
/// meta and writer, which belong to one store, and pending_deletes, because a backup has no content without a use. Where
/// the content was is left out too, that is content_places with the columns place_id and object_key. A restored store
/// has everything in the bucket of its own settings.
/// </summary>
/// <remarks>
/// A new table or column has to be added here, a test compares this with the database. A backup that is older than a
/// column gets NULL there. When that is not right, the restore needs a conversion.
/// </remarks>
internal static class StoreTables
{
    public const string Chunks = "chunks";

    public static readonly StoreTable[] All =
    [
        new("stores", [Text("name"), Number("created")],
            "SELECT name, created FROM stores",
            "INSERT INTO stores(name, created) VALUES(?1, ?2)",
            "SELECT COUNT(*) FROM stores"),
        new("users", [Text("name"), Text("password"), Number("must_change"), Number("is_admin"), Number("disabled"), Number("created"), Number("last_used")],
            "SELECT name, password, must_change, is_admin, disabled, created, last_used FROM users",
            "INSERT INTO users(name, password, must_change, is_admin, disabled, created, last_used) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            "SELECT COUNT(*) FROM users"),
        // The secrets stay encrypted with the account key. A server with another one can restore them, but not use them.
        new("access_keys", [Text("name"), Text("store"), Text("user_name"), Text("secret"), Number("created"), Number("last_used")],
            "SELECT name, store, user_name, secret, created, last_used FROM access_keys",
            "INSERT INTO access_keys(name, store, user_name, secret, created, last_used) VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
            "SELECT COUNT(*) FROM access_keys"),
        new("permissions", [Id, Text("user_name"), Text("store"), Text("service"), Text("name"), Text("role")],
            "SELECT id, user_name, store, service, name, role FROM permissions ORDER BY id",
            "INSERT INTO permissions(user_name, store, service, name, role) VALUES(?1, ?2, ?3, ?4, ?5)",
            "SELECT COUNT(*) FROM permissions"),
        new("service_properties", [Text("service"), Text("xml")],
            "SELECT service, xml FROM service_properties",
            "INSERT INTO service_properties(service, xml) VALUES(?1, ?2)",
            "SELECT COUNT(*) FROM service_properties"),
        new("containers",
            [
                Id, Name("name"), Text("etag"), Number("last_modified"), Text("metadata"), Text("public_access"), Text("acl"), Text("lease"),
                Number("expires"), Text("root_access")
            ],
            "SELECT id, name, etag, last_modified, metadata, public_access, acl, lease, expires, root_access FROM containers ORDER BY id",
            """
            INSERT INTO containers(name, etag, last_modified, metadata, public_access, acl, lease, expires, root_access)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
            """,
            "SELECT COUNT(*) FROM containers"),
        new("blobs",
            [
                Id, Reference("container_id", "containers"), new("name", ColumnKind.LongName), Name("snapshot"), Text("type"), Number("length"),
                Text("etag"), Number("created"), Number("last_modified"), Text("headers"), Text("metadata"), Text("tags"), Text("state"),
                Text("lease"), Number("expires"), Number("protected_until")
            ],
            """
            SELECT id, container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags, state,
              lease, expires, protected_until FROM blobs ORDER BY id
            """,
            """
            INSERT INTO blobs(container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags,
              state, lease, expires, protected_until)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)
            """,
            "SELECT COUNT(*) FROM blobs"),
        new("extents",
            [
                Reference("blob_id", "blobs"), Number("offset"), Number("length"), new("chunk_id", ColumnKind.Chunk), Number("chunk_offset"),
                Text("block_id")
            ],
            """SELECT blob_id, "offset", length, chunk_id, chunk_offset, block_id FROM extents ORDER BY blob_id, "offset" """,
            """INSERT INTO extents(blob_id, "offset", length, chunk_id, chunk_offset, block_id) VALUES(?1, ?2, ?3, ?4, ?5, ?6)""",
            "SELECT COUNT(*) FROM extents"),
        new("blocks",
            [
                Reference("container_id", "containers"), new("blob_name", ColumnKind.LongName), Name("block_id"), Number("sequence"),
                Number("length"), new("chunk_id", ColumnKind.Chunk), Number("created")
            ],
            "SELECT container_id, blob_name, full_name, block_id, sequence, length, chunk_id, created FROM blocks",
            """
            INSERT INTO blocks(container_id, blob_name, full_name, block_id, sequence, length, chunk_id, created)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            """,
            "SELECT COUNT(*) FROM blocks"),
        new("queues", [Id, Name("name"), Text("metadata"), Text("acl")],
            "SELECT id, name, metadata, acl FROM queues ORDER BY id",
            "INSERT INTO queues(name, metadata, acl) VALUES(?1, ?2, ?3)",
            "SELECT COUNT(*) FROM queues"),
        new("messages",
            [
                Reference("queue_id", "queues"), Name("id"), Number("inserted"), Number("expires"), Number("visible"), Text("pop_receipt"),
                Number("dequeue_count"), Text("text")
            ],
            "SELECT queue_id, id, inserted, expires, visible, pop_receipt, dequeue_count, text FROM messages ORDER BY sequence",
            """
            INSERT INTO messages(queue_id, id, inserted, expires, visible, pop_receipt, dequeue_count, text)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            """,
            "SELECT COUNT(*) FROM messages"),
        new("tables", [Id, new("label", ColumnKind.TableLabel), Text("acl")],
            "SELECT id, label, acl FROM tables ORDER BY id",
            "INSERT INTO tables(name, label, acl) VALUES(?1, ?2, ?3)",
            "SELECT COUNT(*) FROM tables"),
        new("entities",
            [
                Reference("table_id", "tables"), new("partition_key", ColumnKind.EntityKey), new("row_key", ColumnKind.EntityKey),
                Number("timestamp"), Text("properties")
            ],
            """SELECT table_id, partition_key, full_partition, row_key, full_row, "timestamp", properties FROM entities""",
            """
            INSERT INTO entities(table_id, partition_key, full_partition, row_key, full_row, "timestamp", properties)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)
            """,
            "SELECT COUNT(*) FROM entities"),
        new("shares",
            [
                Id, Name("name"), Name("snapshot"), Text("etag"), Number("last_modified"), Text("metadata"), Number("quota"), Text("state"),
                Text("acl"), Text("lease")
            ],
            "SELECT id, name, snapshot, etag, last_modified, metadata, quota, state, acl, lease FROM shares ORDER BY id",
            """
            INSERT INTO shares(name, snapshot, etag, last_modified, metadata, quota, state, acl, lease)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
            """,
            "SELECT COUNT(*) FROM shares"),
        new("share_permissions", [Reference("share_id", "shares"), Text("id"), Text("sddl")],
            "SELECT share_id, id, sddl FROM share_permissions",
            "INSERT INTO share_permissions(share_id, id, sddl) VALUES(?1, ?2, ?3)",
            "SELECT COUNT(*) FROM share_permissions"),
        new("share_items",
            [
                Reference("share_id", "shares"), Number("item_id"), Number("parent"), new("label", ColumnKind.ItemLabel), Text("type"),
                Number("length"), Text("etag"), Number("last_modified"), Text("state"), Text("lease")
            ],
            "SELECT share_id, item_id, parent, label, type, length, etag, last_modified, state, lease FROM share_items",
            """
            INSERT INTO share_items(share_id, item_id, parent, name, label, type, length, etag, last_modified, state, lease)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
            """,
            "SELECT COUNT(*) FROM share_items"),
        new("share_extents",
            [
                Reference("share_id", "shares"), Number("item_id"), Number("offset"), Number("length"), new("chunk_id", ColumnKind.Chunk),
                Number("chunk_offset")
            ],
            """SELECT share_id, item_id, "offset", length, chunk_id, chunk_offset FROM share_extents ORDER BY share_id, item_id, "offset" """,
            """INSERT INTO share_extents(share_id, item_id, "offset", length, chunk_id, chunk_offset) VALUES(?1, ?2, ?3, ?4, ?5, ?6)""",
            "SELECT COUNT(*) FROM share_extents")
    ];

    private static StoreColumn Id => new("id", ColumnKind.Id);
    private static StoreColumn Number(string name) => new(name, ColumnKind.Number);
    private static StoreColumn Text(string name) => new(name, ColumnKind.Text);
    private static StoreColumn Name(string name) => new(name, ColumnKind.Name);
    private static StoreColumn Reference(string name, string target) => new(name, ColumnKind.Reference, target);
}
