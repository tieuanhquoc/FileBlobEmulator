using System.Data.Common;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Share;

/// <summary>Properties of a share that nothing searches for.</summary>
public sealed record ShareState
{
    public string? Tier { get; init; }
    public DateTimeOffset? TierChanged { get; init; }
}

public sealed record ShareRow(
    long Id, ResourceKey Key, string Snapshot, string ETag, DateTimeOffset LastModified, Dictionary<string, string> Metadata,
    long Quota, ShareState State, List<AccessPolicy> Policies, Lease? Lease)
{
    public const string Columns = "id, name, snapshot, etag, last_modified, metadata, quota, state, acl, lease";

    public string Name => Key.Name;

    public bool IsSnapshot => !Snapshot.Equals(Schema.BaseBlob, StringComparison.Ordinal);

    public static ShareRow Map(DbDataReader row) => new(
        row.GetInt64(0), ResourceKey.Load(KeyCodec.Read(row, 1)), KeyCodec.Read(row, 2), row.GetString(3), Json.Time(row, 4), Json.Map(row.GetString(5)),
        row.GetInt64(6), Json.Load<ShareState>(row.GetString(7)), AccessPolicies.Load(row.GetString(8)),
        Lease.Load(row.IsDBNull(9) ? null : row.GetString(9)));
}

/// <summary>What Windows knows about a file or directory, and everything else that nothing searches for.</summary>
public sealed record ItemState
{
    public string Attributes { get; init; } = "None";
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset LastWritten { get; init; }
    public DateTimeOffset Changed { get; init; }

    /// <summary>Key of the security descriptor in share_permissions.</summary>
    public string Permission { get; init; } = "";

    public BlobHeaders Headers { get; init; } = new(null, null, null, null, null, null);
    public Dictionary<string, string> Metadata { get; init; } = [];
    public CopyInfo? Copy { get; init; }
}

/// <summary>A file or directory. The root directory of a share has the id 0.</summary>
public sealed record ItemRow(
    long ShareId, long Id, long Parent, string Name, bool IsDirectory, long Length, string ETag, DateTimeOffset LastModified,
    ItemState State, Lease? Lease)
{
    public const string Columns = "share_id, item_id, parent, label, type, length, etag, last_modified, state, lease";
    public const string DirectoryType = "Directory";
    public const string FileType = "File";
    public const long RootId = 0;
    public const long RootParent = -1;

    public bool IsReadOnly => State.Attributes.Contains("ReadOnly", StringComparison.Ordinal);

    public static ItemRow Map(DbDataReader row) => new(
        row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetString(3), row.GetString(4) is DirectoryType, row.GetInt64(5),
        row.GetString(6), Json.Time(row, 7), Json.Load<ItemState>(row.GetString(8)), Lease.Load(row.IsDBNull(9) ? null : row.GetString(9)));
}

/// <summary>Splits and checks paths by the naming rules of Windows, which shares follow.</summary>
internal static class SharePath
{
    private const int MaxLength = 2048;
    private const int MaxName = 255;
    private const int MaxDepth = 250;
    private static readonly System.Buffers.SearchValues<char> Reserved = System.Buffers.SearchValues.Create("\"\\:|<>*?");

    /// <summary>Names from the root down. Empty for the root directory.</summary>
    /// <param name="path">Decoded path without the share.</param>
    /// <param name="keepTrailingDots">Windows drops dots at the end of a name, so by default they do not count.</param>
    public static string[] Parse(string? path, bool keepTrailingDots)
    {
        path = path?.TrimEnd('/') ?? "";
        if (path.Length == 0)
            return [];
        if (path.Length > MaxLength)
            throw Invalid("The path is too long.");
        var names = path.Split('/');
        if (names.Length > MaxDepth)
            throw Invalid("The path has too many directories.");
        for (var index = 0; index < names.Length; index++)
        {
            var name = names[index];
            if (name is "." or ".." || name.Length is 0 or > MaxName || name.AsSpan().ContainsAny(Reserved) ||
                name.Any(c => char.IsControl(c) || c is '\uFFFE' or '\uFFFF'))
                throw Invalid("The specified resource name contains invalid characters or has an invalid length.");
            names[index] = keepTrailingDots ? name : name.TrimEnd('.');
            if (names[index].Length == 0)
                throw Invalid("The specified resource name consists of dots.");
        }

        return names;
    }

    /// <summary>Names that differ only in case are the same file.</summary>
    public static string Key(string name) => name.ToUpperInvariant();

    private static StorageException Invalid(string message) => new(400, "InvalidResourceName", message);
}
