using System.Security.Cryptography;
using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Share;

/// <summary>
/// SQL for shares, directories and files. Content references change only in <see cref="OverwriteRange"/>,
/// <see cref="AddFileExtent"/>, <see cref="DeleteItem"/> and <see cref="DeleteShare"/>, which release chunks in the same
/// transaction.
/// </summary>
internal static class ShareRepository
{
    // Full access for the system, administrators and signed-in users, like a new share of the service.
    private const string RootPermission = "O:SYG:SYD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;AU)";

    public static ShareRow? FindShare(this Db db, ResourceKey key, string? snapshot = null) => db.First(
        $"SELECT {ShareRow.Columns} FROM shares WHERE name = ?1 AND snapshot = ?2",
        ShareRow.Map, db.Key(key.Stored), db.Key(snapshot ?? Schema.BaseBlob));

    public static ShareRow GetShare(this Db db, ResourceKey key, string? snapshot = null) => db.FindShare(key, snapshot) ??
        throw new StorageException(404, "ShareNotFound", "The specified share does not exist.");

    /// <summary>Snapshots of a share, oldest first, without the share itself.</summary>
    public static List<ShareRow> ShareSnapshots(this Db db, ResourceKey key) => db.Query(
        $"SELECT {ShareRow.Columns} FROM shares WHERE name = ?1 AND snapshot < ?2 ORDER BY snapshot",
        ShareRow.Map, db.Key(key.Stored), db.Key(Schema.BaseBlob));

    /// <summary>Shares of a store after a position in listing order. The snapshots of a share come before the share.</summary>
    /// <param name="db">Any connection.</param>
    /// <param name="store">The store.</param>
    /// <param name="prefix">What the names start with.</param>
    /// <param name="after">Name and snapshot of the last one of the page before.</param>
    /// <param name="snapshots">Whether snapshots are listed.</param>
    /// <param name="count">Most rows to return.</param>
    /// <param name="isVisible">Whether the caller may see a share of this name. The others do not count.</param>
    public static List<ShareRow> SharesAfter(
        this Db db, StoreScope store, string prefix, (string Name, string Snapshot) after, bool snapshots, int count, Func<string, bool> isVisible) =>
        KeyOrder.Pages<ShareRow>((last, size) => db.Query(
                $"""
                SELECT {ShareRow.Columns} FROM shares
                WHERE name >= ?1 AND (name > ?2 OR (name = ?2 AND snapshot > ?3)) AND (?4 = 1 OR snapshot = ?5)
                ORDER BY name, snapshot LIMIT ?6
                """, ShareRow.Map, db.Key(store.Prefix + prefix), db.Key(last?.Key.Stored ?? store.Prefix + after.Name),
                db.Key(last?.Snapshot ?? after.Snapshot), snapshots ? 1L : 0L, db.Key(Schema.BaseBlob), (long)size), Math.Min(count, KeyOrder.PageSize))
            .TakeWhile(row => row.Key.Stored.StartsWith(store.Prefix + prefix, StringComparison.Ordinal))
            .Where(row => row.Key.Store == store && isVisible(row.Name)).Take(count).ToList();

    /// <summary>Adds a share with an empty root directory.</summary>
    public static void CreateShare(this WriteDb db, ShareRow row)
    {
        db.RequireStore(row.Key.Store);
        row = db.InsertShare(row);
        var state = new ItemState
        {
            Attributes = ItemRow.DirectoryType, Created = row.LastModified, LastWritten = row.LastModified, Changed = row.LastModified,
            Permission = db.SavePermission(row.Id, RootPermission)
        };
        db.InsertItem(new ItemRow(row.Id, ItemRow.RootId, ItemRow.RootParent, "", true, 0, row.ETag, row.LastModified, state, null));
    }

    public static void SaveShare(this WriteDb db, ShareRow row) => db.Execute(
        """
        UPDATE shares SET etag = ?2, last_modified = ?3, metadata = ?4, quota = ?5, state = ?6, acl = ?7, lease = ?8 WHERE id = ?1
        """, row.Id, row.ETag, row.LastModified.Ticks, Json.Save(row.Metadata), row.Quota, Json.Save(row.State),
        AccessPolicies.Save(row.Policies), Lease.Save(row.Lease));

