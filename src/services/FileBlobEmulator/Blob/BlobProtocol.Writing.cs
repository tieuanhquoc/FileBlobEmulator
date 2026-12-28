using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Creating blobs, and the block operations of block and append blobs.</summary>
public sealed partial class BlobProtocol
{
    private static readonly HashSet<string> BlockTiers = new(StringComparer.Ordinal) { "Hot", "Cool", "Cold", "Archive" };

    private static readonly HashSet<string> PageTiers = new(StringComparer.Ordinal)
        { "P4", "P6", "P10", "P15", "P20", "P30", "P40", "P50", "P60", "P70", "P80" };

    /// <summary>Where a new blob goes, after all checks that decide whether it may.</summary>
    /// <param name="Container">Container of the blob.</param>
    /// <param name="Name">Name of the blob.</param>
    /// <param name="Existing">The blob that is replaced. It may already be stored as a version or a deleted snapshot.</param>
    /// <param name="Lease">Stays with the name when the blob is replaced.</param>
    /// <param name="RowId">The row to use again, 0 for a new one.</param>
    /// <param name="VersionId">Set when the new blob is a version.</param>
    private sealed record Target(ContainerRow Container, string Name, BlobRow? Existing, Lease? Lease, long RowId, string? VersionId);

    private static Target OpenForCreate(WriteDb db, StorageRequest request, Grant grant, BlobRetention retention) =>
        OpenForCreate(db, request, grant, retention, db.GetContainer(ContainerOf(request)), BlobOf(request));

    private static Target OpenForCreate(
        WriteDb db, StorageRequest request, Grant grant, BlobRetention retention, ContainerRow container, string name)
    {
        var existing = db.FindLiving(container.Id, name, request.Now);
        var conditions = Conditions.FromRequest(request);
        if (existing is not null && conditions.RequiresAbsence)
            throw new StorageException(409, "BlobAlreadyExists", "The specified blob already exists.");
        if (existing is not null && grant.CreateOnly)
            throw RequestAuthenticator.PermissionMismatch();
        if (existing?.State.Directory == true)
            throw PathConflict();
        if (existing is not null)
            CheckIncremental(existing, request);
        var lease = Lease.CheckWrite(existing?.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        conditions.CheckWrite(existing?.ETag, existing?.LastModified ?? default, MatchTags(container.Name, existing?.Tags ?? []));
        var rowId = existing?.Id ?? 0;
        if (existing is null)
            retention.ReplaceDeleted(db, container.Id, name);
        else if (retention.Replace(db, existing))
            rowId = 0;
        return new Target(container, name, existing, lease, rowId, retention.NewVersionId());
    }

    /// <summary>Creates the blob, or replaces the existing one and its content.</summary>
    private BlobRow SaveNew(WriteDb db, Target target, StorageRequest request, NewBlob blob, IReadOnlyList<Extent> content)
    {
        // Uncommitted blocks belong to the version that is being replaced.
        db.DeleteBlocks(target.Container.Id, target.Name);
        var row = db.SaveBlob(NewVersion(target, request, blob));
        SetContent(db, target, row, content);
        return row;
    }

    private static void SetContent(WriteDb db, Target target, BlobRow row, IReadOnlyList<Extent> content)
    {
        if (target.RowId != 0)
        {
            db.ReplaceExtents(row.Id, content);
            return;
        }

        // Asking for old content of a row that was just created would only cost a round trip.
        foreach (var extent in content)
            db.AddExtent(row.Id, extent);
    }

    private static IReadOnlyList<Extent> WholeChunk(NewChunk chunk) => chunk.Address is null ? [] : [new Extent(0, chunk.Length, chunk.Address, 0, null)];

    private sealed record NewBlob(
        string Type, long Length, BlobHeaders Headers, Dictionary<string, string> Metadata, Dictionary<string, string> Tags, BlobState State)
    {
        public static NewBlob FromRequest(StorageRequest request, string type, BlobHeaders headers) => new(
            type, 0, headers, request.Metadata(), BlobTags.FromHeader(request.Header("x-ms-tags")),
            new BlobState { Tier = TierHeader(request, type) }.WithProtection(request));
    }

    private async Task PutBlockBlob(StorageRequest request, Grant grant)
    {
        var template = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromUpload(request));
        var chunk = await ReceiveAsync(request, ContentKind.Whole, MaxPutBlob,BodyChecksums.Md5Header, "x-ms-blob-content-md5");
        var md5 = Convert.ToBase64String(chunk.Md5);
        var blob = template with { Length = chunk.Length, Headers = template.Headers with { ContentMd5 = md5 } };
        var retention = await RetentionAsync(request);
        var saved = await CommitAsync(chunk, db => SaveNew(db, OpenForCreate(db, request, grant, retention), request, blob, WholeChunk(chunk)));
        WriteCreated(request, saved);
        WriteChecksums(request, chunk);
    }

