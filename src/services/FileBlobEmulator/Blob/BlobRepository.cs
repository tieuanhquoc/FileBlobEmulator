using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>
/// SQL for containers and blobs. Content references change only in <see cref="ReplaceExtents"/>,
/// <see cref="OverwritePages"/>, <see cref="AddExtent"/>, <see cref="DeleteBlob"/>, <see cref="DeleteBlocks"/> and
/// <see cref="DeleteContainer"/>, which release chunks in the same transaction.
/// </summary>
internal static class BlobRepository
{
    public static ContainerRow? FindContainer(this Db db, string name) => db.First(
        $"SELECT {ContainerRow.Columns} FROM containers WHERE name = ?1", ContainerRow.Map, db.Key(name));

    public static ContainerRow GetContainer(this Db db, string? name) => db.FindContainer(name ?? "") ??
        throw new StorageException(404, "ContainerNotFound", "The specified container does not exist.");

    /// <summary>Containers after a name in listing order, at most <paramref name="count"/>.</summary>
    public static List<ContainerRow> ContainersAfter(this Db db, string prefix, string marker, int count) =>
        KeyOrder.Pages<ContainerRow>((last, size) => db.Query(
                $"SELECT {ContainerRow.Columns} FROM containers WHERE name >= ?1 AND name > ?2 ORDER BY name LIMIT ?3",
                ContainerRow.Map, db.Key(prefix), db.Key(last?.Name ?? marker), (long)size), Math.Min(count, KeyOrder.PageSize))
            .TakeWhile(row => row.Name.StartsWith(prefix, StringComparison.Ordinal)).Take(count).ToList();

    public static void SaveContainer(this WriteDb db, ContainerRow row) => db.Execute(
        "UPDATE containers SET etag = ?2, last_modified = ?3, metadata = ?4, public_access = ?5, acl = ?6, lease = ?7 WHERE id = ?1",
        row.Id, row.ETag, row.LastModified.Ticks, Json.Save(row.Metadata), row.PublicAccess, AccessPolicies.Save(row.Policies), Lease.Save(row.Lease));

    public static void DeleteContainer(this WriteDb db, long id)
    {
        var chunks = db.Query(
            """
            SELECT chunk_id FROM extents WHERE blob_id IN (SELECT id FROM blobs WHERE container_id = ?1)
            UNION SELECT chunk_id FROM blocks WHERE container_id = ?1
            """, row => row.GetString(0), id);
        db.Execute("DELETE FROM extents WHERE blob_id IN (SELECT id FROM blobs WHERE container_id = ?1)", id);
        db.Execute("DELETE FROM blocks WHERE container_id = ?1", id);
        db.Execute("DELETE FROM blobs WHERE container_id = ?1", id);
        db.Execute("DELETE FROM containers WHERE id = ?1", id);
        db.ReleaseChunks(chunks);
    }

    public static BlobRow? FindBlob(this Db db, long containerId, string name, string? snapshot = null) => db.First(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot = ?3",
        BlobRow.Map, containerId, db.Key(name), db.Key(snapshot ?? Schema.BaseBlob));

    public static BlobRow GetBlob(this Db db, long containerId, string name, string? snapshot = null) =>
        db.FindBlob(containerId, name, snapshot) ?? throw new StorageException(404, "BlobNotFound", "The specified blob does not exist.");

    /// <summary>Snapshots of a blob, oldest first, without the blob itself.</summary>
    public static List<BlobRow> Snapshots(this Db db, long containerId, string name) => db.Query(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot < ?3 ORDER BY snapshot",
        BlobRow.Map, containerId, db.Key(name), db.Key(Schema.BaseBlob));

    /// <summary>
    /// Blobs with tags in the order they were created, of one container or of all. Fetched only as far as the caller
    /// enumerates.
    /// </summary>
    public static IEnumerable<TaggedBlob> TaggedBlobsAfter(this Db db, long? containerId, long afterId) =>
        KeyOrder.Pages<TaggedBlob>((last, size) => db.Query(
            """
            SELECT blobs.id, containers.name, blobs.name, blobs.full_name, blobs.tags
            FROM blobs JOIN containers ON containers.id = blobs.container_id
            WHERE blobs.id > ?1 AND blobs.snapshot = ?2 AND blobs.tags <> '{}' AND (?3 = 0 OR blobs.container_id = ?3)
            ORDER BY blobs.id LIMIT ?4
            """, row => new TaggedBlob(row.GetInt64(0), KeyCodec.Read(row, 1), KeyCodec.Read(row, 2, 3), Json.Map(row.GetString(4))),
            last?.Id ?? afterId, db.Key(Schema.BaseBlob), containerId ?? 0L, (long)size));

