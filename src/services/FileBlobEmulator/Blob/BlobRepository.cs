using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>
/// SQL for containers and blobs. Content references change only in <see cref="ReplaceExtents"/>,
/// <see cref="OverwritePages"/>, <see cref="AddExtent"/>, <see cref="DeleteBlob"/>, <see cref="DeleteBlocks"/> and
/// <see cref="DeleteContainer"/>, which release chunks in the same transaction.
/// </summary>
internal static class BlobRepository
{
    public static ContainerRow? FindContainer(this Db db, ResourceKey key) => db.First(
        $"SELECT {ContainerRow.Columns} FROM containers WHERE name = ?1 AND expires IS NULL", ContainerRow.Map, db.Key(key.Stored));

    public static ContainerRow GetContainer(this Db db, ResourceKey key) => db.FindContainer(key) ??
        throw new StorageException(404, "ContainerNotFound", "The specified container does not exist.");

    /// <summary>A deleted container that can still be restored.</summary>
    public static ContainerRow? FindDeletedContainer(this Db db, ResourceKey key, string version, DateTimeOffset now) => db.First(
        $"SELECT {ContainerRow.Columns} FROM containers WHERE name = ?1 AND expires > ?2",
        ContainerRow.Map, db.Key(key.Store.Resource(ContainerRow.DeletedName(key.Name, version)).Stored), now.Ticks);

    /// <summary>Containers of a store after a key in listing order, at most <paramref name="count"/>.</summary>
    /// <param name="db">Any connection.</param>
    /// <param name="store">The store.</param>
    /// <param name="prefix">What the names start with.</param>
    /// <param name="marker">The last name of the page before.</param>
    /// <param name="deleted">Also those that can still be restored.</param>
    /// <param name="now">Time of the request.</param>
    /// <param name="count">Most rows to return.</param>
    /// <param name="isVisible">Whether the caller may see a container of this name. The others do not count.</param>
    public static List<ContainerRow> ContainersAfter(
        this Db db, StoreScope store, string prefix, string marker, bool deleted, DateTimeOffset now, int count, Func<string, bool> isVisible) =>
        KeyOrder.Pages<ContainerRow>((last, size) => db.Query(
                $"""
                 SELECT {ContainerRow.Columns} FROM containers
                 WHERE name >= ?1 AND name > ?2 AND (expires IS NULL OR (?3 = 1 AND expires > ?4)) ORDER BY name LIMIT ?5
                 """, ContainerRow.Map, db.Key(store.Prefix + prefix), db.Key(last?.Key.Stored ?? store.Prefix + marker), deleted ? 1L : 0L, now.Ticks, (long)size),
                Math.Min(count, KeyOrder.PageSize))
            .TakeWhile(row => row.Key.Stored.StartsWith(store.Prefix + prefix, StringComparison.Ordinal))
            .Where(row => store.Owns(row.Key.Stored) && isVisible(row.DisplayName)).Take(count).ToList();

    public static void InsertContainer(this WriteDb db, ContainerRow row)
    {
        db.RequireStore(row.Key.Store);
        db.Execute("INSERT INTO containers(name, etag, last_modified, metadata, public_access, acl) VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
            db.Key(row.Key.Stored), row.ETag, row.LastModified.Ticks, Json.Save(row.Metadata), row.PublicAccess, AccessPolicies.Save(row.Policies));
    }

    /// <summary>Hides a container under another name until it expires, or brings it back.</summary>
    public static void MoveContainer(this WriteDb db, long id, ResourceKey key, DateTimeOffset? expires) => db.Execute(
        "UPDATE containers SET name = ?2, expires = ?3, lease = NULL WHERE id = ?1", id, db.Key(key.Stored), expires?.Ticks);

    public static bool HasProtectedBlobs(this Db db, long containerId, DateTimeOffset now) => db.Scalar<long>(
        "SELECT COUNT(*) FROM blobs WHERE container_id = ?1 AND protected_until > ?2", containerId, now.Ticks) > 0;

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

