using System.Text.Json;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Share;

/// <summary>Operations on shares and their snapshots.</summary>
public sealed partial class ShareProtocol
{
    // Limits of the public protocol, in GiB.
    private const long DefaultQuota = 5120;
    private const long MaxQuota = 102_400;
    private const int MaxSnapshots = 200;
    private const string DefaultTier = "TransactionOptimized";

    private static readonly string[] Tiers = [DefaultTier, "Hot", "Cool", "Premium"];
    private static readonly JsonSerializerOptions JsonNames = new(JsonSerializerDefaults.Web);

    private sealed record FilePermission(string? Permission, string? Format);

    private async Task ListShares(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        // The marker is the last share of the page before, and its snapshot when it was one.
        var marker = (request.Query("marker") ?? "").Split('/');
        var limit = MaxResults(request);
        // No deleted shares are kept.
        var includes = Includes(request, "metadata", "snapshots", "deleted");
        var rows = await storage.Database.ReadAsync(db => db.SharesAfter(
            prefix, marker[0], marker.ElementAtOrDefault(1) ?? Schema.BaseBlob, includes.Contains("snapshots"), limit + 1));
        var last = rows.Count > limit ? rows[limit - 1] : null;
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"),
            Optional("Prefix", prefix), Optional("Marker", request.Query("marker")), new XElement("MaxResults", limit),
            new XElement("Shares", rows.Take(limit).Select(row => new XElement("Share",
                new XElement("Name", row.Name),
                row.IsSnapshot ? new XElement("Snapshot", row.Snapshot) : null,
                new XElement("Properties",
                    new XElement("Last-Modified", XmlBody.Rfc1123(row.LastModified)),
                    new XElement("Etag", row.ETag),
                    new XElement("Quota", row.Quota),
                    new XElement("AccessTier", row.State.Tier ?? DefaultTier),
                    row.State.TierChanged is { } changed ? new XElement("AccessTierChangeTime", XmlBody.Rfc1123(changed)) : null,
                    LeaseXml(row.Lease, request.Now),
                    new XElement("EnabledProtocols", "SMB")),
                includes.Contains("metadata") ? MetadataXml(row.Metadata) : null))),
            new XElement("NextMarker", last switch
            {
                null => "",
                { IsSnapshot: true } => $"{last.Name}/{last.Snapshot}",
                _ => last.Name
            })));
    }

    private async Task CreateShare(StorageRequest request, Grant grant)
    {
        var name = request.Resource!;
        ResourceName.Check(name);
        if (request.Header("x-ms-enabled-protocols") is { Length: > 0 } protocols && !protocols.Equals("SMB", StringComparison.OrdinalIgnoreCase))
            throw StorageException.NotImplemented($"The share protocol '{protocols}'");
        var row = new ShareRow(0, name, Schema.BaseBlob, storage.NextETag(), request.Now, request.Metadata(), Quota(request) ?? DefaultQuota,
            new ShareState { Tier = Tier(request) }, [], null);
        await storage.Database.WriteAsync(db =>
        {
            if (db.FindShare(name) is not null)
                throw new StorageException(409, "ShareAlreadyExists", "The specified share already exists.");
            db.CreateShare(row);
        });
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        request.Http.Response.StatusCode = 201;
    }

    private async Task GetShareProperties(StorageRequest request, Grant grant)
    {
        var row = await ReadShare(request);
        var headers = request.Http.Response.Headers;
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        WriteMetadataHeaders(headers, row.Metadata);
        WriteLeaseHeaders(headers, row.Lease, request.Now);
        headers["x-ms-share-quota"] = Text(row.Quota);
        headers["x-ms-enabled-protocols"] = "SMB";
        headers["x-ms-access-tier"] = row.State.Tier ?? DefaultTier;
        if (row.State.TierChanged is { } changed)
            headers["x-ms-access-tier-change-time"] = XmlBody.Rfc1123(changed);
        request.Http.Response.ContentLength = 0;
    }

    private async Task DeleteShare(StorageRequest request, Grant grant)
    {
        var mode = request.Header("x-ms-delete-snapshots");
        var withLeased = string.Equals(mode, "include-leased", StringComparison.OrdinalIgnoreCase);
        var withSnapshots = withLeased || string.Equals(mode, "include", StringComparison.OrdinalIgnoreCase);
        var snapshot = request.MomentQuery(SnapshotParameter);
        if (!string.IsNullOrEmpty(mode) && (!withSnapshots || snapshot is not null))
            throw StorageException.InvalidHeader("x-ms-delete-snapshots", mode);
        await storage.Database.WriteAsync(db =>
        {
            var row = db.GetShare(request.Resource, snapshot);
            Conditions.FromRequest(request).CheckWrite(row.ETag, row.LastModified, _ => false);
            Lease.CheckWrite(row.Lease, request.Header("x-ms-lease-id"), "Share", request.Now);
            var snapshots = snapshot is null ? db.ShareSnapshots(row.Name) : [];
            if (snapshots.Count > 0 && !withSnapshots)
                throw new StorageException(409, "ShareHasSnapshots", "The specified share has snapshots and the operation requires no snapshots.");
            foreach (var old in snapshots)
            {
                if (!withLeased)
                    Lease.CheckWrite(old.Lease, null, "Share", request.Now);
                db.DeleteShare(old.Id);
            }

            db.DeleteShare(row.Id);
        });
        request.Http.Response.StatusCode = 202;
    }

    private async Task SetShareMetadata(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        await ChangeShare(request, row => row with { Metadata = metadata });
    }

    private async Task SetShareProperties(StorageRequest request, Grant grant)
    {
        var (quota, tier) = (Quota(request), Tier(request));
        var saved = await ChangeShare(request, row => row with
        {
            Quota = quota ?? row.Quota,
            State = tier is null ? row.State : row.State with { Tier = tier, TierChanged = request.Now }
        });
        request.Http.Response.Headers["x-ms-share-quota"] = Text(saved.Quota);
    }

    private async Task GetShareAcl(StorageRequest request, Grant grant)
    {
        var row = await ReadShare(request);
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        await XmlBody.WriteAsync(request.Http, 200, AccessPolicies.ToXml(row.Policies));
    }

    private async Task SetShareAcl(StorageRequest request, Grant grant)
    {
        var policies = AccessPolicies.FromXml(await XmlBody.ReadAsync(request));
        await ChangeShare(request, row => row with { Policies = policies });
    }

    private async Task GetShareStatistics(StorageRequest request, Grant grant)
    {
        var row = await ReadShare(request);
        var bytes = await storage.Database.ReadAsync(db => db.ShareUsage(row.Id));
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("ShareStats", new XElement("ShareUsageBytes", bytes)));
    }

    private async Task SnapshotShare(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        var saved = await storage.Database.WriteAsync(db =>
        {
            var row = ShareForWrite(db, request);
            var snapshots = db.ShareSnapshots(row.Name);
            if (snapshots.Count >= MaxSnapshots)
                throw new StorageException(409, "ShareSnapshotCountExceeded", $"A share can have at most {MaxSnapshots} snapshots.");
            // The time is the identity of the snapshot, so two in the same tick need different ones.
            var time = request.Now;
            while (snapshots.Exists(old => old.Snapshot.Equals(XmlBody.Iso8601(time), StringComparison.Ordinal)))
                time = time.AddTicks(1);
            var snapshot = row with
            {
                Snapshot = XmlBody.Iso8601(time), Lease = null, Policies = [], Metadata = metadata.Count > 0 ? metadata : row.Metadata
            };
            db.SnapshotShare(row.Id, snapshot);
            return snapshot;
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.StatusCode = 201;
        request.Http.Response.Headers["x-ms-snapshot"] = saved.Snapshot;
    }

    private async Task LeaseShare(StorageRequest request, Grant grant)
    {
        var (row, result) = await storage.Database.WriteAsync(db =>
        {
            var current = db.GetShare(request.Resource, request.MomentQuery(SnapshotParameter));
            Conditions.FromRequest(request).CheckWrite(current.ETag, current.LastModified, _ => false);
            var outcome = ApplyLease(request, current.Lease);
            var changed = current with { Lease = outcome.Lease };
            db.SaveShare(changed);
            return (changed, outcome);
        });
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        WriteLeaseResult(request.Http.Response, result);
    }

    private async Task CreatePermission(StorageRequest request, Grant grant)
    {
        using var body = new MemoryStream();
        await XmlBody.CopyLimitedAsync(request.Http.Request.Body, body, request.Aborted);
        FilePermission? given;
        try
        {
            given = JsonSerializer.Deserialize<FilePermission>(body.GetBuffer().AsSpan(0, (int)body.Length), JsonNames);
        }
        catch (JsonException ex)
        {
            throw new StorageException(400, "InvalidJsonDocument", "The body is not a valid JSON document. " + ex.Message);
        }

        ItemHeaders.RequireTextFormat(given?.Format);
        var sddl = ItemHeaders.CheckDescriptor(given?.Permission ?? "");
        var key = await storage.Database.WriteAsync(db => db.SavePermission(ShareForWrite(db, request).Id, sddl));
        request.Http.Response.StatusCode = 201;
        request.Http.Response.Headers["x-ms-file-permission-key"] = key;
    }

    private async Task GetPermission(StorageRequest request, Grant grant)
    {
        const string name = "x-ms-file-permission-key";
        ItemHeaders.RequireTextFormat(request.Header("x-ms-file-permission-format"));
        var key = request.Header(name) ?? throw StorageException.MissingHeader(name);
        var sddl = await storage.Database.ReadAsync(db => db.FindPermission(db.GetShare(request.Resource, request.MomentQuery(SnapshotParameter)).Id, key)) ??
                   throw new StorageException(404, "FilePermissionNotFound", "The specified file permission does not exist.");
        await request.Http.Response.WriteAsJsonAsync(new FilePermission(sddl, "sddl"), JsonNames, request.Aborted);
    }

    private async Task<ShareRow> ReadShare(StorageRequest request)
    {
        var row = await storage.Database.ReadAsync(db => db.GetShare(request.Resource, request.MomentQuery(SnapshotParameter)));
        Lease.CheckRead(row.Lease, request.Header("x-ms-lease-id"), "Share", request.Now);
        return row;
    }

    private async Task<ShareRow> ChangeShare(StorageRequest request, Func<ShareRow, ShareRow> change)
    {
        var saved = await storage.Database.WriteAsync(db =>
        {
            var row = ShareForWrite(db, request);
            Conditions.FromRequest(request).CheckWrite(row.ETag, row.LastModified, _ => false);
            // A lease protects a share from being deleted. Other changes just may not name a wrong one.
            Lease.CheckRead(row.Lease, request.Header("x-ms-lease-id"), "Share", request.Now);
            var changed = change(row) with { ETag = storage.NextETag(), LastModified = request.Now };
            db.SaveShare(changed);
            return changed;
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        return saved;
    }

    private static long? Quota(StorageRequest request) => request.LongHeader("x-ms-share-quota") switch
    {
        null => null,
        { } quota and > 0 and <= MaxQuota => quota,
        { } quota => throw StorageException.InvalidHeader("x-ms-share-quota", Text(quota))
    };

    private static string? Tier(StorageRequest request) => request.Header("x-ms-access-tier") is { Length: > 0 } tier
        ? Array.Find(Tiers, name => name.Equals(tier, StringComparison.OrdinalIgnoreCase)) ?? throw StorageException.InvalidHeader("x-ms-access-tier", tier)
        : null;
}
