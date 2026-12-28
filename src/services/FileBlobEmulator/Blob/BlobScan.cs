using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Position in a listing. Snapshot "" sorts before every real value, so a position with it includes the name itself.
/// </summary>
internal sealed record ListPosition(string Name, string Snapshot)
{
    /// <summary>The smallest text that sorts after every name starting with the group.</summary>
    public static string After(string group) => group + char.ConvertFromUtf32(0x10FFFF);
}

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

/// <summary>What a listing returns besides the blobs themselves.</summary>
/// <param name="Snapshots">Snapshots.</param>
/// <param name="Versions">Older versions.</param>
/// <param name="Deleted">What was deleted and can be restored, of the kinds that are listed.</param>
/// <param name="VersionsOnly">The last version of blobs that have no current one.</param>
/// <param name="Uncommitted">Blobs that only have staged blocks.</param>
internal sealed record BlobSelection(bool Snapshots, bool Versions, bool Deleted, bool VersionsOnly, bool Uncommitted)
{
    public static readonly BlobSelection Current = new(false, false, false, false, false);

    public bool OnlyCurrent => !Snapshots && !Versions && !Deleted && !VersionsOnly;

    public bool Includes(BlobRow row) => row.Kind switch
    {
        BlobKind.Current => true,
        BlobKind.Snapshot => Snapshots,
        BlobKind.Version => Versions || VersionsOnly,
        BlobKind.DeletedBlob => Deleted,
        BlobKind.DeletedSnapshot => Deleted && Snapshots,
        BlobKind.DeletedVersion => Deleted && Versions,
        _ => false
    };
}

/// <summary>Reads blobs in listing order. Rows are fetched only as far as the caller enumerates.</summary>
internal static class BlobScan
{
    /// <summary>Blobs after a position, with uncommitted blobs merged in when asked for.</summary>
    public static IEnumerable<BlobRow> BlobsAfter(this Db db, long containerId, ListPosition after, BlobSelection select, int pageSize)
    {
        var now = DateTimeOffset.UtcNow;
        var committed = db.Committed(containerId, after, select.OnlyCurrent, pageSize).Where(row => select.Includes(row) && !row.IsExpired(now) &&
            (row.Kind is not BlobKind.Version || select.Versions || db.IsLastOfDeleted(row)));
        var rows = select.Uncommitted ? KeyOrder.Merge(committed, db.Staged(containerId, after, now, false, pageSize), BlobOrder.Instance) : committed;
        // The query may start early when the name was cut, see KeyCodec.Floor.
        return rows.SkipWhile(row => BlobOrder.Compare(row, after.Name, after.Snapshot) <= 0);
    }

    private static bool IsLastOfDeleted(this Db db, BlobRow version) => db.FindBlob(version.ContainerId, version.Name) is null &&
        db.Kept(version.ContainerId, version.Name, BlobKeys.Version)[^1].Id == version.Id;

    private static IEnumerable<BlobRow> Committed(this Db db, long containerId, ListPosition after, bool onlyCurrent, int pageSize) =>
        KeyOrder.Pages<BlobRow>((last, count) => db.Query(
            $"""
             SELECT {BlobRow.Columns} FROM blobs
             WHERE container_id = ?1 AND name >= ?2 AND (name > ?2 OR snapshot > ?3) AND (?4 = 1 OR snapshot = ?5)
             ORDER BY name, snapshot LIMIT ?6
             """, BlobRow.Map, containerId, last is null ? db.Names.Floor(after.Name) : db.Key(last.Name),
            db.Key(last?.Snapshot ?? after.Snapshot), onlyCurrent ? 0L : 1L, db.Key(Schema.BaseBlob), (long)count), pageSize)
        .Sorted(db.Names, row => row.Name, BlobOrder.Instance);

    /// <summary>Everything stored under a path and below it: blobs, snapshots, versions, and what was deleted or has expired.</summary>
    public static List<BlobRow> Subtree(this Db db, long containerId, string path)
    {
        var below = path + "/";
        var own = db.Query($"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 ORDER BY snapshot", BlobRow.Map, containerId, db.Key(path));
        return [.. own, .. db.Committed(containerId, new ListPosition(below, ""), false, KeyOrder.PageSize).BelowPrefix(below)];
    }

    /// <summary>Names at and below a path that have staged blocks, whether there is a blob or not.</summary>
    public static List<string> StagedNames(this Db db, long containerId, string path)
    {
        var below = path + "/";
        var names = db.Staged(containerId, new ListPosition(below, ""), default, true, KeyOrder.PageSize).BelowPrefix(below).Select(row => row.Name).ToList();
        return db.BlockCount(containerId, path) > 0 ? [path, .. names] : names;
    }

    // The query may start early when the name was cut, see KeyCodec.Floor.
    private static IEnumerable<BlobRow> BelowPrefix(this IEnumerable<BlobRow> rows, string prefix) => rows
        .SkipWhile(row => Utf8Order.Instance.Compare(row.Name, prefix) < 0)
        .TakeWhile(row => row.Name.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>
    /// Names with staged blocks, those that also have a blob only when asked for. Each is found through the first of
    /// its blocks.
    /// </summary>
    private static IEnumerable<BlobRow> Staged(this Db db, long containerId, ListPosition after, DateTimeOffset now, bool withBlobs, int pageSize) =>
        KeyOrder.Pages<BlobRow>((last, count) => db.Query(
            """
            SELECT blob_name, full_name FROM blocks
            WHERE container_id = ?1 AND blob_name >= ?2 AND (blob_name > ?2 OR ?3 = 1)
              AND NOT EXISTS (SELECT 1 FROM blocks earlier WHERE earlier.container_id = blocks.container_id
                AND earlier.blob_name = blocks.blob_name AND earlier.block_id < blocks.block_id)
              AND (?6 = 1 OR NOT EXISTS (SELECT 1 FROM blobs WHERE blobs.container_id = blocks.container_id
                AND blobs.name = blocks.blob_name AND blobs.snapshot = ?4
                AND (blobs.expires IS NULL OR blobs.expires > ?5 OR blobs.protected_until > ?5)))
            ORDER BY blob_name LIMIT ?7
            """, row => UncommittedBlob(containerId, KeyCodec.Read(row, 0, 1)), containerId,
            last is null ? db.Names.Floor(after.Name) : db.Key(last.Name), last is null ? 1L : 0L, db.Key(Schema.BaseBlob), now.Ticks,
            withBlobs ? 1L : 0L, (long)count), pageSize)
        .Sorted(db.Names, row => row.Name, BlobOrder.Instance);

    private static BlobRow UncommittedBlob(long containerId, string name) => new(0, containerId, name, Schema.BaseBlob, BlobTypes.Block, 0,
        "", DateTimeOffset.MinValue, DateTimeOffset.MinValue, new BlobHeaders(null, null, null, null, null, null), [], [], new BlobState(), null);
}
