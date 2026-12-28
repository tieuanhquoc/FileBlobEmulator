using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Blob service: maps requests to operations. The handlers are in the other parts of this class.</summary>
public sealed partial class BlobProtocol(
    StorageEngine storage, ServiceProperties properties, RequestAuthenticator authenticator, ServerOptions options) : IStorageProtocol
{
    internal const string RootContainer = "$root";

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

    public Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId) => http.Items.ContainsKey(DataLakeItem)
        ? WriteJsonAsync(http, new { error = new { code = failure.Code, message = StorageDispatcher.ErrorText(failure, requestId) } })
        : XmlBody.WriteAsync(http, failure.Status, StorageDispatcher.ErrorXml(failure, requestId));

    public OperationRoute Resolve(StorageRequest request)
    {
        if (!IsDataLake(request))
            return ResolveBlobOperation(request);
        request.Http.Items[DataLakeItem] = true;
        return WithPathErrors(ResolvePath(request));
    }

    private OperationRoute ResolveBlobOperation(StorageRequest request)
    {
        var (method, comp, restype) = (request.Method, request.Query("comp"), request.Query("restype"));
        if (request.HasQuery("deletetype"))
            throw StorageException.NotImplemented("Deleting for good what can still be restored");
        if (restype is "account" && comp is "properties" && method is "GET" or "HEAD")
            return new OperationRoute(BlobOperations.GetAccountInfo, GetAccountInfo);
        if (request.Resource is null)
            return properties.Resolve(request) ?? UserDelegation.Resolve(request, authenticator) ?? ResolveService(method, comp);
        if (request.Item is null && (restype is "container" || comp is "batch"))
            return ResolveContainer(request, method, comp);
        // A single path segment without restype=container addresses a blob in the root container.
        if (request.Item is null)
            request.AddressRootBlob(RootContainer);
        CheckMoment(request, method, comp);
        return ResolveBlob(request, method, comp);
    }

    private OperationRoute ResolveService(string method, string? comp) => (method, comp) switch
    {
        ("GET", "list") => new OperationRoute(BlobOperations.ListContainers, ListContainers),
        ("POST", "batch") => new OperationRoute(BlobOperations.Batch, SubmitBatch),
        ("GET", "blobs") => new OperationRoute(BlobOperations.FindByTags, FindBlobsByTags),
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
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? BlobOperations.BreakContainerLease : BlobOperations.LeaseContainer, LeaseContainer) { Accepts = LeaseProtocol.Headers },
        ("PUT", "undelete") => new OperationRoute(BlobOperations.RestoreContainer, RestoreContainer) { Accepts = [DeletedNameHeader, DeletedVersionHeader] },
        ("GET", "list") => new OperationRoute(ListsTags(request) ? BlobOperations.ListBlobsWithTags : BlobOperations.ListBlobs, ListBlobs),
        ("GET", "blobs") => new OperationRoute(BlobOperations.FindInContainer, FindBlobsByTags),
        ("POST", "batch") => new OperationRoute(BlobOperations.Batch, SubmitBatch),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveBlob(StorageRequest request, string method, string? comp) => (method, comp) switch
    {
        ("GET" or "HEAD", null or "metadata") => new OperationRoute(BlobOperations.GetBlob, GetBlob),
        ("DELETE", null) => new OperationRoute(request.HasQuery("versionid") ? BlobOperations.DeleteVersion : BlobOperations.DeleteBlob, DeleteBlob),
        ("PUT", "undelete") => new OperationRoute(BlobOperations.WriteBlob, RestoreBlob),
        ("PUT", "expiry") => new OperationRoute(BlobOperations.WriteBlob, SetBlobExpiry) { Accepts = ExpiryHeaders },
        ("PUT", PolicyComponent) => new OperationRoute(BlobOperations.ProtectBlob, SetImmutabilityPolicy) { Accepts = [BlobProtection.UntilHeader, BlobProtection.ModeHeader] },
        ("DELETE", PolicyComponent) => new OperationRoute(BlobOperations.ProtectBlob, DeleteImmutabilityPolicy),
        ("PUT", HoldComponent) => new OperationRoute(BlobOperations.ProtectBlob, SetLegalHold) { Accepts = [BlobProtection.HoldHeader] },
        ("PUT", null) => ResolvePutBlob(request),
        ("PUT", "block") => new OperationRoute(BlobOperations.WriteBlob, StageBlock),
        ("PUT", "blocklist") => Creating(request, BlobOperations.WriteBlob, CommitBlockList),
        ("GET", "blocklist") => new OperationRoute(BlobOperations.GetBlockList, GetBlockList),
        ("PUT", "appendblock") => new OperationRoute(BlobOperations.AppendBlock, AppendBlock),
        ("PUT", "seal") => new OperationRoute(BlobOperations.WriteBlob, SealBlob),
        ("PUT", "page") => new OperationRoute(BlobOperations.WriteBlob, WritePages),
        ("GET", "pagelist") => new OperationRoute(BlobOperations.GetPageRanges, GetPageRanges),
        ("PUT", "properties") => new OperationRoute(BlobOperations.WriteBlob, SetBlobProperties),
        ("PUT", "metadata") => new OperationRoute(BlobOperations.WriteBlob, SetBlobMetadata),
        ("PUT", "tier") => new OperationRoute(BlobOperations.WriteBlob, SetBlobTier),
        ("PUT", "snapshot") => new OperationRoute(BlobOperations.CreateSnapshot, CreateSnapshot),
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? BlobOperations.BreakBlobLease : BlobOperations.WriteBlob, LeaseBlob) { Accepts = LeaseProtocol.Headers },
        ("PUT", "copy") => new OperationRoute(BlobOperations.WriteBlob, AbortCopy),
        ("PUT", IncrementalComponent) => new OperationRoute(BlobOperations.CopyBlob, CopyIncremental) { Accepts = ["x-ms-copy-source", "x-ms-if-tags"], AcceptsNothingElse = true },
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
                BlobTypes.Block when request.Header("x-ms-copy-source") is not null => Creating(request, BlobOperations.CreateBlob, PutBlobFromUrl),
                BlobTypes.Block => Creating(request, BlobOperations.CreateBlob, PutBlockBlob),
                BlobTypes.Append => Creating(request, BlobOperations.CreateBlob, CreateAppendBlob),
                BlobTypes.Page => Creating(request, BlobOperations.CreateBlob, CreatePageBlob),
                _ => throw StorageException.InvalidHeader("x-ms-blob-type", type)
            };
        }

        return request.Header("x-ms-copy-source") is null
            ? throw StorageException.MissingHeader("x-ms-blob-type")
            : Creating(request, BlobOperations.CopyBlob, CopyBlob);
    }

    // ---- Shared by the handlers ----

    private static string ContainerOf(StorageRequest request) => request.Resource!;

    private static string BlobOf(StorageRequest request) => request.Item!.Length <= 1024
        ? request.Item
        : throw new StorageException(400, "InvalidResourceName", "A blob name can have at most 1024 characters.");

    private static string? SnapshotOf(StorageRequest request) => request.MomentQuery("snapshot");

    /// <summary>The blob, or the snapshot or version of it that the request names.</summary>
    private static BlobRow GetAddressed(Db db, long containerId, StorageRequest request)
    {
        var name = BlobOf(request);
        if (request.MomentQuery("versionid") is not { } version)
            return db.GetBlob(containerId, name, SnapshotOf(request));
        if (db.FindBlob(containerId, name, BlobKeys.Version + version) is { } older)
            return older;
        var current = db.GetBlob(containerId, name);
        return version.Equals(current.State.VersionId, StringComparison.Ordinal) ? current : throw BlobRepository.BlobNotFound();
    }

    private async ValueTask<BlobRetention> RetentionAsync(StorageRequest request) =>
        new(storage, options.BlobVersioning, await properties.DeletedBlobDaysAsync(), request.Now);

    private static Func<string, bool> MatchTags(string container, Dictionary<string, string> tags) =>
        expression => BlobTagFilter.Parse(expression).Matches(container, tags);

    private Task<T> CommitAsync<T>(NewChunk chunk, Func<WriteDb, T> change) => storage.CommitAsync(chunk, change);

    private Task<NewChunk> ReceiveAsync(StorageRequest request, ContentKind kind, long maxLength, params string[] md5Headers) =>
        storage.ReceiveAsync(request, kind, maxLength, md5Headers);

    /// <summary>Loads container and base blob for a change, and checks lease and preconditions.</summary>
    private static (ContainerRow Container, BlobRow Blob) OpenForWrite(WriteDb db, StorageRequest request) =>
        OpenForWrite(db, request, db.GetContainer(ContainerOf(request)), BlobOf(request));

    private static (ContainerRow Container, BlobRow Blob) OpenForWrite(WriteDb db, StorageRequest request, ContainerRow container, string name)
    {
        var blob = CheckIncremental(db.GetBlob(container.Id, name), request);
        var lease = Lease.CheckWrite(blob.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        Conditions.FromRequest(request).CheckWrite(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
        BlobProtection.Check(blob, request.Now);
        return (container, blob with { Lease = lease });
    }

    private BlobRow Touch(BlobRow blob, StorageRequest request) => blob with { ETag = storage.NextETag(), LastModified = request.Now };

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
