using System.Diagnostics;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage;

/// <summary>Opens the metadata and the content, checks that they belong together, and settles interrupted writes.</summary>
public sealed class StorageEngine : IAsyncDisposable
{
    // Containers that start together often have to wait for the database.
    private static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(30);

    private readonly StoreClock _clock;
    private readonly IContentStore _content;
    private readonly DataDirectory? _directory;

    private StorageEngine(StoreClock clock, MetadataDatabase database, ChunkStore chunks, IContentStore content, DataDirectory? directory)
    {
        _clock = clock;
        _content = content;
        _directory = directory;
        Database = database;
        Chunks = chunks;
    }

    public MetadataDatabase Database { get; }
    public ChunkStore Chunks { get; }

    /// <param name="options">Where metadata and content are.</param>
    /// <param name="loggers">Creates the loggers of all parts.</param>
    /// <param name="lost">Called when another server has taken over the store and this one has to stop.</param>
    public static async Task<StorageEngine> OpenAsync(StorageOptions options, ILoggerFactory loggers, Action lost)
    {
        var logger = loggers.CreateLogger<StorageEngine>();
        var directory = options.UsesDataDirectory ? DataDirectory.Open(options.DataRoot) : null;
        IContentStore? content = null;
        MetadataDatabase? database = null;
        try
        {
            var dialect = options.CreateDialect(directory);
            content = options.CreateContentStore(directory, loggers);
            logger.LogInformation("Opening the metadata in {Metadata} and the content in {Content}", dialect.Description, content.Description);
            var state = await WaitForAsync(() => Task.FromResult(dialect.Inspect()), logger);
            var opened = content;
            var contentId = await WaitForAsync(opened.ReadStoreIdAsync, logger);
            CheckIdentity(state, dialect, content, contentId, await opened.HasContentAsync());

            // Nothing was changed up to here.
            var clock = new StoreClock();
            PrepareSchema(dialect, state.Version, clock, logger);
            database = new MetadataDatabase(dialect, clock, loggers.CreateLogger<MetadataDatabase>(), lost);
            await content.PrepareAsync(await GetStoreIdAsync(database));
            var metadata = database;
            await content.RecoverAsync(() => LoadKnownChunksAsync(metadata));
            return new StorageEngine(clock, database, new ChunkStore(content, database, loggers.CreateLogger<ChunkStore>()), content, directory);
        }
        catch
        {
            if (database is not null)
                await database.DisposeAsync();
            if (content is not null)
                await content.DisposeAsync();
            directory?.Dispose();
            throw;
        }
    }

    public string NextETag() => $"\"0x{NextTick():X}\"";

    /// <inheritdoc cref="StoreClock.NextTick"/>
    public long NextTick() => _clock.NextTick();

    /// <inheritdoc cref="StoreClock.ContinueAfter"/>
    internal void ContinueAfter(long tick) => _clock.ContinueAfter(tick);

    public async ValueTask DisposeAsync()
    {
        // Deleting released content needs the database, so it ends first.
        await Chunks.DisposeAsync();
        await Database.DisposeAsync();
        await _content.DisposeAsync();
        _directory?.Dispose();
    }

    /// <summary>
    /// Creates or upgrades the tables. An upgrade takes the right to write first. Otherwise a server that is refused
    /// afterwards would have upgraded the store under the older server that uses it, which could not start again.
    /// </summary>
    private static void PrepareSchema(SqlDialect dialect, long version, StoreClock clock, ILogger logger)
    {
        // The lock on the data directory protects a local file already, and a new store has nobody to protect.
        if (!dialect.IsRemote || version == 0 || version >= Schema.Version)
        {
            dialect.PrepareSchema(version);
            return;
        }

        var lease = new WriterLease(dialect, clock, logger);
        using var db = new WriteDb(dialect.Connect(forWriting: true), dialect);
        lease.Acquire(db);
        dialect.PrepareSchema(version);
        lease.Release(db);
    }

    /// <summary>First contact with a database or a content store, which may still be starting.</summary>
    private static async Task<T> WaitForAsync<T>(Func<Task<T>> contact, ILogger logger)
    {
        for (var watch = Stopwatch.StartNew(); ; await Task.Delay(TimeSpan.FromSeconds(1)))
        {
            try
            {
                return await contact();
            }
            catch (StorageUnavailableException ex) when (watch.Elapsed < ConnectTime)
            {
                logger.LogWarning("{Message} Trying again", ex.Message);
            }
            catch (StorageUnavailableException ex)
            {
                throw new StoreException(ex.Message, ex);
            }
        }
    }

    /// <summary>
    /// The metadata and the content carry the same id. A pair that does not match would make every blob look lost, or
    /// make content in use look like leftovers.
    /// </summary>
    private static void CheckIdentity(DatabaseState state, SqlDialect dialect, IContentStore content, string? contentId, bool hasContent)
    {
        if (state.StoreId is null)
        {
            if (contentId is not null || hasContent)
                throw new StoreException(
                    $"{content.Description} contains data, but the metadata in {dialect.Description} is new or empty. Restore the metadata that belongs to it. Nothing was changed.");
            return;
        }

        if (contentId is null)
        {
            // A start that was interrupted between the two steps leaves a store without content.
            if (hasContent || state.HasChunks)
                throw new StoreException(
                    $"{content.Description} has no store.id, but the metadata in {dialect.Description} belongs to a store with content. Restore store.id, or point to the right content. Nothing was changed.");
            return;
        }

        if (!string.Equals(contentId, state.StoreId, StringComparison.Ordinal))
            throw new StoreException(
                $"The metadata in {dialect.Description} and the content in {content.Description} belong to different stores. Restore a matching pair. Nothing was changed.");
    }

    private static async Task<string> GetStoreIdAsync(MetadataDatabase database)
    {
        var id = await database.ReadAsync(db => db.Scalar<string>("""SELECT value FROM meta WHERE "key" = 'store_id'"""));
        if (id is not null)
            return id;
        id = Guid.NewGuid().ToString("N");
        await database.WriteAsync(db => db.Execute("INSERT INTO meta VALUES('store_id', ?1)", id));
        return id;
    }

    private static async Task<KnownChunks> LoadKnownChunksAsync(MetadataDatabase database)
    {
        var (used, released) = await database.ReadAsync(db => (
            db.Query("SELECT id FROM chunks", row => row.GetString(0)),
            db.Query("SELECT chunk_id FROM pending_deletes", row => row.GetString(0))));
        return new KnownChunks(used.ToHashSet(StringComparer.Ordinal), released.ToHashSet(StringComparer.Ordinal));
    }
}
