using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace StorageMigrator;

/// <summary>Copies containers with their blobs and snapshots.</summary>
internal sealed class BlobMigrator(SourceAddress source, BlobServiceClient target, MigrationReport report, Journal journal, MigrationOptions options, bool hasDirectories)
{
    // Enough to keep a local server busy.
    public const int ParallelBlobs = 8;

    public async Task RunAsync()
    {
        if (source.Container is { } single)
        {
            if (options.Includes(single.Name))
                await report.GuardAsync("container " + single.Name, () => CopyContainerAsync(single, null));
            return;
        }

        await foreach (var container in source.Blobs!.GetBlobContainersAsync(BlobContainerTraits.Metadata))
        {
            if (options.Includes(container.Name))
                await report.GuardAsync("container " + container.Name, () => CopyContainerAsync(source.Blobs.GetBlobContainerClient(container.Name), container.Properties.Metadata));
        }
    }

    private async Task CopyContainerAsync(BlobContainerClient from, IDictionary<string, string>? metadata)
    {
        Console.WriteLine("container " + from.Name);
        var to = target.GetBlobContainerClient(options.TargetName(from.Name));
        TargetContainer? copies = null;
        if (!options.DryRun)
        {
            await PrepareAsync(from, to, metadata);
            copies = await TargetContainer.OpenAsync(to, from.Name, report, journal, options.Overwrite);
        }

        report.Count("containers");
        var traits = await CanListTagsAsync(from) ? BlobTraits.Metadata | BlobTraits.Tags : BlobTraits.Metadata;
        await Parallel.ForEachAsync(VersionsByNameAsync(from, traits), new ParallelOptions { MaxDegreeOfParallelism = ParallelBlobs }, async (versions, _) =>
        {
            // Data Lake copies directories, together with their access control lists.
            if (hasDirectories && versions[^1].Metadata.TryGetValue("hdi_isfolder", out var mark) && mark.Equals("true", StringComparison.OrdinalIgnoreCase))
                return;
            await report.GuardAsync($"{from.Name}/{versions[^1].Name}", () => CopyBlobAsync(from, copies, versions));
        });
        copies?.ReportMissing();
    }

    /// <summary>Creates the container, or compares the one that is there.</summary>
    private async Task PrepareAsync(BlobContainerClient from, BlobContainerClient to, IDictionary<string, string>? metadata)
    {
        BlobContainerAccessPolicy? policy = null;
        try
        {
            metadata ??= (await from.GetPropertiesAsync()).Value.Metadata;
            policy = (await from.GetAccessPolicyAsync()).Value;
        }
        catch (RequestFailedException ex) when (ex.Status is 403 or 404)
        {
            // A SAS never gives access to the policies, and one for a single container not to its properties either.
            report.Problem("container " + from.Name, "its metadata, public access or stored policies cannot be read with this SAS, set them in the target yourself. Its blobs are copied");
        }

        if (await to.CreateIfNotExistsAsync(PublicAccessType.None, metadata) is not null)
        {
            if (policy is not null)
                await to.SetAccessPolicyAsync(policy.BlobPublicAccess, policy.SignedIdentifiers);
            return;
        }

        var stored = (await to.GetPropertiesAsync()).Value;
        var isSame = (metadata is null || TargetContainer.SameEntries(metadata, stored.Metadata)) &&
                     (policy is null || policy.BlobPublicAccess == (stored.PublicAccess ?? PublicAccessType.None));
        if (isSame)
            return;
        if (!options.Overwrite)
        {
            report.Problem("container " + from.Name, "its metadata or public access differs in the target, use --overwrite to replace it. Its blobs are copied");
            return;
        }

        if (metadata is not null)
            await to.SetMetadataAsync(metadata);
        if (policy is not null)
            await to.SetAccessPolicyAsync(policy.BlobPublicAccess, policy.SignedIdentifiers);
    }

