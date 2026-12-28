using FileBlobEmulator.Blob;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Http;

/// <summary>What a request sends of the blob or file it is addressed to.</summary>
internal enum ContentKind
{
    /// <summary>A block, a page or another piece. More of them can follow, also when this one happens to be everything.</summary>
    Part,

    /// <summary>All of it, which makes one object that can be used without this server.</summary>
    Whole
}

/// <summary>
/// Moves content between requests and the store in the one order that cannot lose it. Every service with content uses
/// these methods.
/// </summary>
internal static class ContentTransfer
{
    /// <summary>Stores the request body and checks it against the checksums the client sent.</summary>
    public static async Task<NewChunk> ReceiveAsync(
        this StorageEngine storage, StorageRequest request, ContentKind kind, long maxLength, params string[] md5Headers)
    {
        var declared = request.Http.Request.ContentLength;
        if (declared > maxLength)
            throw new BodyTooLargeException(maxLength);
        var withCrc64 = request.Header(BodyChecksums.Crc64Header) is not null;
        var chunk = await storage.Chunks.WriteAsync(OwnerOf(request, kind), request.Http.Request.Body,maxLength, withCrc64, request.Aborted);
        try
        {
            if (declared is not null && declared != chunk.Length)
                throw new StorageException(400, "IncompleteBody", "The body is shorter than the Content-Length header.");
            BodyChecksums.Verify(request, chunk.Md5, chunk.Crc64, BodyChecksums.Crc64Header, md5Headers);
            return chunk;
        }
        catch
        {
            await storage.Chunks.DiscardAsync(chunk);
            throw;
        }
    }

    /// <summary>
    /// Runs a metadata change that refers to a freshly written chunk. The chunk is removed again when the change fails
    /// or does not use it.
    /// </summary>
    public static async Task<T> CommitAsync<T>(this StorageEngine storage, NewChunk chunk, Func<WriteDb, T> change)
    {
        try
        {
            return await storage.Database.WriteAsync(db =>
            {
                db.RegisterChunk(chunk);
                var result = change(db);
                if (chunk.Address is not null)
                    db.ReleaseChunks([chunk.Address.Id]);
                return result;
            });
        }
        catch (CommitUnknownException)
        {
            // The database may refer to the chunk, so it has to stay.
            throw;
        }
        catch
        {
            await storage.Chunks.DiscardAsync(chunk);
            throw;
        }
    }

    private static ContentOwner OwnerOf(StorageRequest request, ContentKind kind) =>
        new(request.Service == ServiceKind.File, request.Resource ?? "", request.Item ?? "", kind == ContentKind.Whole);

    private const string SourceCrc64Header = "x-ms-source-content-crc64";
    private const string SourceMd5Header = "x-ms-source-content-md5";

    public static bool HasSourceChecksum(StorageRequest request) =>
        request.Header(SourceMd5Header) is not null || request.Header(SourceCrc64Header) is not null;

