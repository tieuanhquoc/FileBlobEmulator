using System.Collections.Concurrent;
using System.Security.Cryptography;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.Shares.Models;

namespace StorageMigrator;

/// <summary>One version of a blob, wherever it comes from.</summary>
internal sealed record SourceBlob(BlobType Type, long Length, BlobHttpHeaders Headers, IDictionary<string, string> Metadata, Func<Task<CheckedStream>> OpenAsync)
{
    public IDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Tier { get; init; }
    public bool IsSealed { get; init; }
    public long SequenceNumber { get; init; }

    /// <summary>An empty folder, as Azure and the web page of the server show it.</summary>
    public static SourceBlob Folder() => new(BlobType.Block, 0, new BlobHttpHeaders(), new Dictionary<string, string>(StringComparer.Ordinal) { ["hdi_isfolder"] = "true" },
        () => Task.FromResult(new CheckedStream(Stream.Null, 0, null)));
}

/// <summary>
/// The headers that a download returns, for blobs and files alike. Everything that is copied has to be compared too: a
/// file with the right content and the wrong encoding or type does not open.
/// </summary>
internal sealed record ContentHeaders(string Type, string Encoding, string Language, string Disposition, string CacheControl)
{
    public static ContentHeaders Of(BlobHttpHeaders headers) =>
        Create(headers.ContentType, headers.ContentEncoding, headers.ContentLanguage, headers.ContentDisposition, headers.CacheControl);

    public static ContentHeaders Of(BlobProperties blob) =>
        Create(blob.ContentType, blob.ContentEncoding, blob.ContentLanguage, blob.ContentDisposition, blob.CacheControl);

    public static ContentHeaders Of(ShareFileProperties file) => Create(
        file.ContentType, string.Join(", ", file.ContentEncoding ?? []), string.Join(", ", file.ContentLanguage ?? []), file.ContentDisposition, file.CacheControl);

    // Services return this type for content that was stored without one.
    private static ContentHeaders Create(string? type, string? encoding, string? language, string? disposition, string? cacheControl) =>
        new(string.IsNullOrEmpty(type) ? "application/octet-stream" : type, encoding ?? "", language ?? "", disposition ?? "", cacheControl ?? "");
}

/// <summary>Writes blobs to a container of the target, and reads each one back to compare it.</summary>
internal sealed class TargetContainer
{
    // Append blocks and page writes of up to 4 MiB are accepted by every API version.
    private const int PartSize = 4 * 1024 * 1024;

    // Each blob keeps this much in memory while it is copied, and several are copied at once.
    private static readonly StorageTransferOptions Transfer = new() { InitialTransferSize = PartSize, MaximumTransferSize = 2 * PartSize, MaximumConcurrency = 2 };

    private readonly BlobContainerClient _client;
    private readonly MigrationReport _report;
    private readonly Journal _journal;
    private readonly MigrationOptions _options;
    private readonly string _folder;
    private readonly string _source;
    private readonly ConcurrentDictionary<string, string>? _placesTaken;

    // By the names in the target.
    private readonly Dictionary<string, Existing> _existing;

    // Two sources can go to the same container, and what came from one must not count as a copy of the other.
    private readonly string _prefix;

    // Names in the source of the blobs that the target has now.
    private readonly ConcurrentDictionary<string, bool> _here = new(StringComparer.Ordinal);

    private TargetContainer(
        BlobContainerClient client, string folder, string source, MigrationReport report, Journal journal, MigrationOptions options, Dictionary<string, Existing> existing)
    {
        _client = client;
        _folder = folder;
        _source = source;
        _report = report;
        _journal = journal;
        _options = options;
        _existing = existing;
        _placesTaken = options.Selection.PlacesTakenIn(client.Name);
        // Encoded, because a folder can have any character, also those that separate the parts.
        _prefix = $"blob {client.Name}{(folder.Length == 0 ? "" : "/" + Uri.EscapeDataString(folder))} < {source}/";
    }

