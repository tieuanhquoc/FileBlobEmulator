using System.Collections.Concurrent;
using System.Diagnostics;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Deletes content after the commit that removed its last reference. It works through the ids that such transactions
/// put into pending_deletes and never looks for content that seems unused. After a crash it finds the same rows again.
/// Every place has a list of its own, so that a bucket that is gone does not stop the deletions in the others.
/// </summary>
internal sealed class ReleasedChunks : IAsyncDisposable
{
    private const int PageSize = 200;

    // Content that is being read, or a store that is down, must not make a list grow without limit in memory.
    private const int MaxOpen = 10_000;
    private const int ParallelDeletes = 8;

    // Then the place itself is the problem. Each try can take half a minute, and the other places wait for the last one.
    private const int MaxFailures = 2 * ParallelDeletes;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    // A backup runs in another process, reads the metadata and then copies the content. Without this time, it would
    // never catch up with blobs that are replaced all the time.
    private static readonly TimeSpan KeepTime = TimeSpan.FromSeconds(10);

    // While the server stops, it still keeps every other server away from the store.
    private static readonly TimeSpan ShutdownTime = TimeSpan.FromSeconds(10);

    private readonly IContentStore _content;
    private readonly MetadataDatabase _database;
    private readonly ChunkPins _pins;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _signal = new(1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _deadline = new();

    // By place, 0 for files.
    private readonly Dictionary<long, Waiting> _waiting = [];
    private readonly Task _loop;

    public ReleasedChunks(IContentStore content, MetadataDatabase database, ChunkPins pins, ILogger logger)
    {
        _content = content;
        _database = database;
        _pins = pins;
        _logger = logger;
        _database.ChunksReleased += Wake;
        _pins.ReleasedChunkUnpinned += Wake;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Finishes what can be deleted in a short time. The rest stays in the database for the next start.</summary>
    public async ValueTask DisposeAsync()
    {
        _database.ChunksReleased -= Wake;
        _pins.ReleasedChunkUnpinned -= Wake;
        await _stopping.CancelAsync();
        _deadline.CancelAfter(ShutdownTime);
        await _loop;
        await TryDeleteAsync(keep: false);
        _deadline.Dispose();
        _stopping.Dispose();
        _signal.Dispose();
    }

    private void Wake(object? sender, EventArgs args)
    {
        // One waiting signal is enough, because every run looks at everything.
        if (_signal.CurrentCount == 0)
            _signal.Release();
    }

    private async Task RunAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(NextRun(), _stopping.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await TryDeleteAsync(keep: true);
        }
    }

    /// <summary>When the next content has been kept long enough, or a failed or pinned one is worth another try.</summary>
    private TimeSpan NextRun()
    {
        var ages = _waiting.Values.SelectMany(place => place.Open).Select(item => Stopwatch.GetElapsedTime(item.Seen))
            .Where(age => age < KeepTime).ToList();
        // A little later than exact, so that it does not wake up just before.
        return ages.Count == 0 ? RetryInterval : KeepTime - ages.Max() + TimeSpan.FromMilliseconds(50);
    }

    private async Task TryDeleteAsync(bool keep)
    {
        foreach (var place in _content.Places)
            _waiting.TryAdd(place ?? 0, new Waiting(place ?? 0));
        await Task.WhenAll(_waiting.Values.Select(place => TryDeleteAsync(place, keep)));
    }

    private async Task TryDeleteAsync(Waiting place, bool keep)
    {
        if (keep && place.LastFailure is { } failure && Stopwatch.GetElapsedTime(failure) < RetryInterval)
            return;
        place.LastFailure = null;
        try
        {
            while (place.LastFailure is null && await ReadMoreAsync(place))
                await DeleteOpenAsync(place, keep);
            if (place.LastFailure is null)
                await DeleteOpenAsync(place, keep);
        }
        catch (Exception ex)
        {
            // Nothing is lost, the rows are still there.
            _logger.LogWarning(ex, "Deleting released content failed, it will be tried again");
        }
    }

    /// <summary>Returns true when there may be more rows.</summary>
    private async Task<bool> ReadMoreAsync(Waiting place)
    {
        if (place.Open.Count >= MaxOpen)
            return false;
        // There is one writer, so the rows become visible in the order of their numbers.
        var rows = await _database.ReadAsync(db => db.Query(
            """
            SELECT sequence, chunk_id, place_id, object_key FROM pending_deletes
              WHERE sequence > ?1 AND COALESCE(place_id, 0) = ?2 ORDER BY sequence LIMIT ?3
            """,
            row => new PendingDelete(row.GetInt64(0), ChunkAddress.Read(row, 1), Stopwatch.GetTimestamp()), place.LastSeen, place.Id, (long)PageSize));
        if (rows.Count == 0)
            return false;
        place.Open.AddRange(rows);
        place.LastSeen = rows[^1].Sequence;
        return rows.Count == PageSize;
    }

    private async Task DeleteOpenAsync(Waiting place, bool keep)
    {
        // With a full list, waiting would make the deletions fall behind the changes for good.
        var deletable = place.Open.Where(item => !_pins.IsPinned(item.Chunk.Id) &&
            (!keep || place.Open.Count >= MaxOpen || Stopwatch.GetElapsedTime(item.Seen) >= KeepTime)).ToList();
        if (deletable.Count == 0)
            return;
        var deleted = new ConcurrentDictionary<long, bool>();
        var failed = new ConcurrentDictionary<long, bool>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = ParallelDeletes, CancellationToken = _deadline.Token };
        try
        {
            await Parallel.ForEachAsync(deletable, options, async (item, cancellationToken) =>
            {
                if (failed.Count >= MaxFailures)
                    return;
                try
                {
                    await _content.DeleteAsync(item.Chunk, cancellationToken);
                    deleted[item.Sequence] = true;
                }
                catch (Exception ex)
                {
                    failed[item.Sequence] = true;
                    _logger.LogWarning(ex, "Could not delete released content {Id}, it will be tried again", item.Chunk.Id);
                }
            });
        }
        finally
        {
            // The ones that failed go to the end, so that the others have their turn next time.
            var again = place.Open.Where(item => failed.ContainsKey(item.Sequence)).ToList();
            place.Open.RemoveAll(item => deleted.ContainsKey(item.Sequence) || failed.ContainsKey(item.Sequence));
            place.Open.AddRange(again);
            if (again.Count > 0)
                place.LastFailure = Stopwatch.GetTimestamp();
            _database.ClearPendingDeletes(deleted.Keys);
        }
    }

    /// <summary>What has to be deleted in one place, as far as it has been read.</summary>
    private sealed class Waiting(long id)
    {
        public long Id => id;
        public List<PendingDelete> Open { get; } = [];
        public long LastSeen { get; set; }

        /// <summary>Null when the last try had no error.</summary>
        public long? LastFailure { get; set; }
    }

    private sealed record PendingDelete(long Sequence, ChunkAddress Chunk, long Seen);
}
