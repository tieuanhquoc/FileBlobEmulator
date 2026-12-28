using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Share;

/// <summary>
/// File service over HTTP: maps requests to operations. The handlers are in the other parts of this class. Shares
/// cannot be mounted, because that needs the network protocols SMB or NFS.
/// </summary>
public sealed partial class ShareProtocol(StorageEngine storage, ServiceProperties properties, RequestAuthenticator authenticator) : IStorageProtocol
{
    private const string SnapshotParameter = "sharesnapshot";

    public ServiceKind Kind => ServiceKind.File;

    public async Task<ResourceAccess?> LoadAccessAsync(string resource) =>
        await storage.Database.ReadAsync(db => db.FindShare(resource)) is { } share ? new ResourceAccess(null, share.Policies) : null;

    public Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId) =>
        XmlBody.WriteAsync(http, failure.Status, StorageDispatcher.ErrorXml(failure, requestId));

    public OperationRoute Resolve(StorageRequest request)
    {
        var (method, comp, restype) = (request.Method, request.Query("comp"), request.Query("restype"));
        if (request.Resource is null)
        {
            return properties.Resolve(request) ?? UserDelegation.Resolve(request, authenticator) ?? (method is "GET" && comp is "list"
                ? new OperationRoute(ShareOperations.ListShares, ListShares)
                : throw Unsupported());
        }

        if (comp is "listhandles" or "forceclosehandles")
            return ResolveHandles(method, comp);
        return restype switch
        {
            "share" when request.Item is null => ResolveShare(request, method, comp),
            "directory" => ResolveDirectory(method, comp),
            null when request.Item is not null => ResolveFile(request, method, comp),
            "symboliclink" or "hardlink" => throw StorageException.NotImplemented("Links, which only NFS shares have,"),
            _ => throw Unsupported()
        };
    }

    private OperationRoute ResolveShare(StorageRequest request, string method, string? comp) => (method, comp) switch
    {
        ("PUT", null) => new OperationRoute(ShareOperations.CreateShare, CreateShare),
        ("GET" or "HEAD", null or "metadata") => new OperationRoute(ShareOperations.GetShare, GetShareProperties),
        ("DELETE", null) => new OperationRoute(ShareOperations.DeleteShare, DeleteShare),
        ("PUT", "metadata") => new OperationRoute(ShareOperations.SetShare, SetShareMetadata),
        ("PUT", "properties") => new OperationRoute(ShareOperations.SetShare, SetShareProperties),
        ("GET" or "HEAD", "acl") => new OperationRoute(ShareOperations.GetShareAcl, GetShareAcl),
        ("PUT", "acl") => new OperationRoute(ShareOperations.SetShareAcl, SetShareAcl),
        ("GET", "stats") => new OperationRoute(ShareOperations.GetShare, GetShareStatistics),
        ("PUT", "snapshot") => new OperationRoute(ShareOperations.SnapshotShare, SnapshotShare),
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? ShareOperations.BreakShareLease : ShareOperations.SetShare, LeaseShare) { Accepts = LeaseProtocol.Headers },
        ("PUT", "filepermission") => new OperationRoute(ShareOperations.CreatePermission, CreatePermission),
        ("GET", "filepermission") => new OperationRoute(ShareOperations.GetPermission, GetPermission),
        ("PUT", "undelete") => throw StorageException.NotImplemented("Restoring a deleted share"),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveDirectory(string method, string? comp) => (method, comp) switch
    {
        ("PUT", null) => new OperationRoute(ShareOperations.CreateDirectory, CreateDirectory),
        ("GET" or "HEAD", null or "metadata") => new OperationRoute(ShareOperations.GetDirectory, GetDirectoryProperties),
        ("DELETE", null) => new OperationRoute(ShareOperations.DeleteDirectory, DeleteDirectory),
        ("PUT", "metadata") => new OperationRoute(ShareOperations.WriteDirectory, SetDirectoryMetadata),
        ("PUT", "properties") => new OperationRoute(ShareOperations.WriteDirectory, SetDirectoryProperties),
        ("PUT", "rename") => new OperationRoute(ShareOperations.CreateDirectory, RenameDirectory),
        ("GET", "list") => new OperationRoute(ShareOperations.ListItems, ListItems),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveFile(StorageRequest request, string method, string? comp) => (method, comp) switch
    {
        ("GET", null) => new OperationRoute(ShareOperations.GetFile, DownloadFile),
        ("HEAD", null) or ("GET" or "HEAD", "metadata") => new OperationRoute(ShareOperations.GetFile, GetFileProperties),
        ("DELETE", null) => new OperationRoute(ShareOperations.DeleteFile, DeleteFile),
        ("PUT", null) when request.Header("x-ms-copy-source") is not null => new OperationRoute(ShareOperations.CreateFile, CopyFile),
        ("PUT", null) => new OperationRoute(ShareOperations.CreateFile, CreateFile),
        ("PUT", "metadata") => new OperationRoute(ShareOperations.WriteFile, SetFileMetadata),
        ("PUT", "properties") => new OperationRoute(ShareOperations.WriteFile, SetFileProperties),
        ("PUT", "range") => new OperationRoute(ShareOperations.WriteFile, WriteRange),
        ("GET", "rangelist") => new OperationRoute(ShareOperations.GetFile, GetRanges),
        ("PUT", "lease") => new OperationRoute(IsBreak(request) ? ShareOperations.BreakFileLease : ShareOperations.WriteFile, LeaseFile) { Accepts = LeaseProtocol.Headers },
        ("PUT", "copy") => new OperationRoute(ShareOperations.WriteFile, AbortCopy),
        ("PUT", "rename") => new OperationRoute(ShareOperations.CreateFile, RenameFile),
        _ => throw Unsupported()
    };

    private OperationRoute ResolveHandles(string method, string comp) => (method, comp) switch
    {
        ("GET", "listhandles") => new OperationRoute(ShareOperations.ListHandles, ListHandles),
        ("PUT", "forceclosehandles") => new OperationRoute(ShareOperations.CloseHandles, CloseHandles),
        _ => throw Unsupported()
    };

    // ---- Shared by the handlers ----

    private static string[] PathOf(StorageRequest request) => SharePath.Parse(request.Item, IsTrue(request, "x-ms-allow-trailing-dot"));

    /// <summary>The share a request changes. Snapshots never change.</summary>
    private static ShareRow ShareForWrite(Db db, StorageRequest request) => request.HasQuery(SnapshotParameter)
        ? throw new StorageException(400, "InvalidQueryParameterValue", "A share snapshot is read-only.")
        : db.GetShare(request.Resource);

    private static ItemRow GetRoot(Db db, ShareRow share) => db.FindItem(share.Id, ItemRow.RootId) ??
        throw new InvalidOperationException($"Share '{share.Name}' has no root directory.");

    /// <summary>The directory that holds the last name of a path.</summary>
    private static ItemRow GetParent(Db db, ShareRow share, string[] path)
    {
        var parent = GetRoot(db, share);
        for (var index = 0; index < path.Length - 1; index++)
        {
            parent = db.FindItem(share.Id, parent.Id, path[index]) is { IsDirectory: true } found
                ? found
                : throw new StorageException(404, "ParentNotFound", "The specified parent path does not exist.");
        }

        return parent;
    }

    private static ItemRow GetItem(Db db, ShareRow share, string[] path, bool isDirectory)
    {
        var item = path.Length == 0 ? GetRoot(db, share) : db.FindItem(share.Id, GetParent(db, share, path).Id, path[^1]);
        return item?.IsDirectory == isDirectory
            ? item
            : throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.");
    }

    /// <summary>Finds a file or directory for a read, also in a snapshot.</summary>
    private static ItemRow FindForRead(Db db, StorageRequest request, bool isDirectory)
    {
        var item = GetItem(db, db.GetShare(request.Resource, request.MomentQuery(SnapshotParameter)), PathOf(request), isDirectory);
        Lease.CheckRead(item.Lease, request.Header("x-ms-lease-id"), "File", request.Now);
        Conditions.FromRequest(request).CheckRead(item.ETag, item.LastModified, _ => false);
        return item;
    }

    /// <summary>Finds a file or directory for a change, and checks lease and preconditions.</summary>
    private static ItemRow OpenForWrite(Db db, StorageRequest request, bool isDirectory)
    {
        var item = GetItem(db, ShareForWrite(db, request), PathOf(request), isDirectory);
        return CheckWrite(request, item, request.Header("x-ms-lease-id"));
    }

    private static ItemRow CheckWrite(StorageRequest request, ItemRow item, string? leaseId)
    {
        var lease = Lease.CheckWrite(item.Lease, leaseId, "File", request.Now);
        Conditions.FromRequest(request).CheckWrite(item.ETag, item.LastModified, _ => false);
        return item with { Lease = lease };
    }

    /// <summary>The attribute protects content. Only changing the properties of the file can take it away.</summary>
    private static void RequireWritable(ItemRow item)
    {
        if (item.IsReadOnly)
            throw new StorageException(409, "ReadOnlyAttribute", "The specified resource is read-only and cannot be modified at this time.");
    }

    private ItemRow Touch(ItemRow item, StorageRequest request) => item with { ETag = storage.NextETag(), LastModified = request.Now };

    private static void WriteItem(StorageRequest request, ItemRow item, int status)
    {
        request.Http.Response.StatusCode = status;
        WriteVersionHeaders(request.Http.Response, item.ETag, item.LastModified);
        request.Http.Response.Headers["x-ms-request-server-encrypted"] = "true";
        ItemHeaders.Write(request, item);
    }
}
