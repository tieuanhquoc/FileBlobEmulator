namespace FileBlobEmulator.Http;

/// <summary>HTTP preconditions. The same class serves target and copy source, which use different header names.</summary>
public sealed record Conditions(
    string? IfMatch,
    string? IfNoneMatch,
    DateTimeOffset? IfModifiedSince,
    DateTimeOffset? IfUnmodifiedSince,
    string? IfTags)
{
    public static readonly Conditions None = new(null, null, null, null, null);

    public bool RequiresAbsence => string.Equals(IfNoneMatch, "*", StringComparison.Ordinal);

    public static Conditions FromRequest(StorageRequest request) => new(
        Value(request, "If-Match"), Value(request, "If-None-Match"),
        request.DateHeader("If-Modified-Since"), request.DateHeader("If-Unmodified-Since"), Value(request, "x-ms-if-tags"));

    public static Conditions FromSource(StorageRequest request) => new(
        Value(request, "x-ms-source-if-match"), Value(request, "x-ms-source-if-none-match"),
        request.DateHeader("x-ms-source-if-modified-since"), request.DateHeader("x-ms-source-if-unmodified-since"),
        Value(request, "x-ms-source-if-tags"));

    /// <summary>Checks a read. "Not changed" is 304 for reads and 412 for everything else.</summary>
    public void CheckRead(string etag, DateTimeOffset lastModified, Func<string, bool> matchesTags) =>
        Check(etag, lastModified, matchesTags, () => new StorageException(304, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met."));

    /// <summary>Checks a change. Pass a null ETag when the resource does not exist.</summary>
    public void CheckWrite(string? etag, DateTimeOffset lastModified, Func<string, bool> matchesTags)
    {
        if (etag is null)
        {
            if (IfMatch is not null || IfTags is not null)
                throw StorageException.ConditionNotMet();
            return;
        }

        Check(etag, lastModified, matchesTags, StorageException.ConditionNotMet);
    }

    private void Check(string etag, DateTimeOffset lastModified, Func<string, bool> matchesTags, Func<StorageException> notChanged)
    {
        // Headers carry whole seconds.
        var modified = lastModified.AddTicks(-(lastModified.Ticks % TimeSpan.TicksPerSecond));
        if (IfMatch is not null && !Matches(IfMatch, etag))
            throw StorageException.ConditionNotMet();
        if (IfMatch is null && IfUnmodifiedSince is { } unmodifiedSince && modified > unmodifiedSince)
            throw StorageException.ConditionNotMet();
        if (IfNoneMatch is not null && Matches(IfNoneMatch, etag))
            throw notChanged();
        if (IfNoneMatch is null && IfModifiedSince is { } modifiedSince && modified <= modifiedSince)
            throw notChanged();
        if (IfTags is not null && !matchesTags(IfTags))
            throw StorageException.ConditionNotMet();
    }

    private static bool Matches(string list, string etag) =>
        list.Split(',', StringSplitOptions.TrimEntries).Any(candidate =>
            candidate is "*" || candidate.Trim('"').Equals(etag.Trim('"'), StringComparison.OrdinalIgnoreCase));

    private static string? Value(StorageRequest request, string name) => request.Header(name) is { Length: > 0 } value ? value : null;
}
