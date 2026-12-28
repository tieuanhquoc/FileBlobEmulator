using System.Collections.Concurrent;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;

namespace StorageMigrator;

/// <summary>Copies file shares with directories, files, attributes, times and Windows permissions.</summary>
internal sealed class ShareMigrator(ShareServiceClient source, ShareServiceClient target, MigrationReport report, Journal journal, MigrationOptions options)
{
    private const int ParallelFiles = 8;

    public async Task RunAsync()
    {
        await foreach (var share in source.GetSharesAsync(ShareTraits.Metadata, ShareStates.Snapshots))
        {
            if (options.Selection.Find(ItemKind.Share, share.Name) is not { } destination)
                continue;
            if (share.Snapshot is not null)
                report.Problem($"snapshot {share.Snapshot} of share {share.Name}", "snapshots of shares are not copied");
            else
                await report.CopyItemAsync(ItemKind.Share, "share", share.Name, () => CopyShareAsync(share, destination));
        }
    }

    private async Task CopyShareAsync(ShareItem item, Destination destination)
    {
        var from = source.GetShareClient(item.Name);
        var to = target.GetShareClient(destination.Name);
        if (!options.DryRun)
            await CopySettingsAsync(from, to, item.Properties, destination.KeyFrom(item.Name));
        report.Count("shares");
        await new ShareCopy(from, to, $"file {destination.KeyFrom(item.Name)}/", report, journal, options).RunAsync();
    }

    /// <summary>Creates the share, or compares the one that is there.</summary>
    private async Task CopySettingsAsync(ShareClient from, ShareClient to, ShareProperties properties, string place)
    {
        var settings = new Settings(journal, options);
        async Task<string> PropertiesAsync() => DescribeProperties((await to.GetPropertiesAsync()).Value);
        async Task<string> PoliciesAsync() => DescribePolicies((await to.GetAccessPolicyAsync()).Value);
        if (await to.CreateIfNotExistsAsync(new ShareCreateOptions { Metadata = properties.Metadata, QuotaInGB = properties.QuotaInGB }) is not null)
        {
            await settings.OwnAsync("properties of share " + place, PropertiesAsync);
            await settings.OwnAsync("policies of share " + place, PoliciesAsync);
        }

        await report.GuardAsync($"metadata and quota of share {from.Name}", () =>
            settings.CopyAsync("properties of share " + place, DescribeProperties(properties), PropertiesAsync, async () =>
            {
                await to.SetMetadataAsync(properties.Metadata);
                if (properties.QuotaInGB is { } quota)
                    await to.SetPropertiesAsync(new ShareSetPropertiesOptions { QuotaInGB = quota });
            }));
        await report.GuardAsync($"stored policies of share {from.Name}", async () =>
        {
            var policies = (await from.GetAccessPolicyAsync()).Value.ToList();
            await settings.CopyAsync("policies of share " + place, DescribePolicies(policies), PoliciesAsync, () => to.SetAccessPolicyAsync(policies));
        });

        static string DescribeProperties(ShareProperties share) => $"{share.QuotaInGB}\n" + Settings.Describe(share.Metadata);
        static string DescribePolicies(IEnumerable<ShareSignedIdentifier> policies) => Settings.Describe(policies.Select(policy =>
            (policy.Id, policy.AccessPolicy?.PolicyStartsOn, policy.AccessPolicy?.PolicyExpiresOn, policy.AccessPolicy?.Permissions)));
    }

    /// <summary>The copy of one share. Its files have the prefix in the journal.</summary>
    private sealed class ShareCopy(ShareClient from, ShareClient to, string prefix, MigrationReport report, Journal journal, MigrationOptions options)
    {
        // Many files share the same permission. The key in the source tells which one it is.
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _permissions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(ShareClient Share, string Key), Lazy<Task<string>>> _permissionTexts = new();
        private readonly Settings _settings = new(journal, options);

        public async Task RunAsync()
        {
            await CopyDirectoryAsync(from.GetRootDirectoryClient(), to.GetRootDirectoryClient(), isRoot: true);
            // A dry run does not look at the files one by one.
            foreach (var key in options.DryRun ? [] : journal.Missing(prefix))
                report.Note($"{key} is no longer in the source, a copy in the target was kept");
        }

