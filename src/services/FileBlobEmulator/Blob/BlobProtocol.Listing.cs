using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>List Blobs, flat and by hierarchy.</summary>
public sealed partial class BlobProtocol
{
    private const int DelimiterPage = 100;

    /// <summary>Position after the last returned entry. A prefix entry continues after everything below it.</summary>
    private sealed record ListMarker(string Name, string Snapshot);

    private async Task ListBlobs(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        var delimiter = request.Query("delimiter") ?? "";
        var includes = Includes(request);
        var limit = MaxResults(request);
        var markerText = request.Query("marker");
        var showOnly = request.Query("showonly");
        if (showOnly is not null)
            throw StorageException.NotImplemented("The showonly parameter");

        var (container, items, next) = storage.Database.Read(db =>
        {
            var row = db.GetContainer(request.Resource);
            var (found, marker) = Collect(db, row.Id, prefix, delimiter, request.Query("startFrom"), DecodeMarker(markerText),
                includes.Contains("snapshots", StringComparer.OrdinalIgnoreCase),
                includes.Contains("uncommittedblobs", StringComparer.OrdinalIgnoreCase), limit);
            return (row, found, marker);
        });

        var withMetadata = includes.Contains("metadata", StringComparer.OrdinalIgnoreCase);
        var withTags = includes.Contains("tags", StringComparer.OrdinalIgnoreCase);
        var withCopy = includes.Contains("copy", StringComparer.OrdinalIgnoreCase);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"), new XAttribute("ContainerName", container.Name),
            Optional("Prefix", prefix), Optional("Marker", markerText), new XElement("MaxResults", limit), Optional("Delimiter", delimiter),
            new XElement("Blobs", items.Select(item => item switch
            {
                string commonPrefix => new XElement("BlobPrefix", NameXml("Name", commonPrefix)),
                BlobRow blob => BlobXml(blob, request.Now, withMetadata, withTags, withCopy),
                _ => throw new InvalidOperationException("Unknown list entry.")
            })),
            new XElement("NextMarker", next)));
    }

    private static (List<object> Items, string Next) Collect(Db db, long containerId, string prefix, string delimiter, string? startFrom,
        ListMarker? marker, bool snapshots, bool uncommitted, int limit)
    {
        var items = new List<object>();
        // Lower bound of the next query. Snapshot "" sorts before every real value, so it includes the name itself.
        var position = marker ?? new ListMarker(string.CompareOrdinal(startFrom, prefix) > 0 ? startFrom! : prefix, "");
        ListMarker? last = null;
        while (true)
        {
            string? group = null;
            var full = false;
            // With a delimiter most rows may belong to one group, so a full page per group would be wasted.
            var page = delimiter.Length == 0 ? limit - items.Count + 1 : Math.Min(limit - items.Count + 1, DelimiterPage);
            var candidates = Candidates(db, containerId, position, snapshots, uncommitted, page);
            foreach (var blob in candidates)
            {
                if (!blob.Name.StartsWith(prefix, StringComparison.Ordinal))
                    return (items, "");
                if (items.Count == limit)
                {
                    full = true;
                    break;
                }

                var end = delimiter.Length == 0 ? -1 : blob.Name.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
                if (end >= 0)
                {
                    group = blob.Name[..(end + delimiter.Length)];
                    items.Add(group);
                    // Skip the rest of the group with one seek instead of reading every blob in it.
                    last = new ListMarker(After(group), "");
                    break;
                }

                items.Add(blob);
                last = new ListMarker(blob.Name, blob.Snapshot);
            }

            if (full)
                return (items, EncodeMarker(last!));
            if (group is null && candidates.Count < page)
                return (items, "");
            position = last!;
        }
    }

    /// <summary>Entries after a position in listing order, with uncommitted blobs merged in when asked for.</summary>
    private static List<BlobRow> Candidates(Db db, long containerId, ListMarker after, bool snapshots, bool uncommitted, int count)
    {
        var rows = db.Query(
            $"""
             SELECT {BlobRow.Columns} FROM blobs WHERE container_id = ?1 AND (name, snapshot) > (?2, ?3) AND (?4 OR snapshot = '~')
             ORDER BY name, snapshot LIMIT ?5
             """, BlobRow.Map, containerId, after.Name, after.Snapshot, snapshots, count);
        if (!uncommitted)
            return rows;

        var staged = db.Query(
            """
            SELECT DISTINCT blob_name FROM blocks WHERE container_id = ?1 AND (blob_name > ?2 OR (blob_name = ?2 AND ?3 < '~'))
              AND NOT EXISTS (SELECT 1 FROM blobs WHERE blobs.container_id = blocks.container_id AND name = blob_name AND snapshot = '~')
            ORDER BY blob_name LIMIT ?4
            """, row => UncommittedBlob(containerId, row.GetString(0)), containerId, after.Name, after.Snapshot, count);
        return rows.Concat(staged).OrderBy(row => row.Name, Utf8Order.Instance).ThenBy(row => row.Snapshot, StringComparer.Ordinal)
            .Take(count).ToList();
    }

    private static BlobRow UncommittedBlob(long containerId, string name) => new(0, containerId, name, Schema.BaseBlob, BlobTypes.Block, 0,
        "", DateTimeOffset.MinValue, DateTimeOffset.MinValue, new BlobHeaders(null, null, null, null, null, null), [], [], new BlobState(), null);

    /// <summary>The smallest text that sorts after every name starting with the group.</summary>
    private static string After(string group) => group + char.ConvertFromUtf32(0x10FFFF);

    private static XElement BlobXml(BlobRow blob, DateTimeOffset now, bool withMetadata, bool withTags, bool withCopy)
    {
        var headers = blob.Headers;
        var uncommitted = blob.Id == 0;
        var element = new XElement("Blob", NameXml("Name", blob.Name));
        if (blob.IsSnapshot)
            element.Add(new XElement("Snapshot", blob.Snapshot));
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
            blob.IsSnapshot ? null : LeaseXml(blob.Lease, now),
            withCopy ? CopyXml(blob.State.Copy) : null,
            new XElement("ServerEncrypted", "true"),
            blob.State.Sealed ? new XElement("Sealed", "true") : null,
            blob.Tags.Count > 0 ? new XElement("TagCount", blob.Tags.Count) : null));
        if (withMetadata)
            element.Add(MetadataXml(blob.Metadata));
        if (withTags && blob.Tags.Count > 0)
            element.Add(BlobTags.ToXml(blob.Tags));
        return element;
    }

    private static IEnumerable<XElement> CopyXml(CopyInfo? copy) => copy is null
        ? []
        :
        [
            new XElement("CopyId", copy.Id), new XElement("CopySource", copy.Source), new XElement("CopyStatus", copy.Status),
            new XElement("CopyProgress", copy.Progress), new XElement("CopyCompletionTime", XmlBody.Rfc1123(copy.Completed))
        ];

    /// <summary>Names may hold characters that XML cannot carry. The protocol then sends them percent-encoded.</summary>
    private static XElement NameXml(string element, string name) => IsXmlText(name)
        ? new XElement(element, name)
        : new XElement(element, new XAttribute("Encoded", "true"), Uri.EscapeDataString(name));

    // A carriage return is legal XML but every parser turns it into a line feed.
    private static bool IsXmlText(string text)
    {
        try
        {
            XmlConvert.VerifyXmlChars(text);
            return !text.Contains('\r', StringComparison.Ordinal);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string EncodeMarker(ListMarker marker) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(marker));

    private static ListMarker? DecodeMarker(string? text)
    {
        if (text is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<ListMarker>(Convert.FromBase64String(text));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw StorageException.InvalidQuery("marker", text);
        }
    }
}
