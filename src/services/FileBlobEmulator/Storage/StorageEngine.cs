namespace FileBlobEmulator.Storage;

/// <summary>Opens the data directory, checks that its parts belong together, and settles interrupted writes.</summary>
public sealed class StorageEngine : IAsyncDisposable
{
    private readonly DataDirectory _directory;
    private long _lastTick;

    private StorageEngine(DataDirectory directory, MetadataDatabase database, ChunkStore chunks)
    {
        _directory = directory;
        Database = database;
        Chunks = chunks;
    }

    public MetadataDatabase Database { get; }
    public ChunkStore Chunks { get; }

    /// <summary>What the last start found. Shown in the log and used by tests.</summary>
    public RecoveryReport Recovery { get; private set; } = new(0, 0, []);

    public static async Task<StorageEngine> OpenAsync(string root, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger<StorageEngine>();
        var directory = DataDirectory.Open(root);
        MetadataDatabase? database = null;
        try
        {
            var isNew = directory.IsNew();
            if (!isNew && !File.Exists(directory.DatabasePath))
                throw new DataDirectoryException(
                    $"'{directory.Root}' has store.id but no metadata.db. Restore metadata.db. Nothing was changed.");

            directory.CreateFolders();
            var chunks = new ChunkStore(directory, loggers.CreateLogger<ChunkStore>());
            database = new MetadataDatabase(directory.DatabasePath, chunks);
            await CheckIdentityAsync(directory, database);
            var engine = new StorageEngine(directory, database, chunks);
            engine.Recovery = StorageRecovery.Run(directory, database, logger);
            return engine;
        }
        catch
        {
            if (database is not null)
                await database.DisposeAsync();
            directory.Dispose();
            throw;
        }
    }

    public string NextETag() => $"\"0x{NextTick():X}\"";

    /// <summary>The current time in ticks. Values never repeat, even when two changes happen in the same tick.</summary>
    public long NextTick()
    {
        long previous, next;
        do
        {
            previous = Interlocked.Read(ref _lastTick);
            next = Math.Max(previous + 1, DateTime.UtcNow.Ticks);
        } while (Interlocked.CompareExchange(ref _lastTick, next, previous) != previous);

        return next;
    }

    public async ValueTask DisposeAsync()
    {
        await Database.DisposeAsync();
        _directory.Dispose();
    }

    private static async Task CheckIdentityAsync(DataDirectory directory, MetadataDatabase database)
    {
        var databaseId = database.Read(db => db.Scalar<string>("SELECT value FROM meta WHERE key = 'store_id'"));
        var directoryId = File.Exists(directory.StoreIdPath) ? (await File.ReadAllTextAsync(directory.StoreIdPath)).Trim() : null;
        var hasChunks = Directory.EnumerateFiles(directory.Chunks, "*", SearchOption.AllDirectories).Any();

        if (databaseId is null)
        {
            if (directoryId is not null || hasChunks)
                throw new DataDirectoryException(
                    $"'{directory.Root}' contains data but metadata.db is new or empty. Restore the metadata.db that belongs to it. Nothing was changed.");
            databaseId = Guid.NewGuid().ToString("N");
            await database.WriteAsync(db =>
            {
                db.Execute("INSERT INTO meta VALUES('store_id', ?1)", databaseId);
                db.Execute("INSERT INTO meta VALUES('schema_version', ?1)", Schema.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            });
        }

        if (directoryId is null)
        {
            // A start that was interrupted between the two steps leaves a store without content.
            if (hasChunks || database.Read(db => db.Scalar<long>("SELECT COUNT(*) FROM chunks")) > 0)
                throw new DataDirectoryException($"'{directory.Root}' contains data but store.id is missing. Restore store.id. Nothing was changed.");
            DurableFileSystem.CreateText(directory.StoreIdPath, databaseId);
        }
        else if (!string.Equals(directoryId, databaseId, StringComparison.Ordinal))
        {
            throw new DataDirectoryException(
                $"metadata.db and the files in '{directory.Root}' belong to different stores. Restore a matching pair. Nothing was changed.");
        }

        var version = database.Read(db => db.Scalar<string>("SELECT value FROM meta WHERE key = 'schema_version'"));
        if (!string.Equals(version, Schema.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
            throw new DataDirectoryException($"'{directory.Root}' uses schema version {version}, this server supports {Schema.Version}.");
    }
}