        private async Task CopyDirectoryAsync(ShareDirectoryClient source, ShareDirectoryClient target, bool isRoot)
        {
            var properties = (await source.GetPropertiesAsync()).Value;
            if (!isRoot)
            {
                if (!options.DryRun && await target.CreateIfNotExistsAsync(new ShareDirectoryCreateOptions { Metadata = properties.Metadata }) is not null)
                    await _settings.OwnAsync(Key(), StoredAsync);
                report.Count("directories in shares");
            }

            var files = new List<ShareFileItem>();
            await foreach (var item in source.GetFilesAndDirectoriesAsync())
            {
                if (item.IsDirectory)
                    await report.GuardAsync($"directory {from.Name}/{source.Path}/{item.Name}",
                        () => CopyDirectoryAsync(source.GetSubdirectoryClient(item.Name), target.GetSubdirectoryClient(item.Name), isRoot: false));
                else
                    files.Add(item);
            }

            await Parallel.ForEachAsync(files, report.AtOnce(ParallelFiles), async (file, _) =>
                await report.GuardAsync($"file {from.Name}/{source.Path}/{file.Name}", () => CopyFileAsync(source.GetFileClient(file.Name), target.GetFileClient(file.Name), file)));
            if (options.DryRun || isRoot)
                return;
            await _settings.CopyAsync(Key(), await DescribeAsync(from, properties), StoredAsync, async () =>
            {
                await target.SetMetadataAsync(properties.Metadata);
                await SetTimesAsync();
            });
            // After everything in it, because creating files changes the times of a directory.
            await SetTimesAsync();

            string Key() => $"directory {prefix}{source.Path}";
            async Task<string> StoredAsync() => await DescribeAsync(to, (await target.GetPropertiesAsync()).Value);
            async Task SetTimesAsync() => await target.SetHttpHeadersAsync(new ShareDirectorySetHttpHeadersOptions { SmbProperties = await SmbAsync(properties.SmbProperties) });
            // Without the times, which change with every file.
            async Task<string> DescribeAsync(ShareClient share, ShareDirectoryProperties directory) =>
                $"{directory.SmbProperties.FileAttributes}\n{await PermissionAsync(share, directory.SmbProperties)}\n" + Settings.Describe(directory.Metadata);
        }

        /// <summary>The text of a permission. Its key is another one in every share.</summary>
        private async Task<string> PermissionAsync(ShareClient share, FileSmbProperties properties) => properties.FilePermissionKey is { Length: > 0 } key
            ? await _permissionTexts.GetOrAdd((share, key), item => new Lazy<Task<string>>(async () => (await item.Share.GetPermissionAsync(item.Key)).Value.Permission)).Value
            : "";

        private async Task CopyFileAsync(ShareFileClient source, ShareFileClient target, ShareFileItem item)
        {
            if (options.DryRun)
            {
                report.Count("files");
                report.Count("bytes", item.FileSize ?? 0);
                return;
            }

            var properties = (await source.GetPropertiesAsync()).Value;
            var (key, signature) = (prefix + source.Path, properties.ETag.ToString("H"));
            var stored = await FindAsync(target);
            switch (journal.Decide(key, signature, stored?.ETag.ToString("H")))
            {
                case Decision.Unchanged:
                    report.Count("files unchanged since the last run");
                    return;
                case Decision.Compare when await IsSameAsync(source, properties, target, stored!):
                    journal.Finish(key, signature, stored!.ETag.ToString("H"));
                    report.Count("files already there");
                    return;
                case Decision.Compare when !options.Overwrite && !(journal.IsHalfWritten(key, MarkOf(stored)) && await IsRestAsync(source, properties, target, stored!)):
                    throw new InvalidDataException($"the target has a different file with this name, {options.Advice.Replace}");
            }

            if (stored is not null)
                await HashAsync(source, properties);
            await WriteAsync(source, properties, target, stored, journal.Begin(key));
            journal.Finish(key, signature, (await target.GetPropertiesAsync()).Value.ETag.ToString("H"));
            report.Count("files");
            report.Count("bytes", properties.ContentLength);
        }

