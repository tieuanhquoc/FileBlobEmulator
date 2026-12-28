using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Page blob operations.</summary>
public sealed partial class BlobProtocol
{
    private const int PageSize = 512;
    private const long MaxPageBlob = 8L * 1024 * 1024 * 1024 * 1024;

    private async Task WritePages(StorageRequest request, Grant grant)
    {
        var range = ByteRange.FromRequest(request) ?? throw StorageException.MissingHeader("x-ms-range");
        if (range.End is not { } last || range.Start % PageSize != 0 || (last + 1) % PageSize != 0)
            throw InvalidPageRange();
        var length = last - range.Start + 1;
        var action = request.Header("x-ms-page-write");
        NewChunk chunk;
        if (string.Equals(action, "clear", StringComparison.OrdinalIgnoreCase))
        {
            RequireEmptyBody(request);
            chunk = new NewChunk(null, 0, [], null);
        }
        else if (string.Equals(action, "update", StringComparison.OrdinalIgnoreCase))
        {
            if (length > MaxPageWrite)
                throw new BodyTooLargeException(MaxPageWrite);
            chunk = await ReceiveBlockAsync(request, grant, MaxPageWrite);
        }
        else
        {
            throw StorageException.InvalidHeader("x-ms-page-write", action);
        }

        var saved = await CommitAsync(chunk, db =>
        {
            if (chunk.Address is not null && chunk.Length != length)
                throw InvalidPageRange();
            var blob = OpenForWrite(db, request).Blob.Require(BlobTypes.Page);
            CheckSequenceNumber(request, blob.State.SequenceNumber);
            if (last >= blob.Length)
                throw InvalidPageRange();
            db.OverwritePages(blob.Id, range.Start, length, chunk.Address);
            return db.SaveBlob(Touch(blob, request));
        });
        WriteCreated(request, saved);
        if (chunk.Address is not null)
            WriteChecksums(request, chunk);
    }

    private async Task GetPageRanges(StorageRequest request, Grant grant)
    {
        if (request.Header("x-ms-previous-snapshot-url") is not null)
            throw StorageException.NotImplemented("The x-ms-previous-snapshot-url header");
        var range = ByteRange.FromRequest(request);
        var previous = request.MomentQuery("prevsnapshot");
        var limit = MaxResults(request);
        var marker = request.LongQuery("marker") ?? 0;
        var (blob, ranges) = await storage.Database.ReadAsync(db =>
        {
            var (container, row) = FindForRead(db, request);
            row.Require(BlobTypes.Page);
            if (row.Length == 0)
                return (row, []);
            var (offset, length) = range?.Within(row.Length) ?? (0, row.Length);
            var end = offset + length;
            offset = Math.Max(offset, marker);
            var current = db.Extents(row.Id, offset, end);
            var older = previous is null ? [] : db.Extents(PreviousSnapshot(db, container.Id, row, previous).Id, offset, end);
            return (row, PageRanges.Changed(current, older, offset, end));
        });

        WriteVersionHeaders(request.Http.Response, blob.ETag, blob.LastModified);
        request.Http.Response.Headers["x-ms-blob-content-length"] = Text(blob.Length);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("PageList",
            ranges.Take(limit).Select(item => new XElement(item.Cleared ? "ClearRange" : "PageRange",
                new XElement("Start", item.Start), new XElement("End", item.End - 1))),
            new XElement("NextMarker", ranges.Count > limit ? Text(ranges[limit].Start) : "")));
    }

    private static BlobRow PreviousSnapshot(Db db, long containerId, BlobRow blob, string snapshot)
    {
        var older = db.FindBlob(containerId, blob.Name, snapshot) ??
                    throw new StorageException(409, "PreviousSnapshotNotFound", "The previous snapshot is not found.");
        return string.CompareOrdinal(older.Snapshot, blob.Snapshot) < 0
            ? older
            : throw new StorageException(400, "PreviousSnapshotCannotBeNewer", "The prevsnapshot query parameter value cannot be newer than snapshot query parameter value.");
    }

    private static void CheckSequenceNumber(StorageRequest request, long current)
    {
        if ((request.LongHeader("x-ms-if-sequence-number-le") is { } most && current > most) ||
            (request.LongHeader("x-ms-if-sequence-number-lt") is { } below && current >= below) ||
            (request.LongHeader("x-ms-if-sequence-number-eq") is { } equal && current != equal))
            throw new StorageException(412, "SequenceNumberConditionNotMet", "The sequence number condition specified was not met.");
    }

    private static long? PageBlobLength(StorageRequest request)
    {
        var length = request.LongHeader("x-ms-blob-content-length");
        return length is { } value && (value is < 0 or > MaxPageBlob || value % PageSize != 0)
            ? throw StorageException.InvalidHeader("x-ms-blob-content-length", Text(value))
            : length;
    }

    private static long? SequenceNumber(StorageRequest request)
    {
        var number = request.LongHeader("x-ms-blob-sequence-number");
        return number is < 0 ? throw StorageException.InvalidHeader("x-ms-blob-sequence-number", Text(number.Value)) : number;
    }

    private static StorageException InvalidPageRange() => new(416, "InvalidPageRange", "The page range specified is invalid.");
}

/// <summary>A range of pages, end exclusive.</summary>
internal sealed record PageRange(long Start, long End, bool Cleared);

internal static class PageRanges
{
    /// <summary>
    /// Compares two states of a page blob. Chunks never change, so a page is unchanged exactly when it still points to
    /// the same place in the same chunk. Without an older state every written page counts as changed.
    /// </summary>
    public static List<PageRange> Changed(List<Extent> current, List<Extent> older, long start, long end)
    {
        var borders = new SortedSet<long> { start, end };
        foreach (var extent in current.Concat(older))
        {
            borders.Add(Math.Clamp(extent.Offset, start, end));
            borders.Add(Math.Clamp(extent.End, start, end));
        }

        var ranges = new List<PageRange>();
        var (now, before) = (0, 0);
        var from = start;
        foreach (var to in borders.Skip(1))
        {
            var newer = Source(current, ref now, from);
            var old = Source(older, ref before, from);
            if (newer != old)
            {
                var cleared = newer is null;
                if (ranges.Count > 0 && ranges[^1].End == from && ranges[^1].Cleared == cleared)
                    ranges[^1] = ranges[^1] with { End = to };
                else
                    ranges.Add(new PageRange(from, to, cleared));
            }

            from = to;
        }

        return ranges;
    }

    private static (string Chunk, long Shift)? Source(List<Extent> extents, ref int index, long position)
    {
        while (index < extents.Count && extents[index].End <= position)
            index++;
        return index < extents.Count && extents[index].Offset <= position
            ? (extents[index].ChunkId, extents[index].ChunkOffset - extents[index].Offset)
            : null;
    }
}
