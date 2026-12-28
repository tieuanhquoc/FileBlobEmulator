using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Decides what happens to a blob that is replaced or deleted. Every operation that does either goes through here. What
/// is kept becomes a row under another key, see <see cref="BlobKeys"/>. Its content is neither copied nor touched.
/// </summary>
/// <param name="storage">Gives out times that never repeat, so no two kept rows of a blob have the same key.</param>
/// <param name="versioning">Replaced and deleted blobs become older versions.</param>
/// <param name="deletedDays">Days during which something deleted can be restored, 0 to delete for good.</param>
/// <param name="now">Time of the request.</param>
internal sealed class BlobRetention(StorageEngine storage, bool versioning, int deletedDays, DateTimeOffset now)
{
    /// <summary>Id of the version that a change creates, null when versioning is off.</summary>
    public string? NewVersionId() => versioning ? NewMoment() : null;

    /// <summary>A version stays one after versioning was turned off, so replacing it keeps it too.</summary>
    public bool KeepsVersion(BlobRow blob) => versioning || blob.State.VersionId is not null;

    /// <summary>
    /// Makes room for new content under the name of a blob. When this returns false, nothing is kept and the row of the
    /// blob has to be used again.
    /// </summary>
    public bool Replace(WriteDb db, BlobRow blob)
    {
        if (KeepsVersion(blob))
        {
            // The old version stays protected, therefore replacing a protected blob loses nothing.
            BecomeVersion(db, blob);
            return true;
        }

        BlobProtection.Check(blob, now);
        if (deletedDays == 0)
            return false;
        Delete(db, blob, BlobKeys.DeletedSnapshot + NewMoment());
        return true;
    }

    /// <summary>A new blob takes the place of a deleted one, which from now on is restored as a snapshot.</summary>
    public void ReplaceDeleted(WriteDb db, long containerId, string name)
    {
        if (deletedDays == 0)
            return;
        foreach (var deleted in db.Kept(containerId, name, BlobKeys.DeletedBlob))
            db.MoveBlob(deleted, BlobKeys.DeletedSnapshot + deleted.Moment, deleted.State, deleted.Expires);
    }

    /// <summary>Deletes a blob, a snapshot or a version. Returns true when it is gone for good.</summary>
    public bool Remove(WriteDb db, BlobRow blob)
    {
        BlobProtection.Check(blob, now);
        if (blob.Kind is BlobKind.Current && KeepsVersion(blob))
        {
            BecomeVersion(db, blob);
            return false;
        }

        if (deletedDays == 0)
        {
            db.DeleteBlob(blob.Id);
            return true;
        }

        if (blob.Kind is BlobKind.Current)
            ReplaceDeleted(db, blob.ContainerId, blob.Name);
        Delete(db, blob, blob.Kind switch
        {
            BlobKind.Current => BlobKeys.DeletedBlob + NewMoment(),
            BlobKind.Snapshot => BlobKeys.DeletedSnapshot + blob.Moment,
            BlobKind.Version => BlobKeys.DeletedVersion + blob.Moment,
            _ => throw new InvalidOperationException($"{blob.Kind} is already deleted.")
        });
        return false;
    }

    /// <summary>Restores everything that was deleted of a blob. Returns false when there is no trace of it.</summary>
    public bool Restore(WriteDb db, long containerId, string name)
    {
        var current = db.FindLiving(containerId, name, now);
        var found = current is not null || db.Kept(containerId, name, BlobKeys.Version).Count > 0;
        // The one deleted last becomes the blob again, unless there is a new one.
        foreach (var blob in Restorable(BlobKeys.DeletedBlob).AsEnumerable().Reverse())
        {
            Put(blob, current is null ? Schema.BaseBlob : blob.Moment);
            current = blob;
        }

        foreach (var snapshot in Restorable(BlobKeys.DeletedSnapshot))
            Put(snapshot, snapshot.Moment);
        foreach (var version in Restorable(BlobKeys.DeletedVersion))
            Put(version, BlobKeys.Version + version.Moment);
        return found;

        List<BlobRow> Restorable(string prefix) => db.Kept(containerId, name, prefix).FindAll(row => !row.IsExpired(now));

        void Put(BlobRow row, string key)
        {
            db.MoveBlob(row, key, row.State with { Deleted = null }, null);
            found = true;
        }
    }

