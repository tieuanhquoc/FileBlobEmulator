using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Position in a listing. Snapshot "" sorts before every real value, so a position with it includes the name itself.
/// </summary>
internal sealed record ListPosition(string Name, string Snapshot);

/// <summary>Listing order: UTF-8 bytes of the name, then the snapshots of a blob before the blob itself.</summary>
internal sealed class BlobOrder : IComparer<BlobRow>
{
    public static readonly BlobOrder Instance = new();

    public int Compare(BlobRow? x, BlobRow? y) => Compare(x!, y!.Name, y.Snapshot);

    public static int Compare(BlobRow row, string name, string snapshot)
    {
        var byName = Utf8Order.Instance.Compare(row.Name, name);
        return byName != 0 ? byName : string.CompareOrdinal(row.Snapshot, snapshot);
    }
}

/// <summary>Reads blobs in listing order. Rows are fetched only as far as the caller enumerates.</summary>
internal static class BlobScan
{
    /// <summary>Blobs after a position, with uncommitted blobs merged in when asked for.</summary>
    public static IEnumerable<BlobRow> BlobsAfter(this Db db, long containerId, ListPosition after, bool snapshots, bool uncommitted, int pageSize)
    {
        var committed = db.Committed(containerId, after, snapshots, pageSize);
        var rows = uncommitted ? KeyOrder.Merge(committed, db.Uncommitted(containerId, after, pageSize), BlobOrder.Instance) : committed;
        // The query may start early when the name was cut, see KeyCodec.Floor.
        return rows.SkipWhile(row => BlobOrder.Compare(row, after.Name, after.Snapshot) <= 0);
    }

    private static IEnumerable<BlobRow> Committed(this Db db, long containerId, ListPosition after, bool snapshots, int pageSize) =>
        KeyOrder.Pages<BlobRow>((last, count) => db.Query(
            $"""
             SELECT {BlobRow.Columns} FROM blobs
             WHERE container_id = ?1 AND name >= ?2 AND (name > ?2 OR snapshot > ?3) AND (?4 = 1 OR snapshot = ?5)
             ORDER BY name, snapshot LIMIT ?6
             """, BlobRow.Map, containerId, last is null ? db.Names.Floor(after.Name) : db.Key(last.Name),
            db.Key(last?.Snapshot ?? after.Snapshot), snapshots ? 1L : 0L, db.Key(Schema.BaseBlob), (long)count), pageSize)
        .Sorted(db.Names, row => row.Name, BlobOrder.Instance);

    /// <summary>Names that only have staged blocks. Each is found through the first of its blocks.</summary>
    private static IEnumerable<BlobRow> Uncommitted(this Db db, long containerId, ListPosition after, int pageSize) =>
        KeyOrder.Pages<BlobRow>((last, count) => db.Query(
            """
            SELECT blob_name, full_name FROM blocks
            WHERE container_id = ?1 AND blob_name >= ?2 AND (blob_name > ?2 OR ?3 = 1)
              AND NOT EXISTS (SELECT 1 FROM blocks earlier WHERE earlier.container_id = blocks.container_id
                AND earlier.blob_name = blocks.blob_name AND earlier.block_id < blocks.block_id)
              AND NOT EXISTS (SELECT 1 FROM blobs WHERE blobs.container_id = blocks.container_id
                AND blobs.name = blocks.blob_name AND blobs.snapshot = ?4)
            ORDER BY blob_name LIMIT ?5
            """, row => UncommittedBlob(containerId, KeyCodec.Read(row, 0, 1)), containerId,
            last is null ? db.Names.Floor(after.Name) : db.Key(last.Name), last is null ? 1L : 0L, db.Key(Schema.BaseBlob), (long)count), pageSize)
        .Sorted(db.Names, row => row.Name, BlobOrder.Instance);

    private static BlobRow UncommittedBlob(long containerId, string name) => new(0, containerId, name, Schema.BaseBlob, BlobTypes.Block, 0,
        "", DateTimeOffset.MinValue, DateTimeOffset.MinValue, new BlobHeaders(null, null, null, null, null, null), [], [], new BlobState(), null);
}
