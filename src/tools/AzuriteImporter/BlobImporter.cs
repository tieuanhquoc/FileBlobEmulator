using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace AzuriteImporter;

/// <summary>Copies containers and blobs, and reads every blob back from the target to compare it.</summary>
internal sealed class BlobImporter(BlobServiceClient source, BlobServiceClient target, ImportReport report, bool overwrite)
{
    // Enough to keep a local server busy. Each blob is held in a temporary file while it is copied.
    private const int ParallelBlobs = 8;

    // Append blocks and page writes of up to 4 MiB are accepted by every API version.
    private const int ChunkSize = 4 * 1024 * 1024;

    public async Task RunAsync()
    {
        await foreach (var container in source.GetBlobContainersAsync(BlobContainerTraits.Metadata))
            await report.GuardAsync(container.Name, () => CopyContainerAsync(container));
    }

    private async Task CopyContainerAsync(BlobContainerItem item)
    {
        Console.WriteLine("container " + item.Name);
        var from = source.GetBlobContainerClient(item.Name);
        var to = target.GetBlobContainerClient(item.Name);
        if (await to.CreateIfNotExistsAsync(PublicAccessType.None, item.Properties.Metadata) is not null)
        {
            var policy = (await from.GetAccessPolicyAsync()).Value;
            await to.SetAccessPolicyAsync(policy.BlobPublicAccess, policy.SignedIdentifiers);
            report.Copied("containers");
        }

        using var slots = new SemaphoreSlim(ParallelBlobs);
        var running = new List<Task>();
        await foreach (var versions in VersionsByNameAsync(from))
        {
            await slots.WaitAsync();
            running.Add(Task.Run(async () =>
            {
                try
                {
                    await report.GuardAsync($"{item.Name}/{versions[^1].Name}", () => CopyBlobAsync(from, to, versions));
                }
                finally
                {
                    slots.Release();
                }
            }));
        }

        await Task.WhenAll(running);
    }

