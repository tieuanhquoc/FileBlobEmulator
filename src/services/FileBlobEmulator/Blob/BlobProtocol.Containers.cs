using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Operations on one container.</summary>
public sealed partial class BlobProtocol
{
    private const string DeletedNameHeader = "x-ms-deleted-container-name";
    private const string DeletedVersionHeader = "x-ms-deleted-container-version";

    private static readonly HashSet<string> SystemContainers = new(StringComparer.Ordinal) { RootContainer, Website.Container, "$logs" };

    private async Task CreateContainer(StorageRequest request, Grant grant)
    {
        var name = request.Resource!;
        if (!SystemContainers.Contains(name))
            ResourceName.Check(name);
        var row = new ContainerRow(0, request.Key, storage.NextETag(), request.Now, MetadataOf(request), PublicAccessOf(request), [], null);
        await storage.Database.WriteAsync(db =>
        {
            if (db.FindContainer(row.Key) is not null)
                throw new StorageException(409, "ContainerAlreadyExists", "The specified container already exists.");
            db.InsertContainer(row);
        });
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        request.Http.Response.StatusCode = 201;
    }

    private async Task GetContainerProperties(StorageRequest request, Grant grant) => await ReadContainerAsync(request);

    private async Task<ContainerRow> ReadContainerAsync(StorageRequest request)
    {
        var row = await storage.Database.ReadAsync(db => db.GetContainer(request.Key));
        Lease.CheckRead(row.Lease, request.Header("x-ms-lease-id"), "Container", request.Now);
        var headers = request.Http.Response.Headers;
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        WriteMetadataHeaders(headers, row.Metadata);
        WriteLeaseHeaders(headers, row.Lease, request.Now);
        if (row.PublicAccess is not null)
            headers["x-ms-blob-public-access"] = row.PublicAccess;
        headers["x-ms-has-immutability-policy"] = "false";
        headers["x-ms-has-legal-hold"] = "false";
        request.Http.Response.ContentLength = 0;
        return row;
    }

    private async Task DeleteContainer(StorageRequest request, Grant grant)
    {
        await ChangeContainer(request, (db, row) =>
        {
            if (db.HasProtectedBlobs(row.Id, request.Now))
                throw new StorageException(409, "ContainerProtectedFromDeletion", "The container has blobs with a legal hold or a retention date and can't be deleted.");
            if (options.ContainerRetentionDays > 0)
            {
                db.MoveContainer(row.Id, row.Key.Store.Resource(ContainerRow.DeletedName(row.Name, storage.NextTick())),
                    request.Now.AddDays(options.ContainerRetentionDays));
            }
            else
            {
                db.DeleteContainer(row.Id);
            }

            return null;
        });
        request.Http.Response.StatusCode = 202;
    }

    private async Task RestoreContainer(StorageRequest request, Grant grant)
    {
        var name = request.Resource!;
        if (!SystemContainers.Contains(name))
            ResourceName.Check(name);
        var deletedName = request.Header(DeletedNameHeader) ?? throw StorageException.MissingHeader(DeletedNameHeader);
        var version = request.Header(DeletedVersionHeader) ?? throw StorageException.MissingHeader(DeletedVersionHeader);
        // It can come back under another name, which must not open what the caller could not reach before.
        RequestAuthenticator.RequireRole(grant, request, deletedName, Role.Manager);
        await storage.Database.WriteAsync(db =>
        {
            if (db.FindContainer(request.Key) is not null)
                throw new StorageException(409, "ContainerAlreadyExists", "The specified container already exists.");
            var deleted = db.FindDeletedContainer(request.Store.Resource(deletedName), version, request.Now) ??
                          throw new StorageException(409, "ContainerNotFound", "There is no deleted container with this name and version that can be restored.");
            db.MoveContainer(deleted.Id, request.Key, null);
        });
        request.Http.Response.StatusCode = 201;
    }

    private async Task SetContainerMetadata(StorageRequest request, Grant grant)
    {
        var metadata = MetadataOf(request);
        await ChangeContainer(request, (_, row) => row with { Metadata = metadata });
    }

    private async Task GetContainerAcl(StorageRequest request, Grant grant)
    {
        var row = await storage.Database.ReadAsync(db => db.GetContainer(request.Key));
        Lease.CheckRead(row.Lease, request.Header("x-ms-lease-id"), "Container", request.Now);
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        if (row.PublicAccess is not null)
            request.Http.Response.Headers["x-ms-blob-public-access"] = row.PublicAccess;
        await XmlBody.WriteAsync(request.Http, 200, AccessPolicies.ToXml(row.Policies));
    }

    private async Task SetContainerAcl(StorageRequest request, Grant grant)
    {
        var policies = AccessPolicies.FromXml(await XmlBody.ReadAsync(request));
        var access = PublicAccessOf(request);
        await ChangeContainer(request, (_, row) => row with { Policies = policies, PublicAccess = access });
    }

    private async Task LeaseContainer(StorageRequest request, Grant grant)
    {
        var (row, result) = await storage.Database.WriteAsync(db =>
        {
            var current = db.GetContainer(request.Key);
            Conditions.FromRequest(request).CheckWrite(current.ETag, current.LastModified, _ => false);
            var outcome = ApplyLease(request, current.Lease);
            // A lease does not change the ETag or the modification time.
            var changed = current with { Lease = outcome.Lease };
            db.SaveContainer(changed);
            return (changed, outcome);
        });
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        WriteLeaseResult(request.Http.Response, result);
    }

    /// <summary>Applies a change to a container. A null result means that it was deleted.</summary>
    private async Task ChangeContainer(StorageRequest request, Func<WriteDb, ContainerRow, ContainerRow?> change)
    {
        var saved = await storage.Database.WriteAsync(db =>
        {
            var row = db.GetContainer(request.Key);
            Conditions.FromRequest(request).CheckWrite(row.ETag, row.LastModified, _ => false);
            var leaseId = request.Header("x-ms-lease-id");
            var deleting = HttpMethods.IsDelete(request.Method);
            // Only deleting needs the lease. Other changes just may not name a wrong one.
            if (deleting)
                Lease.CheckWrite(row.Lease, leaseId, "Container", request.Now);
            else
                Lease.CheckRead(row.Lease, leaseId, "Container", request.Now);
            if (change(db, row) is not { } changed)
                return null;
            changed = changed with { ETag = storage.NextETag(), LastModified = request.Now };
            db.SaveContainer(changed);
            return changed;
        });
        if (saved is not null)
            WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
    }

    private static string? PublicAccessOf(StorageRequest request) => request.Header("x-ms-blob-public-access") switch
    {
        null or "" => null,
        "container" or "blob" => request.Header("x-ms-blob-public-access"),
        var other => throw StorageException.InvalidHeader("x-ms-blob-public-access", other)
    };
}
