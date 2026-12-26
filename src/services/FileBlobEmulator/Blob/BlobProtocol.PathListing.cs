using System.Globalization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Listing directories, and access control lists.</summary>
public sealed partial class BlobProtocol
{
    private const int MaxAccessChanges = 2000;

    private async Task ListPaths(StorageRequest request, Grant grant)
    {
        var directory = CleanPath(request.Query("directory"));
        var limit = MaxResults(request);
        if (!bool.TryParse(request.Query("recursive"), out var recursive))
            throw StorageException.InvalidQuery("recursive", request.Query("recursive"));
        var after = DecodeMarker(request.Query("continuation"));
        var (container, entries) = await storage.Database.ReadAsync(db =>
        {
            var row = db.GetContainer(request.Resource);
            if (!GetPath(db, row, directory).IsDirectory)
                throw PathConflict();
            return (row, db.Paths(row.Id, directory, recursive, after, Math.Min(limit + 1, KeyOrder.PageSize)).Take(limit + 1).ToList());
        });

        WriteVersionHeaders(request.Http.Response, container.ETag, container.LastModified);
        WriteContinuation(request, entries, limit);
        await WriteJsonAsync(request.Http, new { paths = entries.Take(limit).Select(entry => PathJson(entry.Row ?? ImpliedDirectory(container, entry.Name))) });
    }

    private static void WriteContinuation(StorageRequest request, List<PathEntry> entries, int limit)
    {
        if (entries.Count > limit)
            request.Http.Response.Headers[PathHeaders.Continuation] = EncodeMarker(entries[limit - 1].Next);
    }

    // The service sends numbers and booleans as text.
    private static object PathJson(BlobRow row) => new
    {
        name = row.Name,
        isDirectory = row.IsDirectory ? "true" : null,
        contentLength = Text(row.Length),
        lastModified = XmlBody.Rfc1123(row.LastModified),
        etag = row.ETag.Trim('"'),
        owner = row.Access.Owner,
        group = row.Access.Group,
        permissions = row.Access.Permissions(),
        creationTime = FileTime(row.Created),
        expiryTime = row.Expires is { } expires ? FileTime(expires) : null
    };

    private static string FileTime(DateTimeOffset time) => time.ToFileTime().ToString(CultureInfo.InvariantCulture);

    private static void WriteAccessHeaders(IHeaderDictionary headers, PathAccess access)
    {
        headers[PathHeaders.Owner] = access.Owner;
        headers[PathHeaders.Group] = access.Group;
        headers[PathHeaders.Permissions] = access.Permissions();
        headers[PathHeaders.Acl] = access.Acl;
    }

    private async Task GetPathAccess(StorageRequest request, Grant grant)
    {
        var row = await ReadPathAsync(request);
        WriteVersionHeaders(request.Http.Response, row.ETag, row.LastModified);
        WriteAccessHeaders(request.Http.Response.Headers, row.Access);
        request.Http.Response.ContentLength = 0;
    }

    // Like tiers and tags, access is not part of the version of a blob, so changing it gives no new ETag.
    private async Task SetPathAccess(StorageRequest request, Grant grant)
    {
        if (!Array.Exists(AccessHeaders, name => request.Header(name) is not null))
            throw StorageException.MissingHeader(PathHeaders.Acl);
        var path = CleanPath(request.Item);
        var retention = await RetentionAsync(request);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var container = db.GetContainer(request.Resource);
            var row = GetPath(db, container, path);
            Lease.CheckRead(row.Lease, request.Header(LeaseIdHeader), "Blob", request.Now);
            Conditions.FromRequest(request).CheckWrite(row.ETag, row.LastModified, _ => false);
            return SaveAccess(db, request, retention, container, row, row.Access.With(request, row.IsDirectory));
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.ContentLength = 0;
    }

    private BlobRow SaveAccess(WriteDb db, StorageRequest request, BlobRetention retention, ContainerRow container, BlobRow row, PathAccess access)
    {
        if (row.Id != 0)
            return db.SaveBlob(row with { State = row.State with { Access = access } });
        if (row.Name.Length > 0)
            return AddDirectory(db, request, retention, container, row.Name, access);
        db.SaveRootAccess(container.Id, access);
        return row;
    }

    private async Task SetAccessRecursive(StorageRequest request, Grant grant)
    {
        var path = CleanPath(request.Item);
        var mode = request.Query("mode") is "set" or "modify" or "remove"
            ? request.Query("mode")!
            : throw StorageException.InvalidQuery("mode", request.Query("mode"));
        var text = request.Header(PathHeaders.Acl) ?? throw StorageException.MissingHeader(PathHeaders.Acl);
        var change = AccessList.Parse(text, toRemove: mode is "remove");
        if (mode is "set")
            change = change.Checked(directory: true, text);
        var limit = (int)Math.Min(request.LongQuery("maxRecords") ?? MaxAccessChanges, MaxAccessChanges);
        if (limit <= 0)
            throw StorageException.InvalidQuery("maxRecords", request.Query("maxRecords"));
        var after = DecodeMarker(request.Query("continuation"));
        var retention = await RetentionAsync(request);
        var (entries, directories) = await storage.Database.WriteAsync(db =>
        {
            var container = db.GetContainer(request.Resource);
            var root = GetPath(db, container, path);
            if (root.IsDirectory)
                RequireTreeToken(request);
            var below = root.IsDirectory ? db.Paths(container.Id, path, true, after, KeyOrder.PageSize) : [];
            // Changes add rows for directories, so reading has to end before the first one.
            var found = (after is null ? below.Prepend(new PathEntry(path, root, new ListPosition(path.Length == 0 ? "" : path + "/", ""))) : below)
                .Take(limit + 1).ToList();
            foreach (var entry in found.Take(limit))
            {
                var row = entry.Row ?? ImpliedDirectory(container, entry.Name);
                SaveAccess(db, request, retention, container, row, row.Access.With(change, mode, row.IsDirectory));
            }

            return (found, found.Take(limit).Count(entry => entry.IsDirectory));
        });

        WriteContinuation(request, entries, limit);
        await WriteJsonAsync(request.Http, new
        {
            directoriesSuccessful = directories, filesSuccessful = Math.Min(entries.Count, limit) - directories,
            failureCount = 0, failedEntries = Array.Empty<object>()
        });
    }
}
