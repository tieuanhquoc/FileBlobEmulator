namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// Tables of the database servers. <see cref="SqliteSchema"/> has the same ones for SQLite. Times are UTC ticks.
/// </summary>
internal static class Schema
{
    /// <summary>Raise this when a table changes, and add the migration of every dialect next to it.</summary>
    public const long Version = 5;

    /// <summary>The version that added content_places.</summary>
    public const long FirstWithPlaces = 4;

    /// <summary>
    /// Snapshot value of a base blob. It sorts after every timestamp, so a listing in key order returns the
    /// snapshots of a blob before the blob itself.
    /// </summary>
    public const string BaseBlob = "~";

    // Every index has to fit SQL Server, which has the smallest limits: 900 bytes for the clustered index of entities
    // (8 + 2 * 432) and 1700 for others, of which blocks needs the most (8 + 1532 + 100).
    public const int NameBytes = 1500;
    public const int EntityKeyBytes = 400;

    /// <summary>
    /// Version 2, as it was released. The words in braces are types, see <see cref="SqlDialect.TypeNames"/>. Names a
    /// client chooses are always keys, so that no database applies its own rules for case, accents or spaces to them.
    /// </summary>
    public static readonly string[] RemoteStatements =
    [
        """{create} meta("key" {id} NOT NULL PRIMARY KEY, value {text} NOT NULL)""",

        // One row. Its lock is what makes sure that a single server writes, see WriterLease.
        "{create} writer(id {int} NOT NULL PRIMARY KEY, epoch {int} NOT NULL, batch {id} NOT NULL, last_tick {int} NOT NULL)",
        "{create} service_properties(service {id} NOT NULL PRIMARY KEY, xml {text} NOT NULL)",

        // Content. ChunkReferences names every table that refers to it.
        "{create} chunks(id {id} NOT NULL PRIMARY KEY, length {int} NOT NULL)",
        "{create} pending_deletes(sequence {identity}, chunk_id {id} NOT NULL)",
        """
        {create} containers(
          id {identity},
          name {short} NOT NULL,
          etag {id} NOT NULL,
          last_modified {int} NOT NULL,
          metadata {text} NOT NULL,
          public_access {text},
          acl {text} NOT NULL,
          lease {text},
          UNIQUE(name))
        """,
        """
        {create} blobs(
          id {identity},
          container_id {int} NOT NULL,
          name {name} NOT NULL,
          full_name {full} NOT NULL,
          snapshot {short} NOT NULL,
          type {id} NOT NULL,
          length {int} NOT NULL,
          etag {id} NOT NULL,
          created {int} NOT NULL,
          last_modified {int} NOT NULL,
          headers {text} NOT NULL,
          metadata {text} NOT NULL,
          tags {text} NOT NULL,
          state {text} NOT NULL,
          lease {text},
          UNIQUE(container_id, name, snapshot),
          FOREIGN KEY(container_id) REFERENCES containers(id))
        """,
        """
        {create} extents(
          blob_id {int} NOT NULL,
          "offset" {int} NOT NULL,
          length {int} NOT NULL,
          chunk_id {id} NOT NULL,
          chunk_offset {int} NOT NULL,
          block_id {id},
          PRIMARY KEY(blob_id, "offset"),
          FOREIGN KEY(blob_id) REFERENCES blobs(id),
          FOREIGN KEY(chunk_id) REFERENCES chunks(id))
        """,
        "CREATE INDEX extents_by_chunk ON extents(chunk_id)",
        """
        {create} blocks(
          container_id {int} NOT NULL,
          blob_name {name} NOT NULL,
          full_name {full} NOT NULL,
          block_id {short} NOT NULL,
          sequence {int} NOT NULL,
          length {int} NOT NULL,
          chunk_id {id} NOT NULL,
          created {int} NOT NULL,
          PRIMARY KEY {nonclustered} (container_id, blob_name, block_id),
          FOREIGN KEY(container_id) REFERENCES containers(id),
          FOREIGN KEY(chunk_id) REFERENCES chunks(id))
        """,
        "CREATE INDEX blocks_by_chunk ON blocks(chunk_id)",
        "CREATE INDEX blocks_by_age ON blocks(created)",

        "{create} queues(id {identity}, name {short} NOT NULL, metadata {text} NOT NULL, acl {text} NOT NULL, UNIQUE(name))",
        """
        {create} messages(
          sequence {identity},
          queue_id {int} NOT NULL,
          id {short} NOT NULL,
          inserted {int} NOT NULL,
          expires {int} NOT NULL,
          visible {int} NOT NULL,
          pop_receipt {id} NOT NULL,
          dequeue_count {int} NOT NULL,
          text {text} NOT NULL,
          UNIQUE(queue_id, id),
          FOREIGN KEY(queue_id) REFERENCES queues(id))
        """,
        "CREATE INDEX messages_by_visibility ON messages(queue_id, visible, sequence)",

        // name is the lower-case form, because table names do not depend on case. label is what the client wrote.
        "{create} tables(id {identity}, name {short} NOT NULL, label {id} NOT NULL, acl {text} NOT NULL, UNIQUE(name))",
        """
        {create} entities(
          table_id {int} NOT NULL,
          partition_key {entity} NOT NULL,
          full_partition {full} NOT NULL,
          row_key {entity} NOT NULL,
          full_row {full} NOT NULL,
          "timestamp" {int} NOT NULL,
          properties {text} NOT NULL,
          PRIMARY KEY(table_id, partition_key, row_key),
          FOREIGN KEY(table_id) REFERENCES tables(id))
        """
    ];

