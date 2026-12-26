using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Deleting and moving files and directories. Each runs in one transaction, so a directory is never half gone. What is in
/// it is treated like single blobs: leases, legal holds and retention dates count, and soft delete keeps what it should.
/// </summary>
public sealed partial class BlobProtocol
{
    private static readonly Dictionary<ServiceKind, Operation> MoveSources = new() { [ServiceKind.Blob] = BlobOperations.MovePath };

    private async Task DeletePath(StorageRequest request, Grant grant)
    {
        var path = RequiredPath(request);
        var recursive = string.Equals(request.Query("recursive"), "true", StringComparison.OrdinalIgnoreCase);
        var retention = await RetentionAsync(request);
        await storage.Database.WriteAsync(db =>
        {
            var container = db.GetContainer(request.Resource);
            db.FindLiving(container.Id, path, request.Now);
            var target = GetPath(db, container, path);
            CheckPathWrite(request, target);
            if (target.IsDirectory)
            {
                if (db.HasChildren(container.Id, path))
                {
                    if (!recursive)
                        throw DirectoryNotEmpty();
                    RequireTreeToken(request);
                }

                RemoveTree(db, request, retention, container.Id, path);
                return;
            }

            if (db.Snapshots(container.Id, path).Count > 0)
                throw new StorageException(409, "SnapshotsPresent", "This operation is not permitted because the file has snapshots.");
            retention.Remove(db, target);
            db.DeleteBlocks(container.Id, path);
        });
        request.Http.Response.ContentLength = 0;
    }

    /// <summary>Lease and preconditions of the path that a request names.</summary>
    private static void CheckPathWrite(StorageRequest request, BlobRow? row)
    {
        Lease.CheckWrite(row?.Lease, request.Header(LeaseIdHeader), "Blob", request.Now);
        Conditions.FromRequest(request).CheckWrite(row is null or { Id: 0 } ? null : row.ETag, row?.LastModified ?? default, _ => false);
    }

    /// <summary>A SAS for one blob must not reach what is below its name.</summary>
    private static void RequireTreeToken(StorageRequest request)
    {
        if (SasToken.CoversOnlyBlob(request))
            throw RequestAuthenticator.PermissionMismatch();
    }

    private static void RemoveTree(WriteDb db, StorageRequest request, BlobRetention retention, long containerId, string path)
    {
        foreach (var (current, all) in Living(db, request, containerId, path))
        {
            foreach (var snapshot in all.Where(row => row.Kind is BlobKind.Snapshot))
                retention.Remove(db, snapshot);
            retention.Remove(db, current);
        }

        foreach (var name in db.StagedNames(containerId, path))
            db.DeleteBlocks(containerId, name);
    }

    /// <summary>
    /// Every blob at and below a path with all rows of its name. Blobs that have expired are removed on the way. Refuses
    /// when someone else has a lease on one of them. The lease of the path itself was checked with the request.
    /// </summary>
    private static List<(BlobRow Current, List<BlobRow> All)> Living(WriteDb db, StorageRequest request, long containerId, string path)
    {
        var living = new List<(BlobRow, List<BlobRow>)>();
        foreach (var rows in db.Subtree(containerId, path).GroupBy(row => row.Name, StringComparer.Ordinal))
        {
            var current = rows.FirstOrDefault(row => row.Kind is BlobKind.Current);
            if (current?.IsExpired(request.Now) == true)
            {
                db.RemoveExpired(current, request.Now);
                continue;
            }

            if (current is null)
                continue;
            if (!current.Name.Equals(path, StringComparison.Ordinal))
                Lease.CheckWrite(current.Lease, null, "Blob", request.Now);
            living.Add((current, rows.ToList()));
        }

        return living;
    }