    /// <param name="db">Any connection.</param>
    /// <param name="containerId">Container of the blob.</param>
    /// <param name="name">Name of the blob.</param>
    /// <param name="key">A snapshot or one of <see cref="BlobKeys"/>, the blob itself when it is null.</param>
    public static BlobRow? FindBlob(this Db db, long containerId, string name, string? key = null) =>
        db.FindRow(containerId, name, key) is { } row && !row.IsExpired(DateTimeOffset.UtcNow) ? row : null;

    /// <summary>Also finds a blob that has expired and still takes up its name.</summary>
    public static BlobRow? FindRow(this Db db, long containerId, string name, string? key = null) => db.First(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot = ?3",
        BlobRow.Map, containerId, db.Key(name), db.Key(key ?? Schema.BaseBlob));

    /// <summary>The blob itself. One that has expired is removed first, so that its name can be used again.</summary>
    public static BlobRow? FindLiving(this WriteDb db, long containerId, string name, DateTimeOffset now)
    {
        var row = db.FindRow(containerId, name);
        if (row?.IsExpired(now) != true)
            return row;
        db.RemoveExpired(row, now);
        return null;
    }

    /// <summary>What was kept of a blob under one of the prefixes in <see cref="BlobKeys"/>, oldest first.</summary>
    public static List<BlobRow> Kept(this Db db, long containerId, string name, string prefix) => db.Query(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot > ?3 AND snapshot < ?4 ORDER BY snapshot",
        BlobRow.Map, containerId, db.Key(name), db.Key(prefix), db.Key(prefix + "~"));

    /// <summary>Changes what a row is. Its content and its ETag stay, so a download that is running can go on.</summary>
    public static void MoveBlob(this WriteDb db, BlobRow row, string key, BlobState state, DateTimeOffset? expires) => db.Execute(
        "UPDATE blobs SET snapshot = ?2, state = ?3, expires = ?4, lease = NULL WHERE id = ?1",
        row.Id, db.Key(key), Json.Save(state), expires?.Ticks);

    /// <summary>Gives a row another name. Leases do not move along.</summary>
    public static void RenameBlob(this WriteDb db, long id, long containerId, string name) => db.Execute(
        "UPDATE blobs SET container_id = ?2, name = ?3, full_name = ?4, lease = NULL WHERE id = ?1",
        id, containerId, db.Key(name), db.Names.Full(name));

    /// <summary>Gives staged blocks to another blob. Blocks that wait there for a commit are dropped.</summary>
    public static void RenameBlocks(this WriteDb db, long fromContainerId, string from, long toContainerId, string to)
    {
        db.DeleteBlocks(toContainerId, to);
        db.Execute("UPDATE blocks SET container_id = ?3, blob_name = ?4, full_name = ?5 WHERE container_id = ?1 AND blob_name = ?2",
            fromContainerId, db.Key(from), toContainerId, db.Key(to), db.Names.Full(to));
    }

    public static void SaveRootAccess(this WriteDb db, long containerId, PathAccess access) =>
        db.Execute("UPDATE containers SET root_access = ?2 WHERE id = ?1", containerId, Json.Save(access));

    /// <summary>Removes a blob that has expired, and its snapshots, which nobody could reach through it any more.</summary>
    public static void RemoveExpired(this WriteDb db, BlobRow row, DateTimeOffset now)
    {
        if (row.Kind is BlobKind.Current)
        {
            foreach (var snapshot in db.Snapshots(row.ContainerId, row.Name).Where(snapshot => !(snapshot.State.ProtectedUntil() > now.Ticks)))
                db.DeleteBlob(snapshot.Id);
        }

        db.DeleteBlob(row.Id);
    }

    /// <summary>
    /// Deletes what has expired, at most <paramref name="limit"/> rows. It looks only at the time that was set for a
    /// blob or container, never at whether something seems to be used. Returns the number of deleted rows.
    /// </summary>
    public static int DeleteExpired(this WriteDb db, DateTimeOffset now, int limit)
    {
        var blobs = db.Query(
            $"""
             SELECT {BlobRow.Columns} FROM blobs WHERE expires <= ?1 AND (protected_until IS NULL OR protected_until <= ?1)
             ORDER BY expires LIMIT ?2
             """, BlobRow.Map, now.Ticks, (long)limit);
        foreach (var blob in blobs)
            db.RemoveExpired(blob, now);
        if (blobs.Count > 0)
            return blobs.Count;

        // A container can hold any number of blobs, so each gets a transaction of its own.
        var containers = db.Query("SELECT id FROM containers WHERE expires <= ?1 ORDER BY expires LIMIT ?2", row => row.GetInt64(0), now.Ticks, 1L);
        foreach (var container in containers)
            db.DeleteContainer(container);
        return containers.Count;
    }

