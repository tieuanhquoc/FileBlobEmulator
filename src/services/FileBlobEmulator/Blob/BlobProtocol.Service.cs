using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using static FileBlobEmulator.Http.LeaseProtocol;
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
        // No container is hidden for belonging to the system.
        var includes = Includes(request, "metadata", "deleted", "system");
        var withMetadata = includes.Contains("metadata");
        var rows = await storage.Database.ReadAsync(db => db.ContainersAfter(
            request.Store, prefix, marker, includes.Contains("deleted"), request.Now, limit + 1, grant.Sees(request)));
        var more = rows.Count > limit;
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"),
            Optional("Prefix", prefix), Optional("Marker", marker), new XElement("MaxResults", limit),
            new XElement("Containers", rows.Take(limit).Select(row => new XElement("Container",
                new XElement("Name", row.DisplayName),
                row.Expires is null ? null : new XElement("Deleted", "true"),
                Optional("Version", row.DeletedVersion),
                new XElement("Properties",
                    row.Expires is null ? null : DeletedXml(row.Deleted, row.Expires.Value, request.Now),
                    new XElement("Last-Modified", XmlBody.Rfc1123(row.LastModified)),
                    new XElement("Etag", row.ETag),
                    LeaseXml(row.Lease, request.Now),
                    Optional("PublicAccess", row.PublicAccess),
                    new XElement("HasImmutabilityPolicy", "false"), new XElement("HasLegalHold", "false")),
                withMetadata ? MetadataXml(row.Metadata) : null))),
            new XElement("NextMarker", more ? rows[limit - 1].Name : "")));
    }

    private async Task FindBlobsByTags(StorageRequest request, Grant grant)
    {
        var where = request.Query("where") ?? throw StorageException.InvalidQuery("where", null);
        var filter = BlobTagFilter.Parse(where);
        var limit = MaxResults(request);
        var after = request.LongQuery("marker") ?? 0;
        var found = await storage.Database.ReadAsync(db =>
        {
            var container = request.Resource is null ? null : db.GetContainer(request.Key);
            var isVisible = grant.Sees(request);
            return db.TaggedBlobsAfter(request.Store, container?.Id, after)
                .Where(blob => isVisible(blob.Container) && filter.Matches(blob.Container, blob.Tags)).Take(limit + 1).ToList();
        });

        var next = found.Count > limit ? found[limit - 1].Id.ToString(CultureInfo.InvariantCulture) : "";
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"), new XElement("Where", where),
            new XElement("Blobs", found.Take(limit).Select(match => new XElement("Blob",
                NameXml("Name", match.Name), new XElement("ContainerName", match.Container), BlobTags.ToXml(match.Tags)))),
            new XElement("NextMarker", next)));
    }
}