    /// <summary>Copies a share with all its items. Content is shared, because it never changes.</summary>
    public static void SnapshotShare(this WriteDb db, long shareId, ShareRow snapshot)
    {
        var id = db.InsertShare(snapshot).Id;
        db.Execute("INSERT INTO share_permissions(share_id, id, sddl) SELECT ?2, id, sddl FROM share_permissions WHERE share_id = ?1", shareId, id);
        db.Execute(
            """
            INSERT INTO share_items(share_id, item_id, parent, name, label, type, length, etag, last_modified, state)
            SELECT ?2, item_id, parent, name, label, type, length, etag, last_modified, state FROM share_items WHERE share_id = ?1
            """, shareId, id);
        db.Execute(
            """
            INSERT INTO share_extents(share_id, item_id, "offset", length, chunk_id, chunk_offset)
            SELECT ?2, item_id, "offset", length, chunk_id, chunk_offset FROM share_extents WHERE share_id = ?1
            """, shareId, id);
    }

    public static void DeleteShare(this WriteDb db, long id)
    {
        var chunks = db.Query("SELECT DISTINCT chunk_id FROM share_extents WHERE share_id = ?1", row => row.GetString(0), id);
        db.Execute("DELETE FROM share_extents WHERE share_id = ?1", id);
        db.Execute("DELETE FROM share_items WHERE share_id = ?1", id);
        db.Execute("DELETE FROM share_permissions WHERE share_id = ?1", id);
        db.Execute("DELETE FROM shares WHERE id = ?1", id);
        db.ReleaseChunks(chunks);
    }

    /// <summary>Bytes of all files in a share.</summary>
    public static long ShareUsage(this Db db, long shareId) =>
        db.Scalar<long>("SELECT COALESCE(SUM(length), 0) FROM share_items WHERE share_id = ?1", shareId);

    public static ItemRow? FindItem(this Db db, long shareId, long parent, string name) => db.First(
        $"SELECT {ItemRow.Columns} FROM share_items WHERE share_id = ?1 AND parent = ?2 AND name = ?3",
        ItemRow.Map, shareId, parent, db.Key(SharePath.Key(name)));

    public static ItemRow? FindItem(this Db db, long shareId, long itemId) => db.First(
        $"SELECT {ItemRow.Columns} FROM share_items WHERE share_id = ?1 AND item_id = ?2", ItemRow.Map, shareId, itemId);

    /// <summary>Entries of a directory whose names begin with a prefix, in the order of their names.</summary>
    public static List<ItemRow> ItemsAfter(this Db db, long shareId, long parent, string prefix, string marker, int count)
    {
        var start = SharePath.Key(prefix);
        return KeyOrder.Pages<ItemRow>((last, size) => db.Query(
                $"SELECT {ItemRow.Columns} FROM share_items WHERE share_id = ?1 AND parent = ?2 AND name >= ?3 AND name > ?4 ORDER BY name LIMIT ?5",
                ItemRow.Map, shareId, parent, db.Key(start), db.Key(SharePath.Key(last?.Name ?? marker)), (long)size),
                Math.Min(count, KeyOrder.PageSize))
            .TakeWhile(row => SharePath.Key(row.Name).StartsWith(start, StringComparison.Ordinal)).Take(count).ToList();
    }

    public static void InsertItem(this WriteDb db, ItemRow row) => db.Execute(
        """
        INSERT INTO share_items(share_id, item_id, parent, name, label, type, length, etag, last_modified, state, lease)
        VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
        """, row.ShareId, row.Id, row.Parent, db.Key(SharePath.Key(row.Name)), row.Name,
        row.IsDirectory ? ItemRow.DirectoryType : ItemRow.FileType, row.Length, row.ETag, row.LastModified.Ticks, Json.Save(row.State),
        Lease.Save(row.Lease));

    /// <summary>Saves every property, also the name and the directory of an item that was moved.</summary>
    public static ItemRow SaveItem(this WriteDb db, ItemRow row)
    {
        db.Execute(
            """
            UPDATE share_items SET parent = ?3, name = ?4, label = ?5, length = ?6, etag = ?7, last_modified = ?8, state = ?9, lease = ?10
            WHERE share_id = ?1 AND item_id = ?2
            """, row.ShareId, row.Id, row.Parent, db.Key(SharePath.Key(row.Name)), row.Name, row.Length, row.ETag, row.LastModified.Ticks,
            Json.Save(row.State), Lease.Save(row.Lease));
        return row;
    }

