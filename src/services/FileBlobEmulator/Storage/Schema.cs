namespace FileBlobEmulator.Storage;

/// <summary>
/// Database schema. Times are UTC ticks. Text compares by UTF-8 bytes, which is the listing order of the service.
/// </summary>
internal static class Schema
{
    /// <summary>Raise this when a table changes, and add the migration next to it.</summary>
    public const long Version = 1;

    /// <summary>
    /// Snapshot value of a base blob. It sorts after every timestamp, so a listing by primary key returns the
    /// snapshots of a blob before the blob itself.
    /// </summary>
    public const string BaseBlob = "~";

    public static readonly string[] Statements =
    [
        "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID",
        "CREATE TABLE IF NOT EXISTS service_properties(service TEXT PRIMARY KEY, xml TEXT NOT NULL) WITHOUT ROWID",

        // Content files. extents and blocks are the only references to them.
        "CREATE TABLE IF NOT EXISTS chunks(id TEXT PRIMARY KEY, length INTEGER NOT NULL) WITHOUT ROWID",
        """
        CREATE TABLE IF NOT EXISTS containers(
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
        CREATE TABLE IF NOT EXISTS blobs(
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
        CREATE TABLE IF NOT EXISTS extents(
          blob_id INTEGER NOT NULL REFERENCES blobs(id),
          offset INTEGER NOT NULL,
          length INTEGER NOT NULL,
          chunk_id TEXT NOT NULL REFERENCES chunks(id),
          chunk_offset INTEGER NOT NULL,
          block_id TEXT,
          PRIMARY KEY(blob_id, offset)) WITHOUT ROWID
        """,
        "CREATE INDEX IF NOT EXISTS extents_by_chunk ON extents(chunk_id)",
        """
        CREATE TABLE IF NOT EXISTS blocks(
          container_id INTEGER NOT NULL REFERENCES containers(id),
          blob_name TEXT NOT NULL,
          block_id TEXT NOT NULL,
          sequence INTEGER NOT NULL,
          length INTEGER NOT NULL,
          chunk_id TEXT NOT NULL REFERENCES chunks(id),
          created INTEGER NOT NULL,
          PRIMARY KEY(container_id, blob_name, block_id)) WITHOUT ROWID
        """,
        "CREATE INDEX IF NOT EXISTS blocks_by_chunk ON blocks(chunk_id)",
        "CREATE INDEX IF NOT EXISTS blocks_by_age ON blocks(created)",

        """
        CREATE TABLE IF NOT EXISTS queues(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL UNIQUE,
          metadata TEXT NOT NULL,
          acl TEXT NOT NULL)
        """,
        """
        CREATE TABLE IF NOT EXISTS messages(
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
        "CREATE INDEX IF NOT EXISTS messages_by_visibility ON messages(queue_id, visible, sequence)",

        """
        CREATE TABLE IF NOT EXISTS tables(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL COLLATE NOCASE UNIQUE,
          acl TEXT NOT NULL)
        """,
        """
        CREATE TABLE IF NOT EXISTS entities(
          table_id INTEGER NOT NULL REFERENCES tables(id),
          partition_key TEXT NOT NULL,
          row_key TEXT NOT NULL,
          timestamp INTEGER NOT NULL,
          properties TEXT NOT NULL,
          PRIMARY KEY(table_id, partition_key, row_key)) WITHOUT ROWID
        """
    ];
}
