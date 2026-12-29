using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace StorageMigrator;

/// <summary>Copies containers with their blobs and snapshots.</summary>
/// <param name="source">Account or container to copy.</param>
/// <param name="target">Receives the containers.</param>
/// <param name="lake">Null for a source without directories.</param>
/// <param name="report">Hears about everything.</param>
/// <param name="journal">Knows what earlier runs have copied.</param>
/// <param name="options">What to do.</param>
internal sealed class BlobMigrator(SourceAddress source, BlobServiceClient target, LakeMigrator? lake, MigrationReport report, Journal journal, MigrationOptions options)
{
    private readonly Settings _settings = new(journal, options);

    // Containers of the target that this run has created, also for the folder of another source.
    private readonly HashSet<string> _created = new(StringComparer.Ordinal);

    // Enough to keep a local server busy.
    public const int ParallelBlobs = 8;

    public async Task RunAsync()
    {
        if (source.Container is { } single)
        {
            if (options.Selection.Find(ItemKind.Container, single.Name) is { } destination)
                await report.CopyItemAsync(ItemKind.Container, "container", single.Name, () => CopyContainerAsync(single, destination, null));
            return;
        }

        await foreach (var container in source.Blobs!.GetBlobContainersAsync(BlobContainerTraits.Metadata))
        {
            if (options.Selection.Find(ItemKind.Container, container.Name) is { } destination)
            {
                await report.CopyItemAsync(ItemKind.Container, "container", container.Name,
                    () => CopyContainerAsync(source.Blobs.GetBlobContainerClient(container.Name), destination, container.Properties.Metadata));
            }
        }
    }

    private async Task CopyContainerAsync(BlobContainerClient from, Destination destination, IDictionary<string, string>? metadata)
    {
        var to = target.GetBlobContainerClient(destination.Name);
        TargetContainer? copies = null;
        if (!options.DryRun)
        {
            await PrepareAsync(from, to, destination.Folder, metadata);
            copies = await TargetContainer.OpenAsync(to, destination.Folder, from.Name, report, journal, options);
            if (lake is not null)
                copies.OnWritten = path => lake.OwnFileAsync(from.Name, destination, path);
        }

        report.Count("containers");
        var traits = await CanListTagsAsync(from) ? BlobTraits.Metadata | BlobTraits.Tags : BlobTraits.Metadata;
        var folders = new FolderMarkers();
        // Something with snapshots is more than a marker.
        var blobs = VersionsByNameAsync(from, traits).Where(versions => !folders.Take(versions[^1].Name, versions.Count == 1 ? versions[0].Properties.ContentLength : null));
        await Parallel.ForEachAsync(blobs, report.AtOnce(ParallelBlobs), async (versions, _) =>
        {
            // Data Lake copies directories, together with their access control lists.
            if (lake is not null && versions[^1].Metadata.TryGetValue("hdi_isfolder", out var mark) && mark.Equals("true", StringComparison.OrdinalIgnoreCase))
                return;
            await report.GuardAsync($"{from.Name}/{versions[^1].Name}", () => CopyBlobAsync(from, copies, versions));
        });
        await folders.CopyAsync(from.Name, copies, report, async name => await from.GetBlobClient(name).ExistsAsync());
        copies?.ReportMissing();
        if (lake is not null)
            await report.GuardAsync($"directories and access control lists of {from.Name}", () => lake.CopyAsync(from.Name, destination, copies));
    }

    /// <summary>Creates the container, or compares the one that is there.</summary>
    private async Task PrepareAsync(BlobContainerClient from, BlobContainerClient to, string folder, IDictionary<string, string>? metadata)
    {
        if (folder.Length > 0)
        {
            // Public access of the source must not open everything else in the container.
            if (await TargetContainer.CreateMissingAsync(to, null, options))
                _created.Add(to.Name);
            if (await IsSameContainerAsync(from, to))
                throw new InvalidDataException("it cannot be copied into itself. Choose another container");
            report.Note($"container {from.Name}: its metadata, public access and stored policies are not copied, because its blobs go into a folder");
            return;
        }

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

        async Task<string> MetadataAsync() => Settings.Describe((await to.GetPropertiesAsync()).Value.Metadata);
        async Task<string> AccessAsync() => DescribeAccess((await to.GetAccessPolicyAsync()).Value);
        var place = $"{to.Name} < {from.Name}";
        if (await TargetContainer.CreateMissingAsync(to, metadata, options) || _created.Contains(to.Name))
        {
            _created.Add(to.Name);
            await _settings.OwnAsync("metadata of container " + place, MetadataAsync);
            await _settings.OwnAsync("access of container " + place, AccessAsync);
            if (lake is not null)
                await lake.OwnRootAsync(from.Name, new Destination(to.Name));
        }

        // The blobs are copied in any case.
        if (metadata is not null)
        {
            await report.GuardAsync($"metadata of container {from.Name}", () =>
                _settings.CopyAsync("metadata of container " + place, Settings.Describe(metadata), MetadataAsync, () => to.SetMetadataAsync(metadata)));
        }

        if (policy is not null)
        {
            await report.GuardAsync($"public access and stored policies of container {from.Name}", () =>
                _settings.CopyAsync("access of container " + place, DescribeAccess(policy), AccessAsync, () => to.SetAccessPolicyAsync(policy.BlobPublicAccess, policy.SignedIdentifiers)));
        }
    }

    private static string DescribeAccess(BlobContainerAccessPolicy access) => $"{access.BlobPublicAccess}\n" + Settings.Describe(access.SignedIdentifiers.Select(policy =>
        (policy.Id, policy.AccessPolicy?.PolicyStartsOn, policy.AccessPolicy?.PolicyExpiresOn, policy.AccessPolicy?.Permissions)));

    /// <summary>
    /// Whether both are one container, which can have several addresses. Its copies would be found and copied again
    /// without an end. Only a blob tells, because a SAS may not be allowed to ask for the container.
    /// </summary>
    private static async Task<bool> IsSameContainerAsync(BlobContainerClient from, BlobContainerClient to)
    {
        await foreach (var page in from.GetBlobsAsync().AsPages(pageSizeHint: 1))
        {
            if (page.Values is not [var first, ..])
                continue;
            try
            {
                return (await to.GetBlobClient(first.Name).GetPropertiesAsync()).Value.ETag.ToString("H") == first.Properties.ETag?.ToString("H");
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return false;
            }
        }

        return false;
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
            report.Note($"container {container.Name}: the source has no tags ({ex.ErrorCode})");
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
            TargetContainer.CheckName(from, name);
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
