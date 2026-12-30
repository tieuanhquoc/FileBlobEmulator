using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

internal static class BlobTypes
{
    public const string Block = "BlockBlob";
    public const string Append = "AppendBlob";
    public const string Page = "PageBlob";
}

/// <summary>Content headers of a blob, returned on every read.</summary>
public sealed record BlobHeaders(
    string? ContentType, string? ContentEncoding, string? ContentLanguage, string? ContentDisposition, string? CacheControl, string? ContentMd5)
{
    /// <summary>The x-ms-blob-* headers. Everything not sent is cleared.</summary>
    public static BlobHeaders FromStorageHeaders(StorageRequest request) => new(
        request.Header("x-ms-blob-content-type"), request.Header("x-ms-blob-content-encoding"),
        request.Header("x-ms-blob-content-language"), request.Header("x-ms-blob-content-disposition"),
        request.Header("x-ms-blob-cache-control"), BodyChecksums.Md5(request, "x-ms-blob-content-md5"));

    /// <summary>Put Blob also accepts the plain HTTP headers. The x-ms-blob-* form wins.</summary>
    public static BlobHeaders FromUpload(StorageRequest request)
    {
        var headers = FromStorageHeaders(request);
        return headers with
        {
            ContentType = headers.ContentType ?? request.Header("Content-Type"),
            ContentEncoding = headers.ContentEncoding ?? request.Header("Content-Encoding"),
            ContentLanguage = headers.ContentLanguage ?? request.Header("Content-Language"),
            CacheControl = headers.CacheControl ?? request.Header("Cache-Control")
        };
    }
}

public sealed record CopyInfo(string Id, string Source, string Status, string Progress, DateTimeOffset Completed);

/// <summary>Where an incremental copy continues.</summary>
/// <param name="Source">Container and name of the blob whose snapshots are copied.</param>
/// <param name="SourceSnapshot">The snapshot that was copied last. The next one has to be newer.</param>
/// <param name="Snapshot">The snapshot of the destination that holds it.</param>
public sealed record IncrementalCopy(string Source, string SourceSnapshot, string Snapshot);

/// <summary>Properties that only some blob types use.</summary>
public sealed record BlobState
{
    public string? Tier { get; init; }
    public DateTimeOffset? TierChanged { get; init; }
    public long SequenceNumber { get; init; }
    public bool Sealed { get; init; }
    public int AppendedBlocks { get; init; }
    public CopyInfo? Copy { get; init; }

    /// <summary>Set for the destination of incremental copies, which only allows a few operations, and for its snapshots.</summary>
    public IncrementalCopy? Incremental { get; init; }

    /// <summary>Set on every version, the current one included. Blobs written without versioning have none.</summary>
    public string? VersionId { get; init; }

    public bool LegalHold { get; init; }
    public DateTimeOffset? ImmutableUntil { get; init; }

    /// <summary>A locked date can only move further away.</summary>
    public bool ImmutableLocked { get; init; }

    /// <summary>Set for a directory that was created through Data Lake. It can't be overwritten with content.</summary>
    public bool Directory { get; init; }

    /// <summary>Owner and access control list, once Data Lake has set them.</summary>
    public PathAccess? Access { get; init; }

    /// <summary>When the blob was deleted, while it can still be restored.</summary>
    public DateTimeOffset? Deleted { get; init; }

    /// <summary>Until when nothing may change or delete the blob, in ticks. A legal hold has no end.</summary>
    public long? ProtectedUntil() => LegalHold ? long.MaxValue : ImmutableUntil?.Ticks;
}

/// <summary>What a row of the table blobs is, see <see cref="BlobKeys"/>.</summary>
public enum BlobKind
{
    Current,
    Snapshot,
    Version,
    DeletedBlob,
    DeletedSnapshot,
    DeletedVersion
}

/// <summary>
/// Values of the column snapshot. A snapshot has its time there and the blob itself <see cref="Schema.BaseBlob"/>. What
/// is kept after a change or a deletion has a prefix, and an id that is a time as well. All prefixes sort after the blob
/// itself.
/// </summary>
internal static class BlobKeys
{
    public const string Version = "~v";
    public const string DeletedBlob = "~d";
    public const string DeletedSnapshot = "~s";
    public const string DeletedVersion = "~w";

    public static BlobKind Kind(string key) => key switch
    {
        Schema.BaseBlob => BlobKind.Current,
        ['~', 'v', ..] => BlobKind.Version,
        ['~', 'd', ..] => BlobKind.DeletedBlob,
        ['~', 's', ..] => BlobKind.DeletedSnapshot,
        ['~', 'w', ..] => BlobKind.DeletedVersion,
        _ => BlobKind.Snapshot
    };
}

