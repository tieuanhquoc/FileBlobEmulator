using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>Changes that leave the content alone, plus snapshots and deletion.</summary>
public sealed partial class BlobProtocol
{
    private static readonly string[] ContentHeaderNames =
    [
        "x-ms-blob-content-type", "x-ms-blob-content-encoding", "x-ms-blob-content-language",
        "x-ms-blob-content-disposition", "x-ms-blob-cache-control", "x-ms-blob-content-md5"
    ];

    private async Task SetBlobProperties(StorageRequest request, Grant grant)
    {
        var headers = BlobHeaders.FromStorageHeaders(request);
        var length = PageBlobLength(request);
        var action = request.Header("x-ms-sequence-number-action");
        // Resizing or numbering a page blob on its own keeps the content headers. Any other call replaces all of them.
        var keepHeaders = (length is not null || action is not null) && !Array.Exists(ContentHeaderNames, name => request.SentHeader(name) is not null);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForWrite(db, request).Blob;
            if (length is not null || action is not null)
                blob.Require(BlobTypes.Page);
            if (length < blob.Length)
                db.OverwritePages(blob.Id, length.Value, blob.Length - length.Value, null);
            return db.SaveBlob(Touch(blob, request) with
            {
                Length = length ?? blob.Length,
                Headers = keepHeaders ? blob.Headers : headers,
                State = blob.State with { SequenceNumber = NextSequenceNumber(request, action, blob.State.SequenceNumber) }
            });
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        if (saved.Type is BlobTypes.Page)
            request.Http.Response.Headers["x-ms-blob-sequence-number"] = Text(saved.State.SequenceNumber);
    }

    private static long NextSequenceNumber(StorageRequest request, string? action, long current)
    {
        var given = SequenceNumber(request);
        return action switch
        {
            null => current,
            "increment" when given is null => current + 1,
            "max" when given is not null => Math.Max(current, given.Value),
            "update" when given is not null => given.Value,
            "increment" => throw StorageException.InvalidHeader("x-ms-blob-sequence-number", Text(given!.Value)),
            "max" or "update" => throw StorageException.MissingHeader("x-ms-blob-sequence-number"),
            _ => throw StorageException.InvalidHeader("x-ms-sequence-number-action", action)
        };
    }

    private async Task SetBlobMetadata(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        var retention = await RetentionAsync(request);
        var saved = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForWrite(db, request).Blob;
            return SaveMetadata(db, retention, blob, Touch(blob, request), metadata);
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        WriteVersionId(request, saved);
        request.Http.Response.Headers["x-ms-request-server-encrypted"] = "true";
    }

    /// <summary>Changing metadata is the only change without new content that makes a version.</summary>
    private static BlobRow SaveMetadata(WriteDb db, BlobRetention retention, BlobRow blob, BlobRow changed, Dictionary<string, string> metadata)
    {
        changed = changed with { Metadata = changed.State.Directory ? WithDirectoryMark(metadata) : metadata };
        if (!retention.KeepsVersion(blob))
            return db.SaveBlob(changed);
        retention.Replace(db, blob);
        changed = db.SaveBlob(changed with { Id = 0, State = changed.State with { VersionId = retention.NewVersionId() } });
        db.CopyExtents(blob.Id, changed.Id);
        return changed;
    }

