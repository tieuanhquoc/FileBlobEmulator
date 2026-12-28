using System.Globalization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Content of files in Data Lake. Appended data waits like the uncommitted blocks of a blob, and a flush makes it a part
/// of the file.
/// </summary>
public sealed partial class BlobProtocol
{
    // Not valid in base64, so no block of the Blob service has such an id.
    private const string AppendedPrefix = "dfs:";

    private static string AppendedId(long position) => AppendedPrefix + position.ToString("D19", CultureInfo.InvariantCulture);

    private async Task AppendToPath(StorageRequest request, Grant grant)
    {
        var path = RequiredPath(request);
        var position = Position(request);
        var flush = string.Equals(request.Query("flush"), "true", StringComparison.OrdinalIgnoreCase);
        var chunk = await ReceiveAsync(request, ContentKind.Part, MaxBlock, BodyChecksums.Md5Header);
        if (chunk.Address is null)
            throw StorageException.InvalidHeader("Content-Length", "0");
        var saved = await CommitAsync(chunk, db =>
        {
            var file = OpenFile(db, request, path);
            if (position < file.Length)
                throw StorageException.InvalidQuery("position", Text(position));
            if (db.BlockCount(file.ContainerId, path) >= MaxStagedBlocks)
                throw new StorageException(409, "BlockCountExceedsLimit", "The uncommitted block count cannot exceed the maximum limit of 100,000 blocks.");
            db.StageBlock(file.ContainerId, path, new StagedBlock(AppendedId(position), chunk.Length, chunk.Address), storage.NextTick(), request.Now);
            return flush ? Flush(db, request, file, position + chunk.Length, false) : null;
        });
        if (saved is not null)
            WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        WriteChecksums(request, chunk);
        request.Http.Response.StatusCode = 202;
        request.Http.Response.ContentLength = 0;
    }

    private async Task FlushPath(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var path = RequiredPath(request);
        var position = Position(request);
        var keepRest = string.Equals(request.Query("retainUncommittedData"), "true", StringComparison.OrdinalIgnoreCase);
        var saved = await storage.Database.WriteAsync(db => Flush(db, request, OpenFile(db, request, path), position, keepRest));
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.Headers["x-ms-request-server-encrypted"] = "true";
        request.Http.Response.ContentLength = 0;
    }

    private static long Position(StorageRequest request) => request.LongQuery("position") is { } position and >= 0
        ? position
        : throw StorageException.InvalidQuery("position", request.Query("position"));

    private static BlobRow OpenFile(WriteDb db, StorageRequest request, string path)
    {
        var file = OpenForWrite(db, request, db.GetContainer(request.Resource), path).Blob.Require(BlobTypes.Block);
        return file.IsDirectory ? throw PathConflict() : file;
    }

    /// <summary>Adds the appended data up to a position, which must be the end of data without gaps.</summary>
    private BlobRow Flush(WriteDb db, StorageRequest request, BlobRow file, long position, bool keepRest)
    {
        var appended = db.Blocks(file.ContainerId, file.Name)
            .Where(block => block.Id.StartsWith(AppendedPrefix, StringComparison.Ordinal))
            .Select(block => (Start: long.Parse(block.Id.AsSpan(AppendedPrefix.Length), CultureInfo.InvariantCulture), Block: block))
            .OrderBy(part => part.Start).ToList();
        var end = file.Length;
        foreach (var (start, block) in appended.Where(part => part.Start >= file.Length && part.Start < position))
        {
            if (start != end)
                throw InvalidFlushPosition();
            db.AddExtent(file.Id, new Extent(start, block.Length, block.Chunk, 0, null));
            end += block.Length;
        }

        if (end != position)
            throw InvalidFlushPosition();
        // Deleting a block releases its content, so the new references have to exist first.
        if (!keepRest)
            db.DeleteBlocks(file.ContainerId, file.Name);
        foreach (var (_, block) in appended.Where(part => keepRest && part.Start < position))
            db.DeleteBlock(file.ContainerId, file.Name, block);

        // A checksum that was stored for the old content would be wrong for the new one.
        var headers = end == file.Length ? file.Headers : file.Headers with { ContentMd5 = null };
        return db.SaveBlob(Touch(file, request) with { Length = end, Headers = ContentHeaders(request, headers) });

        static StorageException InvalidFlushPosition() => new(400, "InvalidFlushPosition",
            "The uploaded data is not contiguous or the position query parameter value is not equal to the length of the file after appending the uploaded data.");
    }

    private async Task SetPathProperties(StorageRequest request, Grant grant)
    {
        var path = RequiredPath(request);
        var metadata = request.SentHeader(PathHeaders.Properties) is null ? null : MetadataOf(request);
        var retention = await RetentionAsync(request);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var row = OpenForWrite(db, request, db.GetContainer(request.Resource), path).Blob;
            // New metadata must not turn a directory into a file, also when another tool made it one by metadata alone.
            var changed = Touch(row, request) with
            {
                Headers = ContentHeaders(request, row.Headers), State = row.State with { Directory = row.IsDirectory }
            };
            return metadata is null ? db.SaveBlob(changed) : SaveMetadata(db, retention, row, changed, metadata);
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.ContentLength = 0;
    }
}
