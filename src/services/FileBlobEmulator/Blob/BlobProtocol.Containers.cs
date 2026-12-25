using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Operations on one container.</summary>
public sealed partial class BlobProtocol
{
    private static readonly HashSet<string> SystemContainers = new(StringComparer.Ordinal) { RootContainer, "$web", "$logs" };

    private async Task CreateContainer(StorageRequest request, Grant grant)
    {
        var name = request.Resource!;
        if (!SystemContainers.Contains(name))
            ResourceName.Check(name);
        var row = new ContainerRow(0, name, storage.NextETag(), request.Now, request.Metadata(), PublicAccessOf(request), [], null);
        await storage.Database.WriteAsync(db =>
        {
            if (db.FindContainer(name) is not null)
                throw new StorageException(409, "ContainerAlreadyExists", "The specified container already exists.");
            db.Execute("INSERT INTO containers(name, etag, last_modified, metadata, public_access, acl) VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
                db.Key(name), row.ETag, row.LastModified.Ticks, Json.Save(row.Metadata), row.PublicAccess, AccessPolicies.Empty);
        });
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        request.Http.Response.StatusCode = 201;
    }

    private async Task GetContainerProperties(StorageRequest request, Grant grant)
    {
        var row = await storage.Database.ReadAsync(db => db.GetContainer(request.Resource));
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
    }

    private async Task DeleteContainer(StorageRequest request, Grant grant)
    {
        await ChangeContainer(request, (db, row) =>
        {
            db.DeleteContainer(row.Id);
            return null;
        });
        request.Http.Response.StatusCode = 202;
    }

    private async Task SetContainerMetadata(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        await ChangeContainer(request, (_, row) => row with { Metadata = metadata });
    }

    private async Task GetContainerAcl(StorageRequest request, Grant grant)
    {
        var row = await storage.Database.ReadAsync(db => db.GetContainer(request.Resource));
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
            var current = db.GetContainer(request.Resource);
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
            var row = db.GetContainer(request.Resource);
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

    private sealed record LeaseResult(Lease? Lease, int Status, int? RemainingSeconds = null);

    private static LeaseResult ApplyLease(StorageRequest request, Lease? current)
    {
        var action = request.Header("x-ms-lease-action");
#pragma warning disable CA1308 // Protocol values are lower case.
        return action?.ToLowerInvariant() switch
#pragma warning restore CA1308
        {
            "acquire" => new LeaseResult(Lease.Acquire(current, request.LongHeader("x-ms-lease-duration"), request.Header("x-ms-proposed-lease-id"), request.Now), 201),
            "renew" => new LeaseResult(Lease.Renew(current, LeaseId(), request.Now), 200),
            "change" => new LeaseResult(Lease.Change(current, LeaseId(),
                request.Header("x-ms-proposed-lease-id") ?? throw StorageException.MissingHeader("x-ms-proposed-lease-id"), request.Now), 200),
            "release" => new LeaseResult(Lease.Release(current, LeaseId()), 200),
            "break" => Break(),
            _ => throw StorageException.InvalidHeader("x-ms-lease-action", action)
        };

        string LeaseId() => request.Header("x-ms-lease-id") ?? throw StorageException.MissingHeader("x-ms-lease-id");

        LeaseResult Break()
        {
            var (lease, remaining) = Lease.Break(current, request.LongHeader("x-ms-lease-break-period"), request.Now);
            return new LeaseResult(lease, 202, remaining);
        }
    }

    private static void WriteLeaseResult(HttpResponse response, LeaseResult result)
    {
        response.StatusCode = result.Status;
        if (result.RemainingSeconds is { } seconds)
            response.Headers["x-ms-lease-time"] = seconds.ToString(CultureInfo.InvariantCulture);
        else if (result.Lease is not null)
            response.Headers["x-ms-lease-id"] = result.Lease.Id;
    }

    private static void WriteLeaseHeaders(IHeaderDictionary headers, Lease? lease, DateTimeOffset now)
    {
        var (status, state, duration) = LeaseText(lease, now);
        headers["x-ms-lease-status"] = status;
        headers["x-ms-lease-state"] = state;
        if (duration is not null)
            headers["x-ms-lease-duration"] = duration;
    }

    private static string? PublicAccessOf(StorageRequest request) => request.Header("x-ms-blob-public-access") switch
    {
        null or "" => null,
        "container" or "blob" => request.Header("x-ms-blob-public-access"),
        var other => throw StorageException.InvalidHeader("x-ms-blob-public-access", other)
    };
}
