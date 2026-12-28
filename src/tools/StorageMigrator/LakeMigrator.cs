using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;

namespace StorageMigrator;

/// <summary>
/// Copies what the blob service does not show of an account with directories: the directories, and owner, group and
/// access control list of every path. It runs after the blobs, which are the files.
/// </summary>
internal sealed class LakeMigrator(SourceAddress source, DataLakeServiceClient target, MigrationReport report, MigrationOptions options)
{
    private const string DirectoryMark = "hdi_isfolder";

    /// <summary>Whether the source has directories. A SAS for one container may not be allowed to ask.</summary>
    public static async Task<bool> IsNeededAsync(SourceAddress source, MigrationOptions options)
    {
        if (options.DataLake)
            return true;
        try
        {
            AccountInfo account = source.Container is { } container ? await container.GetAccountInfoAsync() : await source.Blobs!.GetAccountInfoAsync();
            return account.IsHierarchicalNamespaceEnabled;
        }
        catch (RequestFailedException ex)
        {
            MigrationReport.Note($"The source does not tell whether it has Data Lake directories ({ex.Status} {ex.ErrorCode}). If it has, add --data-lake");
            return false;
        }
    }

    public async Task RunAsync()
    {
        if (source.Container is { } single)
        {
            await CopyAsync(single.Name);
            return;
        }

        await foreach (var container in source.Blobs!.GetBlobContainersAsync())
            await CopyAsync(container.Name);
    }

    private async Task CopyAsync(string name)
    {
        if (options.Includes(name))
            await report.GuardAsync($"directories and access control lists of {name}", () => CopyFileSystemAsync(name));
    }

    private async Task CopyFileSystemAsync(string name)
    {
        var from = source.Lake!.GetFileSystemClient(name);
        var to = target.GetFileSystemClient(options.TargetName(name));
        var paths = new List<PathItem>();
        await foreach (var path in from.GetPathsAsync(new DataLakeGetPathsOptions { Recursive = true }))
            paths.Add(path);
        report.Count("directories", paths.Count(path => path.IsDirectory == true));
        if (options.DryRun)
            return;

        // Parents come first, because a name is always longer than that of its parent.
        foreach (var directory in paths.Where(path => path.IsDirectory == true).OrderBy(path => path.Name.Length))
            await report.GuardAsync($"{name}/{directory.Name}", () => CopyDirectoryAsync(from.GetDirectoryClient(directory.Name), to.GetDirectoryClient(directory.Name)));
        await report.GuardAsync($"access control list of {name}", () => CopyAccessAsync(from.GetDirectoryClient("/"), to.GetDirectoryClient("/")));
        await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = BlobMigrator.ParallelBlobs }, async (path, _) =>
        {
            DataLakePathClient Client(DataLakeFileSystemClient system) => path.IsDirectory == true ? system.GetDirectoryClient(path.Name) : system.GetFileClient(path.Name);
            await report.GuardAsync($"access control list of {name}/{path.Name}", () => CopyAccessAsync(Client(from), Client(to)));
        });
    }

    private static async Task CopyDirectoryAsync(DataLakeDirectoryClient from, DataLakeDirectoryClient to)
    {
        var metadata = Clean((await from.GetPropertiesAsync()).Value.Metadata);
        try
        {
            if (!TargetContainer.SameEntries(metadata, Clean((await to.GetPropertiesAsync()).Value.Metadata)))
                await to.SetMetadataAsync(metadata);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Also for a directory that so far only shows because there are files in it. The SDK fails on an empty list.
            await to.CreateAsync(new DataLakePathCreateOptions { Metadata = metadata.Count == 0 ? null : metadata });
        }

        static Dictionary<string, string> Clean(IDictionary<string, string> metadata) => metadata
            .Where(pair => !pair.Key.Equals(DirectoryMark, StringComparison.OrdinalIgnoreCase)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private async Task CopyAccessAsync(DataLakePathClient from, DataLakePathClient to)
    {
        var wanted = (await from.GetAccessControlAsync()).Value;
        if (IsSame(wanted, (await to.GetAccessControlAsync()).Value))
            return;
        await to.SetAccessControlListAsync([.. wanted.AccessControlList], wanted.Owner, wanted.Group);
        if (!IsSame(wanted, (await to.GetAccessControlAsync()).Value))
            throw new InvalidDataException("the target stored another access control list");
        report.Count("access control lists");
    }

    private static bool IsSame(PathAccessControl left, PathAccessControl right) =>
        string.Equals(left.Owner, right.Owner, StringComparison.Ordinal) && string.Equals(left.Group, right.Group, StringComparison.Ordinal) &&
        left.AccessControlList.Select(entry => entry.ToString()).ToHashSet(StringComparer.Ordinal).SetEquals(right.AccessControlList.Select(entry => entry.ToString()));
}
