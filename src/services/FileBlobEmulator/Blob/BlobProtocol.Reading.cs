using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Get Blob, Get Blob Properties, and content access for copies.</summary>
public sealed partial class BlobProtocol
{
    // Range checksums are limited by the protocol, which also bounds the memory they need.
    private const long MaxChecksumRange = 4L * 1024 * 1024;

    private async Task GetBlob(StorageRequest request, Grant grant)
    {
        if (HttpMethods.IsHead(request.Method) || request.HasQuery("comp"))
        {
            var row = await storage.Database.ReadAsync(db => FindForRead(db, request).Blob);
            WriteBlobHeaders(request, row);
            request.Http.Response.ContentLength = HttpMethods.IsHead(request.Method) ? row.Length : 0;
            return;
        }

        var range = ByteRange.FromRequest(request);
        var (blob, content) = await OpenContentAsync(request, FindForRead, range);
        await using (content.ConfigureAwait(false))
        {
            await content.OpenFirstAsync(request.Aborted);
            var body = await AddRangeChecksumAsync(request, range, content);
            WriteBlobHeaders(request, blob);
            var response = request.Http.Response;
            if (range is not null)
            {
                response.StatusCode = 206;
                response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture,
                    $"bytes {range.Value.Start}-{range.Value.Start + content.Length - 1}/{blob.Length}");
                // Content-MD5 describes the body that is sent, so the one of the whole blob moves to its own header.
                if (blob.Headers.ContentMd5 is { } md5)
                    response.Headers["x-ms-blob-content-md5"] = md5;
            }
            else if (blob.Headers.ContentMd5 is { } md5)
            {
                response.Headers.ContentMD5 = md5;
            }

            response.ContentLength = content.Length;
            await body.CopyToAsync(response.Body, request.Aborted);
        }
    }

    /// <summary>Finds a blob or snapshot and applies the lease and precondition headers of a read.</summary>
    private static (ContainerRow Container, BlobRow Blob) FindForRead(Db db, StorageRequest request)
    {
        var container = db.GetContainer(ContainerOf(request));
        var blob = db.GetBlob(container.Id, BlobOf(request), SnapshotOf(request));
        Lease.CheckRead(blob.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        Conditions.FromRequest(request).CheckRead(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
        return (container, blob);
    }

    /// <summary>
    /// Opens content that matches the returned row. The chunks are pinned first and the row is checked again after that:
    /// if it is unchanged, any later delete sees the pin.
    /// </summary>
    private async Task<(BlobRow Blob, BlobContentStream Content)> OpenContentAsync(
        StorageRequest request, Func<Db, StorageRequest, (ContainerRow Container, BlobRow Blob)> find, ByteRange? range)
    {
        while (true)
        {
            request.Aborted.ThrowIfCancellationRequested();
            var (blob, offset, length, extents) = await storage.Database.ReadAsync(db =>
            {
                var row = find(db, request).Blob;
                if (row.IsArchived)
                    throw new StorageException(409, "BlobArchived", "This operation is not permitted on an archived blob.");
                var (start, count) = range?.Within(row.Length) ?? (0, row.Length);
                return (row, start, count, db.Extents(row.Id, start, start + count));
            });
            var pin = storage.Chunks.Pin(extents.Select(extent => extent.ChunkId).Distinct(StringComparer.Ordinal).ToList());
            var isCurrent = false;
            try
            {
                isCurrent = blob.ETag.Equals(await storage.Database.ReadAsync(db => db.ETagOf(blob.Id)), StringComparison.Ordinal);
            }
            finally
            {
                if (!isCurrent)
                    pin.Dispose();
            }

            if (isCurrent)
                return (blob, new BlobContentStream(storage.Chunks, extents, offset, length, pin));
        }
    }

    private static async Task<Stream> AddRangeChecksumAsync(StorageRequest request, ByteRange? range, BlobContentStream content)
    {
        var md5 = IsTrue(request, "x-ms-range-get-content-md5");
        var crc64 = IsTrue(request, "x-ms-range-get-content-crc64");
        if (!md5 && !crc64)
            return content;
        if (range is null || content.Length > MaxChecksumRange)
            throw StorageException.InvalidHeader(md5 ? "x-ms-range-get-content-md5" : "x-ms-range-get-content-crc64", "true");

        var buffer = new MemoryStream((int)content.Length);
        await content.CopyToAsync(buffer, request.Aborted);
        using var digest = new BodyDigest(crc64);
        digest.Append(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        if (md5)
            request.Http.Response.Headers.ContentMD5 = Convert.ToBase64String(digest.Md5());
        if (crc64)
            request.Http.Response.Headers[BodyChecksums.Crc64Header] = Convert.ToBase64String(digest.Crc64()!);
        buffer.Position = 0;
        return buffer;
    }

    private static void WriteBlobHeaders(StorageRequest request, BlobRow blob)
    {
        var response = request.Http.Response;
        var headers = response.Headers;
        WriteVersionHeaders(response, blob.ETag, blob.LastModified);
        WriteMetadataHeaders(headers, blob.Metadata);
        headers.AcceptRanges = "bytes";
        headers["x-ms-creation-time"] = XmlBody.Rfc1123(blob.Created);
        headers["x-ms-blob-type"] = blob.Type;
        headers["x-ms-server-encrypted"] = "true";
        if (!blob.IsSnapshot)
            WriteLeaseHeaders(headers, blob.Lease, request.Now);

        var stored = blob.Headers;
        // Only a signed URL may override headers. Otherwise any link to a public blob could change how it is shown.
        string? Override(string name) => request.HasQuery("sig") ? request.Query(name) : null;
        response.ContentType = Override("rsct") ?? stored.ContentType ?? "application/octet-stream";
        Set("Content-Encoding", Override("rsce") ?? stored.ContentEncoding);
        Set("Content-Language", Override("rscl") ?? stored.ContentLanguage);
        Set("Content-Disposition", Override("rscd") ?? stored.ContentDisposition);
        Set("Cache-Control", Override("rscc") ?? stored.CacheControl);
        if (HttpMethods.IsHead(request.Method))
        {
            Set("Content-MD5", stored.ContentMd5);
            Set("x-ms-access-tier", blob.Tier);
            if (blob.TierInferred)
                headers["x-ms-access-tier-inferred"] = "true";
            if (blob.State.TierChanged is { } changed)
                headers["x-ms-access-tier-change-time"] = XmlBody.Rfc1123(changed);
        }

        if (blob.Type is BlobTypes.Page)
            headers["x-ms-blob-sequence-number"] = Text(blob.State.SequenceNumber);
        if (blob.Type is BlobTypes.Append)
            headers["x-ms-blob-committed-block-count"] = Text(blob.State.AppendedBlocks);
        if (blob.State.Sealed)
            headers["x-ms-blob-sealed"] = "true";
        if (blob.Tags.Count > 0)
            headers["x-ms-tag-count"] = Text(blob.Tags.Count);
        if (blob.State.Copy is { } copy)
        {
            headers["x-ms-copy-id"] = copy.Id;
            headers["x-ms-copy-source"] = copy.Source;
            headers["x-ms-copy-status"] = copy.Status;
            headers["x-ms-copy-progress"] = copy.Progress;
            headers["x-ms-copy-completion-time"] = XmlBody.Rfc1123(copy.Completed);
        }

        void Set(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                headers[name] = value;
        }
    }

    private static bool IsTrue(StorageRequest request, string name) =>
        string.Equals(request.Header(name), "true", StringComparison.OrdinalIgnoreCase);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task GetBlockList(StorageRequest request, Grant grant)
    {
        var type = request.Query("blocklisttype") ?? "committed";
        if (type is not ("committed" or "uncommitted" or "all"))
            throw StorageException.InvalidQuery("blocklisttype", type);
        var (blob, committed, staged) = await storage.Database.ReadAsync(db =>
        {
            var container = db.GetContainer(ContainerOf(request));
            var name = BlobOf(request);
            var snapshot = SnapshotOf(request);
            var row = db.FindBlob(container.Id, name, snapshot)?.Require(BlobTypes.Block);
            var uncommitted = snapshot is null ? db.Blocks(container.Id, name) : [];
            if (row is null && uncommitted.Count == 0)
                throw new StorageException(404, "BlobNotFound", "The specified blob does not exist.");
            Lease.CheckRead(row?.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
            Conditions.FromRequest(request).CheckWrite(row?.ETag, row?.LastModified ?? default, MatchTags(container.Name, row?.Tags ?? []));
            return (row, row is null ? [] : db.Extents(row.Id).Where(extent => extent.BlockId is not null).ToList(), uncommitted);
        });

        if (blob is not null)
        {
            WriteVersionHeaders(request.Http.Response, blob.ETag, blob.LastModified);
            request.Http.Response.Headers["x-ms-blob-content-length"] = Text(blob.Length);
        }

        await XmlBody.WriteAsync(request.Http, 200, new XElement("BlockList",
            type is "uncommitted" ? null : new XElement("CommittedBlocks", committed.Select(block => BlockXml(block.BlockId!, block.Length))),
            type is "committed" ? null : new XElement("UncommittedBlocks", staged.Select(block => BlockXml(block.Id, block.Length)))));

        static XElement BlockXml(string id, long size) => new("Block", new XElement("Name", id), new XElement("Size", size));
    }
}
