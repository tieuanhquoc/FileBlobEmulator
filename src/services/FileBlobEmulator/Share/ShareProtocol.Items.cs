using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Share;

/// <summary>Directories, and what files have in common with them: properties, listing, renaming and deletion.</summary>
public sealed partial class ShareProtocol
{
    private static readonly Dictionary<ServiceKind, Operation> FileRenameSources = new() { [ServiceKind.File] = ShareOperations.MoveAway };
    private static readonly Dictionary<ServiceKind, Operation> DirectoryRenameSources = new() { [ServiceKind.File] = ShareOperations.MoveDirectoryAway };

    private async Task CreateDirectory(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var path = PathOf(request);
        var id = storage.NextTick();
        var saved = await storage.Database.WriteAsync(db =>
        {
            var share = ShareForWrite(db, request);
            var parent = GetParent(db, share, path);
            if (path.Length == 0 || db.FindItem(share.Id, parent.Id, path[^1]) is not null)
                throw AlreadyExists();
            var item = new ItemRow(share.Id, id, parent.Id, path[^1], true, 0, storage.NextETag(), request.Now,
                ItemHeaders.ForNew(db, request, parent, true), null);
            db.InsertItem(item);
            return item;
        });
        WriteItem(request, saved, 201);
    }

    private async Task GetDirectoryProperties(StorageRequest request, Grant grant)
    {
        var item = await storage.Database.ReadAsync(db => FindForRead(db, request, true));
        WriteItem(request, item, 200);
        WriteMetadataHeaders(request.Http.Response.Headers, item.State.Metadata);
        request.Http.Response.Headers["x-ms-server-encrypted"] = "true";
        request.Http.Response.ContentLength = 0;
    }

    private async Task DeleteDirectory(StorageRequest request, Grant grant)
    {
        await storage.Database.WriteAsync(db =>
        {
            var item = OpenForWrite(db, request, true);
            if (item.Id == ItemRow.RootId)
                throw new StorageException(409, "CannotDeleteRootDirectory", "The root directory of a share cannot be deleted.");
            RequireWritable(item);
            if (db.ItemsAfter(item.ShareId, item.Id, "", "", 1).Count > 0)
                throw new StorageException(409, "DirectoryNotEmpty", "The specified directory is not empty.");
            db.DeleteItem(item);
        });
        request.Http.Response.StatusCode = 202;
    }

    private Task SetDirectoryMetadata(StorageRequest request, Grant grant) => SetMetadata(request, true);

    private Task SetFileMetadata(StorageRequest request, Grant grant) => SetMetadata(request, false);

    private async Task SetMetadata(StorageRequest request, bool isDirectory)
    {
        var metadata = request.Metadata();
        var saved = await storage.Database.WriteAsync(db =>
        {
            var item = OpenForWrite(db, request, isDirectory);
            return db.SaveItem(Touch(item, request) with { State = item.State with { Metadata = metadata, Changed = request.Now } });
        });
        WriteItem(request, saved, 200);
    }

    private async Task SetDirectoryProperties(StorageRequest request, Grant grant)
    {
        var saved = await storage.Database.WriteAsync(db =>
        {
            var item = OpenForWrite(db, request, true);
            return db.SaveItem(Touch(item, request) with { State = ItemHeaders.ForChange(db, request, item) });
        });
        WriteItem(request, saved, 200);
    }

