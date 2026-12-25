using System.Data.Common;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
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

/// <summary>Properties that only some blob types use.</summary>
public sealed record BlobState
{
    public string? Tier { get; init; }
    public DateTimeOffset? TierChanged { get; init; }
    public long SequenceNumber { get; init; }
    public bool Sealed { get; init; }
    public int AppendedBlocks { get; init; }
    public CopyInfo? Copy { get; init; }
}

public sealed record ContainerRow(
    long Id, string Name, string ETag, DateTimeOffset LastModified, Dictionary<string, string> Metadata,
    string? PublicAccess, List<AccessPolicy> Policies, Lease? Lease)
{
    public const string Columns = "id, name, etag, last_modified, metadata, public_access, acl, lease";

    public static ContainerRow Map(DbDataReader row) => new(
        row.GetInt64(0), KeyCodec.Read(row, 1), row.GetString(2), Json.Time(row, 3), Json.Map(row.GetString(4)),
        row.IsDBNull(5) ? null : row.GetString(5), AccessPolicies.Load(row.GetString(6)),
        Lease.Load(row.IsDBNull(7) ? null : row.GetString(7)));
}

public sealed record BlobRow(
    long Id, long ContainerId, string Name, string Snapshot, string Type, long Length, string ETag, DateTimeOffset Created,
    DateTimeOffset LastModified, BlobHeaders Headers, Dictionary<string, string> Metadata, Dictionary<string, string> Tags,
    BlobState State, Lease? Lease)
{
    public const string Columns =
        "id, container_id, name, full_name, snapshot, type, length, etag, created, last_modified, headers, metadata, tags, state, lease";

    public bool IsSnapshot => !Snapshot.Equals(Schema.BaseBlob, StringComparison.Ordinal);

    /// <summary>Block blobs without an explicit tier report the account default.</summary>
    public bool TierInferred => Tier is not null && State.Tier is null;

    public static BlobRow Map(DbDataReader row) => new(
        row.GetInt64(0), row.GetInt64(1), KeyCodec.Read(row, 2, 3), KeyCodec.Read(row, 4), row.GetString(5), row.GetInt64(6), row.GetString(7),
        Json.Time(row, 8), Json.Time(row, 9), Json.Load<BlobHeaders>(row.GetString(10)), Json.Map(row.GetString(11)),
        Json.Map(row.GetString(12)), Json.Load<BlobState>(row.GetString(13)), Lease.Load(row.IsDBNull(14) ? null : row.GetString(14)));

    /// <summary>Reported access tier. Append blobs have none, page blobs only an explicit one.</summary>
    public string? Tier => State.Tier ?? (Type is BlobTypes.Block && Id != 0 ? "Hot" : null);

    public bool IsArchived => State.Tier is "Archive";

    public BlobRow Require(string type) => Type.Equals(type, StringComparison.Ordinal)
        ? this
        : throw new StorageException(409, "InvalidBlobType", "The blob type is invalid for this operation.");
}

/// <summary>A piece of blob content inside a chunk file.</summary>
public sealed record Extent(long Offset, long Length, string ChunkId, long ChunkOffset, string? BlockId)
{
    public long End => Offset + Length;
}

internal static class Json
{
    public static T Load<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
    public static string Save<T>(T value) => JsonSerializer.Serialize(value);

    public static Dictionary<string, string> Map(string json) =>
        json.Equals("{}", StringComparison.Ordinal) ? [] : Load<Dictionary<string, string>>(json);

    public static DateTimeOffset Time(DbDataReader row, int column) => new(row.GetInt64(column), TimeSpan.Zero);
}
