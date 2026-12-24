using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace FileBlobEmulator.Storage;

/// <summary>
/// SQLite database for all metadata. Reads run in parallel on pooled connections. Writes go through one thread,
/// which commits requests that arrive together in a single transaction, so they share one disk flush.
/// </summary>
public sealed class MetadataDatabase : IAsyncDisposable
{
    // Bounds how long the first request in a batch waits for the others.
    private const int MaxBatchSize = 64;

    private readonly string _connectionString;
    private readonly ChunkStore _chunks;
    private readonly ConcurrentBag<Db> _readers = [];
    private readonly Channel<WorkItem> _writes = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly WriteDb _writer;
    private readonly Thread _writerThread;

    public MetadataDatabase(string path, ChunkStore chunks)
    {
        _chunks = chunks;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        _writer = new WriteDb(OpenConnection());
        // FULL flushes the log on every commit. WAL keeps readers unblocked while a write is in progress.
        _writer.Scalar<string>("PRAGMA journal_mode = WAL");
        foreach (var statement in Schema.Statements)
            Run(_writer, statement);
        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "metadata-writer" };
        _writerThread.Start();
    }

    /// <summary>Runs a query against one consistent snapshot of the database.</summary>
    public T Read<T>(Func<Db, T> query)
    {
        if (!_readers.TryTake(out var reader))
            reader = new Db(OpenConnection());
        var healthy = false;
        try
        {
            reader.Execute("BEGIN");
            var result = query(reader);
            reader.Execute("COMMIT");
            healthy = true;
            return result;
        }
        catch (Exception ex) when (ex is not SqliteException)
        {
            reader.Execute("ROLLBACK");
            healthy = true;
            throw;
        }
        finally
        {
            if (healthy)
                _readers.Add(reader);
            else
                reader.Dispose();
        }
    }

    /// <summary>
    /// Runs a change atomically. The task completes only after the change is on disk. If the delegate throws,
    /// its changes are rolled back and the exception reaches the caller.
    /// </summary>
    public Task<T> WriteAsync<T>(Func<WriteDb, T> change)
    {
        var item = new WorkItem<T>(change);
        return _writes.Writer.TryWrite(item)
            ? item.Task
            : Task.FromException<T>(new ObjectDisposedException(nameof(MetadataDatabase)));
    }

    public Task WriteAsync(Action<WriteDb> change) => WriteAsync(db =>
    {
        change(db);
        return true;
    });

    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        await Task.Run(_writerThread.Join);
        foreach (var reader in _readers)
            reader.Dispose();
        _writer.Dispose();
    }

    private void WriteLoop()
    {
        var batch = new List<WorkItem>(MaxBatchSize);
        while (WaitForWork())
        {
            batch.Clear();
            while (batch.Count < MaxBatchSize && _writes.Reader.TryRead(out var item))
                batch.Add(item);
            if (batch.Count > 0)
                CommitBatch(batch);
        }
    }

    // The writer is a dedicated thread, so blocking it does not hold a pool thread.
    private bool WaitForWork() => _writes.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult();

    private void CommitBatch(List<WorkItem> batch)
    {
        List<string> released;
        try
        {
            _writer.Execute("BEGIN IMMEDIATE");
            foreach (var item in batch)
                RunInSavepoint(item);
            _writer.Execute("COMMIT");
            released = _writer.TakeReleased();
        }
        catch (Exception ex)
        {
            _writer.TakeReleased();
            RollbackAfterFailure();
            foreach (var item in batch)
                item.FailCommit(ex);
            return;
        }

        foreach (var item in batch)
            item.Complete();
        _chunks.DeleteReleased(released);
    }

    private void RunInSavepoint(WorkItem item)
    {
        _writer.Execute("SAVEPOINT item");
        var releasedBefore = _writer.TakeReleased();
        if (item.Run(_writer))
        {
            _writer.Execute("RELEASE item");
        }
        else
        {
            // Chunks this item released are referenced again after the rollback.
            _writer.TakeReleased();
            _writer.Execute("ROLLBACK TO item");
            _writer.Execute("RELEASE item");
        }

        _writer.RestoreReleased(releasedBefore);
    }

    private void RollbackAfterFailure()
    {
        try
        {
            _writer.Execute("ROLLBACK");
        }
        catch (SqliteException)
        {
            // SQLite has already ended the transaction itself, for example when the disk is full.
        }
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // fullfsync matters on macOS only, where a plain fsync does not reach the disk itself.
        command.CommandText =
            "PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL; PRAGMA fullfsync = ON; PRAGMA checkpoint_fullfsync = ON; PRAGMA busy_timeout = 10000;";
        command.ExecuteNonQuery();
        return connection;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1857:A constant is expected for the parameter",
        Justification = "Schema statements are constants of this program.")]
    private static void Run(Db db, string statement) => db.Execute(statement);

    private abstract class WorkItem
    {
        public abstract bool Run(WriteDb db);
        public abstract void Complete();
        public abstract void FailCommit(Exception exception);
    }

    private sealed class WorkItem<T>(Func<WriteDb, T> change) : WorkItem
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T? _result;
        private Exception? _failure;

        public Task<T> Task => _completion.Task;

        public override bool Run(WriteDb db)
        {
            try
            {
                _result = change(db);
                return true;
            }
            catch (Exception ex)
            {
                _failure = ex;
                return false;
            }
        }

        public override void Complete()
        {
            if (_failure is null)
                _completion.SetResult(_result!);
            else
                _completion.SetException(_failure);
        }

        public override void FailCommit(Exception exception) =>
            _completion.SetException(_failure ?? new CommitFailedException(exception));
    }
}

/// <summary>
/// The commit itself failed, so it is unknown whether the change reached the disk. Files belonging to the change must
/// be kept, the next start sorts them out.
/// </summary>
public sealed class CommitFailedException(Exception inner) : Exception("The metadata transaction could not be committed.", inner);
