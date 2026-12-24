namespace FileBlobEmulator.Storage;

/// <summary>Raised when starting could damage or hide existing data. The server must not continue.</summary>
public sealed class DataDirectoryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Layout of the data directory, held under an exclusive lock for the lifetime of the process.
/// A second process on the same directory would treat the first one's unfinished writes as leftovers.
/// </summary>
public sealed class DataDirectory : IDisposable
{
    private const string LockFileName = ".lock";
    private const string StoreIdFileName = "store.id";

    // Created by operating systems and volume drivers, never by this server.
    private static readonly HashSet<string> IgnoredEntries = new(StringComparer.Ordinal)
        { LockFileName, ".DS_Store", "lost+found" };

    private readonly FileStream _lock;

    private DataDirectory(string root, FileStream lockStream)
    {
        Root = root;
        _lock = lockStream;
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "metadata.db");
    public string StoreIdPath => Path.Combine(Root, StoreIdFileName);
    public string Chunks => Path.Combine(Root, "chunks");
    public string Incoming => Path.Combine(Root, "incoming");
    public string Quarantine => Path.Combine(Root, "quarantine");

    public static DataDirectory Open(string root)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(Path.Combine(root, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException ex)
        {
            throw new DataDirectoryException(
                $"Data directory '{root}' is in use by another process. Two servers on one directory would lose data.", ex);
        }

        return new DataDirectory(root, lockStream);
    }

    /// <summary>True for a directory that has never held a store. Throws if it holds something unknown.</summary>
    public bool IsNew()
    {
        if (File.Exists(DatabasePath) || File.Exists(StoreIdPath))
            return false;

        var unknown = Directory.EnumerateFileSystemEntries(Root).Select(Path.GetFileName)
            .FirstOrDefault(name => !IgnoredEntries.Contains(name!));
        return unknown is null
            ? true
            : throw new DataDirectoryException(
                $"Data directory '{Root}' has no store but contains '{unknown}'. It may belong to an older version or another program, " +
                "or its metadata.db is missing. Nothing was changed. Point BLOB_ROOT at an empty directory, or restore metadata.db and store.id.");
    }

    public void CreateFolders()
    {
        Directory.CreateDirectory(Incoming);
        Directory.CreateDirectory(Quarantine);
        for (var shard = 0; shard < 256; shard++)
            Directory.CreateDirectory(Path.Combine(Chunks, shard.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));

        DurableFileSystem.FlushDirectory(Chunks);
        DurableFileSystem.FlushDirectory(Root);
    }

    public void Dispose() => _lock.Dispose();
}
