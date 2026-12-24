using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>Copies within this server. Whole blobs share their chunks, ranges are written to a new one.</summary>
public sealed partial class BlobProtocol
{
    private async Task CopyBlob(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var source = await OpenSourceAsync(request, grant);
        var requested = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromStorageHeaders(request));
        var copyTags = string.Equals(request.Header("x-ms-copy-source-tag-option"), "COPY", StringComparison.OrdinalIgnoreCase);
        var synchronous = IsTrue(request, "x-ms-requires-sync");
        var saved = await storage.Database.WriteAsync(db =>
        {
            var from = FindSource(db, request, source);
            // An asynchronous copy to an online tier is how an archived blob is brought back.
            if (from.IsArchived && (synchronous || requested.State.Tier is null))
                throw new StorageException(409, "BlobArchived", "This operation is not permitted on an archived blob.");
            var copy = new CopyInfo(Guid.NewGuid().ToString(), WithoutToken(source), "success", $"{from.Length}/{from.Length}", request.Now);
            return SaveCopy(db, OpenForCreate(db, request, grant), request, from, requested with
            {
                Type = from.Type,
                Headers = from.Headers,
                Metadata = requested.Metadata.Count > 0 ? requested.Metadata : from.Metadata,
                Tags = copyTags ? from.Tags : requested.Tags,
                State = new BlobState
                {
                    Tier = requested.State.Tier, SequenceNumber = from.State.SequenceNumber, AppendedBlocks = from.State.AppendedBlocks,
                    Sealed = IsTrue(request, "x-ms-seal-blob"), Copy = copy
                }
            });
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.StatusCode = 202;
        request.Http.Response.Headers["x-ms-copy-id"] = saved.State.Copy!.Id;
        request.Http.Response.Headers["x-ms-copy-status"] = saved.State.Copy.Status;
    }

    private async Task PutBlobFromUrl(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var source = await OpenSourceAsync(request, grant);
        var requested = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromStorageHeaders(request));
        var copyHeaders = !string.Equals(request.Header("x-ms-copy-source-blob-properties"), "false", StringComparison.OrdinalIgnoreCase);
        // The checksum has to be known before the reply, and gaps of a page blob become real content of a block blob.
        var (from, chunk) = await CopyContentAsync(request, source, null, MaxPutBlob);
        var headers = requested.Headers;
        if (copyHeaders)
        {
            headers = new BlobHeaders(
                headers.ContentType ?? from.Headers.ContentType, headers.ContentEncoding ?? from.Headers.ContentEncoding,
                headers.ContentLanguage ?? from.Headers.ContentLanguage, headers.ContentDisposition ?? from.Headers.ContentDisposition,
                headers.CacheControl ?? from.Headers.CacheControl, null);
        }

        var blob = requested with { Length = chunk.Length, Headers = headers with { ContentMd5 = Convert.ToBase64String(chunk.Md5) } };
        var saved = await CommitAsync(chunk, db => SaveNew(db, OpenForCreate(db, request, grant), request, blob, WholeChunk(chunk)));
        WriteCreated(request, saved);
        WriteChecksums(request, chunk);
    }

    private async Task AbortCopy(StorageRequest request, Grant grant)
    {
        await storage.Database.ReadAsync(db => FindForRead(db, request));
        // Copies finish within the request that starts them.
        throw new StorageException(409, "NoPendingCopyOperation", "There is currently no pending copy operation.");
    }

    private BlobRow SaveCopy(WriteDb db, Target target, StorageRequest request, BlobRow from, NewBlob blob)
    {
        blob = blob with { Length = from.Length };
        if (target.Existing?.Id == from.Id)
        {
            // Copying a blob onto itself only changes its properties.
            db.DeleteBlocks(target.Container.Id, target.Name);
            return db.SaveBlob(NewVersion(target, request, blob));
        }

        var row = SaveNew(db, target, request, blob, []);
        db.CopyExtents(from.Id, row.Id);
        return row;
    }

    private static async Task<StorageRequest> OpenSourceAsync(StorageRequest request, Grant grant)
    {
        var url = request.Header("x-ms-copy-source") ?? throw StorageException.MissingHeader("x-ms-copy-source");
        var source = await request.Http.RequestServices.GetRequiredService<StorageDispatcher>()
            .AuthorizeSourceAsync(request, grant, url, BlobOperations.GetBlob);
        return source.Resource is null ? throw StorageException.InvalidHeader("x-ms-copy-source", url) : source;
    }

    private static BlobRow FindSource(Db db, StorageRequest request, StorageRequest source)
    {
        try
        {
            var container = db.GetContainer(ContainerOf(source));
            var blob = db.GetBlob(container.Id, BlobOf(source), SnapshotOf(source));
            Lease.CheckRead(blob.Lease, request.Header("x-ms-source-lease-id"), "Blob", request.Now);
            Conditions.FromSource(request).CheckWrite(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
            return blob;
        }
        catch (StorageException ex) when (ex.Code is "ConditionNotMet")
        {
            throw new StorageException(412, "SourceConditionNotMet", "The source condition specified using HTTP conditional header(s) is not met.");
        }
        catch (StorageException ex) when (ex.Status == 404)
        {
            throw new StorageException(404, "CannotVerifyCopySource", "The specified resource does not exist.");
        }
    }

    private async Task<NewChunk> ReceiveFromUrlAsync(StorageRequest request, Grant grant, long maxLength)
    {
        RequireEmptyBody(request);
        var range = ByteRange.Parse("x-ms-source-range", request.Header("x-ms-source-range"));
        return (await CopyContentAsync(request, await OpenSourceAsync(request, grant), range, maxLength)).Chunk;
    }

    private async Task<(BlobRow From, NewChunk Chunk)> CopyContentAsync(StorageRequest request, StorageRequest source, ByteRange? range, long maxLength)
    {
        const string crc64Header = "x-ms-source-content-crc64";
        var (from, content) = await OpenContentAsync(request, (db, _) =>
        {
            var row = FindSource(db, request, source);
            return (db.GetContainer(ContainerOf(source)), row);
        }, range);
        await using (content.ConfigureAwait(false))
        {
            var chunk = await storage.Chunks.WriteAsync(content, maxLength, request.Header(crc64Header) is not null, request.Aborted);
            try
            {
                BodyChecksums.Verify(request, chunk.Md5, chunk.Crc64, crc64Header, "x-ms-source-content-md5");
                return (from, chunk);
            }
            catch
            {
                await storage.Chunks.DiscardAsync(chunk);
                throw;
            }
        }
    }

    // Every reader of the copy sees its source URL, so the signature of a SAS must not be kept.
    private static string WithoutToken(StorageRequest source) =>
        source.Endpoint + source.RawPath[(source.IsHostStyle ? 0 : source.RawPath.IndexOf('/', 1))..] +
        (SnapshotOf(source) is { } snapshot ? "?snapshot=" + Uri.EscapeDataString(snapshot) : "");
}
