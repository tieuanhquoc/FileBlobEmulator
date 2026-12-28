using System.Globalization;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Layout of the data directory, held under an exclusive lock for the lifetime of the process. It holds the content
/// files, the SQLite database, or both. A second process on the same directory would treat the first one's unfinished
/// writes as leftovers.
/// </summary>
public sealed class DataDirectory : IDisposable
{
    private const string LockFileName = ".lock";
    private const string StoreIdFileName = "store.id";

    // What the migration tool remembers. It says nothing about the store, and can be there before one that is moved here.
    private const string MigrationsFolder = "migrations";

    // The others are created by operating systems and volume drivers, never by this server.
    private static readonly HashSet<string> IgnoredEntries = new(StringComparer.Ordinal)
        { LockFileName, MigrationsFolder, ".DS_Store", "lost+found" };

    private readonly FileStream? _lock;

    private DataDirectory(string root, FileStream? lockStream)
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

    public string PathOf(string chunkId) => Path.Combine(Chunks, chunkId[..2], chunkId);

    /// <summary>Takes the lock. Throws if the directory holds something unknown instead of a store.</summary>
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
            throw new StoreException(
                $"Data directory '{root}' is in use by another process. Two servers on one directory would lose data.", ex);
        }

        var directory = new DataDirectory(root, lockStream);
        try
        {
            directory.RefuseUnknownEntries();
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    /// <summary>The same directory without the lock, for looking at it while a server uses it.</summary>
    public static DataDirectory View(string root) => new(Path.GetFullPath(root), null);

    public void CreateContentFolders()
    {
        Directory.CreateDirectory(Incoming);
        Directory.CreateDirectory(Quarantine);
        for (var shard = 0; shard < 256; shard++)
            Directory.CreateDirectory(Path.Combine(Chunks, shard.ToString("x2", CultureInfo.InvariantCulture)));

        DurableFileSystem.FlushDirectory(Chunks);
        DurableFileSystem.FlushDirectory(Root);
    }

    public void Dispose() => _lock?.Dispose();

    private void RefuseUnknownEntries()
    {
        if (File.Exists(DatabasePath) || File.Exists(StoreIdPath))
            return;
        var unknown = Directory.EnumerateFileSystemEntries(Root).Select(Path.GetFileName)
            .FirstOrDefault(name => !IgnoredEntries.Contains(name!));
        if (unknown is not null)
            throw new StoreException(
                $"Data directory '{Root}' has no store but contains '{unknown}'. It may belong to an older version or another program, " +
                "or its metadata.db is missing. Nothing was changed. Point BLOB_ROOT at an empty directory, or restore metadata.db and store.id.");
    }
}
