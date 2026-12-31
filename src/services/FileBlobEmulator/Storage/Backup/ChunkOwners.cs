using System.Text.Json;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Share;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>
/// Finds out what each piece of content in a backup belongs to, so that restored objects get names like uploaded ones. A
/// piece that several blobs share gets the name of one of them.
/// </summary>
internal static class ChunkOwners
{
    /// <summary>For content that nothing in the backup uses.</summary>
    public static readonly ContentOwner Nobody = new(false, StoreScope.Main.Resource(""), "", IsWhole: false);

    public static Dictionary<string, ContentOwner> Read(BackupSnapshot snapshot)
    {
        var owners = new Dictionary<string, ContentOwner>(StringComparer.Ordinal);
        AddBlobs(snapshot, owners);
        AddFiles(snapshot, owners);
        return owners;
    }

    private static void AddBlobs(BackupSnapshot snapshot, Dictionary<string, ContentOwner> owners)
    {
        var containers = Rows(snapshot, "containers", "id", "name", "expires").ToDictionary(row => row[0].GetInt64(),
            row => ResourceKey.Load(row[1].GetString()!) is var key && IsNull(row[2]) ? key : key.Store.Resource(ContainerRow.OriginalName(key.Name)));
        var blobs = Rows(snapshot, "blobs", "id", "container_id", "name", "length").ToDictionary(row => row[0].GetInt64(),
            row => (Container: containers[row[1].GetInt64()], Name: row[2].GetString()!, Length: row[3].GetInt64()));
        var lengths = snapshot.Chunks().ToDictionary(chunk => chunk.Id, chunk => chunk.Length, StringComparer.Ordinal);
        foreach (var row in Rows(snapshot, "extents", "blob_id", "offset", "length", "chunk_id", "chunk_offset"))
        {
            var (blob, chunk) = (blobs[row[0].GetInt64()], row[3].GetString()!);
            var isWhole = row[1].GetInt64() == 0 && row[4].GetInt64() == 0 && row[2].GetInt64() == blob.Length && lengths.GetValueOrDefault(chunk) == blob.Length;
            // Only the mark of a directory is referred to without a length.
            owners.TryAdd(chunk, new ContentOwner(false, blob.Container, blob.Name, isWhole, IsFolder: row[2].GetInt64() == 0));
        }

        foreach (var row in Rows(snapshot, "blocks", "container_id", "blob_name", "chunk_id"))
            owners.TryAdd(row[2].GetString()!, new ContentOwner(false, containers[row[0].GetInt64()], row[1].GetString()!, IsWhole: false));
    }

    private static void AddFiles(BackupSnapshot snapshot, Dictionary<string, ContentOwner> owners)
    {
        var shares = Rows(snapshot, "shares", "id", "name").ToDictionary(row => row[0].GetInt64(), row => ResourceKey.Load(row[1].GetString()!));
        var items = Rows(snapshot, "share_items", "share_id", "item_id", "parent", "label").ToDictionary(
            row => (Share: row[0].GetInt64(), Item: row[1].GetInt64()), row => (Parent: row[2].GetInt64(), Name: row[3].GetString()!));
        foreach (var row in Rows(snapshot, "share_extents", "share_id", "item_id", "chunk_id"))
        {
            var (share, chunk) = (row[0].GetInt64(), row[2].GetString()!);
            if (!owners.ContainsKey(chunk))
                owners.Add(chunk, new ContentOwner(true, shares[share], PathOf(share, row[1].GetInt64()), IsWhole: false));
        }

        string PathOf(long share, long item)
        {
            var names = new Stack<string>();
            for (var id = item; id != ItemRow.RootId; id = items[(share, id)].Parent)
                names.Push(items[(share, id)].Name);
            return string.Join('/', names);
        }
    }

    /// <summary>Columns are found by name, because an older backup may lack some tables and columns.</summary>
    private static IEnumerable<JsonElement[]> Rows(BackupSnapshot snapshot, string table, params string[] columns)
    {
        if (snapshot.Manifest.Find(table) is not { } saved)
            return [];
        var positions = Array.ConvertAll(columns, saved.Columns.IndexOf);
        return snapshot.Rows(table).Select(row => Array.ConvertAll(positions, position => position < 0 ? default : row[position]));
    }

    private static bool IsNull(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
}