public sealed record ContainerRow(
    long Id, ResourceKey Key, string ETag, DateTimeOffset LastModified, Dictionary<string, string> Metadata,
    string? PublicAccess, List<AccessPolicy> Policies, Lease? Lease, DateTimeOffset? Expires = null, PathAccess? RootAccess = null)
{
    public const string Columns = "id, name, etag, last_modified, metadata, public_access, acl, lease, expires, root_access";

    /// <summary>Without the store. For a deleted container it also has the time of the deletion.</summary>
    public string Name => Key.Name;

    // Not allowed in the name of a container, so the key of a deleted one never stands in the way of a new one.
    private const char DeletedSeparator = '~';

    /// <summary>Set for a deleted container that can still be restored: identifies it among those with the same name.</summary>
    public string? DeletedVersion => Expires is null ? null : Name[(Name.IndexOf(DeletedSeparator, StringComparison.Ordinal) + 1)..];

    /// <summary>What the client calls it. <see cref="Name"/> is the key it is stored under.</summary>
    public string DisplayName => Expires is null ? Name : OriginalName(Name);

    /// <summary>Undoes <see cref="DeletedName(string, long)"/>.</summary>
    public static string OriginalName(string deletedName) => deletedName[..deletedName.IndexOf(DeletedSeparator, StringComparison.Ordinal)];

    public DateTimeOffset Deleted => new(long.Parse(DeletedVersion!, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture), TimeSpan.Zero);

    /// <summary>Key of a deleted container. The tick is never used twice.</summary>
    public static string DeletedName(string name, long tick) => $"{name}{DeletedSeparator}{tick:X}";

    public static string DeletedName(string name, string version) => $"{name}{DeletedSeparator}{version}";

    public static ContainerRow Map(DbDataReader row) => new(
        row.GetInt64(0), ResourceKey.Load(KeyCodec.Read(row, 1)), row.GetString(2), Json.Time(row, 3), Json.Map(row.GetString(4)),
        row.IsDBNull(5) ? null : row.GetString(5), AccessPolicies.Load(row.GetString(6)),
        Lease.Load(row.IsDBNull(7) ? null : row.GetString(7)), row.IsDBNull(8) ? null : Json.Time(row, 8),
        row.IsDBNull(9) ? null : Json.Load<PathAccess>(row.GetString(9)));
}

public sealed record BlobRow(
    long Id, long ContainerId, string Name, string Snapshot, string Type, long Length, string ETag, DateTimeOffset Created,
    DateTimeOffset LastModified, BlobHeaders Headers, Dictionary<string, string> Metadata, Dictionary<string, string> Tags,
    BlobState State, Lease? Lease, DateTimeOffset? Expires = null)
{
    public const string Columns =
        "id, container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags, state, lease, expires";

    /// <summary>Metadata by which every client of the Blob service recognizes a directory of Data Lake.</summary>
    public const string DirectoryMark = "hdi_isfolder";

    public BlobKind Kind => BlobKeys.Kind(Snapshot);

    /// <summary>Other tools create directories through the Blob service, by the metadata alone.</summary>
    public bool IsDirectory => State.Directory ||
        (Metadata.TryGetValue(DirectoryMark, out var mark) && mark.Equals("true", StringComparison.OrdinalIgnoreCase));

    public PathAccess Access => State.Access ?? (IsDirectory ? PathAccess.OfDirectory : PathAccess.OfFile);

    /// <summary>The time that identifies a snapshot or a version, without the prefix of its key.</summary>
    public string Moment => Kind is BlobKind.Current or BlobKind.Snapshot ? Snapshot : Snapshot[BlobKeys.Version.Length..];

    /// <summary>Gone for every client, also before the row is removed. What is protected does not expire.</summary>
    public bool IsExpired(DateTimeOffset now) => Expires <= now && !(State.ProtectedUntil() > now.Ticks);

    /// <summary>Block blobs without an explicit tier report the account default.</summary>
    public bool TierInferred => Tier is not null && State.Tier is null;

    public static BlobRow Map(DbDataReader row) => new(
        row.GetInt64(0), row.GetInt64(1), KeyCodec.Read(row, 2, 3), KeyCodec.Read(row, 4), row.GetString(5), row.GetInt64(6), row.GetString(7),
        Json.Time(row, 8), Json.Time(row, 9), Json.Load<BlobHeaders>(row.GetString(10)), Json.Map(row.GetString(11)),
        Json.Map(row.GetString(12)), Json.Load<BlobState>(row.GetString(13)), Lease.Load(row.IsDBNull(14) ? null : row.GetString(14)),
        row.IsDBNull(15) ? null : Json.Time(row, 15));

    /// <summary>Reported access tier. Append blobs have none, page blobs only an explicit one.</summary>
    public string? Tier => State.Tier ?? (Type is BlobTypes.Block && Id != 0 ? "Hot" : null);

    public bool IsArchived => State.Tier is "Archive";

    public BlobRow Require(string type) => Type.Equals(type, StringComparison.Ordinal)
        ? this
        : throw new StorageException(409, "InvalidBlobType", "The blob type is invalid for this operation.");
}

/// <summary>A piece of blob content inside a chunk.</summary>
public sealed record Extent(long Offset, long Length, ChunkAddress Chunk, long ChunkOffset, string? BlockId)
{
    public long End => Offset + Length;
    public string ChunkId => Chunk.Id;

    /// <summary>What is left of the extent when a range is overwritten: nothing, or a part on one or both sides.</summary>
    public IEnumerable<Extent> Outside(long start, long end)
    {
        if (Offset < start)
            yield return this with { Length = Math.Min(End, start) - Offset };
        if (End > end)
        {
            var from = Math.Max(Offset, end);
            yield return new Extent(from, End - from, Chunk, ChunkOffset + from - Offset, null);
        }
    }
}

internal static class Json
{
    public static T Load<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
    public static string Save<T>(T value) => JsonSerializer.Serialize(value);

    public static Dictionary<string, string> Map(string json) =>
        json.Equals("{}", StringComparison.Ordinal) ? [] : Load<Dictionary<string, string>>(json);

    public static DateTimeOffset Time(DbDataReader row, int column) => new(row.GetInt64(column), TimeSpan.Zero);
}
