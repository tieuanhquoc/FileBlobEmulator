using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Copies within this server. Whole blobs share their chunks, ranges are written to a new one.</summary>
public sealed partial class BlobProtocol
{
    private const string IncrementalComponent = "incrementalcopy";

    private static readonly Dictionary<ServiceKind, Operation> CopySources = new() { [ServiceKind.Blob] = BlobOperations.GetBlob };
    private static readonly Dictionary<ServiceKind, Operation> TaggedCopySources = new()
        { [ServiceKind.Blob] = BlobOperations.GetBlob with { AlsoNeeds = BlobOperations.GetTags.ServiceSas } };
    private static readonly Dictionary<ServiceKind, Operation> SnapshotSources = new() { [ServiceKind.Blob] = BlobOperations.CopySnapshot };

    private async Task CopyBlob(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var copyTags = CopiesTags(request);
        var source = await OpenSourceAsync(request, grant, copyTags ? TaggedCopySources : CopySources);
        var requested = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromStorageHeaders(request));
        var synchronous = IsTrue(request, "x-ms-requires-sync");
        var retention = await RetentionAsync(request);
        var verified = await VerifySourceAsync(request, source);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var from = FindSource(db, request, source);
            if (verified is not null && !verified.Equals(from.ETag, StringComparison.Ordinal))
                throw new StorageException(412, "SourceConditionNotMet", "The source was changed while its checksum was calculated.");
            // An asynchronous copy to an online tier is how an archived blob is brought back.
            if (from.IsArchived && (synchronous || requested.State.Tier is null))
                throw new StorageException(409, "BlobArchived", "This operation is not permitted on an archived blob.");
            var copy = Copied(source, from, request.Now);
            return SaveCopy(db, OpenForCreate(db, request, grant, retention), request, from, requested with
            {
                Type = from.Type,
                Headers = from.Headers,
                Metadata = requested.Metadata.Count > 0 ? requested.Metadata : from.Metadata,
                Tags = copyTags ? from.Tags : requested.Tags,
                State = requested.State with
                {
                    SequenceNumber = from.State.SequenceNumber, AppendedBlocks = from.State.AppendedBlocks,
                    Sealed = IsTrue(request, "x-ms-seal-blob"), Copy = copy
                }
            });
        });
        WriteCopied(request, saved);
    }

    /// <summary>
    /// Copies a snapshot of a page blob and keeps it as a snapshot of the destination. Unchanged pages share their
    /// content with the copies before, because all of them refer to the chunks of the source.
    /// </summary>
    private async Task CopyIncremental(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var source = await OpenSourceAsync(request, grant, SnapshotSources);
        var moment = SnapshotOf(source) ??
                     throw new StorageException(409, "IncrementalCopySourceMustBeSnapshot", "The source of an incremental copy has to be a snapshot.");
        var retention = await RetentionAsync(request);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var from = FindSource(db, request, source).Require(BlobTypes.Page);
            // The slash in front keeps a store apart from a container of the same name in the main store.
            var origin = $"{(source.Store.IsMain ? "" : "/")}{source.Key.Stored}/{from.Name}";
            var target = OpenForCreate(db, request, grant, retention);
            if (target.Existing is { } existing)
                CheckNextIncrement(existing, origin, moment);
            var row = SaveCopy(db, target, request, from, new NewBlob(BlobTypes.Page, from.Length, from.Headers, from.Metadata, [], new BlobState
            {
                SequenceNumber = from.State.SequenceNumber, Copy = Copied(source, from, request.Now),
                Incremental = new IncrementalCopy(origin, moment, NewSnapshotTime())
            }));
            AddSnapshot(db, row, row.State.Incremental!.Snapshot);
            return row;
        });
        WriteCopied(request, saved);
    }

    private static void CheckNextIncrement(BlobRow existing, string origin, string snapshot)
    {
        if (existing.State.Incremental is not { } last || !last.Source.Equals(origin, StringComparison.Ordinal))
            throw new StorageException(409, "IncrementalCopyBlobMismatch", "The destination was not made by incremental copies of the same source blob.");
        if (string.CompareOrdinal(snapshot, last.SourceSnapshot) <= 0)
            throw new StorageException(409, "IncrementalCopyOfEarlierSnapshotNotAllowed", "This snapshot or a newer one was already copied.");
    }

    /// <summary>
    /// The destination of incremental copies has to stay what the last copy made it. Its properties can be read, it can
    /// be deleted, and content is read from its snapshots.
    /// </summary>
    private static BlobRow CheckIncremental(BlobRow blob, StorageRequest request)
    {
        if (blob.State.Incremental is null || blob.Kind is not BlobKind.Current)
            return blob;
        var allowed = (request.Method, request.Query("comp")) is ("DELETE" or "HEAD", _) or ("GET", "metadata") or ("PUT", IncrementalComponent);
        return allowed
            ? blob
            : throw new StorageException(409, "OperationNotAllowedOnIncrementalCopyBlob", "The specified operation is not allowed on an incremental copy blob.");
    }

    /// <summary>The new blob gets the tags of the source. Tags in the request would contradict that.</summary>
    private static bool CopiesTags(StorageRequest request)
    {
        const string header = "x-ms-copy-source-tag-option";
        var option = request.Header(header);
        if (!string.Equals(option, "COPY", StringComparison.OrdinalIgnoreCase))
            return false;
        return request.Header("x-ms-tags") is null ? true : throw StorageException.InvalidHeader(header, option);
    }

    /// <summary>
    /// Compares the source with the checksum in the request, for a copy that shares the content instead of reading it.
    /// Returns the ETag of what was compared, or null when the request has no checksum.
    /// </summary>
    private async Task<string?> VerifySourceAsync(StorageRequest request, StorageRequest source)
    {
        if (!ContentTransfer.HasSourceChecksum(request))
            return null;
        var (blob, content) = await OpenSourceContentAsync(storage, request, source, null);
        await using (content.ConfigureAwait(false))
            await ContentTransfer.VerifySourceAsync(request, content);
        return blob.ETag;
    }

    private static CopyInfo Copied(StorageRequest source, BlobRow from, DateTimeOffset now) =>
        new(Guid.NewGuid().ToString(), source.UrlWithoutToken(), "success", $"{from.Length}/{from.Length}", now);

    private static void WriteCopied(StorageRequest request, BlobRow saved)
    {
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        WriteVersionId(request, saved);
        request.Http.Response.StatusCode = 202;
        request.Http.Response.Headers["x-ms-copy-id"] = saved.State.Copy!.Id;
        request.Http.Response.Headers["x-ms-copy-status"] = saved.State.Copy.Status;
    }

    private async Task PutBlobFromUrl(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var copyTags = CopiesTags(request);
        var source = await OpenSourceAsync(request, grant, copyTags ? TaggedCopySources : CopySources);
        var requested = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromStorageHeaders(request));
        var copyHeaders = !string.Equals(request.Header("x-ms-copy-source-blob-properties"), "false", StringComparison.OrdinalIgnoreCase);
        // The checksum has to be known before the reply, and gaps of a page blob become real content of a block blob.
        var (from, chunk) = await CopyContentAsync(request, ContentKind.Whole, source, null, MaxPutBlob);
        var headers = requested.Headers;
        if (copyHeaders)
        {
            headers = new BlobHeaders(
                headers.ContentType ?? from.Headers.ContentType, headers.ContentEncoding ?? from.Headers.ContentEncoding,
                headers.ContentLanguage ?? from.Headers.ContentLanguage, headers.ContentDisposition ?? from.Headers.ContentDisposition,
                headers.CacheControl ?? from.Headers.CacheControl, null);
        }

        var blob = requested with
        {
            Length = chunk.Length, Headers = headers with { ContentMd5 = Convert.ToBase64String(chunk.Md5) },
            Tags = copyTags ? from.Tags : requested.Tags
        };
        var retention = await RetentionAsync(request);
        var saved = await CommitAsync(chunk, db => SaveNew(db, OpenForCreate(db, request, grant, retention), request, blob, WholeChunk(chunk)));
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
        if (target.RowId == from.Id)
        {
            // Copying a blob onto itself only changes its properties.
            db.DeleteBlocks(target.Container.Id, target.Name);
            return db.SaveBlob(NewVersion(target, request, blob));
        }

        var row = SaveNew(db, target, request, blob, []);
        // Without content there is at most the mark of a directory, which belongs to the place where the directory is.
        if (from.Length > 0)
            db.CopyExtents(from.Id, row.Id);
        return row;
    }

    private static async Task<StorageRequest> OpenSourceAsync(StorageRequest request, Grant grant, IReadOnlyDictionary<ServiceKind, Operation> sources)
    {
        var url = request.Header("x-ms-copy-source") ?? throw StorageException.MissingHeader("x-ms-copy-source");
        var source = await request.Http.RequestServices.GetRequiredService<StorageDispatcher>()
            .AuthorizeSourceAsync(request, grant, url, sources);
        return source.Resource is null ? throw StorageException.InvalidHeader("x-ms-copy-source", url) : source;
    }

    /// <summary>The blob that a request copies from. Files can be copied from blobs too.</summary>
    internal static BlobRow FindSource(Db db, StorageRequest request, StorageRequest source)
    {
        try
        {
            var container = db.GetContainer(source.Key);
            var blob = CheckIncremental(GetAddressed(db, container.Id, source), source);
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
        return (await CopyContentAsync(request, ContentKind.Part, await OpenSourceAsync(request, grant, CopySources), range, maxLength)).Chunk;
    }

    private async Task<(BlobRow From, NewChunk Chunk)> CopyContentAsync(
        StorageRequest request, ContentKind kind, StorageRequest source, ByteRange? range, long maxLength)
    {
        var (from, content) = await OpenSourceContentAsync(storage, request, source, range);
        return (from, await storage.StoreCopyAsync(request, kind, content, maxLength));
    }

    /// <summary>Opens the content of a blob that a request copies from.</summary>
    internal static Task<(BlobRow Blob, BlobContentStream Content)> OpenSourceContentAsync(
        StorageEngine storage, StorageRequest request, StorageRequest source, ByteRange? range) =>
        OpenContentAsync(storage, request, (db, _) =>
        {
            var row = FindSource(db, request, source);
            return (db.GetContainer(source.Key), row);
        }, range);
}
