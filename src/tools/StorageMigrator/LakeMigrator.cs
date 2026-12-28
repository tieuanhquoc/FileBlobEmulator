using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;

namespace StorageMigrator;

/// <summary>
/// Copies what the blob service does not show of an account with directories: the directories, and owner, group and
/// access control list of every path. For each container it runs after the blobs, which are the files.
/// </summary>
internal sealed class LakeMigrator(DataLakeServiceClient source, DataLakeServiceClient target, MigrationReport report, Journal journal, MigrationOptions options)
{
    private const string DirectoryMark = "hdi_isfolder";

    private readonly Settings _settings = new(journal, options);

    /// <summary>Whether the source has directories. A SAS for one container may not be allowed to ask.</summary>
    public static async Task<bool> IsNeededAsync(SourceAddress source, MigrationReport report, MigrationOptions options)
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
            report.Note($"The source does not tell whether it has Data Lake directories ({ex.Status} {ex.ErrorCode}). If it has, {options.Advice.CopyPermissions}");
            return false;
        }
    }

    /// <summary>To be called for each file that the blob service has just written.</summary>
    public Task OwnFileAsync(string name, Destination destination, string path) =>
        OwnAccessAsync(name, destination, path, target.GetFileSystemClient(destination.Name).GetFileClient(destination.Folder + path));

    /// <summary>To be called for a container that was just created.</summary>
    public Task OwnRootAsync(string name, Destination destination) =>
        OwnAccessAsync(name, destination, "", target.GetFileSystemClient(destination.Name).GetDirectoryClient("/"));

    /// <param name="name">Name of the container in the source.</param>
    /// <param name="destination">Where it goes.</param>
    /// <param name="copies">Its blobs in the target. Null for a dry run.</param>
    public async Task CopyAsync(string name, Destination destination, TargetContainer? copies)
    {
        var from = source.GetFileSystemClient(name);
        var to = target.GetFileSystemClient(destination.Name);
        var paths = new List<PathItem>();
        await foreach (var path in from.GetPathsAsync(new DataLakeGetPathsOptions { Recursive = true }))
            paths.Add(path);
        report.Count("directories", paths.Count(path => path.IsDirectory == true));
        if (copies is null)
            return;

        // What belongs to the whole source belongs to its folder in the target, not to everything else there.
        var root = to.GetDirectoryClient(destination.Folder.Length == 0 ? "/" : destination.Folder.TrimEnd('/'));
        await report.GuardAsync($"access control list of {name}", async () =>
        {
            if (destination.Folder.Length > 0 && await CreateMissingAsync(root, new DataLakePathCreateOptions()))
                await OwnAccessAsync(name, destination, "", root);
            await CopyAccessAsync(name, destination, "", from.GetDirectoryClient("/"), root);
        });

        // Parents come first, because a name is always longer than that of its parent.
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in paths.Where(path => path.IsDirectory == true).OrderBy(path => path.Name.Length))
        {
            if (await report.GuardAsync($"{name}/{directory.Name}",
                    () => CopyDirectoryAsync(name, destination, directory.Name, from.GetDirectoryClient(directory.Name), to.GetDirectoryClient(destination.Folder + directory.Name))))
                directories.Add(directory.Name);
        }

        // Whatever could not be copied was reported, and what has its name in the target belongs to somebody else.
        var copied = paths.Where(path => path.IsDirectory == true ? directories.Contains(path.Name) : copies.Has(path.Name));
        await Parallel.ForEachAsync(copied, report.AtOnce(BlobMigrator.ParallelBlobs), async (path, _) =>
        {
            DataLakePathClient Client(DataLakeFileSystemClient system, string folder) => path.IsDirectory == true
                ? system.GetDirectoryClient(folder + path.Name)
                : system.GetFileClient(folder + path.Name);
            await report.GuardAsync($"access control list of {name}/{path.Name}", () => CopyAccessAsync(name, destination, path.Name, Client(from, ""), Client(to, destination.Folder)));
        });
    }

    /// <summary>Null when it is missing, also for a directory that only shows because there are files in it.</summary>
    private static async Task<PathProperties?> PropertiesAsync(DataLakePathClient path)
    {
        try
        {
            return (await path.GetPropertiesAsync()).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Returns whether the directory is new.</summary>
    private static async Task<bool> CreateMissingAsync(DataLakeDirectoryClient directory, DataLakePathCreateOptions options)
    {
        if (await PropertiesAsync(directory) is not null)
            return false;
        // One that shows because of its files counts as existing here, so it is created without the condition. That
        // cannot replace a file, which the service refuses.
        if (await directory.CreateIfNotExistsAsync(options) is null && await PropertiesAsync(directory) is null)
            await directory.CreateAsync(options);
        return true;
    }

    private async Task CopyDirectoryAsync(string name, Destination destination, string path, DataLakeDirectoryClient from, DataLakeDirectoryClient to)
    {
        // Without properties of its own, the directory shows in the target as well because of its files.
        if (await PropertiesAsync(from) is not { } properties)
            return;
        var metadata = WithoutMark(properties.Metadata);
        var key = $"metadata of directory {Place(name, destination, path)}";
        // The SDK fails on an empty list.
        if (await CreateMissingAsync(to, new DataLakePathCreateOptions { Metadata = metadata.Count == 0 ? null : metadata }))
        {
            await _settings.OwnAsync(key, StoredAsync);
            await OwnAccessAsync(name, destination, path, to);
        }

        await _settings.CopyAsync(key, Settings.Describe(metadata), StoredAsync, () => to.SetMetadataAsync(metadata));

        async Task<string> StoredAsync() => await PropertiesAsync(to) is { IsDirectory: true } stored
            ? Settings.Describe(WithoutMark(stored.Metadata))
            : throw new InvalidDataException("the target has a file with the name of this directory");

        static Dictionary<string, string> WithoutMark(IDictionary<string, string> metadata) => metadata
            .Where(pair => !pair.Key.Equals(DirectoryMark, StringComparison.OrdinalIgnoreCase)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private Task OwnAccessAsync(string name, Destination destination, string path, DataLakePathClient to) =>
        _settings.OwnAsync($"access of {Place(name, destination, path)}", () => DescribeAccessAsync(to));

    private async Task CopyAccessAsync(string name, Destination destination, string path, DataLakePathClient from, DataLakePathClient to)
    {
        var access = (await from.GetAccessControlAsync()).Value;
        var wanted = Describe(access);
        var isWritten = await _settings.CopyAsync($"access of {Place(name, destination, path)}", wanted, () => DescribeAccessAsync(to), async () =>
        {
            await to.SetAccessControlListAsync([.. access.AccessControlList], access.Owner, access.Group);
            if (!wanted.Equals(await DescribeAccessAsync(to), StringComparison.Ordinal))
                throw new InvalidDataException("the target stored another access control list");
        });
        if (isWritten)
            report.Count("access control lists");
    }

    private static string Place(string name, Destination destination, string path) => $"{destination.Name}/{destination.Folder}{path} < {name}/{path}";

    private static async Task<string> DescribeAccessAsync(DataLakePathClient path) => Describe((await path.GetAccessControlAsync()).Value);

    private static string Describe(PathAccessControl access) =>
        $"{access.Owner}\n{access.Group}\n" + string.Join('\n', access.AccessControlList.Select(entry => entry.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
}
