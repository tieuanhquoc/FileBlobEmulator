using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Blob;

/// <summary>
/// SQL for containers and blobs. Content references change only in <see cref="ReplaceExtents"/>,
/// <see cref="OverwritePages"/>, <see cref="AddExtent"/>, <see cref="DeleteBlob"/>, <see cref="DeleteBlocks"/> and
/// <see cref="DeleteContainer"/>, which release chunks in the same transaction.
/// </summary>
internal static class BlobRepository
{
    public static ContainerRow? FindContainer(this Db db, string name) => db.First(
        $"SELECT {ContainerRow.Columns} FROM containers WHERE name = ?1", ContainerRow.Map, name);

    public static ContainerRow GetContainer(this Db db, string? name) => db.FindContainer(name ?? "") ??
        throw new StorageException(404, "ContainerNotFound", "The specified container does not exist.");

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
        BlobRow.Map, containerId, name, snapshot ?? Schema.BaseBlob);

    public static BlobRow GetBlob(this Db db, long containerId, string name, string? snapshot = null) =>
        db.FindBlob(containerId, name, snapshot) ?? throw new StorageException(404, "BlobNotFound", "The specified blob does not exist.");

    /// <summary>Snapshots of a blob, oldest first, without the blob itself.</summary>
    public static List<BlobRow> Snapshots(this Db db, long containerId, string name) => db.Query(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot < ?3 ORDER BY snapshot",
        BlobRow.Map, containerId, name, Schema.BaseBlob);

    /// <summary>Every content change gives a new ETag, so an equal ETag means equal content.</summary>
    public static string? ETagOf(this Db db, long blobId) => db.Scalar<string>("SELECT etag FROM blobs WHERE id = ?1", blobId);

    /// <summary>Inserts a row with id 0, updates it otherwise. Returns the row with its id.</summary>
    public static BlobRow SaveBlob(this WriteDb db, BlobRow row)
    {
        if (row.Id == 0)
        {
            var id = db.Insert(
                """
                INSERT INTO blobs(container_id, name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags, state, lease)
                VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13)
                """, row.ContainerId, row.Name, row.Snapshot, row.Type, row.Length, row.ETag, row.Created.Ticks, row.LastModified.Ticks,
                Json.Save(row.Headers), Json.Save(row.Metadata), Json.Save(row.Tags), Json.Save(row.State), Lease.Save(row.Lease));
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
        SELECT offset, length, chunk_id, chunk_offset, block_id FROM extents
        WHERE blob_id = ?1 AND offset < ?3
          AND offset >= COALESCE((SELECT MAX(offset) FROM extents WHERE blob_id = ?1 AND offset <= ?2), 0)
          AND offset + length > ?2
        ORDER BY offset
        """, row => new Extent(row.GetInt64(0), row.GetInt64(1), row.GetString(2), row.GetInt64(3), row.IsDBNull(4) ? null : row.GetString(4)),
        blobId, start, end);

    public static void AddExtent(this WriteDb db, long blobId, Extent extent) => db.Execute(
        "INSERT INTO extents VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
        blobId, extent.Offset, extent.Length, extent.ChunkId, extent.ChunkOffset, extent.BlockId);

    /// <summary>Lets another blob share the same content.</summary>
    public static void CopyExtents(this WriteDb db, long fromBlobId, long toBlobId) => db.Execute(
        "INSERT INTO extents SELECT ?2, offset, length, chunk_id, chunk_offset, block_id FROM extents WHERE blob_id = ?1",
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
            db.Execute("DELETE FROM extents WHERE blob_id = ?1 AND offset = ?2", blobId, extent.Offset);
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
        "SELECT COUNT(*) FROM blocks WHERE container_id = ?1 AND blob_name = ?2", containerId, blobName);

    /// <summary>Any staged block id, to compare its length with a new one.</summary>
    public static string? AnyBlockId(this Db db, long containerId, string blobName) => db.Scalar<string>(
        "SELECT block_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 LIMIT 1", containerId, blobName);

    public static List<StagedBlock> Blocks(this Db db, long containerId, string blobName) => db.Query(
        "SELECT block_id, length, chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 ORDER BY sequence",
        row => new StagedBlock(row.GetString(0), row.GetInt64(1), row.GetString(2)), containerId, blobName);

    public static void StageBlock(this WriteDb db, long containerId, string blobName, StagedBlock block, DateTimeOffset now)
    {
        var old = db.Scalar<string>("SELECT chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2 AND block_id = ?3",
            containerId, blobName, block.Id);
        db.Execute(
            """
            INSERT INTO blocks VALUES(?1, ?2, ?3, (SELECT COALESCE(MAX(sequence), 0) + 1 FROM blocks WHERE container_id = ?1 AND blob_name = ?2), ?4, ?5, ?6)
            ON CONFLICT DO UPDATE SET sequence = excluded.sequence, length = excluded.length, chunk_id = excluded.chunk_id, created = excluded.created
            """, containerId, blobName, block.Id, block.Length, block.ChunkId, now.Ticks);
        if (old is not null)
            db.ReleaseChunks([old]);
    }

    public static void DeleteBlocks(this WriteDb db, long containerId, string blobName)
    {
        var chunks = db.Query("SELECT chunk_id FROM blocks WHERE container_id = ?1 AND blob_name = ?2", row => row.GetString(0), containerId, blobName);
        if (chunks.Count == 0)
            return;
        db.Execute("DELETE FROM blocks WHERE container_id = ?1 AND blob_name = ?2", containerId, blobName);
        db.ReleaseChunks(chunks);
    }

    /// <summary>
    /// Drops uncommitted blocks of blobs whose newest block is older than the limit. A blob that is still being
    /// uploaded keeps all its blocks.
    /// </summary>
    public static int DeleteExpiredBlocks(this WriteDb db, DateTimeOffset olderThan)
    {
        var expired = db.Query("SELECT container_id, blob_name FROM blocks GROUP BY container_id, blob_name HAVING MAX(created) < ?1",
            row => (Container: row.GetInt64(0), Name: row.GetString(1)), olderThan.Ticks);
        foreach (var (container, name) in expired)
            db.DeleteBlocks(container, name);
        return expired.Count;
    }
}

public sealed record StagedBlock(string Id, long Length, string ChunkId);
