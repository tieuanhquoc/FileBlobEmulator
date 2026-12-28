using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Share;

/// <summary>Files: content, ranges, copies and leases.</summary>
public sealed partial class ShareProtocol
{
    // Limits of the public protocol.
    private const long MaxFile = 4L * 1024 * 1024 * 1024 * 1024;
    private const long MaxRange = 4L * 1024 * 1024;
    private const long Gibibyte = 1024L * 1024 * 1024;

    private static readonly NewChunk NoContent = new(null, 0, [], null);

    private static readonly Dictionary<ServiceKind, Operation> CopySources = new()
    {
        [ServiceKind.File] = ShareOperations.GetFile, [ServiceKind.Blob] = BlobOperations.GetBlob
    };

    private async Task CreateFile(StorageRequest request, Grant grant)
    {
        var type = request.Header("x-ms-type") ?? throw StorageException.MissingHeader("x-ms-type");
        if (!type.Equals("file", StringComparison.OrdinalIgnoreCase))
            throw StorageException.InvalidHeader("x-ms-type", type);
        var length = FileLength(request) ?? throw StorageException.MissingHeader("x-ms-content-length");
        // Newer clients send small files along. Older ones always write the content afterwards.
        var chunk = await storage.ReceiveAsync(request, ContentKind.Part, Math.Min(MaxRange, length),BodyChecksums.Md5Header);
        var id = storage.NextTick();
        var saved = await storage.CommitAsync(chunk, db =>
        {
            var target = OpenForCreate(db, request, grant, ignoreReadOnly: false);
            RequireSpace(db, target, length);
            var item = SaveNew(db, request, target, id, length, ItemHeaders.ForNew(db, request, target.Parent, false));
            if (chunk.Address is not null)
                db.AddFileExtent(item, new Extent(0, chunk.Length, chunk.Address, 0, null));
            return item;
        });
        WriteItem(request, saved, 201);
        if (chunk.Address is not null)
            request.Http.Response.Headers.ContentMD5 = Convert.ToBase64String(chunk.Md5);
    }