    /// <summary>
    /// Runs on every database, for new stores as well as old ones. MySQL commits each statement at once, so all of them
    /// have to work a second time after a start that was interrupted, see <see cref="MySqlDialect"/>.
    /// </summary>
    public static readonly string[] ToVersion3 =
    [
        // Set for something that was deleted and can still be restored: when it is gone for good.
        "ALTER TABLE containers ADD expires {int}",
        // Owner and access control list of the root directory. Those of every other path are in blobs.state.
        "ALTER TABLE containers ADD root_access {text}",
        "ALTER TABLE blobs ADD expires {int}",
        // Until then nothing may change or delete the blob. A legal hold has no end.
        "ALTER TABLE blobs ADD protected_until {int}",
        "CREATE INDEX containers_by_expiry ON containers(expires)",
        "CREATE INDEX blobs_by_expiry ON blobs(expires)",

        // A snapshot of a share is a row of its own, with copies of the items and extents.
        """
        {create} shares(
          id {identity},
          name {short} NOT NULL,
          snapshot {short} NOT NULL,
          etag {id} NOT NULL,
          last_modified {int} NOT NULL,
          metadata {text} NOT NULL,
          quota {int} NOT NULL,
          state {text} NOT NULL,
          acl {text} NOT NULL,
          lease {text},
          UNIQUE(name, snapshot))
        """,
        // parent is the item_id of the directory, so moving a directory changes one row. name is the upper-case form,
        // because names of files do not depend on case. label is what the client wrote.
        """
        {create} share_items(
          share_id {int} NOT NULL,
          item_id {int} NOT NULL,
          parent {int} NOT NULL,
          name {name} NOT NULL,
          label {text} NOT NULL,
          type {id} NOT NULL,
          length {int} NOT NULL,
          etag {id} NOT NULL,
          last_modified {int} NOT NULL,
          state {text} NOT NULL,
          lease {text},
          PRIMARY KEY(share_id, item_id),
          UNIQUE(share_id, parent, name),
          FOREIGN KEY(share_id) REFERENCES shares(id))
        """,
        """
        {create} share_extents(
          share_id {int} NOT NULL,
          item_id {int} NOT NULL,
          "offset" {int} NOT NULL,
          length {int} NOT NULL,
          chunk_id {id} NOT NULL,
          chunk_offset {int} NOT NULL,
          PRIMARY KEY(share_id, item_id, "offset"),
          FOREIGN KEY(share_id, item_id) REFERENCES share_items(share_id, item_id),
          FOREIGN KEY(chunk_id) REFERENCES chunks(id))
        """,
        "CREATE INDEX share_extents_by_chunk ON share_extents(chunk_id)",
        """
        {create} share_permissions(
          share_id {int} NOT NULL,
          id {id} NOT NULL,
          sddl {text} NOT NULL,
          PRIMARY KEY(share_id, id),
          FOREIGN KEY(share_id) REFERENCES shares(id))
        """
    ];