    /// <summary>Tags need a permission of their own, and accounts with directories may have none.</summary>
    private async Task<bool> CanListTagsAsync(BlobContainerClient container)
    {
        try
        {
            await foreach (var _ in container.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Tags }).AsPages(pageSizeHint: 1))
                break;
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 403)
        {
            report.Problem("container " + container.Name, "the SAS does not allow to read tags (t), so blobs are copied without them");
            return false;
        }
        catch (RequestFailedException ex) when (ex.Status is 400 or 409)
        {
            MigrationReport.Note($"container {container.Name}: the source has no tags ({ex.ErrorCode})");
            return false;
        }
    }

    /// <summary>
    /// All versions of one blob at a time, snapshots from old to new and the blob itself last. Only the order of names
    /// is taken from the source, because servers differ in how they order the versions of a name.
    /// </summary>
    private static async IAsyncEnumerable<List<BlobItem>> VersionsByNameAsync(BlobContainerClient container, BlobTraits traits)
    {
        var versions = new List<BlobItem>();
        await foreach (var blob in container.GetBlobsAsync(new GetBlobsOptions { Traits = traits, States = BlobStates.Snapshots }))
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

    private async Task CopyBlobAsync(BlobContainerClient from, TargetContainer? copies, List<BlobItem> versions)
    {
        var name = versions[^1].Name;
        if (versions[^1].Snapshot is not null)
            throw new InvalidDataException($"the source lists {versions.Count} snapshots but not the blob they belong to");
        if (versions.Exists(version => version.Properties.AccessTier == AccessTier.Archive))
            throw new InvalidDataException("it is in the archive tier, where nothing can be read. Move it to another tier first");
        if (copies is null)
        {
            if (!TargetContainer.KeepsName(from, name))
                throw new InvalidDataException("the name has parts such as '..' that cannot be sent in a URL");
            report.Count("blobs");
            report.Count("bytes", versions.Sum(version => version.Properties.ContentLength ?? 0));
            return;
        }

        var blob = from.GetBlobBaseClient(name);
        await copies.CopyAsync(name, Signature(versions), [.. versions.Select<BlobItem, Func<Task<SourceBlob>>>(version =>
            () => DescribeAsync(version.Snapshot is null ? blob : blob.WithSnapshot(version.Snapshot), version.Tags))]);
    }

    /// <summary>The ETag of a blob does not change with its tags and its tier.</summary>
    private static string Signature(List<BlobItem> versions)
    {
        var text = new StringBuilder();
        foreach (var version in versions)
        {
            text.Append(CultureInfo.InvariantCulture, $"{version.Snapshot}|{version.Properties.ETag}|{version.Properties.AccessTier}");
            foreach (var (key, value) in (version.Tags ?? new Dictionary<string, string>(StringComparer.Ordinal)).OrderBy(tag => tag.Key, StringComparer.Ordinal))
                text.Append(CultureInfo.InvariantCulture, $"|{key.Length}{key}{value}");
            text.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static async Task<SourceBlob> DescribeAsync(BlobBaseClient blob, IDictionary<string, string>? tags)
    {
        var properties = (await blob.GetPropertiesAsync()).Value;
        var headers = new BlobHttpHeaders
        {
            ContentType = properties.ContentType, ContentEncoding = properties.ContentEncoding, ContentLanguage = properties.ContentLanguage,
            ContentDisposition = properties.ContentDisposition, CacheControl = properties.CacheControl, ContentHash = properties.ContentHash
        };
        var hasTier = properties.BlobType == BlobType.Block && !properties.AccessTierInferred && !string.IsNullOrEmpty(properties.AccessTier);
        // The condition makes a blob that is replaced meanwhile fail, instead of mixing two contents.
        var conditions = new BlobRequestConditions { IfMatch = properties.ETag };
        return new SourceBlob(properties.BlobType, properties.ContentLength, headers, properties.Metadata, async () => new CheckedStream(
            (await blob.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = conditions })).Value.Content, properties.ContentLength, properties.ContentHash))
        {
            Tags = tags ?? new Dictionary<string, string>(StringComparer.Ordinal), Tier = hasTier ? properties.AccessTier : null,
            IsSealed = properties.IsSealed, SequenceNumber = properties.BlobSequenceNumber
        };
    }
}