    private async Task ListItems(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        var marker = request.Query("marker") ?? "";
        var limit = MaxResults(request);
        var includes = Includes(request, "timestamps", "etag", "attributes", "permissionkey");
        var (directory, rows) = await storage.Database.ReadAsync(db =>
        {
            var found = FindForRead(db, request, true);
            return (found, db.ItemsAfter(found.ShareId, found.Id, prefix, marker, limit + 1));
        });

        var root = new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"), new XAttribute("ShareName", request.Resource!),
            new XAttribute("DirectoryPath", request.Item ?? ""),
            Optional("Marker", marker), prefix.Length == 0 ? null : NameXml("Prefix", prefix), new XElement("MaxResults", limit),
            new XElement("Entries", rows.Take(limit).Select(row => ItemXml(row, includes))),
            new XElement("NextMarker", rows.Count > limit ? rows[limit - 1].Name : ""),
            new XElement("DirectoryId", directory.Id));
        if (request.Query(SnapshotParameter) is { } snapshot)
            root.Add(new XAttribute("ShareSnapshot", snapshot));
        await XmlBody.WriteAsync(request.Http, 200, root);
    }

    private static XElement ItemXml(ItemRow item, HashSet<string> includes)
    {
        var element = new XElement(item.IsDirectory ? "Directory" : "File", NameXml("Name", item.Name), new XElement("FileId", item.Id));
        var values = new XElement("Properties", item.IsDirectory ? null : new XElement("Content-Length", item.Length));
        if (includes.Contains("timestamps"))
        {
            values.Add(new XElement("CreationTime", XmlBody.Iso8601(item.State.Created)),
                // Reading does not change anything here, so the last access that is known is the last write.
                new XElement("LastAccessTime", XmlBody.Iso8601(item.State.LastWritten)),
                new XElement("LastWriteTime", XmlBody.Iso8601(item.State.LastWritten)),
                new XElement("ChangeTime", XmlBody.Iso8601(item.State.Changed)),
                new XElement("Last-Modified", XmlBody.Rfc1123(item.LastModified)));
        }

        if (includes.Contains("etag"))
            values.Add(new XElement("Etag", item.ETag));
        element.Add(values);
        if (includes.Contains("attributes"))
            element.Add(new XElement("Attributes", ItemHeaders.AttributesText(item.State.Attributes)));
        if (includes.Contains("permissionkey"))
            element.Add(new XElement("PermissionKey", item.State.Permission));
        return element;
    }

    private Task RenameDirectory(StorageRequest request, Grant grant) => Rename(request, grant, true);

    private Task RenameFile(StorageRequest request, Grant grant) => Rename(request, grant, false);

    /// <summary>Moves a file or directory within a share. What a directory holds refers to its id, so it moves along.</summary>
    private async Task Rename(StorageRequest request, Grant grant, bool isDirectory)
    {
        const string header = "x-ms-file-rename-source";
        RequireEmptyBody(request);
        var url = request.Header(header) ?? throw StorageException.MissingHeader(header);
        var source = await request.Http.RequestServices.GetRequiredService<StorageDispatcher>()
            .AuthorizeSourceAsync(request, grant, url, isDirectory ? DirectoryRenameSources : FileRenameSources);
        if (!string.Equals(source.Resource, request.Resource, StringComparison.Ordinal) || source.HasQuery(SnapshotParameter))
            throw StorageException.InvalidHeader(header, source.UrlWithoutToken());
        var from = SharePath.Parse(source.Item, IsTrue(request, "x-ms-source-allow-trailing-dot"));
        var path = PathOf(request);
        if (from.Length == 0 || path.Length == 0)
            throw new StorageException(409, "CannotRenameRootDirectory", "The root directory of a share cannot be renamed.");
        var saved = await storage.Database.WriteAsync(db =>
        {
            var share = ShareForWrite(db, request);
            var item = GetItem(db, share, from, isDirectory);
            item = item with { Lease = Lease.CheckWrite(item.Lease, request.Header("x-ms-source-lease-id"), "File", request.Now) };
            var parent = GetParent(db, share, path);
            if (isDirectory)
                RequireOutside(db, parent, item);
            var target = db.FindItem(share.Id, parent.Id, path[^1]);
            // Only the case of the name changes when source and target are the same.
            if (target is null)
                Conditions.FromRequest(request).CheckWrite(null, default, _ => false);
            else if (target.Id != item.Id)
                Replace(db, request, grant, target);
            var state = ItemHeaders.ForChange(db, request, item);
            if (request.Metadata() is { Count: > 0 } metadata)
                state = state with { Metadata = metadata };
            if (!isDirectory && request.Header("x-ms-content-type") is { Length: > 0 } type)
                state = state with { Headers = state.Headers with { ContentType = type } };
            return db.SaveItem(Touch(item, request) with { Parent = parent.Id, Name = path[^1], State = state });
        });
        WriteItem(request, saved, 200);
    }

    /// <summary>Makes room for something that is moved to the place of a file.</summary>
    private static void Replace(WriteDb db, StorageRequest request, Grant grant, ItemRow target)
    {
        if (!IsTrue(request, "x-ms-file-rename-replace-if-exists") || target.IsDirectory)
            throw AlreadyExists();
        RequireOverwrite(grant);
        CheckWrite(request, target, request.Header("x-ms-destination-lease-id"));
        if (!IsTrue(request, "x-ms-file-rename-ignore-readonly"))
            RequireWritable(target);
        db.DeleteItem(target);
    }

    /// <summary>A directory that moves into itself would be cut off from the share, with everything in it.</summary>
    private static void RequireOutside(Db db, ItemRow parent, ItemRow moved)
    {
        var current = parent;
        while (current.Id != ItemRow.RootId)
        {
            if (current.Id == moved.Id)
                throw new StorageException(409, "DestinationInsideSource", "A directory cannot be moved into itself.");
            current = db.FindItem(current.ShareId, current.Parent) ??
                      throw new InvalidOperationException($"Item {current.Id} has no parent directory.");
        }
    }

    private async Task ListHandles(StorageRequest request, Grant grant)
    {
        await RequireAnyItem(request);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults", new XElement("Entries"), new XElement("NextMarker")));
    }

    private async Task CloseHandles(StorageRequest request, Grant grant)
    {
        if (request.Header("x-ms-handle-id") is not { Length: > 0 })
            throw StorageException.MissingHeader("x-ms-handle-id");
        await RequireAnyItem(request);
        request.Http.Response.Headers["x-ms-number-of-handles-closed"] = "0";
        request.Http.Response.Headers["x-ms-number-of-handles-failed"] = "0";
    }

    /// <summary>Requests about handles do not say whether the path is a file or a directory.</summary>
    private async Task RequireAnyItem(StorageRequest request)
    {
        var path = PathOf(request);
        var exists = await storage.Database.ReadAsync(db =>
        {
            var share = db.GetShare(request.Resource, request.MomentQuery(SnapshotParameter));
            return path.Length == 0 || db.FindItem(share.Id, GetParent(db, share, path).Id, path[^1]) is not null;
        });
        if (!exists)
            throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.");
    }

    /// <summary>A token that may only create must not replace what exists.</summary>
    private static void RequireOverwrite(Grant grant)
    {
        if (grant.CreateOnly)
            throw RequestAuthenticator.PermissionMismatch();
    }

    private static StorageException AlreadyExists() => new(409, "ResourceAlreadyExists", "The specified resource already exists.");
}