    /// <summary>
    /// Where each piece of content is in S3, see <see cref="Content.ContentPlaces"/>. A store in files leaves all of this
    /// empty. Like <see cref="ToVersion3"/>, every statement has to work a second time.
    /// </summary>
    public static readonly string[] ToVersion4 =
    [
        "{create} content_places(id {identity}, bucket {text} NOT NULL, prefix {text} NOT NULL)",
        "ALTER TABLE chunks ADD place_id {int}",
        "ALTER TABLE chunks ADD object_key {text}",
        // The start asks which places have content. Without it, a place that has none would mean reading all chunks.
        "CREATE INDEX chunks_by_place ON chunks(place_id)",
        // The row in chunks is gone when the content is deleted.
        "ALTER TABLE pending_deletes ADD place_id {int}",
        "ALTER TABLE pending_deletes ADD object_key {text}",
        // Where new content of the container goes. Empty for the bucket of the settings.
        "ALTER TABLE containers ADD place_id {int}"
    ];

    /// <summary>
    /// More stores in one database, and who may do what. The names of containers, queues, tables and shares of another
    /// store start with its name, see <see cref="StoreScope"/>, so no table had to be built again. A column store is empty
    /// for the main store. Like <see cref="ToVersion3"/>, every statement has to work a second time.
    /// </summary>
    public static readonly string[] ToVersion5 =
    [
        // Without the main store, whose name is in the settings.
        "{create} stores(name {id} NOT NULL PRIMARY KEY, created {int} NOT NULL)",
        // Without a password it is an app, which has only keys.
        """
        {create} users(
          name {id} NOT NULL PRIMARY KEY,
          password {text},
          must_change {int} NOT NULL,
          is_admin {int} NOT NULL,
          disabled {int} NOT NULL,
          created {int} NOT NULL,
          last_used {int})
        """,
        // A key without a user can do everything in its store. secret is encrypted, see SecretBox.
        """
        {create} access_keys(
          name {id} NOT NULL PRIMARY KEY,
          store {id} NOT NULL,
          user_name {id},
          secret {text} NOT NULL,
          created {int} NOT NULL,
          last_used {int})
        """,
        // name is one name, the beginning of names with a star at the end, or only the star.
        """
        {create} permissions(
          id {identity},
          user_name {id} NOT NULL,
          store {id} NOT NULL,
          service {id} NOT NULL,
          name {id} NOT NULL,
          role {id} NOT NULL)
        """
    ];
}