    /// <summary>Removes a file, or a directory that is known to be empty.</summary>
    public static void DeleteItem(this WriteDb db, ItemRow row)
    {
        db.OverwriteRange(row, 0, long.MaxValue, null);
        db.Execute("DELETE FROM share_items WHERE share_id = ?1 AND item_id = ?2", row.ShareId, row.Id);
    }

    /// <summary>Every change of content gives a new ETag, so an equal ETag means equal content.</summary>
    public static string? ETagOf(this Db db, ItemRow row) =>
        db.Scalar<string>("SELECT etag FROM share_items WHERE share_id = ?1 AND item_id = ?2", row.ShareId, row.Id);

    public static List<Extent> FileExtents(this Db db, ItemRow row, long start = 0, long end = long.MaxValue) => db.Query(
        // The extent that begins before the range can still reach into it.
        """
        SELECT e."offset", e.length, e.chunk_offset, c.id, c.place_id, c.object_key
        FROM share_extents e JOIN chunks c ON c.id = e.chunk_id
        WHERE e.share_id = ?1 AND e.item_id = ?2 AND e."offset" < ?4
          AND e."offset" >= COALESCE((SELECT MAX("offset") FROM share_extents WHERE share_id = ?1 AND item_id = ?2 AND "offset" <= ?3), 0)
          AND e."offset" + e.length > ?3
        ORDER BY e."offset"
        """, extent => new Extent(extent.GetInt64(0), extent.GetInt64(1), ChunkAddress.Read(extent, 3), extent.GetInt64(2), null),
        row.ShareId, row.Id, start, end);

    public static void AddFileExtent(this WriteDb db, ItemRow row, Extent extent) => db.Execute(
        """
        INSERT INTO share_extents(share_id, item_id, "offset", length, chunk_id, chunk_offset) VALUES(?1, ?2, ?3, ?4, ?5, ?6)
        """, row.ShareId, row.Id, extent.Offset, extent.Length, extent.ChunkId, extent.ChunkOffset);

    /// <summary>Clears a range, keeps what lies outside it, and optionally puts new content there.</summary>
    public static void OverwriteRange(this WriteDb db, ItemRow row, long start, long length, ChunkAddress? chunk)
    {
        var end = length == long.MaxValue ? long.MaxValue : start + length;
        var touched = db.FileExtents(row, start, end);
        foreach (var extent in touched)
        {
            db.Execute("""DELETE FROM share_extents WHERE share_id = ?1 AND item_id = ?2 AND "offset" = ?3""", row.ShareId, row.Id, extent.Offset);
            foreach (var rest in extent.Outside(start, end))
                db.AddFileExtent(row, rest);
        }

        if (chunk is not null)
            db.AddFileExtent(row, new Extent(start, length, chunk, 0, null));
        db.ReleaseChunks(touched.Select(extent => extent.ChunkId));
    }

    /// <summary>Keeps a security descriptor and returns its key. The same text always has the same key.</summary>
    public static string SavePermission(this WriteDb db, long shareId, string sddl)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sddl)));
        if (db.FindPermission(shareId, key) is null)
            db.Execute("INSERT INTO share_permissions(share_id, id, sddl) VALUES(?1, ?2, ?3)", shareId, key, sddl);
        return key;
    }

    public static string? FindPermission(this Db db, long shareId, string key) =>
        db.Scalar<string>("SELECT sddl FROM share_permissions WHERE share_id = ?1 AND id = ?2", shareId, key);

    private static ShareRow InsertShare(this WriteDb db, ShareRow row) => row with
    {
        Id = db.Insert(
            """
            INSERT INTO shares(name, snapshot, etag, last_modified, metadata, quota, state, acl, lease)
            VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
            """, db.Key(row.Key.Stored), db.Key(row.Snapshot), row.ETag, row.LastModified.Ticks, Json.Save(row.Metadata), row.Quota,
            Json.Save(row.State), AccessPolicies.Save(row.Policies), Lease.Save(row.Lease))
    };
}
