namespace StorageMigrator;

/// <summary>
/// The consoles of S3 and some other tools keep a folder as an empty item whose name ends with a slash. SDKs of Azure
/// cannot address such a name, so an empty folder becomes what Azure has for it. A folder with something in it needs
/// nothing, because the names in it already show it.
/// </summary>
internal sealed class FolderMarkers
{
    private readonly List<string> _empty = [];
    private readonly List<string> _used = [];
    private string? _last;

    /// <summary>Takes note of an item, and returns whether it is only a marker. Has to see all items in the order of their names.</summary>
    /// <param name="name">Name of the item.</param>
    /// <param name="length">Length of its content.</param>
    public bool Take(string name, long? length)
    {
        Close(name);
        if (length != 0 || name.Length < 2 || name[^1] != '/' || name[^2] == '/')
            return false;
        _last = name;
        return true;
    }

    /// <summary>Creates the empty folders. The other items have to be copied before.</summary>
    /// <param name="source">Name of the container or bucket.</param>
    /// <param name="copies">Null for a dry run.</param>
    /// <param name="report">Hears about everything.</param>
    /// <param name="hasItemAsync">Whether the source also has an item with the name of the folder.</param>
    public async Task CopyAsync(string source, TargetContainer? copies, MigrationReport report, Func<string, Task<bool>> hasItemAsync)
    {
        Close(null);
        // An earlier run may have copied them while they were empty.
        foreach (var name in _used)
            copies?.See(name);
        foreach (var name in _empty)
        {
            await report.GuardAsync($"{source}/{name}/", async () =>
            {
                if (await hasItemAsync(name))
                    throw new InvalidDataException("it is an empty folder, and the source also has a file with this name. The file is copied, the folder cannot be");
                if (copies is null)
                    report.Count("blobs");
                else
                    await copies.CopyAsync(name, "folder", [() => Task.FromResult(SourceBlob.Folder())]);
            });
        }
    }

    private void Close(string? next)
    {
        if (_last is not null)
            (next?.StartsWith(_last, StringComparison.Ordinal) == true ? _used : _empty).Add(_last[..^1]);
        _last = null;
    }
}