    /// <summary>Every content change gives a new ETag, so an equal ETag means equal content.</summary>
    public static string? ETagOf(this Db db, long blobId) => db.Scalar<string>("SELECT etag FROM blobs WHERE id = ?1", blobId);

    /// <summary>Inserts a row with id 0, updates it otherwise. Returns the row with its id.</summary>
    public static BlobRow SaveBlob(this WriteDb db, BlobRow row)
    {
        if (row.Id == 0)
        {
            var id = db.Insert(
                """
                INSERT INTO blobs(container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags, state, lease)
                VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)
                """, row.ContainerId, db.Key(row.Name), db.Names.Full(row.Name), db.Key(row.Snapshot), row.Type, row.Length, row.ETag,
                row.Created.Ticks, row.LastModified.Ticks, Json.Save(row.Headers), Json.Save(row.Metadata), Json.Save(row.Tags),
                Json.Save(row.State), Lease.Save(row.Lease));
            return row with { Id = id };
        }

        db.Execute(
            """
            UPDATE blobs SET type = ?2, length = ?3, etag = ?4, created = ?5, last_modified = ?6, headers = ?7, metadata = ?8,
              tags = ?9, state = ?10, lease = ?11 WHERE id = ?1
            """, row.Id, row.Type, row.Length, row.ETag, row.Created.Ticks, row.LastModified.Ticks, Json.Save(row.Headers),
            Json.Save(row.Metadata), Json.Save(row.Tags), Json.Save(row.State), Lease.Save(row.Lease));
        return row;
    }

    public static List<Extent> Extents(this Db db, long blobId, long start = 0, long end = long.MaxValue) => db.Query(
        // The extent that begins before the range can still reach into it.
        """
        SELECT "offset", length, chunk_id, chunk_offset, block_id FROM extents
        WHERE blob_id = ?1 AND "offset" < ?3
          AND "offset" >= COALESCE((SELECT MAX("offset") FROM extents WHERE blob_id = ?1 AND "offset" <= ?2), 0)
          AND "offset" + length > ?2
        ORDER BY "offset"
        """, row => new Extent(row.GetInt64(0), row.GetInt64(1), row.GetString(2), row.GetInt64(3), row.IsDBNull(4) ? null : row.GetString(4)),
        blobId, start, end);

    public static void AddExtent(this WriteDb db, long blobId, Extent extent) => db.Execute(
        "INSERT INTO extents VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
        blobId, extent.Offset, extent.Length, extent.ChunkId, extent.ChunkOffset, extent.BlockId);

    /// <summary>Lets another blob share the same content.</summary>
    public static void CopyExtents(this WriteDb db, long fromBlobId, long toBlobId) => db.Execute(
        """INSERT INTO extents SELECT ?2, "offset", length, chunk_id, chunk_offset, block_id FROM extents WHERE blob_id = ?1""",
        fromBlobId, toBlobId);

    public static void ReplaceExtents(this WriteDb db, long blobId, IEnumerable<Extent> extents)
    {
        var old = db.Query("SELECT DISTINCT chunk_id FROM extents WHERE blob_id = ?1", row => row.GetString(0), blobId);
        db.Execute("DELETE FROM extents WHERE blob_id = ?1", blobId);
        foreach (var extent in extents)
            db.AddExtent(blobId, extent);
        db.ReleaseChunks(old);
    }

    /// <summary>Clears a range, keeps what lies outside it, and optionally puts new content there.</summary>
    public static void OverwritePages(this WriteDb db, long blobId, long start, long length, string? chunkId)
    {
        var end = start + length;
        var touched = db.Extents(blobId, start, end);
        foreach (var extent in touched)
        {
            db.Execute("""DELETE FROM extents WHERE blob_id = ?1 AND "offset" = ?2""", blobId, extent.Offset);
            if (extent.Offset < start)
                db.AddExtent(blobId, extent with { Length = start - extent.Offset });
            if (extent.End > end)
                db.AddExtent(blobId, new Extent(end, extent.End - end, extent.ChunkId, extent.ChunkOffset + end - extent.Offset, null));
        }

        if (chunkId is not null)
            db.AddExtent(blobId, new Extent(start, length, chunkId, 0, null));
        db.ReleaseChunks(touched.Select(extent => extent.ChunkId));
    }

