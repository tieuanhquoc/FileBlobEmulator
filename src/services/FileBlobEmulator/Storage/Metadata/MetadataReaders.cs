using System.Collections.Concurrent;
using System.Data.Common;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// Connections for reading. SQLite answers from the page cache within microseconds, so its queries run on the thread
/// of the request. Queries to a database server wait for the network, so they get a fixed number of own threads.
/// Otherwise many slow reads would use up the thread pool and stop the whole server.
/// </summary>
internal sealed class MetadataReaders : IDisposable
{
    // Reads that run at the same time on a database server. PostgreSQL allows 100 connections by default.
    private const int RemoteThreads = 16;

    private readonly SqlDialect _dialect;
    private readonly ConcurrentBag<Db> _idle = [];
    private readonly BlockingCollection<Action>? _queue;
    private readonly List<Thread> _threads = [];

    public MetadataReaders(SqlDialect dialect)
    {
        _dialect = dialect;
        if (!dialect.IsRemote)
            return;
        _queue = [];
        for (var index = 0; index < RemoteThreads; index++)
        {
            var thread = new Thread(RunQueue) { IsBackground = true, Name = $"metadata-reader-{index}" };
            thread.Start();
            _threads.Add(thread);
        }
    }

    public Task<T> ReadAsync<T>(Func<Db, T> query)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_queue is null)
        {
            Read(query, answer);
            return answer.Task;
        }

        try
        {
            _queue.Add(() => Read(query, answer));
        }
        catch (InvalidOperationException)
        {
            answer.SetException(new StorageUnavailableException("The server is stopping."));
        }

        return answer.Task;
    }

    public void Dispose()
    {
        _queue?.CompleteAdding();
        _threads.ForEach(thread => thread.Join());
        _queue?.Dispose();
        foreach (var reader in _idle)
            reader.Dispose();
    }

    private void RunQueue()
    {
        foreach (var work in _queue!.GetConsumingEnumerable())
            work();
    }

    private void Read<T>(Func<Db, T> query, TaskCompletionSource<T> answer)
    {
        // Connections that were idle may all be dead after a restart of the database, a new one is not.
        while (_idle.TryTake(out var reader))
        {
            if (TryAnswer(reader, query, answer))
                return;
        }

        Db fresh;
        try
        {
            fresh = new Db(_dialect.Connect(forWriting: false), _dialect);
        }
        catch (Exception ex)
        {
            answer.SetException(ex);
            return;
        }

        if (!TryAnswer(fresh, query, answer))
            answer.SetException(new StorageUnavailableException("The metadata database did not answer the query."));
    }

    /// <summary>
    /// False when the connection turned out to be broken before there was an answer. A query changes nothing, so it can
    /// run again. The request gets its answer before the transaction ends, because that takes another round trip.
    /// </summary>
    private bool TryAnswer<T>(Db reader, Func<Db, T> query, TaskCompletionSource<T> answer)
    {
        Action end = reader.EndRead;
        try
        {
            reader.BeginRead();
            answer.SetResult(query(reader));
        }
        catch (Exception ex) when (reader.IsConnectionFailure(ex))
        {
            reader.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            answer.SetException(ex);
            end = reader.Rollback;
        }

        try
        {
            end();
            _idle.Add(reader);
        }
        catch (Exception)
        {
            // The answer is already on its way, only the connection is of no use any more.
            reader.Dispose();
        }

        return true;
    }
}
