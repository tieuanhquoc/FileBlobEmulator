using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Get Blob, Get Blob Properties, and content access for copies.</summary>
public sealed partial class BlobProtocol
{
    /// <summary>Answers with a blob that the caller has already decided to show.</summary>
    internal Task ServeAsync(StorageRequest request) => GetBlob(request, new Grant(Anonymous: true));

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
        var (blob, content) = await OpenContentAsync(storage, request, FindForRead, range);
        await using (content.ConfigureAwait(false))
        {
            await content.OpenFirstAsync(request.Aborted);
            var body = await ContentTransfer.AddRangeChecksumAsync(request, range, content);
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
        var blob = CheckIncremental(GetAddressed(db, container.Id, request), request);
        Lease.CheckRead(blob.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        Conditions.FromRequest(request).CheckRead(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
        return (container, blob);
    }

    /// <summary>Opens content that matches the returned row, and stays readable when the blob is changed or deleted.</summary>
    private static Task<(BlobRow Blob, BlobContentStream Content)> OpenContentAsync(
        StorageEngine storage, StorageRequest request, Func<Db, StorageRequest, (ContainerRow Container, BlobRow Blob)> find, ByteRange? range) =>
        storage.OpenContentAsync(db =>
            {
                var row = find(db, request).Blob;
                return row.IsArchived
                    ? throw new StorageException(409, "BlobArchived", "This operation is not permitted on an archived blob.")
                    : (row, row.Length);
            },
            (db, row, start, end) => db.Extents(row.Id, start, end),
            (db, row) => row.ETag.Equals(db.ETagOf(row.Id), StringComparison.Ordinal), range, request.Aborted);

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
        headers["x-ms-resource-type"] = blob.IsDirectory ? "directory" : "file";
        if (blob.Kind is BlobKind.Current)
            WriteLeaseHeaders(headers, blob.Lease, request.Now);
        WriteVersionId(request, blob);
        if (blob.Kind is BlobKind.Current && blob.State.VersionId is not null)
            headers["x-ms-is-current-version"] = "true";
        if (blob.State.LegalHold)
            headers[BlobProtection.HoldHeader] = "true";
        if (blob.State.ImmutableUntil is not null)
            WritePolicyHeaders(headers, blob.State);
        if (blob.Expires is { } expires)
            headers["x-ms-expiry-time"] = XmlBody.Rfc1123(expires);

        ContentTransfer.WriteContentHeaders(request, blob.Headers);
        if (HttpMethods.IsHead(request.Method))
        {
            Set("Content-MD5", blob.Headers.ContentMd5);
            Set("x-ms-access-tier", blob.Tier);
            if (blob.TierInferred)
                headers["x-ms-access-tier-inferred"] = "true";
            if (blob.State.TierChanged is { } changed)
                headers["x-ms-access-tier-change-time"] = XmlBody.Rfc1123(changed);
        }

        if (blob.Tags.Count > 0)
            headers["x-ms-tag-count"] = Text(blob.Tags.Count);
        WriteStateHeaders(headers, blob);

        void Set(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                headers[name] = value;
        }
    }

    /// <summary>Headers that depend on the type of the blob and on how it was made.</summary>
    private static void WriteStateHeaders(IHeaderDictionary headers, BlobRow blob)
    {
        if (blob.Type is BlobTypes.Page)
            headers["x-ms-blob-sequence-number"] = Text(blob.State.SequenceNumber);
        if (blob.Type is BlobTypes.Append)
            headers["x-ms-blob-committed-block-count"] = Text(blob.State.AppendedBlocks);
        if (blob.State.Sealed)
            headers["x-ms-blob-sealed"] = "true";
        if (blob.State.Copy is { } copy)
            ContentTransfer.WriteCopyHeaders(headers, copy);
        if (blob.State.Incremental is { } incremental)
        {
            headers["x-ms-incremental-copy"] = "true";
            headers["x-ms-copy-destination-snapshot"] = incremental.Snapshot;
        }
    }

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