    /// <summary>Called with the name in the source for each blob that was written, before the journal says that it is complete.</summary>
    public Func<string, Task> OnWritten { get; set; } = _ => Task.CompletedTask;

    /// <summary>Whether the target has the blob as it is in the source. Otherwise what is there belongs to somebody else.</summary>
    public bool Has(string sourceName) => _here.ContainsKey(sourceName);

    /// <summary>Creates a container that is not there yet, and returns whether it did.</summary>
    public static async Task<bool> CreateMissingAsync(BlobContainerClient client, IDictionary<string, string>? metadata, MigrationOptions options)
    {
        if (await client.CreateIfNotExistsAsync(PublicAccessType.None, metadata) is null)
            return false;
        try
        {
            await options.OnContainerCreated(client.Name);
            return true;
        }
        catch
        {
            // It is still empty. The next run would take it for one that was ready before.
            await client.DeleteAsync();
            throw;
        }
    }

    /// <summary>Looks up what is in the container, which has to exist.</summary>
    /// <param name="client">The container.</param>
    /// <param name="folder">Goes in front of the names of all blobs.</param>
    /// <param name="source">Name of the container or bucket that is copied to it.</param>
    /// <param name="report">Receives the counts.</param>
    /// <param name="journal">Knows what earlier runs have copied.</param>
    /// <param name="options">Says whether to replace what this tool did not write.</param>
    public static async Task<TargetContainer> OpenAsync(
        BlobContainerClient client, string folder, string source, MigrationReport report, Journal journal, MigrationOptions options)
    {
        var existing = new Dictionary<string, Existing>(StringComparer.Ordinal);
        await foreach (var blob in client.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata, States = BlobStates.Snapshots, Prefix = folder }))
        {
            var known = existing.GetValueOrDefault(blob.Name) ?? new Existing(null, null, [], null);
            existing[blob.Name] = blob.Snapshot is { } snapshot
                ? known with { Snapshots = [.. known.Snapshots, snapshot] }
                : known with { ETag = blob.Properties.ETag!.Value.ToString("H"), Type = blob.Properties.BlobType, Mark = blob.Metadata.TryGetValue(Journal.Mark, out var mark) ? mark : null };
        }

        return new TargetContainer(client, folder, source, report, journal, options, existing);
    }

    /// <summary>
    /// Refuses a name that would arrive as another one. The address of a blob is a URL, and the SDK or the URL itself
    /// leaves out some slashes and shortens parts such as .. before it is sent.
    /// </summary>
    public static void CheckName(BlobContainerClient container, string name)
    {
        var path = container.GetBlobClient(name).Uri.AbsolutePath;
        var parent = container.Uri.AbsolutePath.TrimEnd('/') + "/";
        if (!path.StartsWith(parent, StringComparison.Ordinal) || !Uri.UnescapeDataString(path[parent.Length..]).Equals(name, StringComparison.Ordinal))
            throw new InvalidDataException("the name would change on its way, because it begins or ends with a slash or has parts such as '..'. Rename it in the source");
    }

    /// <summary>Says that the source still has a name which needs no copy of its own now.</summary>
    public void See(string sourceName) => _journal.See(_prefix + sourceName);

    /// <param name="sourceName">Name of the blob in the source.</param>
    /// <param name="signature">Changes when anything about the blob changes in the source.</param>
    /// <param name="versions">Snapshots from old to new, and the blob itself last.</param>
    public async Task CopyAsync(string sourceName, string signature, IReadOnlyList<Func<Task<SourceBlob>>> versions)
    {
        var name = _folder + sourceName;
        CheckName(_client, name);
        if (_placesTaken?.TryAdd(name, _source) is false)
            throw new InvalidDataException($"{_placesTaken[name]} has a blob for the same place, {_client.Name}/{name}. Choose another folder for one of them");
        var key = _prefix + sourceName;
        var existing = _existing.GetValueOrDefault(name);
        switch (_journal.Decide(key, signature, existing?.Identity))
        {
            case Decision.Unchanged:
                _report.Count("blobs unchanged since the last run");
                _here.TryAdd(sourceName, true);
                return;
            case Decision.Compare when await IsSameAsync(name, versions, existing!):
                _journal.Finish(key, signature, existing!.Identity!);
                _report.Count("blobs already there");
                _here.TryAdd(sourceName, true);
                return;
            case Decision.Compare when !_options.Overwrite && !(_journal.IsHalfWritten(key, existing!.Mark) && await IsBeginningAsync(name, versions, existing)):
                throw new InvalidDataException($"the target has a different blob with this name, {_options.Advice.Replace}");
        }

        var blobs = new List<SourceBlob>();
        foreach (var version in versions)
            blobs.Add(await version());
        // A plain blob replaces the old one in a single step at the end of the upload.
        var isOneStep = blobs is [{ Type: BlobType.Block }] && existing is null or { Type: BlobType.Block, Snapshots.Count: 0 };
        var written = isOneStep ? await WriteAtOnceAsync(name, blobs[0], existing) : await WriteVersionsAsync(name, blobs, existing, _journal.Begin(key));
        await OnWritten(sourceName);
        _journal.Finish(key, signature, written);
        _here.TryAdd(sourceName, true);
        _report.Count("blobs");
        _report.Count("bytes", blobs.Sum(blob => blob.Length));
        if (blobs.Count > 1)
            _report.Count("snapshots", blobs.Count - 1);
    }

    /// <summary>Tells which blobs were copied by an earlier run and are gone from the source now.</summary>
    public void ReportMissing()
    {
        foreach (var key in _journal.Missing(_prefix).Where(key => _existing.ContainsKey(_folder + key[_prefix.Length..])))
            _report.Note($"{key} is no longer in the source, the copy in the target was kept");
    }

    // Every change of the target names the state that it was decided on, because others use the target at the same time.
    private static T Only<T>(T conditions, ETag? expected) where T : BlobRequestConditions
    {
        if (expected is { } etag)
            conditions.IfMatch = etag;
        else
            conditions.IfNoneMatch = ETag.All;
        return conditions;
    }

    private static async Task<T> WhenUntouchedAsync<T>(Task<T> change)
    {
        try
        {
            return await change;
        }
        catch (RequestFailedException ex) when (ex.ErrorCode is "ConditionNotMet" or "TargetConditionNotMet" or "BlobAlreadyExists" or "SnapshotsPresent")
        {
            throw SomebodyElse(ex);
        }
    }

    private static InvalidDataException SomebodyElse(Exception? reason = null) =>
        new("somebody else has written to this name in the target during the copy, and that was kept. Run it again to compare both", reason);

    /// <summary>Deletes a blob with its snapshots, unless anybody has changed it or taken a snapshot since it was listed.</summary>
    private async Task DeleteAsync(string name, ETag etag, List<string> known)
    {
        var conditions = Only(new BlobRequestConditions(), etag);
        // Without snapshots, the service itself refuses when there is one by now. Otherwise it can only be looked up just before.
        var snapshots = DeleteSnapshotsOption.None;
        if (known.Count > 0)
        {
            snapshots = DeleteSnapshotsOption.IncludeSnapshots;
            var now = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var blob in _client.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = name }))
            {
                if (blob.Snapshot is not null && blob.Name.Equals(name, StringComparison.Ordinal))
                    now.Add(blob.Snapshot);
            }

            if (!now.SetEquals(known))
                throw SomebodyElse();
        }

        await WhenUntouchedAsync(_client.GetBlobBaseClient(name).DeleteIfExistsAsync(snapshots, conditions));
    }

    /// <summary>These writing methods return what identifies the blob in the target from now on.</summary>
    private async Task<string> WriteAtOnceAsync(string name, SourceBlob blob, Existing? existing)
    {
        var target = _client.GetBlobBaseClient(name);
        var (hash, etag) = await WriteAsync(name, blob, blob.Metadata, existing?.ETag is { } old ? new ETag(old) : null);
        if (SameBytes(hash, await HashAsync(target)))
            return Existing.Identify(etag.ToString("H"), []);
        await DeleteOwnAsync(name, etag, []);
        throw new InvalidDataException("the copy differs from the source after writing");
    }

    private async Task<string> WriteVersionsAsync(string name, List<SourceBlob> blobs, Existing? existing, string mark)
    {
        var target = _client.GetBlobBaseClient(name);
        if (existing is not null)
        {
            // Everything old goes first, so it has to be certain that the source can be read.
            foreach (var blob in blobs)
                await HashAsync(blob);
            await DeleteAsync(name, new ETag(existing.ETag!), existing.Snapshots);
        }

        var marked = new Dictionary<string, string>(StringComparer.Ordinal) { [Journal.Mark] = mark };
        var snapshots = new List<string>();
        ETag? etag = null;
        try
        {
            foreach (var blob in blobs)
            {
                (var hash, etag) = await WriteAsync(name, blob, marked, etag, written => etag = written);
                if (!SameBytes(hash, await HashAsync(target)))
                    throw new InvalidDataException("the copy differs from the source after writing");
                etag = (await WhenUntouchedAsync(target.SetMetadataAsync(blob.Metadata, Only(new BlobRequestConditions(), etag)))).Value.ETag;
                if (blob == blobs[^1])
                    break;
                var snapshot = (await WhenUntouchedAsync(target.CreateSnapshotAsync(conditions: Only(new BlobRequestConditions(), etag)))).Value;
                snapshots.Add(snapshot.Snapshot);
                etag = snapshot.ETag;
                // The next version is still missing.
                etag = (await WhenUntouchedAsync(target.SetMetadataAsync(marked, Only(new BlobRequestConditions(), etag)))).Value.ETag;
            }

            return Existing.Identify(etag!.Value.ToString("H"), snapshots);
        }
        catch when (etag is not null)
        {
            // Half a blob, or one without its latest version, must not look like a copy.
            await DeleteOwnAsync(name, etag.Value, snapshots);
            throw;
        }
    }

    /// <summary>Deletes what this run has written, unless somebody else has changed it since.</summary>
    private async Task DeleteOwnAsync(string name, ETag etag, List<string> snapshots)
    {
        try
        {
            await DeleteAsync(name, etag, snapshots);
        }
        catch (Exception)
        {
            // The reason why it had to go says more. The next run compares what is left.
        }
    }

    /// <param name="name">Name in the target.</param>
    /// <param name="blob">What to write.</param>
    /// <param name="metadata">Stands in place of that of the blob.</param>
    /// <param name="expected">What the target has now, null for nothing.</param>
    /// <param name="onStep">Hears about each step that has changed the target.</param>
    private async Task<(byte[] Hash, ETag ETag)> WriteAsync(string name, SourceBlob blob, IDictionary<string, string> metadata, ETag? expected, Action<ETag>? onStep = null)
    {
        await using var content = await blob.OpenAsync();
        ETag etag = default;
        void Written(ETag now)
        {
            etag = now;
            onStep?.Invoke(now);
        }

        switch (blob.Type)
        {
            case BlobType.Block:
                Written((await WhenUntouchedAsync(_client.GetBlobClient(name).UploadAsync(content, new BlobUploadOptions
                {
                    HttpHeaders = blob.Headers, Metadata = metadata, Tags = blob.Tags, TransferOptions = Transfer, Conditions = Only(new BlobRequestConditions(), expected),
                    AccessTier = blob.Tier is { } tier ? new AccessTier(tier) : default(AccessTier?)
                }))).Value.ETag);
                break;
            case BlobType.Append:
                var append = _client.GetAppendBlobClient(name);
                Written((await WhenUntouchedAsync(append.CreateAsync(new AppendBlobCreateOptions
                {
                    HttpHeaders = blob.Headers, Metadata = metadata, Tags = blob.Tags, Conditions = Only(new AppendBlobRequestConditions(), expected)
                }))).Value.ETag);
                await ForEachPartAsync(content, skipZeros: false, async (part, _) =>
                    Written((await WhenUntouchedAsync(append.AppendBlockAsync(part, new AppendBlobAppendBlockOptions { Conditions = Only(new AppendBlobRequestConditions(), etag) }))).Value.ETag));
                if (blob.IsSealed)
                    Written((await WhenUntouchedAsync(append.SealAsync(Only(new AppendBlobRequestConditions(), etag)))).Value.ETag);
                break;
            case BlobType.Page:
                var page = _client.GetPageBlobClient(name);
                Written((await WhenUntouchedAsync(page.CreateAsync(blob.Length, new PageBlobCreateOptions
                {
                    HttpHeaders = blob.Headers, Metadata = metadata, Tags = blob.Tags, SequenceNumber = blob.SequenceNumber, Conditions = Only(new PageBlobRequestConditions(), expected)
                }))).Value.ETag);
                // Pages that were never written read as zeros, so leaving them out keeps the blob sparse.
                await ForEachPartAsync(content, skipZeros: true, async (part, offset) =>
                    Written((await WhenUntouchedAsync(page.UploadPagesAsync(part, offset, new PageBlobUploadPagesOptions { Conditions = Only(new PageBlobRequestConditions(), etag) }))).Value.ETag));
                break;
            default:
                throw new InvalidDataException($"unknown blob type {blob.Type}");
        }

        return (content.Hash, etag);
    }

    /// <summary>Goes through a stream in parts, up to and including its end.</summary>
    public static async Task ForEachPartAsync(Stream data, bool skipZeros, Func<Stream, long, Task> write)
    {
        var buffer = new byte[PartSize];
        for (long offset = 0; ;)
        {
            var length = await data.ReadAtLeastAsync(buffer, PartSize, throwOnEndOfStream: false);
            if (length > 0 && (!skipZeros || buffer.AsSpan(0, length).ContainsAnyExcept((byte)0)))
                await write(new MemoryStream(buffer, 0, length), offset);
            offset += length;
            if (length < PartSize)
                return;
        }
    }

    private async Task<bool> IsSameAsync(string name, IReadOnlyList<Func<Task<SourceBlob>>> versions, Existing existing) =>
        existing.Snapshots.Count == versions.Count - 1 && await HasSnapshotsAsync(name, versions, existing) && await IsSameAsync(_client.GetBlobBaseClient(name), versions[^1]);

    /// <summary>
    /// Whether the target has the first versions, the last of them perhaps in part, and nothing else. That is what a run
    /// leaves behind that was killed. Between two versions the blob has no mark, because a snapshot of it is taken.
    /// </summary>
    private async Task<bool> IsBeginningAsync(string name, IReadOnlyList<Func<Task<SourceBlob>>> versions, Existing existing)
    {
        var count = existing.Snapshots.Count;
        if (count >= versions.Count || !await HasSnapshotsAsync(name, versions, existing))
            return false;
        var target = _client.GetBlobBaseClient(name);
        Task<bool> Fits(Func<Task<SourceBlob>> version) => existing.Mark is null ? IsSameAsync(target, version) : IsPartOfAsync(target, version);
        return await Fits(versions[count]) || (count > 0 && await Fits(versions[count - 1]));
    }

    private static async Task<bool> IsPartOfAsync(BlobBaseClient stored, Func<Task<SourceBlob>> version)
    {
        var blob = await version();
        var properties = (await stored.GetPropertiesAsync()).Value;
        // Only the content of an append blob grows, the others have their length from the start.
        if (properties.BlobType != blob.Type || properties.ContentLength > blob.Length || (blob.Type != BlobType.Append && properties.ContentLength != blob.Length) ||
            properties.Metadata.Count != 1 || ContentHeaders.Of(properties) != ContentHeaders.Of(blob.Headers) ||
            !SameEntries((await stored.GetTagsAsync()).Value.Tags, blob.Tags))
            return false;
        await using var content = (await stored.DownloadStreamingAsync()).Value.Content;
        await using var source = await blob.OpenAsync();
        return await IsPartOfAsync(content, source, canHaveGaps: blob.Type == BlobType.Page);
    }

    /// <summary>Whether everything in a half copy came from the source, so that nothing is lost when it is replaced.</summary>
    /// <param name="copy">Read to its end.</param>
    /// <param name="source">At least as long as the copy.</param>
    /// <param name="canHaveGaps">Whether what is still missing reads as zeros. Otherwise it is missing at the end.</param>
    public static async Task<bool> IsPartOfAsync(Stream copy, Stream source, bool canHaveGaps)
    {
        // The smallest piece that can be written to a page blob.
        const int piece = 512;
        var (left, right) = (new byte[PartSize], new byte[PartSize]);
        while (await copy.ReadAtLeastAsync(left, PartSize, throwOnEndOfStream: false) is > 0 and var length)
        {
            if (await source.ReadAtLeastAsync(right.AsMemory(0, length), length, throwOnEndOfStream: false) != length)
                return false;
            for (var start = 0; start < length; start += piece)
            {
                var part = left.AsSpan(start, Math.Min(piece, length - start));
                if (!part.SequenceEqual(right.AsSpan(start, part.Length)) && !(canHaveGaps && !part.ContainsAnyExcept((byte)0)))
                    return false;
            }
        }

        return true;
    }

    private async Task<bool> HasSnapshotsAsync(string name, IReadOnlyList<Func<Task<SourceBlob>>> versions, Existing existing)
    {
        foreach (var (index, snapshot) in existing.Snapshots.Order(StringComparer.Ordinal).Index())
        {
            if (!await IsSameAsync(_client.GetBlobBaseClient(name).WithSnapshot(snapshot), versions[index]))
                return false;
        }

        return true;
    }

    private static async Task<bool> IsSameAsync(BlobBaseClient stored, Func<Task<SourceBlob>> version)
    {
        var blob = await version();
        var properties = (await stored.GetPropertiesAsync()).Value;
        return properties.ContentLength == blob.Length && properties.BlobType == blob.Type &&
               ContentHeaders.Of(properties) == ContentHeaders.Of(blob.Headers) &&
               SameEntries(properties.Metadata, blob.Metadata) && SameEntries((await stored.GetTagsAsync()).Value.Tags, blob.Tags) &&
               SameBytes(await HashAsync(blob), await HashAsync(stored));
    }

    public static bool SameBytes(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

    public static bool SameEntries(IDictionary<string, string> left, IDictionary<string, string> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value, StringComparison.Ordinal));

    private static async Task<byte[]> HashAsync(BlobBaseClient blob)
    {
        await using var stream = (await blob.DownloadStreamingAsync()).Value.Content;
        return await SHA256.HashDataAsync(stream);
    }

    private static async Task<byte[]> HashAsync(SourceBlob blob)
    {
        await using var stream = await blob.OpenAsync();
        await stream.CopyToAsync(Stream.Null);
        return stream.Hash;
    }

    /// <param name="ETag">Null for a snapshot whose blob was not listed yet.</param>
    /// <param name="Type">Type of the blob.</param>
    /// <param name="Snapshots">Their times.</param>
    /// <param name="Mark">Set while the blob is half written, see <see cref="Journal.Mark"/>.</param>
    private sealed record Existing(string? ETag, BlobType? Type, List<string> Snapshots, string? Mark)
    {
        /// <summary>Changes with everything that somebody does to the blob, as far as it would be lost with it.</summary>
        public string? Identity => ETag is null ? null : Identify(ETag, Snapshots);

        // Taking a snapshot does not change the ETag.
        public static string Identify(string etag, List<string> snapshots) =>
            snapshots.Count == 0 ? etag : $"{etag} {string.Join(' ', snapshots.Order(StringComparer.Ordinal))}";
    }
}