    public static BlobRow GetBlob(this Db db, long containerId, string name, string? snapshot = null) =>
        db.FindBlob(containerId, name, snapshot) ?? throw BlobNotFound();

    public static StorageException BlobNotFound() => new(404, "BlobNotFound", "The specified blob does not exist.");

    /// <summary>Snapshots of a blob, oldest first, without the blob itself.</summary>
    public static List<BlobRow> Snapshots(this Db db, long containerId, string name) => db.Query(
        $"SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND name = ?2 AND snapshot < ?3 ORDER BY snapshot",
        BlobRow.Map, containerId, db.Key(name), db.Key(Schema.BaseBlob));

    /// <summary>
    /// Blobs with tags in the order they were created, of one container or of all in a store. Fetched only as far as the
    /// caller enumerates.
    /// </summary>
    public static IEnumerable<TaggedBlob> TaggedBlobsAfter(this Db db, StoreScope store, long? containerId, long afterId) =>
        KeyOrder.Pages<TaggedBlob>((last, size) => db.Query(
            """
            SELECT blobs.id, containers.name, blobs.name, blobs.full_name, blobs.tags
            FROM blobs JOIN containers ON containers.id = blobs.container_id
            WHERE blobs.id > ?1 AND blobs.snapshot = ?2 AND blobs.tags <> '{}' AND (?3 = 0 OR blobs.container_id = ?3)
              AND containers.expires IS NULL AND (blobs.expires IS NULL OR blobs.expires > ?4 OR blobs.protected_until > ?4)
            ORDER BY blobs.id LIMIT ?5
            """, row => new TaggedBlob(row.GetInt64(0), ResourceKey.Load(KeyCodec.Read(row, 1)), KeyCodec.Read(row, 2, 3), Json.Map(row.GetString(4))),
            last?.Id ?? afterId, db.Key(Schema.BaseBlob), containerId ?? 0L, DateTimeOffset.UtcNow.Ticks, (long)size))
            .Where(blob => store.Owns(blob.Key.Stored));

    /// <summary>Every content change gives a new ETag, so an equal ETag means equal content.</summary>
    public static string? ETagOf(this Db db, long blobId) => db.Scalar<string>("SELECT etag FROM blobs WHERE id = ?1", blobId);

    /// <summary>Inserts a row with id 0, updates it otherwise. Returns the row with its id.</summary>
    public static BlobRow SaveBlob(this WriteDb db, BlobRow row)
    {
        if (row.Id == 0)
        {
            var id = db.Insert(
                """
                INSERT INTO blobs(container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags,
                  state, lease, expires, protected_until)
                VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)
                """, row.ContainerId, db.Key(row.Name), db.Names.Full(row.Name), db.Key(row.Snapshot), row.Type, row.Length, row.ETag,
                row.Created.Ticks, row.LastModified.Ticks, Json.Save(row.Headers), Json.Save(row.Metadata), Json.Save(row.Tags),
                Json.Save(row.State), Lease.Save(row.Lease), row.Expires?.Ticks, row.State.ProtectedUntil());
            return row with { Id = id };
        }

        db.Execute(
            """
            UPDATE blobs SET type = ?2, length = ?3, etag = ?4, created = ?5, last_modified = ?6, headers = ?7, metadata = ?8,
              tags = ?9, state = ?10, lease = ?11, expires = ?12, protected_until = ?13 WHERE id = ?1
            """, row.Id, row.Type, row.Length, row.ETag, row.Created.Ticks, row.LastModified.Ticks, Json.Save(row.Headers),
            Json.Save(row.Metadata), Json.Save(row.Tags), Json.Save(row.State), Lease.Save(row.Lease), row.Expires?.Ticks,
            row.State.ProtectedUntil());
        return row;
    }

