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

    private StorageEngine(StoreClock clock, MetadataDatabase database, ChunkStore chunks, IContentStore content, ContentPlaces? places, DataDirectory? directory)
    {
        _clock = clock;
        _content = content;
        _directory = directory;
        Database = database;
        Chunks = chunks;
        Places = places;
    }

    public MetadataDatabase Database { get; }
    public ChunkStore Chunks { get; }

    /// <summary>The buckets, null when the content is in files.</summary>
    internal ContentPlaces? Places { get; }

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
            var places = content is S3ContentStore s3 ? new ContentPlaces(s3) : null;
            await CheckContentAsync(state, dialect, content, places, logger);

            // Nothing was changed up to here.
            var clock = new StoreClock();
            PrepareSchema(dialect, state.Version, options.S3, clock, logger);
            database = new MetadataDatabase(dialect, clock, loggers.CreateLogger<MetadataDatabase>(), lost);
            var storeId = await GetStoreIdAsync(database);
            if (places is null)
                await content.PrepareAsync(storeId);
            else
                await places.OpenAsync(database, storeId);
            var metadata = database;
            await content.RecoverAsync(() => LoadKnownChunksAsync(metadata));
            return new StorageEngine(clock, database, new ChunkStore(content, places, database, loggers.CreateLogger<ChunkStore>()), content, places, directory);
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
        Places?.Dispose();
        _directory?.Dispose();
    }

    /// <summary>Refuses content that does not belong to the metadata. Changes nothing.</summary>
    private static async Task CheckContentAsync(DatabaseState state, SqlDialect dialect, IContentStore content, ContentPlaces? places, ILogger logger)
    {
        var (known, hasFiles) = ReadPlaces(state, dialect);
        // Reading would fail for the part that is on the other side.
        if (places is null && known.Find(place => place.HasContent) is { } other)
            throw new StoreException($"The metadata in {dialect.Description} belongs to a store with content in the bucket {other.Place.Bucket}, but CONTENT_STORE is disk. Nothing was changed.");
        if (places is not null && known.Count > 0 && hasFiles)
            throw new StoreException($"The metadata in {dialect.Description} belongs to a store with content in files, but CONTENT_STORE is s3. Nothing was changed.");
        if (places is null || known.Count == 0)
        {
            // Without places, everything has to be where the settings point to.
            var contentId = await WaitForAsync(content.ReadStoreIdAsync, logger);
            CheckIdentity(state, dialect, content, contentId, await content.HasContentAsync());
        }

        if (places is null)
            return;
        await WaitForAsync(async () =>
        {
            await places.CheckAsync(state.StoreId, known);
            return true;
        }, logger);
    }

    private static (List<KnownPlace> Known, bool HasFiles) ReadPlaces(DatabaseState state, SqlDialect dialect)
    {
        // Tables of a newer version may look different. PrepareSchema refuses them.
        if (state.Version is < Schema.FirstWithPlaces or > Schema.Version)
            return ([], false);
        using var db = new Db(dialect.Connect(forWriting: false), dialect);
        var files = db.Scalar<long>(
            """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM chunks WHERE place_id IS NULL)
              OR EXISTS (SELECT 1 FROM pending_deletes WHERE place_id IS NULL) THEN 1 ELSE 0 END
            """);
        return (KnownPlace.Read(db), files != 0);
    }

    /// <summary>
    /// Creates or upgrades the tables. An upgrade takes the right to write first. Otherwise a server that is refused
    /// afterwards would have upgraded the store under the older server that uses it, which could not start again.
    /// </summary>
    private static void PrepareSchema(SqlDialect dialect, long version, S3Options? content, StoreClock clock, ILogger logger)
    {
        // The lock on the data directory protects a local file already, and a new store has nobody to protect.
        if (!dialect.IsRemote || version == 0 || version >= Schema.Version)
        {
            dialect.PrepareSchema(version, content);
            return;
        }

        logger.LogInformation("Upgrading the metadata from schema version {Old} to {New}. This can take minutes for a big store", version, Schema.Version);
        var lease = new WriterLease(dialect, clock, logger);
        using (var db = new WriteDb(dialect.Connect(forWriting: true), dialect))
            lease.Acquire(db);
        // Another server may have finished the same upgrade since the version was read. Doing it again would undo what
        // that server has changed since.
        if (dialect.Inspect().Version != version)
            throw new StoreException($"{dialect.Description} was upgraded by another server just now. This one changed nothing.");
        lease.HoldDuring(() => dialect.PrepareSchema(version, content));
        // On a new connection, because the database may have closed one that was idle during a long upgrade.
        using var last = new WriteDb(dialect.Connect(forWriting: true), dialect);
        lease.Release(last);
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
