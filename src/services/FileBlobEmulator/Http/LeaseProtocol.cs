using System.Xml.Linq;
using FileBlobEmulator.Blob;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Http;

/// <summary>What a lease operation did.</summary>
internal sealed record LeaseResult(Lease? Lease, int Status, int? RemainingSeconds = null);

/// <summary>Headers and XML of leases, which are the same for containers, blobs, shares and files.</summary>
internal static class LeaseProtocol
{
    /// <summary>Headers of the lease operations. Every other operation only gets the id of a lease.</summary>
    public static readonly string[] Headers =
        ["x-ms-lease-action", "x-ms-lease-duration", "x-ms-lease-break-period", "x-ms-proposed-lease-id"];

    public static bool IsBreak(StorageRequest request) =>
        string.Equals(request.Header("x-ms-lease-action"), "break", StringComparison.OrdinalIgnoreCase);

    public static LeaseResult ApplyLease(StorageRequest request, Lease? current)
    {
        var action = request.Header("x-ms-lease-action");
#pragma warning disable CA1308 // Protocol values are lower case.
        return action?.ToLowerInvariant() switch
#pragma warning restore CA1308
        {
            "acquire" => new LeaseResult(Lease.Acquire(current, request.LongHeader("x-ms-lease-duration"), request.Header("x-ms-proposed-lease-id"), request.Now), 201),
            "renew" => new LeaseResult(Lease.Renew(current, LeaseId(), request.Now), 200),
            "change" => new LeaseResult(Lease.Change(current, LeaseId(),
                request.Header("x-ms-proposed-lease-id") ?? throw StorageException.MissingHeader("x-ms-proposed-lease-id"), request.Now), 200),
            "release" => new LeaseResult(Lease.Release(current, LeaseId()), 200),
            "break" => Break(),
            _ => throw StorageException.InvalidHeader("x-ms-lease-action", action)
        };

        string LeaseId() => request.Header("x-ms-lease-id") ?? throw StorageException.MissingHeader("x-ms-lease-id");

        LeaseResult Break()
        {
            var (lease, remaining) = Lease.Break(current, request.LongHeader("x-ms-lease-break-period"), request.Now);
            return new LeaseResult(lease, 202, remaining);
        }
    }

    public static void WriteLeaseResult(HttpResponse response, LeaseResult result)
    {
        response.StatusCode = result.Status;
        if (result.RemainingSeconds is { } seconds)
            response.Headers["x-ms-lease-time"] = Text(seconds);
        else if (result.Lease is not null)
            response.Headers["x-ms-lease-id"] = result.Lease.Id;
    }

    public static void WriteLeaseHeaders(IHeaderDictionary headers, Lease? lease, DateTimeOffset now)
    {
        var (status, state, duration) = LeaseText(lease, now);
        headers["x-ms-lease-status"] = status;
        headers["x-ms-lease-state"] = state;
        if (duration is not null)
            headers["x-ms-lease-duration"] = duration;
    }

    public static IEnumerable<XElement> LeaseXml(Lease? lease, DateTimeOffset now)
    {
        var (status, state, duration) = LeaseText(lease, now);
        yield return new XElement("LeaseStatus", status);
        yield return new XElement("LeaseState", state);
        if (duration is not null)
            yield return new XElement("LeaseDuration", duration);
    }

    private static (string Status, string State, string? Duration) LeaseText(Lease? lease, DateTimeOffset now) =>
        Lease.StateOf(lease, now) switch
        {
            LeaseState.Leased => ("locked", "leased", lease!.Seconds == -1 ? "infinite" : "fixed"),
            LeaseState.Breaking => ("locked", "breaking", null),
            LeaseState.Broken => ("unlocked", "broken", null),
            LeaseState.Expired => ("unlocked", "expired", null),
            _ => ("unlocked", "available", null)
        };
}