    public static void DeleteBlob(this WriteDb db, long blobId)
    {
        db.ReplaceExtents(blobId, []);
        db.Execute("DELETE FROM blobs WHERE id = ?1", blobId);
    }

    public static long BlockCount(this Db db, long containerId, string blobName) => db.Scalar<long>(
        "SELECT COUNT(*) FROM blocks WHERE container_id = ?1 AND blob_name = ?2", containerId, db.Key(blobName));

    /// <summary>Any staged block id, to compare its length with a new one.</summary>
    public static string? AnyBlockId(this Db db, long containerId, string blobName) => db.First(
        "SELECT block_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 ORDER BY block_id LIMIT ?3",
        row => KeyCodec.Read(row, 0), containerId, db.Key(blobName), 1L);

    /// <summary>Staged blocks in the order they were uploaded.</summary>
    public static List<StagedBlock> Blocks(this Db db, long containerId, string blobName) => db.Query(
        "SELECT block_id, length, chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 ORDER BY sequence",
        row => new StagedBlock(KeyCodec.Read(row, 0), row.GetInt64(1), row.GetString(2)), containerId, db.Key(blobName));

    /// <param name="db">The running transaction.</param>
    /// <param name="containerId">Container of the blob.</param>
    /// <param name="blobName">The blob does not have to exist yet.</param>
    /// <param name="block">Replaces a staged block with the same id.</param>
    /// <param name="sequence">A tick that was never used before, so later blocks sort behind earlier ones.</param>
    /// <param name="now">Decides when the block expires.</param>
    public static void StageBlock(this WriteDb db, long containerId, string blobName, StagedBlock block, long sequence, DateTimeOffset now)
    {
        var (name, id) = (db.Key(blobName), db.Key(block.Id));
        var old = db.Scalar<string>("SELECT chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 AND block_id = ?3", containerId, name, id);
        if (old is null)
        {
            db.Execute(
                """
                INSERT INTO blocks(container_id, blob_name, full_name, block_id, sequence, length, chunk_id, created)
                VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
                """, containerId, name, db.Names.Full(blobName), id, sequence, block.Length, block.ChunkId, now.Ticks);
            return;
        }

        db.Execute(
            """
            UPDATE blocks SET sequence = ?4, length = ?5, chunk_id = ?6, created = ?7
            WHERE container_id = ?1 AND blob_name = ?2 AND block_id = ?3
            """, containerId, name, id, sequence, block.Length, block.ChunkId, now.Ticks);
        db.ReleaseChunks([old]);
    }

    public static void DeleteBlocks(this WriteDb db, long containerId, string blobName) => db.DeleteBlocksByKey(containerId, db.Key(blobName));

    /// <summary>
    /// Drops uncommitted blocks of blobs whose newest block is older than the limit. A blob that is still being
    /// uploaded keeps all its blocks.
    /// </summary>
    public static int DeleteExpiredBlocks(this WriteDb db, DateTimeOffset olderThan)
    {
        var expired = db.Query("SELECT container_id, blob_name FROM blocks GROUP BY container_id, blob_name HAVING MAX(created) < ?1",
            row => (Container: row.GetInt64(0), NameKey: row.GetValue(1)), olderThan.Ticks);
        foreach (var (container, nameKey) in expired)
            db.DeleteBlocksByKey(container, nameKey);
        return expired.Count;
    }

    private static void DeleteBlocksByKey(this WriteDb db, long containerId, object nameKey)
    {
        var chunks = db.Query("SELECT chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2", row => row.GetString(0), containerId, nameKey);
        if (chunks.Count == 0)
            return;
        db.Execute("DELETE FROM blocks WHERE container_id = ?1 AND blob_name = ?2", containerId, nameKey);
        db.ReleaseChunks(chunks);
    }
}

public sealed record StagedBlock(string Id, long Length, string ChunkId);

internal sealed record TaggedBlob(long Id, string Container, string Name, Dictionary<string, string> Tags);
