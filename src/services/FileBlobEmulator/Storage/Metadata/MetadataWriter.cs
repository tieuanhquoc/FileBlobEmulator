using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// The one thread that writes. Requests that arrive together are committed in one transaction, so they share one disk
/// flush. A request that fails is undone alone and does not affect the others.
/// </summary>
internal sealed class MetadataWriter : IDisposable
{
    /// <summary>
    /// How often a server without work changes the writer row on a database server, to show that it is running. See
    /// <see cref="WriterLease"/>.
    /// </summary>
    public static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(2);

    // Bounds how long the first request in a batch waits for the others.
    private const int MaxBatchSize = 64;

    private readonly SqlDialect _dialect;
    private readonly WriterLease _lease;
    private readonly ILogger _logger;
    private readonly Action _released;
    private readonly Action _lost;
    private readonly BlockingCollection<WorkItem> _queue = [];
    private readonly ConcurrentQueue<long> _finishedDeletes = new();
    private readonly Thread _thread;
    private WriteDb? _db;
    private bool _isLost;

    /// <param name="dialect">The database to write to.</param>
    /// <param name="clock">Gives out the ticks that are stored with each transaction.</param>
    /// <param name="logger">Receives failures that no request can report.</param>
    /// <param name="released">Called after a commit that left content without a reference.</param>
    /// <param name="lost">Called once when another server has taken over.</param>
    public MetadataWriter(SqlDialect dialect, StoreClock clock, ILogger logger, Action released, Action lost)
    {
        _dialect = dialect;
        _logger = logger;
        _released = released;
        _lost = lost;
        _lease = new WriterLease(dialect, clock, logger);
        _db = new WriteDb(dialect.Connect(forWriting: true), dialect);
        try
        {
            _lease.Acquire(_db);
        }
        catch
        {
            _db.Dispose();
            throw;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "metadata-writer" };
        _thread.Start();
    }

    public Task<T> Enqueue<T>(Func<WriteDb, T> change)
    {
        var item = new WorkItem<T>(change);
        try
        {
            _queue.Add(item);
            return item.Task;
        }
        catch (InvalidOperationException)
        {
            return Task.FromException<T>(new StorageUnavailableException("The server is stopping."));
        }
    }

    /// <summary>Removes rows of pending_deletes together with the next change. Being late is harmless.</summary>
    public void ClearPendingDeletes(IEnumerable<long> sequences)
    {
        foreach (var sequence in sequences)
            _finishedDeletes.Enqueue(sequence);
    }

