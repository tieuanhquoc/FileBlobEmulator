using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Restoring deleted blobs, retention dates, legal holds and expiry.</summary>
public sealed partial class BlobProtocol
{
    private const string PolicyComponent = "immutabilityPolicies";
    private const string HoldComponent = "legalhold";
    private const string ExpiryOptionHeader = "x-ms-expiry-option";
    private const string ExpiryTimeHeader = "x-ms-expiry-time";

    /// <summary>
    /// Refuses a snapshot or version in the address of an operation that works on the blob itself. It would change the
    /// blob instead of what the client named.
    /// </summary>
    private static void CheckMoment(StorageRequest request, string method, string? comp)
    {
        var (snapshot, version) = (request.HasQuery("snapshot"), request.HasQuery("versionid"));
        if (!snapshot && !version)
            return;
        var reads = method is "GET" or "HEAD";
        var takesBoth = (reads && comp is null or "metadata" or "tags") || (method, comp) is
            ("DELETE", null or PolicyComponent) or ("PUT", "tier" or "tags" or PolicyComponent or HoldComponent);
        var takesSnapshot = takesBoth || (reads && comp is "blocklist" or "pagelist");
        if ((snapshot && version) || (snapshot && !takesSnapshot) || (version && !takesBoth))
            throw StorageException.InvalidQuery(version ? "versionid" : "snapshot", request.Query(version ? "versionid" : "snapshot"));
    }

    private static readonly string[] ProtectionHeaders = [BlobProtection.HoldHeader, BlobProtection.UntilHeader, BlobProtection.ModeHeader];
    private static readonly string[] ExpiryHeaders = [ExpiryOptionHeader, ExpiryTimeHeader];

    /// <summary>An operation that creates a blob. Protecting it or giving it tags takes the permission for that as well.</summary>
    private static OperationRoute Creating(StorageRequest request, Operation operation, Func<StorageRequest, Grant, Task> handler)
    {
        var protects = Array.Exists(ProtectionHeaders, name => request.Header(name) is not null);
        var tags = request.Header("x-ms-tags") is not null || CopiesTags(request);
        operation = operation with
        {
            AlsoNeeds = (protects ? BlobOperations.ProtectBlob.ServiceSas : "") + (tags ? BlobOperations.SetTags.ServiceSas : "")
        };
        return new OperationRoute(operation, handler) { Accepts = ProtectionHeaders };
    }

    private async Task RestoreBlob(StorageRequest request, Grant grant)
    {
        var retention = await RetentionAsync(request);
        await storage.Database.WriteAsync(db =>
        {
            if (!retention.Restore(db, db.GetContainer(ContainerOf(request)).Id, BlobOf(request)))
                throw BlobRepository.BlobNotFound();
        });
        request.Http.Response.ContentLength = 0;
    }

    private async Task SetImmutabilityPolicy(StorageRequest request, Grant grant)
    {
        var state = await ChangeProtection(request, state => state.WithPolicy(request));
        WritePolicyHeaders(request.Http.Response.Headers, state);
    }

    private async Task DeleteImmutabilityPolicy(StorageRequest request, Grant grant) =>
        await ChangeProtection(request, state => state.WithoutPolicy());

    private async Task SetLegalHold(StorageRequest request, Grant grant)
    {
        var hold = BlobProtection.HoldOf(request) ?? throw StorageException.MissingHeader(BlobProtection.HoldHeader);
        await ChangeProtection(request, state => state with { LegalHold = hold });
        request.Http.Response.Headers[BlobProtection.HoldHeader] = hold ? "true" : "false";
    }

    /// <summary>Protection is not part of the blob version, so it changes no ETag, and a snapshot or version can have its own.</summary>
    private async Task<BlobState> ChangeProtection(StorageRequest request, Func<BlobState, BlobState> change)
    {
        var state = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForAnnotation(db, request);
            return db.SaveBlob(blob with { State = change(blob.State) }).State;
        });
        request.Http.Response.ContentLength = 0;
        return state;
    }

    private static void WritePolicyHeaders(IHeaderDictionary headers, BlobState state)
    {
        headers[BlobProtection.UntilHeader] = XmlBody.Rfc1123(state.ImmutableUntil!.Value);
        headers[BlobProtection.ModeHeader] = BlobProtection.ModeOf(state);
    }

    private async Task SetBlobExpiry(StorageRequest request, Grant grant)
    {
        var saved = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForWrite(db, request).Blob;
            return db.SaveBlob(blob with { Expires = ExpiryOf(request, blob.Created) });
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.ContentLength = 0;
    }

    private static DateTimeOffset? ExpiryOf(StorageRequest request, DateTimeOffset created)
    {
        var option = request.Header(ExpiryOptionHeader) ?? throw StorageException.MissingHeader(ExpiryOptionHeader);
        DateTimeOffset? expires;
        switch (option.ToUpperInvariant())
        {
            case "NEVEREXPIRE":
                return request.Header(ExpiryTimeHeader) is { Length: > 0 } time ? throw StorageException.InvalidHeader(ExpiryTimeHeader, time) : null;
            case "RELATIVETOCREATION":
                expires = After(created);
                break;
            case "RELATIVETONOW":
                expires = After(request.Now);
                break;
            case "ABSOLUTE":
                expires = request.DateHeader(ExpiryTimeHeader);
                break;
            default:
                throw StorageException.InvalidHeader(ExpiryOptionHeader, option);
        }

        if (expires is null)
            throw StorageException.MissingHeader(ExpiryTimeHeader);
        return expires > request.Now ? expires : throw StorageException.InvalidHeader(ExpiryTimeHeader, request.Header(ExpiryTimeHeader));

        DateTimeOffset? After(DateTimeOffset start)
        {
            if (request.LongHeader(ExpiryTimeHeader) is not { } milliseconds)
                return null;
            return milliseconds >= 0 && milliseconds < (DateTimeOffset.MaxValue - start).TotalMilliseconds
                ? start.AddMilliseconds(milliseconds)
                : throw StorageException.InvalidHeader(ExpiryTimeHeader, Text(milliseconds));
        }
    }
}