    /// <summary>
    /// All versions of one blob at a time, snapshots from old to new and the blob itself last. Only the order of names
    /// is taken from the source, because servers differ in how they order the versions of a name.
    /// </summary>
    private static async IAsyncEnumerable<List<BlobItem>> VersionsByNameAsync(BlobContainerClient container, string? prefix = null)
    {
        var versions = new List<BlobItem>();
        await foreach (var blob in container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = prefix }))
        {
            if (versions.Count > 0 && !versions[0].Name.Equals(blob.Name, StringComparison.Ordinal))
            {
                yield return Sorted(versions);
                versions = [];
            }

            versions.Add(blob);
        }

        if (versions.Count > 0)
            yield return Sorted(versions);

        static List<BlobItem> Sorted(List<BlobItem> versions) =>
            [.. versions.OrderBy(version => version.Snapshot is null).ThenBy(version => version.Snapshot, StringComparer.Ordinal)];
    }

    private async Task CopyBlobAsync(BlobContainerClient from, BlobContainerClient to, List<BlobItem> versions)
    {
        var name = versions[^1].Name;
        if (versions[^1].Snapshot is not null)
            throw new InvalidDataException($"the source lists {versions.Count} snapshots but not the blob they belong to");
        // All versions are read before anything is written, so that a damaged source never leaves half a blob behind.
        var contents = new List<SourceVersion>();
        try
        {
            foreach (var version in versions)
            {
                var client = from.GetBlobBaseClient(name);
                contents.Add(await ReadAsync(version.Snapshot is null ? client : client.WithSnapshot(version.Snapshot)));
            }

            var existing = to.GetBlobBaseClient(name);
            if (await existing.ExistsAsync())
            {
                if (await IsSameAsync(to, name, contents))
                {
                    report.Copied("blobs already there");
                    return;
                }

                if (!overwrite)
                    throw new InvalidDataException("the target has a different blob with this name, use --overwrite to replace it");
                await existing.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
            }

            foreach (var content in contents)
            {
                await WriteAsync(to, name, content);
                if (!SameBytes(content.Hash, await HashAsync(existing)))
                    throw new InvalidDataException("the copy differs from the source after writing");
                if (content == contents[^1])
                    break;
                await existing.CreateSnapshotAsync();
                report.Copied("snapshots");
            }

            report.Copied("blobs");
        }
        finally
        {
            foreach (var content in contents)
                await content.Data.DisposeAsync();
        }
    }

    /// <summary>Reads one version to a temporary file and checks it against what the source says about it.</summary>
    private static async Task<SourceVersion> ReadAsync(BlobBaseClient blob)
    {
        var properties = (await blob.GetPropertiesAsync()).Value;
        var tags = (await blob.GetTagsAsync()).Value.Tags;
        var data = new FileStream(Path.Combine(Path.GetTempPath(), "azurite-import-" + Guid.NewGuid().ToString("N")), new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
        });
        try
        {
            await blob.DownloadToAsync(data);
            if (data.Length != properties.ContentLength)
                throw new InvalidDataException($"the source returned {data.Length} of {properties.ContentLength} bytes");
            data.Position = 0;
            if (properties.ContentHash is { Length: > 0 } expected && !SameBytes(expected, await Md5Async(data)))
                throw new InvalidDataException("the content in the source does not match its Content-MD5");
            data.Position = 0;
            return new SourceVersion(properties, tags, data, await SHA256.HashDataAsync(data));
        }
        catch
        {
            await data.DisposeAsync();
            throw;
        }
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "The protocol defines Content-MD5 as a checksum against transfer errors, not as a security feature.")]
    private static ValueTask<byte[]> Md5Async(Stream data) => MD5.HashDataAsync(data);

    private static async Task<bool> IsSameAsync(BlobContainerClient to, string name, List<SourceVersion> contents)
    {
        var stored = new List<BlobItem>();
        await foreach (var versions in VersionsByNameAsync(to, name))
        {
            if (versions[0].Name.Equals(name, StringComparison.Ordinal))
                stored = versions;
        }

        if (stored.Count != contents.Count)
            return false;
        for (var index = 0; index < stored.Count; index++)
        {
            var blob = to.GetBlobBaseClient(name);
            if (stored[index].Snapshot is { } snapshot)
                blob = blob.WithSnapshot(snapshot);
            var properties = (await blob.GetPropertiesAsync()).Value;
            var same = properties.ContentLength == contents[index].Properties.ContentLength &&
                       SameEntries(properties.Metadata, contents[index].Properties.Metadata) &&
                       SameBytes(contents[index].Hash, await HashAsync(blob));
            if (!same)
                return false;
        }

        return true;
    }

    private static bool SameBytes(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

    private static bool SameEntries(IDictionary<string, string> left, IDictionary<string, string> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value, StringComparison.Ordinal));

    private static async Task<byte[]> HashAsync(BlobBaseClient blob)
    {
        await using var stream = await blob.OpenReadAsync();
        return await SHA256.HashDataAsync(stream);
    }

    private static async Task WriteAsync(BlobContainerClient to, string name, SourceVersion version)
    {
        var (properties, tags, data, _) = version;
        var headers = new BlobHttpHeaders
        {
            ContentType = properties.ContentType, ContentEncoding = properties.ContentEncoding, ContentLanguage = properties.ContentLanguage,
            ContentDisposition = properties.ContentDisposition, CacheControl = properties.CacheControl, ContentHash = properties.ContentHash
        };
        data.Position = 0;
        switch (properties.BlobType)
        {
            case BlobType.Block:
                var hasTier = !properties.AccessTierInferred && !string.IsNullOrEmpty(properties.AccessTier);
                await to.GetBlobClient(name).UploadAsync(data, new BlobUploadOptions
                {
                    HttpHeaders = headers, Metadata = properties.Metadata, Tags = tags, AccessTier = hasTier ? new AccessTier(properties.AccessTier) : default(AccessTier?)
                });
                break;
            case BlobType.Append:
                var append = to.GetAppendBlobClient(name);
                await append.CreateAsync(new AppendBlobCreateOptions { HttpHeaders = headers, Metadata = properties.Metadata, Tags = tags });
                await ForEachChunkAsync(data, skipZeros: false, (chunk, _) => append.AppendBlockAsync(chunk));
                if (properties.IsSealed)
                    await append.SealAsync();
                break;
            case BlobType.Page:
                var page = to.GetPageBlobClient(name);
                await page.CreateAsync(data.Length, new PageBlobCreateOptions
                {
                    HttpHeaders = headers, Metadata = properties.Metadata, Tags = tags, SequenceNumber = properties.BlobSequenceNumber
                });
                // Pages that were never written read as zeros, so leaving them out keeps the blob sparse.
                await ForEachChunkAsync(data, skipZeros: true, (chunk, offset) => page.UploadPagesAsync(chunk, offset));
                break;
            default:
                throw new InvalidDataException($"unknown blob type {properties.BlobType}");
        }
    }

    private static async Task ForEachChunkAsync(Stream data, bool skipZeros, Func<Stream, long, Task> write)
    {
        var buffer = new byte[ChunkSize];
        while (true)
        {
            var offset = data.Position;
            var length = await data.ReadAtLeastAsync(buffer, ChunkSize, throwOnEndOfStream: false);
            if (length == 0)
                return;
            if (!skipZeros || buffer.AsSpan(0, length).ContainsAnyExcept((byte)0))
                await write(new MemoryStream(buffer, 0, length), offset);
        }
    }

    private sealed record SourceVersion(BlobProperties Properties, IDictionary<string, string> Tags, FileStream Data, byte[] Hash);
}
