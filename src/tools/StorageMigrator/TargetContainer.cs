using System.Security.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace StorageMigrator;

/// <summary>One version of a blob, wherever it comes from.</summary>
internal sealed record SourceBlob(BlobType Type, long Length, BlobHttpHeaders Headers, IDictionary<string, string> Metadata, Func<Task<CheckedStream>> OpenAsync)
{
    public IDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Tier { get; init; }
    public bool IsSealed { get; init; }
    public long SequenceNumber { get; init; }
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
    private readonly bool _overwrite;
    private readonly Dictionary<string, Existing> _existing;

    // Two sources can go to the same container, and what came from one must not count as a copy of the other.
    private readonly string _prefix;

    private TargetContainer(BlobContainerClient client, string source, MigrationReport report, Journal journal, bool overwrite, Dictionary<string, Existing> existing)
    {
        _client = client;
        _report = report;
        _journal = journal;
        _overwrite = overwrite;
        _existing = existing;
        _prefix = $"blob {client.Name} < {source}/";
    }

    /// <summary>Looks up what is in the container, which has to exist.</summary>
    /// <param name="client">The container.</param>
    /// <param name="source">Name of the container or bucket that is copied to it.</param>
    /// <param name="report">Receives the counts.</param>
    /// <param name="journal">Knows what earlier runs have copied.</param>
    /// <param name="overwrite">Replaces what this tool did not write.</param>
    public static async Task<TargetContainer> OpenAsync(BlobContainerClient client, string source, MigrationReport report, Journal journal, bool overwrite)
    {
        var existing = new Dictionary<string, Existing>(StringComparer.Ordinal);
        await foreach (var blob in client.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots }))
        {
            var known = existing.GetValueOrDefault(blob.Name) ?? new Existing(null, null, []);
            existing[blob.Name] = blob.Snapshot is { } snapshot
                ? known with { Snapshots = [.. known.Snapshots, snapshot] }
                : known with { ETag = blob.Properties.ETag!.Value.ToString("H"), Type = blob.Properties.BlobType };
        }

        return new TargetContainer(client, source, report, journal, overwrite, existing);
    }

    /// <summary>
    /// Reports a name that would arrive as another one. The address of a blob is a URL, and URLs with parts such as ..
    /// are shortened before they are sent.
    /// </summary>
    public static bool KeepsName(BlobContainerClient container, string name)
    {
        var path = container.GetBlobClient(name).Uri.AbsolutePath;
        var parent = container.Uri.AbsolutePath.TrimEnd('/') + "/";
        return path.StartsWith(parent, StringComparison.Ordinal) && Uri.UnescapeDataString(path[parent.Length..]).Equals(name, StringComparison.Ordinal);
    }

    /// <param name="name">Name of the blob on both sides.</param>
    /// <param name="signature">Changes when anything about the blob changes in the source.</param>
    /// <param name="versions">Snapshots from old to new, and the blob itself last.</param>
    public async Task CopyAsync(string name, string signature, IReadOnlyList<Func<Task<SourceBlob>>> versions)
    {
        if (!KeepsName(_client, name))
            throw new InvalidDataException("the name has parts such as '..' that cannot be sent in a URL");
        var key = _prefix + name;
        var existing = _existing.GetValueOrDefault(name);
        switch (_journal.Decide(key, signature, existing?.ETag))
        {
            case Decision.Unchanged:
                _report.Count("blobs unchanged since the last run");
                return;
            case Decision.Compare when await IsSameAsync(name, versions, existing!):
                _journal.Finish(key, signature, existing!.ETag!);
                _report.Count("blobs already there");
                return;
            case Decision.Compare when !_overwrite:
                throw new InvalidDataException("the target has a different blob with this name, use --overwrite to replace it");
        }

        var blobs = new List<SourceBlob>();
        foreach (var version in versions)
            blobs.Add(await version());
        _journal.Begin(key);
        var etag = await WriteVersionsAsync(name, blobs, existing);
        _journal.Finish(key, signature, etag);
        _report.Count("blobs");
        _report.Count("bytes", blobs.Sum(blob => blob.Length));
        if (blobs.Count > 1)
            _report.Count("snapshots", blobs.Count - 1);
    }

    /// <summary>Tells which blobs were copied by an earlier run and are gone from the source now.</summary>
    public void ReportMissing()
    {
        foreach (var key in _journal.Missing(_prefix).Where(key => _existing.ContainsKey(key[_prefix.Length..])))
            MigrationReport.Note($"{key} is no longer in the source, the copy in the target was kept");
    }

    private async Task<string> WriteVersionsAsync(string name, List<SourceBlob> blobs, Existing? existing)
    {
        var target = _client.GetBlobBaseClient(name);
        // A plain blob replaces the old one in a single step at the end of the upload.
        var isOneStep = blobs is [{ Type: BlobType.Block }] && existing is null or { Type: BlobType.Block, Snapshots.Count: 0 };
        if (!isOneStep && existing is not null)
        {
            // Everything old goes first, so it has to be certain that the source can be read.
            foreach (var blob in blobs)
                await HashAsync(blob);
            await target.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
        }

        try
        {
            foreach (var blob in blobs)
            {
                var hash = await WriteAsync(name, blob);
                if (!SameBytes(hash, await HashAsync(target)))
                    throw new InvalidDataException("the copy differs from the source after writing");
                if (blob != blobs[^1])
                    await target.CreateSnapshotAsync();
            }

            return (await target.GetPropertiesAsync()).Value.ETag.ToString("H");
        }
        catch when (!isOneStep)
        {
            // Half a blob, or one without its latest version, must not look like a copy.
            await target.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
            throw;
        }
    }

    private async Task<byte[]> WriteAsync(string name, SourceBlob blob)
    {
        await using var content = await blob.OpenAsync();
        switch (blob.Type)
        {
            case BlobType.Block:
                await _client.GetBlobClient(name).UploadAsync(content, new BlobUploadOptions
                {
                    HttpHeaders = blob.Headers, Metadata = blob.Metadata, Tags = blob.Tags, TransferOptions = Transfer,
                    AccessTier = blob.Tier is { } tier ? new AccessTier(tier) : default(AccessTier?)
                });
                break;
            case BlobType.Append:
                var append = _client.GetAppendBlobClient(name);
                await append.CreateAsync(new AppendBlobCreateOptions { HttpHeaders = blob.Headers, Metadata = blob.Metadata, Tags = blob.Tags });
                await ForEachPartAsync(content, skipZeros: false, (part, _) => append.AppendBlockAsync(part));
                if (blob.IsSealed)
                    await append.SealAsync();
                break;
            case BlobType.Page:
                var page = _client.GetPageBlobClient(name);
                await page.CreateAsync(blob.Length, new PageBlobCreateOptions
                {
                    HttpHeaders = blob.Headers, Metadata = blob.Metadata, Tags = blob.Tags, SequenceNumber = blob.SequenceNumber
                });
                // Pages that were never written read as zeros, so leaving them out keeps the blob sparse.
                await ForEachPartAsync(content, skipZeros: true, (part, offset) => page.UploadPagesAsync(part, offset));
                break;
            default:
                throw new InvalidDataException($"unknown blob type {blob.Type}");
        }

        return content.Hash;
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

    private async Task<bool> IsSameAsync(string name, IReadOnlyList<Func<Task<SourceBlob>>> versions, Existing existing)
    {
        if (existing.Snapshots.Count != versions.Count - 1)
            return false;
        var stored = existing.Snapshots.Order(StringComparer.Ordinal).Select(_client.GetBlobBaseClient(name).WithSnapshot).Append(_client.GetBlobBaseClient(name)).ToList();
        for (var index = 0; index < stored.Count; index++)
        {
            var blob = await versions[index]();
            var properties = (await stored[index].GetPropertiesAsync()).Value;
            var same = properties.ContentLength == blob.Length && properties.BlobType == blob.Type &&
                       string.Equals(properties.ContentType, blob.Headers.ContentType, StringComparison.Ordinal) &&
                       SameEntries(properties.Metadata, blob.Metadata) && SameEntries((await stored[index].GetTagsAsync()).Value.Tags, blob.Tags) &&
                       SameBytes(await HashAsync(blob), await HashAsync(stored[index]));
            if (!same)
                return false;
        }

        return true;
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

    private sealed record Existing(string? ETag, BlobType? Type, List<string> Snapshots);
}