    /// <summary>Checks content that is copied without being read otherwise.</summary>
    public static async Task VerifySourceAsync(StorageRequest request, BlobContentStream content)
    {
        using var digest = new BodyDigest(withCrc64: request.Header(SourceCrc64Header) is not null);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await content.ReadAsync(buffer, request.Aborted)) > 0)
            digest.Append(buffer.AsSpan(0, read));
        BodyChecksums.Verify(request, digest.Md5(), digest.Crc64(), SourceCrc64Header, SourceMd5Header);
    }

    /// <summary>Stores content that is read from another place on this server, and checks it like an upload.</summary>
    public static async Task<NewChunk> StoreCopyAsync(
        this StorageEngine storage, StorageRequest request, ContentKind kind, BlobContentStream content, long maxLength)
    {
        await using (content.ConfigureAwait(false))
        {
            var withCrc64 = request.Header(SourceCrc64Header) is not null;
            var chunk = await storage.Chunks.WriteAsync(OwnerOf(request, kind), content, maxLength, withCrc64, request.Aborted);
            try
            {
                BodyChecksums.Verify(request, chunk.Md5, chunk.Crc64, SourceCrc64Header, SourceMd5Header);
                return chunk;
            }
            catch
            {
                await storage.Chunks.DiscardAsync(chunk);
                throw;
            }
        }
    }

    // Range checksums are limited by the protocol, which also bounds the memory they need.
    private const long MaxChecksumRange = 4L * 1024 * 1024;

    /// <summary>Adds the checksum of a range when the client asks for it. Returns what to send as the body.</summary>
    public static async Task<Stream> AddRangeChecksumAsync(StorageRequest request, ByteRange? range, BlobContentStream content)
    {
        var md5 = ProtocolParts.IsTrue(request, "x-ms-range-get-content-md5");
        var crc64 = ProtocolParts.IsTrue(request, "x-ms-range-get-content-crc64");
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

    /// <summary>Headers that describe content to a browser. A SAS can replace them.</summary>
    public static void WriteContentHeaders(StorageRequest request, BlobHeaders stored)
    {
        var response = request.Http.Response;
        response.ContentType = Override("rsct") ?? stored.ContentType ?? "application/octet-stream";
        Set("Content-Encoding", Override("rsce") ?? stored.ContentEncoding);
        Set("Content-Language", Override("rscl") ?? stored.ContentLanguage);
        Set("Content-Disposition", Override("rscd") ?? stored.ContentDisposition);
        Set("Cache-Control", Override("rscc") ?? stored.CacheControl);

        // Only a signature that covers them may override headers. Otherwise anybody could change how a blob is shown.
        string? Override(string name) => Auth.SasToken.SignsResponseHeaders(request) ? request.Query(name) : null;

        void Set(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                response.Headers[name] = value;
        }
    }

    /// <summary>Headers about the last copy that made this content.</summary>
    public static void WriteCopyHeaders(IHeaderDictionary headers, CopyInfo copy)
    {
        headers["x-ms-copy-id"] = copy.Id;
        headers["x-ms-copy-source"] = copy.Source;
        headers["x-ms-copy-status"] = copy.Status;
        headers["x-ms-copy-progress"] = copy.Progress;
        headers["x-ms-copy-completion-time"] = XmlBody.Rfc1123(copy.Completed);
    }

    /// <summary>
    /// Opens content that matches the returned row.The chunks are pinned first and the row is checked again after that:
    /// if it is unchanged, any later delete sees the pin.
    /// </summary>
    /// <param name="storage">The store.</param>
    /// <param name="find">Finds the row and its length. Runs again when the content changed in the meantime.</param>
    /// <param name="extents">Reads the extents of a row between two offsets.</param>
    /// <param name="isCurrent">The row still has the ETag it was found with. Every change of content gives a new one.</param>
    /// <param name="range">The part to read, null for everything.</param>
    /// <param name="cancellationToken">Ends the search.</param>
    public static async Task<(T Row, BlobContentStream Content)> OpenContentAsync<T>(
        this StorageEngine storage, Func<Db, (T Row, long Length)> find, Func<Db, T, long, long, List<Extent>> extents,
        Func<Db, T, bool> isCurrent, ByteRange? range, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (row, offset, length, parts) = await storage.Database.ReadAsync(db =>
            {
                var (found, size) = find(db);
                var (start, count) = range?.Within(size) ?? (0, size);
                return (found, start, count, extents(db, found, start, start + count));
            });
            var pin = storage.Chunks.Pin(parts.Select(extent => extent.ChunkId).Distinct(StringComparer.Ordinal).ToList());
            var keep = false;
            try
            {
                keep = await storage.Database.ReadAsync(db => isCurrent(db, row));
            }
            finally
            {
                if (!keep)
                    pin.Dispose();
            }

            if (keep)
                return (row, new BlobContentStream(storage.Chunks, parts, offset, length, pin));
        }
    }
}
