using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Operations on the account as a whole.</summary>
public sealed partial class BlobProtocol
{
    private static Task GetAccountInfo(StorageRequest request, Grant grant)
    {
        var headers = request.Http.Response.Headers;
        headers["x-ms-sku-name"] = "Standard_RAGRS";
        headers["x-ms-account-kind"] = "StorageV2";
        headers["x-ms-is-hns-enabled"] = "false";
        request.Http.Response.ContentLength = 0;
        return Task.CompletedTask;
    }

    private async Task ListContainers(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        var marker = request.Query("marker") ?? "";
        var limit = MaxResults(request);
        var withMetadata = Includes(request).Contains("metadata", StringComparer.OrdinalIgnoreCase);
        var rows = storage.Database.Read(db =>
        {
            var found = new List<ContainerRow>();
            db.Scan($"SELECT {ContainerRow.Columns} FROM containers WHERE name >= ?1 AND name > ?2 ORDER BY name", row =>
            {
                if (!row.GetString(1).StartsWith(prefix, StringComparison.Ordinal))
                    return false;
                found.Add(ContainerRow.Map(row));
                return found.Count <= limit;
            }, prefix, marker);
            return found;
        });

        var more = rows.Count > limit;
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"),
            Optional("Prefix", prefix), Optional("Marker", marker), new XElement("MaxResults", limit),
            new XElement("Containers", rows.Take(limit).Select(row => new XElement("Container",
                new XElement("Name", row.Name),
                new XElement("Properties",
                    new XElement("Last-Modified", XmlBody.Rfc1123(row.LastModified)),
                    new XElement("Etag", row.ETag),
                    LeaseXml(row.Lease, request.Now),
                    Optional("PublicAccess", row.PublicAccess),
                    new XElement("HasImmutabilityPolicy", "false"), new XElement("HasLegalHold", "false")),
                withMetadata ? MetadataXml(row.Metadata) : null))),
            new XElement("NextMarker", more ? rows[limit - 1].Name : "")));
    }

    private async Task GetUserDelegationKey(StorageRequest request, Grant grant)
    {
        var body = await XmlBody.ReadAsync(request);
        var start = SasToken.Date(body?.Element("Start")?.Value, "Start") ?? request.Now;
        var expiry = SasToken.Date(body?.Element("Expiry")?.Value, "Expiry") ?? throw StorageException.InvalidXml("Expiry is required.");
        if (expiry <= start || expiry > request.Now.AddDays(7).AddMinutes(5))
            throw StorageException.InvalidXml("Expiry must be after Start and at most seven days from now.");

        var identity = grant.Bearer!;
        var (from, to) = (Seconds(start), Seconds(expiry));
        var version = request.Header("x-ms-version") ?? "2025-11-05";
        var key = authenticator.DelegationKey(identity.ObjectId, identity.TenantId, from, to, "b", version);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("UserDelegationKey",
            new XElement("SignedOid", identity.ObjectId), new XElement("SignedTid", identity.TenantId),
            new XElement("SignedStart", from), new XElement("SignedExpiry", to),
            new XElement("SignedService", "b"), new XElement("SignedVersion", version),
            new XElement("Value", Convert.ToBase64String(key))));

        static string Seconds(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private async Task FindBlobsByTags(StorageRequest request, Grant grant)
    {
        var where = request.Query("where") ?? throw StorageException.InvalidQuery("where", null);
        var filter = BlobTagFilter.Parse(where);
        var limit = MaxResults(request);
        var after = request.LongQuery("marker") ?? 0;
        var found = storage.Database.Read(db =>
        {
            var container = request.Resource is null ? null : db.GetContainer(request.Resource);
            var matches = new List<(long Id, string Container, string Name, Dictionary<string, string> Tags)>();
            db.Scan(
                """
                SELECT blobs.id, containers.name, blobs.name, blobs.tags FROM blobs JOIN containers ON containers.id = container_id
                WHERE blobs.id > ?1 AND snapshot = '~' AND tags <> '{}' AND (?2 IS NULL OR container_id = ?2) ORDER BY blobs.id
                """, row =>
                {
                    var tags = Json.Map(row.GetString(3));
                    if (filter.Matches(row.GetString(1), tags))
                        matches.Add((row.GetInt64(0), row.GetString(1), row.GetString(2), tags));
                    return matches.Count <= limit;
                }, after, container?.Id);
            return matches;
        });

        var next = found.Count > limit ? found[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : "";
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"), new XElement("Where", where),
            new XElement("Blobs", found.Take(limit).Select(match => new XElement("Blob",
                NameXml("Name", match.Name), new XElement("ContainerName", match.Container), BlobTags.ToXml(match.Tags)))),
            new XElement("NextMarker", next)));
    }

    private static IEnumerable<XElement> LeaseXml(Lease? lease, DateTimeOffset now)
    {
        var (status, state, duration) = LeaseText(lease, now);
        yield return new XElement("LeaseStatus", status);
        yield return new XElement("LeaseState", state);
        if (duration is not null)
            yield return new XElement("LeaseDuration", duration);
    }

    private static (string Status, string State, string? Duration) LeaseText(Lease? lease, DateTimeOffset now) =>
        Lease.StateOf(lease, now) switch
        {
            LeaseState.Leased => ("locked", "leased", lease!.Seconds == -1 ? "infinite" : "fixed"),
            LeaseState.Breaking => ("locked", "breaking", null),
            LeaseState.Broken => ("unlocked", "broken", null),
            LeaseState.Expired => ("unlocked", "expired", null),
            _ => ("unlocked", "available", null)
        };
}