    // Tier and tags are not part of the blob version, so neither changes the ETag.
    private async Task SetBlobTier(StorageRequest request, Grant grant)
    {
        var rehydrating = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForAnnotation(db, request);
            var tier = TierHeader(request, blob.Type) ?? throw StorageException.MissingHeader("x-ms-access-tier");
            db.SaveBlob(blob with { State = blob.State with { Tier = tier, TierChanged = request.Now } });
            return blob.IsArchived && tier is not "Archive";
        });
        request.Http.Response.StatusCode = rehydrating ? 202 : 200;
    }

    private async Task GetBlobTags(StorageRequest request, Grant grant)
    {
        var blob = await storage.Database.ReadAsync(db => OpenForAnnotation(db, request));
        await XmlBody.WriteAsync(request.Http, 200, BlobTags.ToXml(blob.Tags));
    }

    private async Task SetBlobTags(StorageRequest request, Grant grant)
    {
        var tags = BlobTags.FromXml(await XmlBody.ReadAsync(request));
        await storage.Database.WriteAsync(db => db.SaveBlob(OpenForAnnotation(db, request) with { Tags = tags }));
        request.Http.Response.StatusCode = 204;
    }

    private static BlobRow OpenForAnnotation(Db db, StorageRequest request)
    {
        var container = db.GetContainer(ContainerOf(request));
        var blob = CheckIncremental(GetAddressed(db, container.Id, request), request);
        Lease.CheckRead(blob.Lease, request.Header("x-ms-lease-id"), "Blob", request.Now);
        Conditions.FromRequest(request).CheckWrite(blob.ETag, blob.LastModified, MatchTags(container.Name, blob.Tags));
        return blob;
    }

    private async Task CreateSnapshot(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        var saved = await storage.Database.WriteAsync(db =>
        {
            var blob = OpenForAnnotation(db, request);
            return AddSnapshot(db, metadata.Count > 0 ? Touch(blob, request) with { Metadata = metadata } : blob, NewSnapshotTime());
        });
        WriteVersionHeaders(request.Http.Response, saved.ETag, saved.LastModified);
        request.Http.Response.StatusCode = 201;
        request.Http.Response.Headers["x-ms-snapshot"] = saved.Snapshot;
        request.Http.Response.Headers["x-ms-request-server-encrypted"] = "true";
    }

    /// <summary>The time is the identity of a snapshot. Another one with the same time may have been deleted and come back.</summary>
    private string NewSnapshotTime() => XmlBody.Iso8601(new DateTimeOffset(storage.NextTick(), TimeSpan.Zero));

    private static BlobRow AddSnapshot(WriteDb db, BlobRow blob, string time)
    {
        var snapshot = db.SaveBlob(blob with
        {
            Id = 0, Snapshot = time, Lease = null, Expires = null,
            State = blob.State.WithoutProtection() with { VersionId = null }
        });
        db.CopyExtents(blob.Id, snapshot.Id);
        return snapshot;
    }

    private async Task LeaseBlob(StorageRequest request, Grant grant)
    {
        var (blob, result) = await storage.Database.WriteAsync(db =>
        {
            var container = db.GetContainer(ContainerOf(request));
            var current = CheckIncremental(db.GetBlob(container.Id, BlobOf(request)), request);
            Conditions.FromRequest(request).CheckWrite(current.ETag, current.LastModified, MatchTags(container.Name, current.Tags));
            var outcome = ApplyLease(request, current.Lease);
            return (db.SaveBlob(current with { Lease = outcome.Lease }), outcome);
        });
        WriteVersionHeaders(request.Http.Response, blob.ETag, blob.LastModified);
        WriteLeaseResult(request.Http.Response, result);
    }

    private async Task DeleteBlob(StorageRequest request, Grant grant)
    {
        var snapshots = request.Header("x-ms-delete-snapshots");
        if (snapshots is not (null or "include" or "only"))
            throw StorageException.InvalidHeader("x-ms-delete-snapshots", snapshots);
        var retention = await RetentionAsync(request);
        var permanent = await storage.Database.WriteAsync(db =>
        {
            if (request.HasQuery("snapshot") || request.HasQuery("versionid"))
            {
                if (snapshots is not null)
                    throw StorageException.InvalidHeader("x-ms-delete-snapshots", snapshots);
                var addressed = OpenForAnnotation(db, request);
                return addressed.Kind is not BlobKind.Current
                    ? retention.Remove(db, addressed)
                    : throw new StorageException(403, "OperationNotAllowedOnRootBlob", "The current version can only be deleted as the blob itself, without its version id.");
            }

            var blob = OpenForWrite(db, request).Blob;
            if (blob.State.Directory && db.HasChildren(blob.ContainerId, blob.Name))
                throw DirectoryNotEmpty();
            var existing = db.Snapshots(blob.ContainerId, blob.Name);
            if (existing.Count > 0 && snapshots is null)
                throw new StorageException(409, "SnapshotsPresent", "This operation is not permitted because the blob has snapshots.");
            var gone = true;
            foreach (var snapshot in existing)
                gone &= retention.Remove(db, snapshot);
            if (snapshots is not "only")
                gone &= retention.Remove(db, blob);
            return gone;
        });
        request.Http.Response.StatusCode = 202;
        request.Http.Response.Headers["x-ms-delete-type-permanent"] = permanent ? "true" : "false";
    }
}
