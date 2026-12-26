using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>List Blobs, flat and by hierarchy.</summary>
public sealed partial class BlobProtocol
{
    private const int DelimiterPage = 100;

    /// <summary>The listing shows the tags of the blobs, which takes the permission for tags. Reads the list like <c>Includes</c>.</summary>
    private static bool ListsTags(StorageRequest request) =>
        request.Query("include")?.Split(',', StringSplitOptions.TrimEntries).Contains("tags", StringComparer.OrdinalIgnoreCase) == true;

    private async Task ListBlobs(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        var delimiter = request.Query("delimiter") ?? "";
        var includes = Includes(request, "copy", "metadata", "snapshots", "tags", "uncommittedblobs",
            "deleted", "versions", "deletedwithversions", "immutabilitypolicy", "legalhold");
        var select = new BlobSelection(includes.Contains("snapshots"), includes.Contains("versions"), includes.Contains("deleted"),
            includes.Contains("deletedwithversions"), includes.Contains("uncommittedblobs"));
        var limit = MaxResults(request);
        var markerText = request.Query("marker");
        var showOnly = request.Query("showonly");
        if (showOnly is not null)
            throw StorageException.NotImplemented("The showonly parameter");

        var (container, items, next) = await storage.Database.ReadAsync(db =>
        {
            var row = db.GetContainer(request.Resource);
            var (found, marker) = Collect(db, row.Id, prefix, delimiter, request.Query("startFrom"), DecodeMarker(markerText), select, limit);
            return (row, found, marker);
        });

        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"), new XAttribute("ContainerName", container.Name),
            Optional("Prefix", prefix), Optional("Marker", markerText), new XElement("MaxResults", limit), Optional("Delimiter", delimiter),
            new XElement("Blobs", items.Select(item => item switch
            {
                string commonPrefix => new XElement("BlobPrefix", NameXml("Name", commonPrefix)),
                BlobRow blob => BlobXml(blob, request.Now, includes),
                _ => throw new InvalidOperationException("Unknown list entry.")
            })),
            new XElement("NextMarker", next)));
    }

    private static (List<object> Items, string Next) Collect(Db db, long containerId, string prefix, string delimiter, string? startFrom,
        ListPosition? marker, BlobSelection select, int limit)
    {
        var items = new List<object>();
        // The position after the last entry. After a prefix entry it lies behind everything below that prefix.
        var position = marker ?? new ListPosition(string.CompareOrdinal(startFrom, prefix) > 0 ? startFrom! : prefix, "");
        // With a delimiter most rows may belong to one group, so a full page per group would be wasted.
        var pageSize = Math.Min(limit + 1, delimiter.Length == 0 ? KeyOrder.PageSize : DelimiterPage);
        while (true)
        {
            string? group = null;
            foreach (var blob in db.BlobsAfter(containerId, position, select, pageSize))
            {
                if (!blob.Name.StartsWith(prefix, StringComparison.Ordinal))
                    return (items, "");
                if (items.Count == limit)
                    return (items, EncodeMarker(position));

                var end = delimiter.Length == 0 ? -1 : blob.Name.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
                if (end >= 0)
                {
                    group = blob.Name[..(end + delimiter.Length)];
                    items.Add(group);
                    // Skip the rest of the group with one seek instead of reading every blob in it.
                    position = new ListPosition(ListPosition.After(group), "");
                    break;
                }

                items.Add(blob);
                position = new ListPosition(blob.Name, blob.Snapshot);
            }

            if (group is null)
                return (items, "");
        }
    }

    private static XElement BlobXml(BlobRow blob, DateTimeOffset now, HashSet<string> includes)
    {
        var headers = blob.Headers;
        var state = blob.State;
        var uncommitted = blob.Id == 0;
        var element = new XElement("Blob", NameXml("Name", blob.Name),
            state.Deleted is null ? null : new XElement("Deleted", "true"),
            blob.Kind is BlobKind.Snapshot or BlobKind.DeletedSnapshot ? new XElement("Snapshot", blob.Moment) : null,
            Optional("VersionId", state.VersionId),
            blob.Kind is BlobKind.Current && state.VersionId is not null ? new XElement("IsCurrentVersion", "true") : null,
            blob.Kind is BlobKind.Version && !includes.Contains("versions") ? new XElement("HasVersionsOnly", "true") : null);
        element.Add(new XElement("Properties",
            uncommitted ? null : new XElement("Creation-Time", XmlBody.Rfc1123(blob.Created)),
            uncommitted ? null : new XElement("Last-Modified", XmlBody.Rfc1123(blob.LastModified)),
            uncommitted ? null : new XElement("Etag", blob.ETag.Trim('"')),
            new XElement("Content-Length", blob.Length),
            new XElement("Content-Type", headers.ContentType ?? (uncommitted ? "" : "application/octet-stream")),
            new XElement("Content-Encoding", headers.ContentEncoding ?? ""), new XElement("Content-Language", headers.ContentLanguage ?? ""),
            new XElement("Content-MD5", headers.ContentMd5 ?? ""), new XElement("Cache-Control", headers.CacheControl ?? ""),
            new XElement("Content-Disposition", headers.ContentDisposition ?? ""),
            blob.Type is BlobTypes.Page ? new XElement("x-ms-blob-sequence-number", blob.State.SequenceNumber) : null,
            new XElement("BlobType", blob.Type),
            Optional("AccessTier", blob.Tier),
            blob.TierInferred ? new XElement("AccessTierInferred", "true") : null,
            blob.State.TierChanged is { } changed ? new XElement("AccessTierChangeTime", XmlBody.Rfc1123(changed)) : null,
            blob.Kind is BlobKind.Current ? LeaseXml(blob.Lease, now) : null,
            includes.Contains("copy") ? CopyXml(state.Copy) : null,
            state.Incremental is null ? null : new XElement("IncrementalCopy", "true"),
            includes.Contains("copy") ? Optional("DestinationSnapshot", state.Incremental?.Snapshot) : null,
            new XElement("ServerEncrypted", "true"),
            state.Deleted is { } deleted && blob.Expires is { } gone ? DeletedXml(deleted, gone, now) : null,
            state.Deleted is null && blob.Expires is { } expires ? new XElement("Expiry-Time", XmlBody.Rfc1123(expires)) : null,
            state.Sealed ? new XElement("Sealed", "true") : null,
            includes.Contains("immutabilitypolicy") && state.ImmutableUntil is { } until
                ? new[] { new XElement("ImmutabilityPolicyUntilDate", XmlBody.Rfc1123(until)), new XElement("ImmutabilityPolicyMode", BlobProtection.ModeOf(state)) }
                : null,
            includes.Contains("legalhold") && state.LegalHold ? new XElement("LegalHold", "true") : null,
            blob.Tags.Count > 0 ? new XElement("TagCount", blob.Tags.Count) : null));
        if (includes.Contains("metadata"))
            element.Add(MetadataXml(blob.Metadata));
        if (includes.Contains("tags") && blob.Tags.Count > 0)
            element.Add(BlobTags.ToXml(blob.Tags));
        return element;
    }

    /// <summary>When something was deleted, and for how many whole days it can still be restored.</summary>
    private static XElement[] DeletedXml(DateTimeOffset deleted, DateTimeOffset expires, DateTimeOffset now) =>
    [
        new("DeletedTime", XmlBody.Rfc1123(deleted)),
        new("RemainingRetentionDays", Math.Max(0, (int)(expires - now).TotalDays))
    ];

    private static IEnumerable<XElement> CopyXml(CopyInfo? copy) => copy is null
        ? []
        :
        [
            new XElement("CopyId", copy.Id), new XElement("CopySource", copy.Source), new XElement("CopyStatus", copy.Status),
            new XElement("CopyProgress", copy.Progress), new XElement("CopyCompletionTime", XmlBody.Rfc1123(copy.Completed))
        ];

    private static string EncodeMarker(ListPosition marker) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(marker));

    private static ListPosition? DecodeMarker(string? text)
    {
        if (text is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<ListPosition>(Convert.FromBase64String(text));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw StorageException.InvalidQuery("marker", text);
        }
    }
}