/// <summary>
/// Tables of SQLite. Text compares by UTF-8 bytes there, which is the listing order of the service. The first version
/// stays as it was released, a new database runs through the same migration as an old one.
/// </summary>
internal static class SqliteSchema
{
    public static readonly string[] Version1 =
    [
        "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID",
        "CREATE TABLE service_properties(service TEXT PRIMARY KEY, xml TEXT NOT NULL) WITHOUT ROWID",
        "CREATE TABLE chunks(id TEXT PRIMARY KEY, length INTEGER NOT NULL) WITHOUT ROWID",
        """
        CREATE TABLE containers(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL UNIQUE,
          etag TEXT NOT NULL,
          last_modified INTEGER NOT NULL,
          metadata TEXT NOT NULL,
          public_access TEXT,
          acl TEXT NOT NULL,
          lease TEXT)
        """,
        """
        CREATE TABLE blobs(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          container_id INTEGER NOT NULL REFERENCES containers(id),
          name TEXT NOT NULL,
          snapshot TEXT NOT NULL,
          type TEXT NOT NULL,
          length INTEGER NOT NULL,
          etag TEXT NOT NULL,
          created INTEGER NOT NULL,
          last_modified INTEGER NOT NULL,
          headers TEXT NOT NULL,
          metadata TEXT NOT NULL,
          tags TEXT NOT NULL,
          state TEXT NOT NULL,
          lease TEXT,
          UNIQUE(container_id, name, snapshot))
        """,
        """
        CREATE TABLE extents(
          blob_id INTEGER NOT NULL REFERENCES blobs(id),
          offset INTEGER NOT NULL,
          length INTEGER NOT NULL,
          chunk_id TEXT NOT NULL REFERENCES chunks(id),
          chunk_offset INTEGER NOT NULL,
          block_id TEXT,
          PRIMARY KEY(blob_id, offset)) WITHOUT ROWID
        """,
        "CREATE INDEX extents_by_chunk ON extents(chunk_id)",
        """
        CREATE TABLE blocks(
          container_id INTEGER NOT NULL REFERENCES containers(id),
          blob_name TEXT NOT NULL,
          block_id TEXT NOT NULL,
          sequence INTEGER NOT NULL,
          length INTEGER NOT NULL,
          chunk_id TEXT NOT NULL REFERENCES chunks(id),
          created INTEGER NOT NULL,
          PRIMARY KEY(container_id, blob_name, block_id)) WITHOUT ROWID
        """,
        "CREATE INDEX blocks_by_chunk ON blocks(chunk_id)",
        "CREATE INDEX blocks_by_age ON blocks(created)",
        """
        CREATE TABLE queues(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL UNIQUE,
          metadata TEXT NOT NULL,
          acl TEXT NOT NULL)
        """,
        """
        CREATE TABLE messages(
          sequence INTEGER PRIMARY KEY AUTOINCREMENT,
          queue_id INTEGER NOT NULL REFERENCES queues(id),
          id TEXT NOT NULL,
          inserted INTEGER NOT NULL,
          expires INTEGER NOT NULL,
          visible INTEGER NOT NULL,
          pop_receipt TEXT NOT NULL,
          dequeue_count INTEGER NOT NULL,
          text TEXT NOT NULL,
          UNIQUE(queue_id, id))
        """,
        "CREATE INDEX messages_by_visibility ON messages(queue_id, visible, sequence)",
        """
        CREATE TABLE tables(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL COLLATE NOCASE UNIQUE,
          acl TEXT NOT NULL)
        """,
        """
        CREATE TABLE entities(
          table_id INTEGER NOT NULL REFERENCES tables(id),
          partition_key TEXT NOT NULL,
          row_key TEXT NOT NULL,
          timestamp INTEGER NOT NULL,
          properties TEXT NOT NULL,
          PRIMARY KEY(table_id, partition_key, row_key)) WITHOUT ROWID
        """
    ];

    /// <summary>
    /// Adds what the database servers need, so that all of them run the same statements. The full names stay empty,
    /// because SQLite indexes names of any length.
    /// </summary>
    public static readonly string[] ToVersion2 =
    [
        "ALTER TABLE blobs ADD COLUMN full_name TEXT NOT NULL DEFAULT ''",
        "ALTER TABLE blocks ADD COLUMN full_name TEXT NOT NULL DEFAULT ''",
        "ALTER TABLE entities ADD COLUMN full_partition TEXT NOT NULL DEFAULT ''",
        "ALTER TABLE entities ADD COLUMN full_row TEXT NOT NULL DEFAULT ''",
        "ALTER TABLE tables ADD COLUMN label TEXT NOT NULL DEFAULT ''",
        "UPDATE tables SET label = name",
        "CREATE TABLE pending_deletes(sequence INTEGER PRIMARY KEY AUTOINCREMENT, chunk_id TEXT NOT NULL)",
        "CREATE TABLE writer(id INTEGER PRIMARY KEY, epoch INTEGER NOT NULL, batch TEXT NOT NULL, last_tick INTEGER NOT NULL)",
        "INSERT INTO writer VALUES(1, 0, '', 0)"
    ];
}
