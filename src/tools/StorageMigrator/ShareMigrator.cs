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
            if (!options.Includes(share.Name))
                continue;
            if (share.Snapshot is not null)
                report.Problem($"snapshot {share.Snapshot} of share {share.Name}", "snapshots of shares are not copied");
            else
                await report.GuardAsync("share " + share.Name, () => CopyShareAsync(share));
        }
    }

    private async Task CopyShareAsync(ShareItem item)
    {
        Console.WriteLine("share " + item.Name);
        var from = source.GetShareClient(item.Name);
        var to = target.GetShareClient(item.Name);
        if (!options.DryRun && await to.CreateIfNotExistsAsync(new ShareCreateOptions { Metadata = item.Properties.Metadata, QuotaInGB = item.Properties.QuotaInGB }) is not null)
            await report.GuardAsync($"stored policies of share {item.Name}", async () => await to.SetAccessPolicyAsync((await from.GetAccessPolicyAsync()).Value));
        report.Count("shares");
        await new ShareCopy(from, to, report, journal, options).RunAsync();
    }

    /// <summary>The copy of one share.</summary>
    private sealed class ShareCopy(ShareClient from, ShareClient to, MigrationReport report, Journal journal, MigrationOptions options)
    {
        // Many files share the same permission. The key in the source tells which one it is.
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _permissions = new(StringComparer.Ordinal);

        private string Prefix => $"file {to.Name}/";

        public async Task RunAsync()
        {
            await CopyDirectoryAsync(from.GetRootDirectoryClient(), to.GetRootDirectoryClient(), isRoot: true);
            foreach (var key in journal.Missing(Prefix))
                MigrationReport.Note($"{key} is no longer in the source, a copy in the target was kept");
        }

        private async Task CopyDirectoryAsync(ShareDirectoryClient source, ShareDirectoryClient target, bool isRoot)
        {
            var properties = (await source.GetPropertiesAsync()).Value;
            if (!isRoot)
            {
                if (!options.DryRun && await target.CreateIfNotExistsAsync(new ShareDirectoryCreateOptions { Metadata = properties.Metadata }) is null)
                    await target.SetMetadataAsync(properties.Metadata);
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

            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = ParallelFiles }, async (file, _) =>
                await report.GuardAsync($"file {from.Name}/{source.Path}/{file.Name}", () => CopyFileAsync(source.GetFileClient(file.Name), target.GetFileClient(file.Name), file)));
            // After everything in it, because creating files changes the times of a directory.
            if (!options.DryRun && !isRoot)
                await target.SetHttpHeadersAsync(new ShareDirectorySetHttpHeadersOptions { SmbProperties = await SmbAsync(properties.SmbProperties) });
        }

        private async Task CopyFileAsync(ShareFileClient source, ShareFileClient target, ShareFileItem item)
        {
            if (options.DryRun)
            {
                report.Count("files");
                report.Count("bytes", item.FileSize ?? 0);
                return;
            }

            var properties = (await source.GetPropertiesAsync()).Value;
            var (key, signature) = (Prefix + source.Path, properties.ETag.ToString("H"));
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
                case Decision.Compare when !options.Overwrite:
                    throw new InvalidDataException("the target has a different file with this name, use --overwrite to replace it");
            }

            if (stored is not null)
                await HashAsync(source, properties);
            journal.Begin(key);
            await WriteAsync(source, properties, target, stored);
            journal.Finish(key, signature, (await target.GetPropertiesAsync()).Value.ETag.ToString("H"));
            report.Count("files");
            report.Count("bytes", properties.ContentLength);
        }

        private async Task WriteAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties? stored)
        {
            var headers = new ShareFileHttpHeaders
            {
                ContentType = properties.ContentType, ContentEncoding = properties.ContentEncoding?.ToArray(), ContentLanguage = properties.ContentLanguage?.ToArray(),
                ContentDisposition = properties.ContentDisposition, CacheControl = properties.CacheControl, ContentHash = properties.ContentHash
            };
            // A file that is read-only for Windows refuses to be replaced.
            if (stored?.SmbProperties.FileAttributes?.HasFlag(NtfsFileAttributes.ReadOnly) == true)
                await target.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { SmbProperties = new FileSmbProperties { FileAttributes = NtfsFileAttributes.None } });
            await target.CreateAsync(properties.ContentLength, new ShareFileCreateOptions { HttpHeaders = headers, Metadata = properties.Metadata });
            try
            {
                await using var content = await OpenAsync(source, properties);
                // Ranges that were never written read as zeros, so leaving them out keeps the file sparse.
                await TargetContainer.ForEachPartAsync(content, skipZeros: true, (part, offset) => target.UploadRangeAsync(new HttpRange(offset, part.Length), part));
                if (!TargetContainer.SameBytes(content.Hash, await HashAsync(target, (await target.GetPropertiesAsync()).Value)))
                    throw new InvalidDataException("the copy differs from the source after writing");
                // Last, because writing changes the times and a read-only file cannot be written.
                await target.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { HttpHeaders = headers, SmbProperties = await SmbAsync(properties.SmbProperties) });
            }
            catch
            {
                await target.DeleteIfExistsAsync();
                throw;
            }
        }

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

        private static async Task<bool> IsSameAsync(ShareFileClient source, ShareFileProperties properties, ShareFileClient target, ShareFileProperties stored) =>
            properties.ContentLength == stored.ContentLength && string.Equals(properties.ContentType, stored.ContentType, StringComparison.Ordinal) &&
            properties.SmbProperties.FileAttributes == stored.SmbProperties.FileAttributes &&
            properties.SmbProperties.FileLastWrittenOn == stored.SmbProperties.FileLastWrittenOn &&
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