    private async Task CreateAppendBlob(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        await CreateEmptyAsync(request, grant, NewBlob.FromRequest(request, BlobTypes.Append, BlobHeaders.FromUpload(request)));
    }

    private async Task CreatePageBlob(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var length = PageBlobLength(request) ?? throw StorageException.MissingHeader("x-ms-blob-content-length");
        var template = NewBlob.FromRequest(request, BlobTypes.Page, BlobHeaders.FromUpload(request));
        await CreateEmptyAsync(request, grant, template with
        {
            Length = length, State = template.State with { SequenceNumber = SequenceNumber(request) ?? 0 }
        });
    }

    private async Task CreateEmptyAsync(StorageRequest request, Grant grant, NewBlob template)
    {
        var retention = await RetentionAsync(request);
        WriteCreated(request, await storage.Database.WriteAsync(db =>
            SaveNew(db, OpenForCreate(db, request, grant, retention), request, template, [])));
    }

    private async Task StageBlock(StorageRequest request, Grant grant)
    {
        var id = request.Query("blockid") ?? throw StorageException.InvalidQuery("blockid", null);
        var decoded = new byte[id.Length];
        if (!Convert.TryFromBase64String(id, decoded, out var idLength) || idLength is 0 or > 64)
            throw StorageException.InvalidQuery("blockid", id);

        var chunk = await ReceiveBlockAsync(request, grant, MaxBlock);
        await CommitAsync(chunk, db =>
        {
            var container = db.GetContainer(ContainerOf(request));
            var name = BlobOf(request);
            var existing = db.FindBlob(container.Id, name)?.Require(BlobTypes.Block);
            Lease.CheckWrite(existing?.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
            if (db.AnyBlockId(container.Id, name) is { } other && other.Length != id.Length)
                throw new StorageException(400, "InvalidBlobOrBlock", "The specified blob or block content is invalid. All block ids of a blob need the same length.");
            if (db.BlockCount(container.Id, name) >= MaxStagedBlocks)
                throw new StorageException(409, "BlockCountExceedsLimit", "The uncommitted block count cannot exceed the maximum limit of 100,000 blocks.");
            db.StageBlock(container.Id, name, new StagedBlock(id, chunk.Length, chunk.Address!), storage.NextTick(), request.Now);
            return true;
        });
        request.Http.Response.StatusCode = 201;
        WriteChecksums(request, chunk);
    }

    private async Task CommitBlockList(StorageRequest request, Grant grant)
    {
        var body = await XmlBody.ReadAsync(request);
        if (body?.Name.LocalName is not "BlockList")
            throw StorageException.InvalidXml("The body must be a BlockList document.");
        var wanted = body.Elements().Select(element => (Source: element.Name.LocalName, Id: element.Value.Trim())).ToList();
        if (wanted.Count > MaxCommittedBlocks)
            throw new StorageException(400, "BlockListTooLong", "The block list may not contain more than 50,000 blocks.");
        var template = NewBlob.FromRequest(request, BlobTypes.Block, BlobHeaders.FromStorageHeaders(request));
        var retention = await RetentionAsync(request);

        var saved = await storage.Database.WriteAsync(db =>
        {
            var target = OpenForCreate(db, request, grant, retention);
            target.Existing?.Require(BlobTypes.Block);
            var extents = ResolveBlocks(wanted,
                target.Existing is null ? [] : db.Extents(target.Existing.Id), db.Blocks(target.Container.Id, target.Name));
            // Deleting the staged blocks releases their chunks, so the new references have to exist first.
            var row = db.SaveBlob(NewVersion(target, request, template with { Length = extents.Sum(extent => extent.Length) }));
            SetContent(db, target, row, extents);
            db.DeleteBlocks(target.Container.Id, target.Name);
            return row;
        });
        WriteCreated(request, saved);
    }

    private static List<Extent> ResolveBlocks(List<(string Source, string Id)> wanted, List<Extent> current, List<StagedBlock> staged)
    {
        var committed = new Dictionary<string, Extent>(StringComparer.Ordinal);
        foreach (var extent in current.Where(extent => extent.BlockId is not null))
            committed.TryAdd(extent.BlockId!, extent);
        var uncommitted = staged.ToDictionary(block => block.Id, block => new Extent(0, block.Length, block.Chunk, 0, block.Id), StringComparer.Ordinal);

        var extents = new List<Extent>(wanted.Count);
        long offset = 0;
        foreach (var (source, id) in wanted)
        {
            var found = source switch
            {
                "Committed" => committed.GetValueOrDefault(id),
                "Uncommitted" => uncommitted.GetValueOrDefault(id),
                "Latest" => uncommitted.GetValueOrDefault(id) ?? committed.GetValueOrDefault(id),
                _ => throw StorageException.InvalidXml($"Unknown element '{source}' in the block list.")
            } ?? throw new StorageException(400, "InvalidBlockList", "The specified block list is invalid.");
            extents.Add(found with { Offset = offset });
            offset += found.Length;
        }

        return extents;
    }

    private async Task AppendBlock(StorageRequest request, Grant grant)
    {
        var chunk = await ReceiveBlockAsync(request, grant, MaxAppendBlock);
        var (saved, offset) = await CommitAsync(chunk, db =>
        {
            var blob = OpenForWrite(db, request).Blob.Require(BlobTypes.Append);
            if (blob.State.Sealed)
                throw new StorageException(409, "BlobIsSealed", "The specified blob is sealed and its contents can't be modified unless the blob is re-created after a delete.");
            CheckAppendPosition(request, blob);
            if (request.LongHeader("x-ms-blob-condition-maxsize") is { } maxSize && blob.Length + chunk.Length > maxSize)
                throw new StorageException(412, "MaxBlobSizeConditionNotMet", "The max blob size condition specified was not met.");
            if (blob.State.AppendedBlocks >= MaxCommittedBlocks)
                throw new StorageException(409, "BlockCountExceedsLimit", "The committed block count cannot exceed the maximum limit of 50,000 blocks.");
            db.AddExtent(blob.Id, new Extent(blob.Length, chunk.Length, chunk.Address!, 0, null));
            var row = db.SaveBlob(Touch(blob, request) with
            {
                Length = blob.Length + chunk.Length,
                State = blob.State with { AppendedBlocks = blob.State.AppendedBlocks + 1 }
            });
            return (row, blob.Length);
        });
        WriteCreated(request, saved);
        WriteChecksums(request, chunk);
        request.Http.Response.Headers["x-ms-blob-append-offset"] = Text(offset);
        request.Http.Response.Headers["x-ms-blob-committed-block-count"] = Text(saved.State.AppendedBlocks);
    }

    private async Task SealBlob(StorageRequest request, Grant grant)
    {
        var saved = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForWrite(db, request).Blob.Require(BlobTypes.Append);
            CheckAppendPosition(request, blob);
            return blob.State.Sealed ? blob : db.SaveBlob(Touch(blob, request) with { State = blob.State with { Sealed = true } });
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.Headers["x-ms-blob-sealed"] = "true";
    }

    private static void CheckAppendPosition(StorageRequest request, BlobRow blob)
    {
        if (request.LongHeader("x-ms-blob-condition-appendpos") is { } position && position != blob.Length)
            throw new StorageException(412, "AppendPositionConditionNotMet", "The append position condition specified was not met.");
    }

    /// <summary>Content of a block, from the body or from another blob.</summary>
    private async Task<NewChunk> ReceiveBlockAsync(StorageRequest request, Grant grant, long maxLength)
    {
        var fromUrl = request.Header("x-ms-copy-source") is not null;
        var chunk = fromUrl
            ? await ReceiveFromUrlAsync(request, grant, maxLength)
            : await ReceiveAsync(request, ContentKind.Part, maxLength, BodyChecksums.Md5Header);
        return chunk.Address is not null ? chunk : throw StorageException.InvalidHeader("Content-Length", "0");
    }

    private BlobRow NewVersion(Target target, StorageRequest request, NewBlob blob) => new(
        target.RowId, target.Container.Id, target.Name, Schema.BaseBlob, blob.Type, blob.Length, storage.NextETag(),
        target.Existing?.Created ?? request.Now, request.Now, blob.Headers, blob.Metadata, blob.Tags,
        blob.State with { VersionId = target.VersionId }, target.Lease);

    private static void WriteCreated(StorageRequest request, BlobRow blob)
    {
        request.Http.Response.StatusCode = 201;
        WriteVersionHeaders(request.Http.Response, blob.ETag, blob.LastModified);
        request.Http.Response.Headers["x-ms-request-server-encrypted"] = "true";
        WriteVersionId(request, blob);
        if (blob.Type is BlobTypes.Page)
            request.Http.Response.Headers["x-ms-blob-sequence-number"] = Text(blob.State.SequenceNumber);
    }

    private static void WriteVersionId(StorageRequest request, BlobRow blob)
    {
        if (blob.State.VersionId is { } version)
            request.Http.Response.Headers["x-ms-version-id"] = version;
    }

    private static string? TierHeader(StorageRequest request, string type)
    {
        var tier = request.Header("x-ms-access-tier");
        if (string.IsNullOrEmpty(tier))
            return null;
        var allowed = type switch { BlobTypes.Block => BlockTiers, BlobTypes.Page => PageTiers, _ => [] };
        return allowed.Contains(tier) ? tier : throw StorageException.InvalidHeader("x-ms-access-tier", tier);
    }
}