    private async Task DownloadFile(StorageRequest request, Grant grant)
    {
        var range = ByteRange.FromRequest(request);
        var (item, content) = await OpenFileAsync(request, db => FindForRead(db, request, false), range);
        await using (content.ConfigureAwait(false))
        {
            await content.OpenFirstAsync(request.Aborted);
            var body = await ContentTransfer.AddRangeChecksumAsync(request, range, content);
            WriteFileHeaders(request, item);
            var response = request.Http.Response;
            if (range is not null)
            {
                response.StatusCode = 206;
                response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture,
                    $"bytes {range.Value.Start}-{range.Value.Start + content.Length - 1}/{item.Length}");
                // Content-MD5 describes the body that is sent, so the one of the whole file moves to its own header.
                if (item.State.Headers.ContentMd5 is { } md5)
                    response.Headers["x-ms-content-md5"] = md5;
            }
            else if (item.State.Headers.ContentMd5 is { } md5)
            {
                response.Headers.ContentMD5 = md5;
            }

            response.ContentLength = content.Length;
            await body.CopyToAsync(response.Body, request.Aborted);
        }
    }

    private async Task GetFileProperties(StorageRequest request, Grant grant)
    {
        var item = await storage.Database.ReadAsync(db => FindForRead(db, request, false));
        WriteFileHeaders(request, item);
        if (item.State.Headers.ContentMd5 is { } md5)
            request.Http.Response.Headers.ContentMD5 = md5;
        request.Http.Response.ContentLength = HttpMethods.IsHead(request.Method) ? item.Length : 0;
    }

    private async Task DeleteFile(StorageRequest request, Grant grant)
    {
        await storage.Database.WriteAsync(db =>
        {
            var item = OpenForWrite(db, request, false);
            RequireWritable(item);
            db.DeleteItem(item);
        });
        request.Http.Response.StatusCode = 202;
    }

    private async Task SetFileProperties(StorageRequest request, Grant grant)
    {
        var length = FileLength(request);
        // Resizing a file on its own keeps the content headers. Any other call replaces all of them.
        var keepHeaders = length is not null && !ItemHeaders.HasContentHeaders(request);
        var headers = ItemHeaders.ContentHeaders(request);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var share = ShareForWrite(db, request);
            var item = OpenForWrite(db, request, false);
            var state = ItemHeaders.ForChange(db, request, item);
            if (length is { } size && size != item.Length)
            {
                RequireWritable(item);
                RequireSpace(db, share, size - item.Length);
                if (size < item.Length)
                    db.OverwriteRange(item, size, long.MaxValue, null);
            }

            return db.SaveItem(Touch(item, request) with
            {
                Length = length ?? item.Length, State = state with { Headers = keepHeaders ? item.State.Headers : headers }
            });
        });
        WriteItem(request, saved, 200);
    }

    private async Task WriteRange(StorageRequest request, Grant grant)
    {
        var range = ByteRange.FromRequest(request) ?? throw StorageException.MissingHeader("x-ms-range");
        if (range.End is not { } last)
            throw StorageException.InvalidHeader("x-ms-range", request.Header("x-ms-range") ?? request.Header("Range"));
        var length = last - range.Start + 1;
        var fromUrl = request.Header("x-ms-copy-source") is not null;
        var action = request.Header("x-ms-write");
        var clearing = string.Equals(action, "clear", StringComparison.OrdinalIgnoreCase);
        if (!clearing && !string.Equals(action, "update", StringComparison.OrdinalIgnoreCase))
            throw action is null ? StorageException.MissingHeader("x-ms-write") : StorageException.InvalidHeader("x-ms-write", action);
        if (clearing || fromUrl)
            RequireEmptyBody(request);
        if (clearing && fromUrl)
            throw StorageException.InvalidHeader("x-ms-write", action);
        if (!clearing && length > MaxRange)
            throw new BodyTooLargeException(MaxRange);

        var chunk = clearing ? NoContent
            : fromUrl ? await CopyRangeAsync(request, grant)
            : await storage.ReceiveAsync(request, ContentKind.Part, MaxRange, BodyChecksums.Md5Header);
        var saved = await storage.CommitAsync(chunk, db =>
        {
            if (!clearing && chunk.Length != length)
                throw InvalidRange();
            var item = OpenForWrite(db, request, false);
            RequireWritable(item);
            if (last >= item.Length)
                throw InvalidRange();
            db.OverwriteRange(item, range.Start, length, chunk.Address);
            return db.SaveItem(Touch(item, request) with
            {
                State = item.State with { LastWritten = ItemHeaders.LastWritten(request, item), Changed = request.Now }
            });
        });
        WriteItem(request, saved, 201);
        if (fromUrl && chunk.Crc64 is not null)
            request.Http.Response.Headers[BodyChecksums.Crc64Header] = Convert.ToBase64String(chunk.Crc64);
        else if (!clearing && !fromUrl)
            request.Http.Response.Headers.ContentMD5 = Convert.ToBase64String(chunk.Md5);
    }

    private const string SupportRenameHeader = "x-ms-file-support-rename";

    private async Task GetRanges(StorageRequest request, Grant grant)
    {
        var range = ByteRange.FromRequest(request);
        var previous = request.MomentQuery("prevsharesnapshot");
        if (previous is null && request.Header(SupportRenameHeader) is { } support)
            throw StorageException.InvalidHeader(SupportRenameHeader, support);
        // Only newer clients read this list in pages. The others need all of it at once.
        var limit = request.HasQuery("maxresults") ? MaxResults(request) : int.MaxValue;
        var marker = request.LongQuery("marker") ?? 0;
        var (item, ranges) = await storage.Database.ReadAsync(db =>
        {
            var row = FindForRead(db, request, false);
            if (row.Length == 0)
                return (row, []);
            var (offset, length) = range?.Within(row.Length) ?? (0, row.Length);
            var end = offset + length;
            offset = Math.Clamp(marker, offset, end);
            var older = previous is null ? null : FindPrevious(db, request, row, previous);
            return (row, PageRanges.Changed(db.FileExtents(row, offset, end), older is null ? [] : db.FileExtents(older, offset, end), offset, end));
        });

        WriteVersionHeaders(request.Http.Response, item.ETag, item.LastModified);
        request.Http.Response.Headers["x-ms-content-length"] = Text(item.Length);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("Ranges",
            ranges.Take(limit).Select(part => new XElement(part.Cleared ? "ClearRange" : "Range",
                new XElement("Start", part.Start), new XElement("End", part.End - 1))),
            ranges.Count > limit ? new XElement("NextMarker", ranges[limit].Start) : null));
    }

    /// <summary>The same file in an older snapshot, or null when the snapshot has none.</summary>
    private static ItemRow? FindPrevious(Db db, StorageRequest request, ItemRow item, string snapshot)
    {
        var older = db.FindShare(request.Resource!, snapshot) ??
                    throw new StorageException(409, "PreviousSnapshotNotFound", "The previous snapshot is not found.");
        if (request.Query(SnapshotParameter) is { } current && string.CompareOrdinal(snapshot, current) >= 0)
            throw new StorageException(400, "PreviousSnapshotCannotBeNewer", "The previous snapshot has to be older than the snapshot that is read.");
        ItemRow? samePath = null;
        try
        {
            samePath = GetItem(db, older, PathOf(request), false);
        }
        catch (StorageException ex) when (ex.Status == 404)
        {
            // Nothing had this path.
        }

        // The id also finds a file that was moved since. A client that does not expect that would apply the changes to
        // the wrong file. Another file that had this path before counts too, because that is what the client has there.
        if (samePath?.Id == item.Id || db.FindItem(older.Id, item.Id) is not { IsDirectory: false } moved)
            return samePath;
        return IsTrue(request, SupportRenameHeader)
            ? moved
            : throw new StorageException(409, "FileWasRenamed", $"The file was renamed after the previous snapshot. Send {SupportRenameHeader} to read its changes.");
    }

    private async Task LeaseFile(StorageRequest request, Grant grant)
    {
        // Leases on files never run out, which is how the service differs from Blob.
        if (request.LongHeader("x-ms-lease-duration") is { } seconds and not -1)
            throw StorageException.InvalidHeader("x-ms-lease-duration", Text(seconds));
        if (string.Equals(request.Header("x-ms-lease-action"), "renew", StringComparison.OrdinalIgnoreCase))
            throw StorageException.InvalidHeader("x-ms-lease-action", request.Header("x-ms-lease-action"));
        var (item, result) = await storage.Database.WriteAsync(db =>
        {
            var current = GetItem(db, ShareForWrite(db, request), PathOf(request), false);
            Conditions.FromRequest(request).CheckWrite(current.ETag, current.LastModified, _ => false);
            var outcome = ApplyLease(request, current.Lease);
            return (db.SaveItem(current with { Lease = outcome.Lease }), outcome);
        });
        WriteVersionHeaders(request.Http.Response, item.ETag, item.LastModified);
        WriteLeaseResult(request.Http.Response, result);
    }

    /// <summary>Copies a whole file or blob. The copy refers to the same content, which never changes.</summary>
    private async Task CopyFile(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var source = await OpenSourceAsync(request, grant);
        var metadata = request.Metadata();
        var id = storage.NextTick();
        var saved = await storage.Database.WriteAsync(db =>
        {
            var from = FindSource(db, request, source);
            var target = OpenForCreate(db, request, grant, IsTrue(request, "x-ms-file-copy-ignore-readonly"));
            RequireSpace(db, target, from.Length);
            var state = ItemHeaders.ForCopy(db, request, target.Parent, from.File?.State, from.Permission) with
            {
                Headers = from.Headers,
                Metadata = metadata.Count > 0 ? metadata : from.Metadata,
                Copy = new CopyInfo(Guid.NewGuid().ToString(), source.UrlWithoutToken(),
                    "success", $"{from.Length}/{from.Length}", request.Now)
            };
            // Copying a file onto itself only changes its properties.
            if (from.File is { } file && target.Existing is { } existing && file.ShareId == existing.ShareId && file.Id == existing.Id)
                return db.SaveItem(Touch(existing, request) with { State = state });
            var item = SaveNew(db, request, target, id, from.Length, state);
            foreach (var extent in from.Extents)
                db.AddFileExtent(item, extent);
            return item;
        });
        WriteItem(request, saved, 202);
        request.Http.Response.Headers["x-ms-copy-id"] = saved.State.Copy!.Id;
        request.Http.Response.Headers["x-ms-copy-status"] = saved.State.Copy.Status;
    }

    private async Task AbortCopy(StorageRequest request, Grant grant)
    {
        await storage.Database.ReadAsync(db => FindForRead(db, request, false));
        // Copies finish within the request that starts them.
        throw new StorageException(409, "NoPendingCopyOperation", "There is currently no pending copy operation.");
    }

    // ---- Shared by the handlers ----

    /// <summary>Where a new file goes, and the file it replaces.</summary>
    private sealed record Target(ShareRow Share, ItemRow Parent, string Name, ItemRow? Existing);

    /// <summary>What a copy takes from its source.</summary>
    private sealed record CopySource(
        long Length, BlobHeaders Headers, Dictionary<string, string> Metadata, List<Extent> Extents, ItemRow? File, string? Permission);

    private static Target OpenForCreate(Db db, StorageRequest request, Grant grant, bool ignoreReadOnly)
    {
        var path = PathOf(request);
        if (path.Length == 0)
            throw StorageException.InvalidQuery("restype", null);
        var share = ShareForWrite(db, request);
        var parent = GetParent(db, share, path);
        var existing = db.FindItem(share.Id, parent.Id, path[^1]);
        if (existing is null)
        {
            Conditions.FromRequest(request).CheckWrite(null, default, _ => false);
            Lease.CheckWrite(null, request.Header("x-ms-lease-id"), "File", request.Now);
            return new Target(share, parent, path[^1], null);
        }

        if (existing.IsDirectory)
            throw new StorageException(409, "ResourceTypeMismatch", "The specified resource type does not match the type of the existing resource.");
        RequireOverwrite(grant);
        existing = CheckWrite(request, existing, request.Header("x-ms-lease-id"));
        if (!ignoreReadOnly)
            RequireWritable(existing);
        return new Target(share, parent, path[^1], existing);
    }

    /// <summary>Saves a file without content. A file that is replaced keeps its id and lease.</summary>
    private ItemRow SaveNew(WriteDb db, StorageRequest request, Target target, long id, long length, ItemState state)
    {
        if (target.Existing is { } existing)
        {
            db.OverwriteRange(existing, 0, long.MaxValue, null);
            return db.SaveItem(Touch(existing, request) with { Name = target.Name, Length = length, State = state });
        }

        var item = new ItemRow(target.Share.Id, id, target.Parent.Id, target.Name, false, length, storage.NextETag(), request.Now, state, null);
        db.InsertItem(item);
        return item;
    }

    private static void RequireSpace(Db db, Target target, long length) =>
        RequireSpace(db, target.Share, length - (target.Existing?.Length ?? 0));

    /// <summary>
    /// Keeps a share within its quota. Adding up all files takes time, so it is only done for a quota below the default,
    /// which somebody has set on purpose.
    /// </summary>
    private static void RequireSpace(Db db, ShareRow share, long added)
    {
        if (added > 0 && share.Quota < DefaultQuota && db.ShareUsage(share.Id) + added > share.Quota * Gibibyte)
            throw new StorageException(403, "ShareSizeLimitReached", "The share size limit has been reached.");
    }

    private static async Task<StorageRequest> OpenSourceAsync(StorageRequest request, Grant grant)
    {
        var url = request.Header("x-ms-copy-source") ?? throw StorageException.MissingHeader("x-ms-copy-source");
        return await request.Http.RequestServices.GetRequiredService<StorageDispatcher>().AuthorizeSourceAsync(request, grant, url, CopySources);
    }

    private static CopySource FindSource(Db db, StorageRequest request, StorageRequest source)
    {
        if (source.Service == ServiceKind.Blob)
        {
            var blob = BlobProtocol.FindSource(db, request, source);
            return blob.IsArchived
                ? throw new StorageException(409, "BlobArchived", "This operation is not permitted on an archived blob.")
                : new CopySource(blob.Length, blob.Headers, blob.Metadata, db.Extents(blob.Id), null, null);
        }

        var file = FindSourceFile(db, request, source);
        return new CopySource(file.Length, file.State.Headers, file.State.Metadata, db.FileExtents(file), file,
            db.FindPermission(file.ShareId, file.State.Permission));
    }

    private static ItemRow FindSourceFile(Db db, StorageRequest request, StorageRequest source)
    {
        try
        {
            var share = db.GetShare(source.Resource, source.MomentQuery(SnapshotParameter));
            return GetItem(db, share, SharePath.Parse(source.Item, IsTrue(request, "x-ms-source-allow-trailing-dot")), false);
        }
        catch (StorageException ex) when (ex.Status == 404)
        {
            throw new StorageException(404, "CannotVerifyCopySource", "The specified resource does not exist.");
        }
    }

    private async Task<NewChunk> CopyRangeAsync(StorageRequest request, Grant grant)
    {
        var source = await OpenSourceAsync(request, grant);
        var range = ByteRange.Parse("x-ms-source-range", request.Header("x-ms-source-range"));
        var content = source.Service == ServiceKind.Blob
            ? (await BlobProtocol.OpenSourceContentAsync(storage, request, source, range)).Content
            : (await OpenFileAsync(request, db => FindSourceFile(db, request, source), range)).Content;
        return await storage.StoreCopyAsync(request, ContentKind.Part, content, MaxRange);
    }

    private Task<(ItemRow Item, BlobContentStream Content)> OpenFileAsync(StorageRequest request, Func<Db, ItemRow> find, ByteRange? range) =>
        storage.OpenContentAsync(db =>
            {
                var item = find(db);
                return (item, item.Length);
            },
            (db, item, start, end) => db.FileExtents(item, start, end),
            (db, item) => item.ETag.Equals(db.ETagOf(item), StringComparison.Ordinal), range, request.Aborted);

    private static void WriteFileHeaders(StorageRequest request, ItemRow item)
    {
        WriteItem(request, item, 200);
        var headers = request.Http.Response.Headers;
        WriteMetadataHeaders(headers, item.State.Metadata);
        if (!request.HasQuery(SnapshotParameter))
            WriteLeaseHeaders(headers, item.Lease, request.Now);
        ContentTransfer.WriteContentHeaders(request, item.State.Headers);
        headers.AcceptRanges = "bytes";
        headers["x-ms-type"] = ItemRow.FileType;
        headers["x-ms-server-encrypted"] = "true";
        if (item.State.Copy is { } copy)
            ContentTransfer.WriteCopyHeaders(headers, copy);
    }

    private static long? FileLength(StorageRequest request) => request.LongHeader("x-ms-content-length") switch
    {
        null => null,
        { } length and >= 0 and <= MaxFile => length,
        { } length => throw StorageException.InvalidHeader("x-ms-content-length", Text(length))
    };

    private static StorageException InvalidRange() =>
        new(416, "InvalidRange", "The range specified is invalid for the current size of the resource.");
}
