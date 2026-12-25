using System.Text.Json;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Blob;

public enum LeaseState
{
    Available,
    Leased,
    Expired,
    Breaking,
    Broken
}

/// <summary>
/// Lease of a container or blob. Expiry and breaking follow from the stored times, so nothing has to run in the
/// background.
/// </summary>
/// <param name="Id">Current lease id.</param>
/// <param name="Seconds">Duration, or -1 for an infinite lease.</param>
/// <param name="Expires">End of a fixed lease.</param>
/// <param name="BreaksAt">Set once the lease is being broken.</param>
public sealed record Lease(string Id, int Seconds, DateTimeOffset? Expires, DateTimeOffset? BreaksAt)
{
    public static Lease? Load(string? json) => json is null ? null : JsonSerializer.Deserialize<Lease>(json);
    public static string? Save(Lease? lease) => lease is null ? null : JsonSerializer.Serialize(lease);

    public static LeaseState StateOf(Lease? lease, DateTimeOffset now) => lease switch
    {
        null => LeaseState.Available,
        { BreaksAt: { } breaks } => breaks > now ? LeaseState.Breaking : LeaseState.Broken,
        { Expires: { } expires } when expires <= now => LeaseState.Expired,
        _ => LeaseState.Leased
    };

    public static bool IsLocked(Lease? lease, DateTimeOffset now) => StateOf(lease, now) is LeaseState.Leased or LeaseState.Breaking;

    public static Lease Acquire(Lease? current, long? seconds, string? proposedId, DateTimeOffset now)
    {
        if (seconds is null or (not -1 and (< 15 or > 60)))
            throw StorageException.InvalidHeader("x-ms-lease-duration", seconds?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        proposedId = proposedId is null ? Guid.NewGuid().ToString() : CheckId("x-ms-proposed-lease-id", proposedId);
        var sameId = current is not null && SameId(current.Id, proposedId);
        switch (StateOf(current, now))
        {
            case LeaseState.Breaking when sameId:
                throw Conflict("LeaseIsBreakingAndCannotBeAcquired", "The lease ID matched, but the lease is currently in breaking state and cannot be acquired until it is broken.");
            case LeaseState.Leased when !sameId:
            case LeaseState.Breaking:
                throw Conflict("LeaseAlreadyPresent", "There is already a lease present.");
            default:
                return new Lease(proposedId, (int)seconds, seconds == -1 ? null : now.AddSeconds((double)seconds), null);
        }
    }

    public static Lease Renew(Lease? current, string id, DateTimeOffset now)
    {
        if (current is null || !SameId(current.Id, id))
            throw IdMismatch();
        return StateOf(current, now) switch
        {
            LeaseState.Breaking or LeaseState.Broken =>
                throw Conflict("LeaseIsBrokenAndCannotBeRenewed", "The lease ID matched, but the lease has been broken explicitly and cannot be renewed."),
            _ => current with { Expires = current.Seconds == -1 ? null : now.AddSeconds(current.Seconds) }
        };
    }

    public static Lease Change(Lease? current, string id, string proposedId, DateTimeOffset now)
    {
        CheckId("x-ms-proposed-lease-id", proposedId);
        switch (StateOf(current, now))
        {
            case LeaseState.Available or LeaseState.Expired or LeaseState.Broken:
                throw NotPresent();
            case LeaseState.Breaking:
                throw Conflict("LeaseIsBreakingAndCannotBeChanged", "The lease ID matched, but the lease is currently in breaking state and cannot be changed.");
        }

        // Repeating a change that already happened succeeds, so a client can safely retry.
        return SameId(current!.Id, id) || SameId(current.Id, proposedId) ? current with { Id = proposedId } : throw IdMismatch();
    }

    public static Lease? Release(Lease? current, string id) => current is not null && SameId(current.Id, id) ? null : throw IdMismatch();

    /// <summary>Returns the new lease and the seconds until it is broken.</summary>
    public static (Lease Lease, int Remaining) Break(Lease? current, long? period, DateTimeOffset now)
    {
        if (period is < 0 or > 60)
            throw StorageException.InvalidHeader("x-ms-lease-break-period", period.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var state = StateOf(current, now);
        if (state == LeaseState.Available)
            throw NotPresent();
        if (state is LeaseState.Expired or LeaseState.Broken)
            return (current! with { BreaksAt = now }, 0);

        // Without a period, a fixed lease runs out normally and an infinite one ends now.
        var natural = state == LeaseState.Breaking ? current!.BreaksAt : current!.Expires;
        var requested = period is null ? (DateTimeOffset?)null : now.AddSeconds((double)period);
        var breaks = (natural, requested) switch
        {
            (null, null) => now,
            ({ } end, null) => end,
            (null, { } end) => end,
            ({ } first, { } second) => first < second ? first : second
        };
        return (current with { BreaksAt = breaks }, (int)Math.Ceiling(Math.Max(0, (breaks - now).TotalSeconds)));
    }

    /// <summary>Checks the lease header of a change to the resource. Returns the lease to keep.</summary>
    public static Lease? CheckWrite(Lease? lease, string? id, string subject, DateTimeOffset now)
    {
        if (!IsLocked(lease, now))
        {
            return id is null
                ? null
                : throw new StorageException(412, $"LeaseNotPresentWith{subject}Operation", $"There is currently no lease on the {subject}.");
        }

        if (id is null)
            throw new StorageException(412, "LeaseIdMissing", $"There is currently a lease on the {subject} and no lease ID was specified in the request.");
        CheckMatch(lease!, id, subject);
        return lease;
    }

    /// <summary>A read needs no lease id, but one that is given has to match.</summary>
    public static void CheckRead(Lease? lease, string? id, string subject, DateTimeOffset now)
    {
        if (id is null)
            return;
        if (!IsLocked(lease, now))
            throw new StorageException(412, $"LeaseNotPresentWith{subject}Operation", $"There is currently no lease on the {subject}.");
        CheckMatch(lease!, id, subject);
    }

    private static void CheckMatch(Lease lease, string id, string subject)
    {
        if (!SameId(lease.Id, id))
            throw new StorageException(412, $"LeaseIdMismatchWith{subject}Operation", $"The lease ID specified did not match the lease ID for the {subject}.");
    }

    private static string CheckId(string header, string id) => Guid.TryParse(id, out _) ? id : throw StorageException.InvalidHeader(header, id);
    private static bool SameId(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
    private static StorageException Conflict(string code, string message) => new(409, code, message);
    private static StorageException NotPresent() => Conflict("LeaseNotPresentWithLeaseOperation", "There is currently no lease present.");
    private static StorageException IdMismatch() => Conflict("LeaseIdMismatchWithLeaseOperation", "The lease ID specified did not match the lease ID for the resource.");
}