    public static List<Extent> Extents(this Db db, long blobId, long start = 0, long end = long.MaxValue) => db.Query(
        // The extent that begins before the range can still reach into it.
        """
        SELECT e."offset", e.length, e.chunk_offset, e.block_id, c.id, c.place_id, c.object_key
        FROM extents e JOIN chunks c ON c.id = e.chunk_id
        WHERE e.blob_id = ?1 AND e."offset" < ?3
          AND e."offset" >= COALESCE((SELECT MAX("offset") FROM extents WHERE blob_id = ?1 AND "offset" <= ?2), 0)
          AND e."offset" + e.length > ?2
        ORDER BY e."offset"
        """, row => new Extent(row.GetInt64(0), row.GetInt64(1), ChunkAddress.Read(row, 4), row.GetInt64(2), row.IsDBNull(3) ? null : row.GetString(3)),
        blobId, start, end);

    public static void AddExtent(this WriteDb db, long blobId, Extent extent) => db.Execute(
        "INSERT INTO extents VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
        blobId, extent.Offset, extent.Length, extent.ChunkId, extent.ChunkOffset, extent.BlockId);

    /// <summary>
    /// Lets another blob share the same content. The caller read the source before, and making room for the new blob can
    /// have removed it since. Without its extents the copy would read as zeros, so that is refused.
    /// </summary>
    public static void CopyExtents(this WriteDb db, long fromBlobId, long toBlobId)
    {
        if (db.ETagOf(fromBlobId) is null)
            throw BlobNotFound();
        db.Execute(
            """INSERT INTO extents SELECT ?2, "offset", length, chunk_id, chunk_offset, block_id FROM extents WHERE blob_id = ?1""",
            fromBlobId, toBlobId);
    }

    public static void ReplaceExtents(this WriteDb db, long blobId, IEnumerable<Extent> extents)
    {
        var old = db.Query("SELECT DISTINCT chunk_id FROM extents WHERE blob_id = ?1", row => row.GetString(0), blobId);
        db.Execute("DELETE FROM extents WHERE blob_id = ?1", blobId);
        foreach (var extent in extents)
            db.AddExtent(blobId, extent);
        db.ReleaseChunks(old);
    }

    /// <summary>Clears a range, keeps what lies outside it, and optionally puts new content there.</summary>
    public static void OverwritePages(this WriteDb db, long blobId, long start, long length, ChunkAddress? chunk)
    {
        var end = start + length;
        var touched = db.Extents(blobId, start, end);
        foreach (var extent in touched)
        {
            db.Execute("""DELETE FROM extents WHERE blob_id = ?1 AND "offset" = ?2""", blobId, extent.Offset);
            foreach (var rest in extent.Outside(start, end))
                db.AddExtent(blobId, rest);
        }

        if (chunk is not null)
            db.AddExtent(blobId, new Extent(start, length, chunk, 0, null));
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
        """
        SELECT b.block_id, b.length, c.id, c.place_id, c.object_key FROM blocks b JOIN chunks c ON c.id = b.chunk_id
        WHERE b.container_id = ?1 AND b.blob_name = ?2 ORDER BY b.sequence
        """,
        row => new StagedBlock(KeyCodec.Read(row, 0), row.GetInt64(1), ChunkAddress.Read(row, 2)), containerId, db.Key(blobName));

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

    public static void DeleteBlock(this WriteDb db, long containerId, string blobName, StagedBlock block)
    {
        db.Execute("DELETE FROM blocks WHERE container_id = ?1 AND blob_name = ?2 AND block_id = ?3", containerId, db.Key(blobName), db.Key(block.Id));
        db.ReleaseChunks([block.ChunkId]);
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

public sealed record StagedBlock(string Id, long Length, ChunkAddress Chunk)
{
    public string ChunkId => Chunk.Id;
}

internal sealed record TaggedBlob(long Id, ResourceKey Key, string Name, Dictionary<string, string> Tags)
{
    public string Container => Key.Name;
}