    private void BecomeVersion(WriteDb db, BlobRow blob)
    {
        // A blob from before versioning has no id yet.
        var id = blob.State.VersionId ?? NewMoment();
        db.MoveBlob(blob, BlobKeys.Version + id, blob.State with { VersionId = id }, null);
    }

    private void Delete(WriteDb db, BlobRow blob, string key) =>
        db.MoveBlob(blob, key, blob.State with { Deleted = now }, now.AddDays(deletedDays));

    private string NewMoment() => XmlBody.Iso8601(new DateTimeOffset(storage.NextTick(), TimeSpan.Zero));
}

/// <summary>Legal holds and retention dates.</summary>
internal static class BlobProtection
{
    public const string HoldHeader = "x-ms-legal-hold";
    public const string UntilHeader = "x-ms-immutability-policy-until-date";
    public const string ModeHeader = "x-ms-immutability-policy-mode";

    /// <summary>Refuses to change or delete a protected blob.</summary>
    public static void Check(BlobRow blob, DateTimeOffset now)
    {
        if (blob.State.LegalHold)
            throw new StorageException(409, "BlobImmutableDueToLegalHold", "This operation is not permitted as the blob is immutable due to one or more legal holds.");
        if (blob.State.ProtectedUntil() > now.Ticks)
            throw ImmutableDueToPolicy();
    }

    /// <summary>The protection that a new blob is created with.</summary>
    public static BlobState WithProtection(this BlobState state, StorageRequest request)
    {
        state = state with { LegalHold = HoldOf(request) ?? false };
        return request.Header(UntilHeader) is null && request.Header(ModeHeader) is null ? state : state.WithPolicy(request);
    }

    public static BlobState WithoutProtection(this BlobState state) => state with { LegalHold = false, ImmutableUntil = null, ImmutableLocked = false };

    /// <summary>Applies a retention date. One that is locked can only be extended.</summary>
    public static BlobState WithPolicy(this BlobState state, StorageRequest request)
    {
        var text = request.Header(UntilHeader) ?? throw StorageException.MissingHeader(UntilHeader);
        var locked = request.Header(ModeHeader)?.ToUpperInvariant() switch
        {
            null or "" or "UNLOCKED" => false,
            "LOCKED" => true,
            _ => throw StorageException.InvalidHeader(ModeHeader, request.Header(ModeHeader))
        };
        if (request.DateHeader(UntilHeader) is not { } until || until <= request.Now)
            throw StorageException.InvalidHeader(UntilHeader, text);
        if (state.ImmutableLocked && (!locked || until < state.ImmutableUntil))
            throw ImmutableDueToPolicy();
        return state with { ImmutableUntil = until, ImmutableLocked = locked };
    }

    public static BlobState WithoutPolicy(this BlobState state) => state.ImmutableLocked
        ? throw ImmutableDueToPolicy()
        : state with { ImmutableUntil = null };

    public static bool? HoldOf(StorageRequest request) => request.Header(HoldHeader)?.ToUpperInvariant() switch
    {
        null or "" => null,
        "TRUE" => true,
        "FALSE" => false,
        _ => throw StorageException.InvalidHeader(HoldHeader, request.Header(HoldHeader))
    };

    public static string ModeOf(BlobState state) => state.ImmutableLocked ? "locked" : "unlocked";

    private static StorageException ImmutableDueToPolicy() =>
        new(409, "BlobImmutableDueToPolicy", "This operation is not permitted as the blob is immutable due to a policy.");
}
