using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Blob;

/// <summary>A file or directory in a listing.</summary>
/// <param name="Name">Path without a slash at the end.</param>
/// <param name="Row">Null for a directory that exists only because something is in it.</param>
/// <param name="Next">Where a listing goes on after this entry.</param>
internal sealed record PathEntry(string Name, BlobRow? Row, ListPosition Next)
{
    public bool IsDirectory => Row?.IsDirectory ?? true;
}

/// <summary>
/// Reads blobs as a tree. Blobs that were uploaded through the Blob service have no rows for the directories in their
/// names. Those directories exist all the same.
/// </summary>
internal static class PathScan
{
    /// <summary>
    /// What is in a directory, in the order of the names. A directory without a row comes where its content is. The empty
    /// path is the root.
    /// </summary>
    public static IEnumerable<PathEntry> Paths(this Db db, long containerId, string directory, bool recursive, ListPosition? after, int pageSize)
    {
        var prefix = directory.Length == 0 ? "" : directory + "/";
        var position = after ?? new ListPosition(prefix, "");
        return recursive ? db.AllBelow(containerId, prefix, position, pageSize) : db.Children(containerId, prefix, position, pageSize);
    }

    private static IEnumerable<PathEntry> AllBelow(this Db db, long containerId, string prefix, ListPosition position, int pageSize)
    {
        foreach (var blob in db.BlobsAfter(containerId, position, BlobSelection.Current, pageSize))
        {
            if (!blob.Name.StartsWith(prefix, StringComparison.Ordinal))
                yield break;
            for (var slash = blob.Name.IndexOf('/', prefix.Length); slash >= 0; slash = blob.Name.IndexOf('/', slash + 1))
            {
                // Everything in a directory is listed in a row, so it is new unless the entry before was in it too.
                var inside = blob.Name[..(slash + 1)];
                if (!position.Name.StartsWith(inside, StringComparison.Ordinal) && db.IsImplied(containerId, blob.Name[..slash]))
                    yield return new PathEntry(blob.Name[..slash], null, new ListPosition(inside, ""));
            }

            position = new ListPosition(blob.Name, blob.Snapshot);
            // Some tools mark a directory with a blob whose name ends in a slash.
            if (!blob.Name.EndsWith('/'))
                yield return new PathEntry(blob.Name, blob, position);
        }
    }

    private static IEnumerable<PathEntry> Children(this Db db, long containerId, string prefix, ListPosition position, int pageSize)
    {
        while (true)
        {
            string? directory = null;
            foreach (var blob in db.BlobsAfter(containerId, position, BlobSelection.Current, pageSize))
            {
                if (!blob.Name.StartsWith(prefix, StringComparison.Ordinal))
                    yield break;
                var slash = blob.Name.IndexOf('/', prefix.Length);
                if (slash >= 0)
                {
                    directory = blob.Name[..slash];
                    break;
                }

                position = new ListPosition(blob.Name, blob.Snapshot);
                if (blob.Name.Length > prefix.Length)
                    yield return new PathEntry(blob.Name, blob, position);
            }

            if (directory is null)
                yield break;
            // Skips what is in the directory with one seek.
            position = new ListPosition(ListPosition.After(directory + "/"), "");
            if (db.IsImplied(containerId, directory))
                yield return new PathEntry(directory, null, position);
        }
    }

    /// <summary>Something is stored below this path. An empty blob that only marks the directory does not count as content.</summary>
    public static bool HasChildren(this Db db, long containerId, string path) =>
        db.Below(containerId, path, 2).Any(blob => blob.Name.Length > path.Length + 1 || blob.Length > 0);

    /// <summary>The path is a directory because of what is stored below it.</summary>
    public static bool IsPrefix(this Db db, long containerId, string path) => db.Below(containerId, path, 1).Any();

    private static IEnumerable<BlobRow> Below(this Db db, long containerId, string path, int pageSize) =>
        db.BlobsAfter(containerId, new ListPosition(path + "/", ""), BlobSelection.Current, pageSize)
            .TakeWhile(blob => blob.Name.StartsWith(path + "/", StringComparison.Ordinal));

    private static bool IsImplied(this Db db, long containerId, string directory) =>
        directory.Length > 0 && !directory.EndsWith('/') && db.FindBlob(containerId, directory) is null;
}
