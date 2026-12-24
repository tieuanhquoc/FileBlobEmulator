using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Blob service: maps requests to operations. The handlers are in the other parts of this class.</summary>
public sealed partial class BlobProtocol(StorageEngine storage, ServiceProperties properties, RequestAuthenticator authenticator)
    : IStorageProtocol
{
    private const string RootContainer = "$root";

    // Data types limits of the public protocol.
    private const long MaxPutBlob = 5000L * 1024 * 1024;
    private const long MaxBlock = 4000L * 1024 * 1024;
    private const long MaxAppendBlock = 100L * 1024 * 1024;
    private const long MaxPageWrite = 4L * 1024 * 1024;
    private const int MaxCommittedBlocks = 50_000;
    private const int MaxStagedBlocks = 100_000;

    public ServiceKind Kind => ServiceKind.Blob;

    public async Task<ResourceAccess?> LoadAccessAsync(string resource) =>
        await storage.Database.ReadAsync(db => db.FindContainer(resource)) is { } container
            ? new ResourceAccess(container.PublicAccess, container.Policies)
            : null;

    public Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId) =>
        XmlBody.WriteAsync(http, failure.Status, StorageDispatcher.ErrorXml(failure, requestId));

    public OperationRoute Resolve(StorageRequest request)
    {
        var (method, comp, restype) = (request.Method, request.Query("comp"), request.Query("restype"));
        if (request.HasQuery("versionid"))
            throw StorageException.NotImplemented("Blob versioning");
        if (restype is "account" && comp is "properties" && method is "GET" or "HEAD")
            return new OperationRoute(BlobOperations.GetAccountInfo, GetAccountInfo);
        if (request.Resource is null)
            return properties.Resolve(request) ?? ResolveService(method, comp, restype);
        if (request.Item is null && (restype is "container" || comp is "batch"))
            return ResolveContainer(request, method, comp);
        return ResolveBlob(request, method, comp);
    }

    private OperationRoute ResolveService(string method, string? comp, string? restype) => (method, comp, restype) switch
    {
        ("GET", "list", _) => new OperationRoute(BlobOperations.ListContainers, ListContainers),
        ("POST", "userdelegationkey", "service") => new OperationRoute(BlobOperations.GetUserDelegationKey, GetUserDelegationKey),
        ("POST", "batch", _) => new OperationRoute(BlobOperations.Batch, SubmitBatch),
        ("GET", "blobs", _) => new OperationRoute(BlobOperations.FindByTags, FindBlobsByTags),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveContainer(StorageRequest request, string method, string? comp) => (method, comp) switch
    {
        ("PUT", null) => new OperationRoute(BlobOperations.CreateContainer, CreateContainer),
        ("GET" or "HEAD", null or "metadata") => new OperationRoute(BlobOperations.GetContainer, GetContainerProperties),
        ("DELETE", null) => new OperationRoute(BlobOperations.DeleteContainer, DeleteContainer),
        ("PUT", "metadata") => new OperationRoute(BlobOperations.SetContainerMetadata, SetContainerMetadata),
        ("GET" or "HEAD", "acl") => new OperationRoute(BlobOperations.GetContainerAcl, GetContainerAcl),
        ("PUT", "acl") => new OperationRoute(BlobOperations.SetContainerAcl, SetContainerAcl),
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? BlobOperations.BreakContainerLease : BlobOperations.LeaseContainer, LeaseContainer),
        ("GET", "list") => new OperationRoute(BlobOperations.ListBlobs, ListBlobs),
        ("GET", "blobs") => new OperationRoute(BlobOperations.FindInContainer, FindBlobsByTags),
        ("POST", "batch") => new OperationRoute(BlobOperations.Batch, SubmitBatch),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveBlob(StorageRequest request, string method, string? comp) => (method, comp) switch
    {
        ("GET" or "HEAD", null or "metadata") => new OperationRoute(BlobOperations.GetBlob, GetBlob),
        ("DELETE", null) => new OperationRoute(BlobOperations.DeleteBlob, DeleteBlob),
        ("PUT", null) => ResolvePutBlob(request),
        ("PUT", "block") => new OperationRoute(BlobOperations.WriteBlob, StageBlock),
        ("PUT", "blocklist") => new OperationRoute(BlobOperations.WriteBlob, CommitBlockList),
        ("GET", "blocklist") => new OperationRoute(BlobOperations.GetBlockList, GetBlockList),
        ("PUT", "appendblock") => new OperationRoute(BlobOperations.AppendBlock, AppendBlock),
        ("PUT", "seal") => new OperationRoute(BlobOperations.WriteBlob, SealBlob),
        ("PUT", "page") => new OperationRoute(BlobOperations.WriteBlob, WritePages),
        ("GET", "pagelist") => new OperationRoute(BlobOperations.GetPageRanges, GetPageRanges),
        ("PUT", "properties") => new OperationRoute(BlobOperations.WriteBlob, SetBlobProperties),
        ("PUT", "metadata") => new OperationRoute(BlobOperations.WriteBlob, SetBlobMetadata),
        ("PUT", "tier") => new OperationRoute(BlobOperations.WriteBlob, SetBlobTier),
        ("PUT", "snapshot") => new OperationRoute(BlobOperations.CreateSnapshot, CreateSnapshot),
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? BlobOperations.BreakBlobLease : BlobOperations.WriteBlob, LeaseBlob),
        ("PUT", "copy") => new OperationRoute(BlobOperations.WriteBlob, AbortCopy),
        ("GET", "tags") => new OperationRoute(BlobOperations.GetTags, GetBlobTags),
        ("PUT", "tags") => new OperationRoute(BlobOperations.SetTags, SetBlobTags),
        _ => throw Unsupported()
    };

    private OperationRoute ResolvePutBlob(StorageRequest request)
    {
        if (request.Header("x-ms-blob-type") is { Length: > 0 } type)
        {
            return type switch
            {
                BlobTypes.Block when request.Header("x-ms-copy-source") is not null => new OperationRoute(BlobOperations.CreateBlob, PutBlobFromUrl),
                BlobTypes.Block => new OperationRoute(BlobOperations.CreateBlob, PutBlockBlob),
                BlobTypes.Append => new OperationRoute(BlobOperations.CreateBlob, CreateAppendBlob),
                BlobTypes.Page => new OperationRoute(BlobOperations.CreateBlob, CreatePageBlob),
                _ => throw StorageException.InvalidHeader("x-ms-blob-type", type)
            };
        }

        return request.Header("x-ms-copy-source") is null
            ? throw StorageException.MissingHeader("x-ms-blob-type")
            : new OperationRoute(BlobOperations.CopyBlob, CopyBlob);
    }

    private static bool IsBreak(StorageRequest request) =>
        string.Equals(request.Header("x-ms-lease-action"), "break", StringComparison.OrdinalIgnoreCase);

    // ---- Shared by the handlers ----

    private static string ContainerOf(StorageRequest request) => IsRootBlob(request) ? RootContainer : request.Resource!;

    // A single path segment without restype=container addresses a blob in the root container.
    private static string BlobOf(StorageRequest request)
    {
        var name = IsRootBlob(request) ? request.Resource! : request.Item!;
        return name.Length <= 1024
            ? name
            : throw new StorageException(400, "InvalidResourceName", "A blob name can have at most 1024 characters.");
    }

    private static bool IsRootBlob(StorageRequest request) => request.Item is null;

    private static string? SnapshotOf(StorageRequest request) => request.Query("snapshot");

    private static Func<string, bool> MatchTags(string container, Dictionary<string, string> tags) =>
        expression => BlobTagFilter.Parse(expression).Matches(container, tags);

    /// <summary>
    /// Runs a metadata change that refers to a freshly written chunk. The chunk is removed again when the change fails
    /// or does not use it.
    /// </summary>
    private async Task<T> CommitAsync<T>(NewChunk chunk, Func<WriteDb, T> change)
    {
        try
        {
            return await storage.Database.WriteAsync(db =>
            {
                db.RegisterChunk(chunk);
                var result = change(db);
                if (chunk.Id is not null)
                    db.ReleaseChunks([chunk.Id]);
                return result;
            });
        }
        catch (CommitUnknownException)
        {
            // The database may refer to the chunk, so it has to stay.
            throw;
        }
        catch
        {
            await storage.Chunks.DiscardAsync(chunk);
            throw;
        }
    }

    /// <summary>Stores the request body and checks it against the checksums the client sent.</summary>
    private async Task<NewChunk> ReceiveAsync(StorageRequest request, long maxLength, params string[] md5Headers)
    {
        var declared = request.Http.Request.ContentLength;
        if (declared > maxLength)
            throw new BodyTooLargeException(maxLength);
        var withCrc64 = request.Header(BodyChecksums.Crc64Header) is not null;
        var chunk = await storage.Chunks.WriteAsync(request.Http.Request.Body, maxLength, withCrc64, request.Aborted);
        try
        {
            if (declared is not null && declared != chunk.Length)
                throw new StorageException(400, "IncompleteBody", "The body is shorter than the Content-Length header.");
            BodyChecksums.Verify(request, chunk.Md5, chunk.Crc64, BodyChecksums.Crc64Header, md5Headers);
            return chunk;
        }
        catch
        {
            await storage.Chunks.DiscardAsync(chunk);
            throw;
        }
    }

    /// <summary>Loads container and base blob for a change, and checks lease and preconditions.</summary>
    private static (ContainerRow Container, BlobRow Blob) OpenForWrite(WriteDb db, StorageRequest request)
    {
        var container = db.GetContainer(ContainerOf(request));
        var blob = db.GetBlob(container.Id, BlobOf(request));
        var lease = Lease.CheckWrite(blob.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        Conditions.FromRequest(request).CheckWrite(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
        return (container, blob with { Lease = lease });
    }

    private BlobRow Touch(BlobRow blob, StorageRequest request) => blob with { ETag = storage.NextETag(), LastModified = request.Now };

    private static void WriteVersionHeaders(HttpResponse response, string etag, DateTimeOffset lastModified)
    {
        response.Headers.ETag = etag;
        response.Headers.LastModified = XmlBody.Rfc1123(lastModified);
    }

    private static void WriteChecksums(StorageRequest request, NewChunk chunk)
    {
        var headers = request.Http.Response.Headers;
        headers["x-ms-request-server-encrypted"] = "true";
        if (chunk.Crc64 is not null)
            headers["x-ms-content-crc64"] = Convert.ToBase64String(chunk.Crc64);
        else
            headers.ContentMD5 = Convert.ToBase64String(chunk.Md5);
    }
}