        private async Task WriteAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties? stored, string mark)
        {
            var headers = new ShareFileHttpHeaders
            {
                ContentType = properties.ContentType, ContentEncoding = properties.ContentEncoding?.ToArray(), ContentLanguage = properties.ContentLanguage?.ToArray(),
                ContentDisposition = properties.ContentDisposition, CacheControl = properties.CacheControl, ContentHash = properties.ContentHash
            };
            // A file that is read-only for Windows refuses to be replaced.
            if (stored?.SmbProperties.FileAttributes?.HasFlag(NtfsFileAttributes.ReadOnly) == true)
                await target.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { SmbProperties = new FileSmbProperties { FileAttributes = NtfsFileAttributes.None } });
            var marked = new Dictionary<string, string>(StringComparer.Ordinal) { [Journal.Mark] = mark };
            // File shares know no conditions, so this relies on the look at the file just before.
            await target.CreateAsync(properties.ContentLength, new ShareFileCreateOptions { HttpHeaders = headers, Metadata = marked });
            try
            {
                await using var content = await OpenAsync(source, properties);
                // Ranges that were never written read as zeros, so leaving them out keeps the file sparse.
                await TargetContainer.ForEachPartAsync(content, skipZeros: true, (part, offset) => target.UploadRangeAsync(new HttpRange(offset, part.Length), part));
                if (!TargetContainer.SameBytes(content.Hash, await HashAsync(target, (await target.GetPropertiesAsync()).Value)))
                    throw new InvalidDataException("the copy differs from the source after writing");
                await target.SetMetadataAsync(properties.Metadata);
                // Last, because writing changes the times and a read-only file cannot be written.
                await target.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { HttpHeaders = headers, SmbProperties = await SmbAsync(properties.SmbProperties) });
            }
            catch
            {
                await DeleteRestAsync(source, properties, target, mark);
                throw;
            }
        }

        /// <summary>Deletes a half copy, unless somebody else has written to it.</summary>
        private static async Task DeleteRestAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, string mark)
        {
            try
            {
                if (await FindAsync(target) is { } stored && mark.Equals(MarkOf(stored), StringComparison.Ordinal) && await IsRestAsync(source, properties, target, stored))
                    await target.DeleteIfExistsAsync();
            }
            catch (Exception)
            {
                // The reason why it had to go says more. What is left still has its mark, and the next run goes on with it.
            }
        }

        private static string? MarkOf(ShareFileProperties? file) => file?.Metadata.TryGetValue(Journal.Mark, out var mark) == true ? mark : null;

        /// <summary>Attributes, times and permission as the target can take them.</summary>
        private async Task<FileSmbProperties> SmbAsync(FileSmbProperties properties) => new()
        {
            FileAttributes = properties.FileAttributes, FileCreatedOn = properties.FileCreatedOn, FileLastWrittenOn = properties.FileLastWrittenOn,
            FilePermissionKey = properties.FilePermissionKey is { Length: > 0 } key
                ? await _permissions.GetOrAdd(key, name => new Lazy<Task<string>>(() => CopyPermissionAsync(name))).Value
                : null
        };

        private async Task<string> CopyPermissionAsync(string key)
        {
            var permission = (await from.GetPermissionAsync(key)).Value;
            return (await to.CreatePermissionAsync(permission)).Value.FilePermissionKey;
        }

        private static async Task<ShareFileProperties?> FindAsync(ShareFileClient file)
        {
            try
            {
                return (await file.GetPropertiesAsync()).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        private async Task<bool> IsSameAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties stored) =>
            properties.SmbProperties.FileAttributes == stored.SmbProperties.FileAttributes &&
            properties.SmbProperties.FileLastWrittenOn == stored.SmbProperties.FileLastWrittenOn &&
            string.Equals(await PermissionAsync(from, properties.SmbProperties), await PermissionAsync(to, stored.SmbProperties), StringComparison.Ordinal) &&
            await HasSameContentAsync(source, properties, target, stored);

        /// <summary>
        /// Whether a half copy has nothing that is not in the source. A run that was killed just before its last step
        /// leaves a file with everything but attributes and times, and without a mark.
        /// </summary>
        private static async Task<bool> IsRestAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties stored)
        {
            if (MarkOf(stored) is null)
                return await HasSameContentAsync(source, properties, target, stored);
            if (stored.ContentLength != properties.ContentLength || stored.Metadata.Count != 1 || !string.Equals(stored.ContentType, properties.ContentType, StringComparison.Ordinal))
                return false;
            await using var copy = await OpenAsync(target, stored);
            await using var content = await OpenAsync(source, properties);
            return await TargetContainer.IsPartOfAsync(copy, content, canHaveGaps: true);
        }

        private static async Task<bool> HasSameContentAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties stored) =>
            properties.ContentLength == stored.ContentLength && string.Equals(properties.ContentType, stored.ContentType, StringComparison.Ordinal) &&
            TargetContainer.SameEntries(properties.Metadata, stored.Metadata) &&
            TargetContainer.SameBytes(await HashAsync(source, properties), await HashAsync(target, stored));

        private static async Task<CheckedStream> OpenAsync(ShareFileClient file, ShareFileProperties properties)
        {
            // An empty file has no range that could be asked for.
            var content = properties.ContentLength == 0 ? Stream.Null : (await file.DownloadAsync()).Value.Content;
            return new CheckedStream(content, properties.ContentLength, properties.ContentHash);
        }

        private static async Task<byte[]> HashAsync(ShareFileClient file, ShareFileProperties properties)
        {
            await using var content = await OpenAsync(file, properties);
            await content.CopyToAsync(Stream.Null);
            return content.Hash;
        }
    }
}