    /// <summary>Finishes the waiting changes and ends the thread, which closes the connection.</summary>
    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join();
        _queue.Dispose();
    }

    private void Run()
    {
        var batch = new List<WorkItem>(MaxBatchSize);
        // A local file needs no sign of life, see WriterLease.
        var wait = _dialect.IsRemote ? IdleInterval : Timeout.InfiniteTimeSpan;
        while (!_queue.IsCompleted)
        {
            batch.Clear();
            if (_queue.TryTake(out var first, wait))
                batch.Add(first);
            while (batch.Count is > 0 and < MaxBatchSize && _queue.TryTake(out var next))
                batch.Add(next);
            if (batch.Count > 0 || (_dialect.IsRemote && !_queue.IsCompleted))
                Commit(batch);
        }

        Finish();
    }

    private void Finish()
    {
        if (!_isLost)
        {
            while (!_finishedDeletes.IsEmpty && Commit([]))
            {
            }

            try
            {
                if (_db is not null)
                    _lease.Release(_db);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not mark the database as free, the next start takes a few seconds longer: {Message}", ex.Message);
            }
        }

        _db?.Dispose();
    }

    /// <summary>Returns true when the transaction was committed.</summary>
    private bool Commit(List<WorkItem> batch)
    {
        if (_isLost)
        {
            FailAll(batch, new StorageUnavailableException("Another server has taken over the metadata database."));
            return false;
        }

        var marker = WriterLease.NewMarker();
        var finishedDeletes = TakeFinishedDeletes();
        var (hasBegun, commitSent) = (false, false);
        var watch = Stopwatch.StartNew();
        bool released;
        try
        {
            var db = Begin();
            hasBegun = true;
            foreach (var sequence in finishedDeletes)
                db.Execute("DELETE FROM pending_deletes WHERE sequence = ?1", sequence);
            foreach (var item in batch)
                item.Run(db);
            _lease.Stamp(db, marker);
            released = db.HasReleased;
            commitSent = true;
            db.Commit();
        }
        catch (Exception ex)
        {
            // After a timeout, running every change alone could block all writes for hours.
            var isRejected = hasBegun && !commitSent && watch.Elapsed.TotalSeconds < SqlDialect.CommandTimeout && IsRejected(ex);
            Abandon();
            var isCommitted = commitSent ? _lease.WasCommitted(marker) : false;
            if (isCommitted is null)
            {
                _logger.LogError(ex, "It is unknown whether {Count} changes were committed, their content is kept", batch.Count);
                FailAll(batch, new CommitUnknownException(ex));
                return false;
            }

            if (isCommitted is false)
            {
                ClearPendingDeletes(finishedDeletes);
                if (isRejected)
                    RunAlone(batch, ex);
                else
                    Refuse(batch, ex);
                return false;
            }

            // Whether something was released is not known for certain here, looking for it costs only one query.
            released = true;
        }

        foreach (var item in batch)
            item.Complete();
        if (released)
            _released();
        return true;
    }

    /// <summary>The database server refused a statement, while the connection to it still works.</summary>
    private bool IsRejected(Exception ex) =>
        _dialect.IsRemote && _db is { IsUsable: true } && (ex is DbException || ex is TransactionLostException { InnerException: DbException });

    /// <summary>
    /// Finds the change that the database rejected, by giving each one a transaction of its own. Only that change
    /// fails then. This does not happen in normal operation, because every change is checked before it is written.
    /// </summary>
    private void RunAlone(List<WorkItem> batch, Exception reason)
    {
        if (batch.Count > 1)
        {
            _logger.LogWarning(reason, "The database rejected one of {Count} changes, they are repeated one by one", batch.Count);
            foreach (var item in batch)
                Commit([item]);
            return;
        }

        _logger.LogError(reason, "The database rejected a change");
        FailAll(batch, (reason as TransactionLostException)?.InnerException ?? reason);
    }

    /// <summary>Starts a transaction. A connection that broke while it was idle is replaced once.</summary>
    private WriteDb Begin()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _db ??= new WriteDb(_dialect.Connect(forWriting: true), _dialect);
                _db.Begin();
                WriterLease.Hold(_db);
                _db.Flush();
                return _db;
            }
            catch (Exception ex) when (attempt == 0 && _dialect.IsRemote && ex is not StorageUnavailableException)
            {
                Abandon();
            }
        }
    }

    /// <summary>The changes are certainly not in the database.</summary>
    private void Refuse(List<WorkItem> batch, Exception reason)
    {
        if (reason is LeaseLostException)
        {
            _isLost = true;
            _logger.LogCritical("{Message}", reason.Message);
            FailAll(batch, new StorageUnavailableException(reason.Message, reason));
            _lost();
            return;
        }

        _logger.LogError(reason, "A transaction with {Count} changes failed and was not committed", batch.Count);
        FailAll(batch, reason as StorageUnavailableException ??
                       new StorageUnavailableException("The metadata database did not accept the change.", reason));
    }

    private static void FailAll(List<WorkItem> batch, Exception reason)
    {
        foreach (var item in batch)
            item.Fail(reason);
    }

    /// <summary>Gives up the transaction by closing its connection, which works in whatever state it is.</summary>
    private void Abandon()
    {
        try
        {
            _db?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Closing a broken database connection failed: {Message}", ex.Message);
        }

        _db = null;
    }

    private List<long> TakeFinishedDeletes()
    {
        // Bounded, so that the first change after a big deletion does not wait for all of it.
        const int maxRows = 1000;
        var taken = new List<long>();
        while (taken.Count < maxRows && _finishedDeletes.TryDequeue(out var sequence))
            taken.Add(sequence);
        return taken;
    }
}