    private async Task RenamePath(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        if (request.Query("mode") is not (null or "legacy" or "posix"))
            throw StorageException.InvalidQuery("mode", request.Query("mode"));
        var (source, from) = await OpenMoveSourceAsync(request, grant);
        var to = RequiredPath(request);
        var sameContainer = string.Equals(source.Resource, request.Resource, StringComparison.Ordinal);
        if (sameContainer && (to + "/").StartsWith(from + "/", StringComparison.Ordinal))
            throw new StorageException(409, "InvalidRenameSourcePath", "A path can't be moved to itself or into itself.");
        var metadata = request.SentHeader(PathHeaders.Properties) is null ? null : MetadataOf(request);
        var retention = await RetentionAsync(request);

        var saved = await storage.Database.WriteAsync(db =>
        {
            var (fromContainer, toContainer) = (db.GetContainer(source.Resource), db.GetContainer(request.Resource));
            var moved = FindPath(db, fromContainer, from) ??
                        throw new StorageException(404, "SourcePathNotFound", "The source path for a rename operation does not exist.");
            Lease.CheckWrite(moved.Lease, request.Header(SourceLeaseIdHeader), "Blob", request.Now);
            Conditions.FromSource(request).CheckWrite(moved.Id == 0 ? null : moved.ETag, moved.LastModified, _ => false);
            if (moved.IsDirectory)
            {
                RequireTreeToken(request);
                RequireTreeToken(source);
            }

            MakeRoom(db, request, grant, retention, toContainer, to, moved.IsDirectory);
            Move(db, request, retention, (fromContainer.Id, from), (toContainer.Id, to), moved.IsDirectory);
            var result = GetPath(db, toContainer, to);
            return metadata is null || result.Id == 0
                ? result
                : db.SaveBlob(result with { Metadata = result.IsDirectory ? WithDirectoryMark(metadata) : metadata });
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.StatusCode = 201;
        request.Http.Response.ContentLength = 0;
    }

    /// <summary>The path to move. The client needs the permission to move it there.</summary>
    private async Task<(StorageRequest Source, string Path)> OpenMoveSourceAsync(StorageRequest request, Grant grant)
    {
        var text = request.Header(PathHeaders.RenameSource);
        if (string.IsNullOrEmpty(text) || !text.StartsWith('/') || text.Contains('\\') || text.Contains('#'))
            throw StorageException.InvalidHeader(PathHeaders.RenameSource, text);

        if (!Uri.TryCreate(text, UriKind.Relative, out var relative))
            throw StorageException.InvalidHeader(PathHeaders.RenameSource, text);

        text = "/" + relative.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped).TrimStart('/');
        // It should start with the file system. The SDK for Go sends the path of its URL, and here that starts with the account.
        if (!request.IsHostStyle && text.StartsWith($"/{request.Account}/", StringComparison.Ordinal) &&
            await storage.Database.ReadAsync(db => db.FindContainer(request.Account)) is null)
            text = text[(request.Account.Length + 1)..];
        var source = await request.Http.RequestServices.GetRequiredService<StorageDispatcher>()
            .AuthorizeSourceAsync(request, grant, request.Endpoint + text, MoveSources, isPath: true);
        if (source.Resource is null || source.HasQuery("snapshot") || source.HasQuery("versionid"))
            throw StorageException.InvalidHeader(PathHeaders.RenameSource, text);
        return (source, RequiredPath(source));
    }

    /// <summary>Checks the destination and removes the file or empty directory that is there.</summary>
    private static void MakeRoom(
        WriteDb db, StorageRequest request, Grant grant, BlobRetention retention, ContainerRow container, string path, bool forDirectory)
    {
        var parent = path.LastIndexOf('/');
        if (parent > 0 && FindPath(db, container, path[..parent]) is var directory && directory?.IsDirectory != true)
        {
            throw directory is null
                ? new StorageException(404, "RenameDestinationParentPathNotFound", "The parent directory of the destination path does not exist.")
                : PathConflict();
        }

        db.FindLiving(container.Id, path, request.Now);
        var existing = FindPath(db, container, path);
        if (existing is not null && Conditions.FromRequest(request).RequiresAbsence)
            throw PathAlreadyExists();
        if (existing is not null && grant.CreateOnly)
            throw RequestAuthenticator.PermissionMismatch();
        CheckPathWrite(request, existing);
        if (existing is not null && existing.IsDirectory != forDirectory)
            throw new StorageException(409, "InvalidSourceOrDestinationResourceType", "The source and destination resource type must be identical.");
        if (forDirectory && db.HasChildren(container.Id, path))
            throw new StorageException(409, "DirectoryNotEmpty", "The destination directory is not empty.");
        if (forDirectory)
            RemoveTree(db, request, retention, container.Id, path);
        else if (existing is not null && !retention.Replace(db, existing))
            db.DeleteBlob(existing.Id);
        db.DeleteBlocks(container.Id, path);
    }

    /// <summary>
    /// Gives everything another name. Snapshots and versions go along with their blob. What was deleted stays, because
    /// it is restored under the name it was deleted with.
    /// </summary>
    private static void Move(WriteDb db, StorageRequest request, BlobRetention retention,
        (long ContainerId, string Path) from, (long ContainerId, string Path) to, bool directory)
    {
        foreach (var (current, all) in Living(db, request, from.ContainerId, from.Path).Where(blob => Included(blob.Current.Name)))
        {
            var name = NewName(current.Name);
            retention.ReplaceDeleted(db, to.ContainerId, name);
            foreach (var row in all.Where(row => row.Kind is BlobKind.Current or BlobKind.Snapshot or BlobKind.Version))
            {
                BlobProtection.Check(row, request.Now);
                db.RenameBlob(row.Id, to.ContainerId, name);
            }
        }

        foreach (var name in db.StagedNames(from.ContainerId, from.Path).Where(Included))
            db.RenameBlocks(from.ContainerId, name, to.ContainerId, NewName(name));

        // Through the Blob service there can be blobs below the name of a file. They are not part of it.
        bool Included(string name) => directory || name.Equals(from.Path, StringComparison.Ordinal);

        string NewName(string name) => name.Length - from.Path.Length + to.Path.Length <= 1024
            ? to.Path + name[from.Path.Length..]
            : throw new StorageException(400, "InvalidResourceName", $"The name of '{name}' would be longer than 1024 characters.");
    }
}
