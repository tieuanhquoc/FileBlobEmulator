using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// A write inside the current transaction. On a database server, statements without a result are collected and sent
/// together with the next query, because each round trip holds up all other writes.
/// </summary>
public sealed class WriteDb(DbConnection connection, SqlDialect dialect) : Db(connection, dialect)
{
    // Committing a blob of 50,000 blocks collects far more statements than one network packet should hold.
    private const int MaxCollected = 500;

    // Entities can have a megabyte each. MySQL refuses packets above max_allowed_packet, 64 MB by default.
    private const long MaxCollectedBytes = 4 * 1024 * 1024;

    private readonly List<(string Sql, object?[] Args)> _collected = [];
    private long _collectedBytes;
    private bool _savepointSent;

    // Its reader may still be in use when Open returns, so it is disposed with the next one.
    private DbBatch? _lastBatch;

    /// <summary>A committed transaction has left content that nothing refers to any more.</summary>
    internal bool HasReleased { get; private set; }

    /// <summary>Runs a statement. An error may show up only at the next query, or at the end of the change.</summary>
    public void Execute([ConstantExpected] string sql, params ReadOnlySpan<object?> args) => Collect(sql, args);

    /// <summary>Runs an INSERT and returns the id that the database assigned.</summary>
    public long Insert([ConstantExpected] string sql, params ReadOnlySpan<object?> args)
    {
        using var reader = Open(Dialect.ReturningId(sql), args);
        return reader.Read() ? reader.GetInt64(0) : throw new InvalidOperationException("The database returned no id.");
    }

    /// <summary>Makes a chunk that is already stored known to the database.</summary>
    public void RegisterChunk(NewChunk chunk)
    {
        if (chunk.Id is not null)
            Execute("INSERT INTO chunks(id, length) VALUES(?1, ?2)", chunk.Id, chunk.Length);
    }

    /// <summary>
    /// Drops chunks that nothing refers to any more. Call it after removing references, in the same transaction. The
    /// ids move to pending_deletes, so the content is also deleted when the server stops right after the commit.
    /// Foreign keys make the database itself refuse to drop a chunk that is still in use.
    /// </summary>
    public void ReleaseChunks(IEnumerable<string> candidates)
    {
        foreach (var id in candidates.Distinct(StringComparer.Ordinal))
        {
            Execute(
                """
                INSERT INTO pending_deletes(chunk_id) SELECT id FROM chunks WHERE id = ?1
                  AND NOT EXISTS (SELECT 1 FROM extents WHERE chunk_id = ?1)
                  AND NOT EXISTS (SELECT 1 FROM blocks WHERE chunk_id = ?1)
                """, id);
            Execute(
                """
                DELETE FROM chunks WHERE id = ?1
                  AND NOT EXISTS (SELECT 1 FROM extents WHERE chunk_id = ?1)
                  AND NOT EXISTS (SELECT 1 FROM blocks WHERE chunk_id = ?1)
                """, id);
            HasReleased = true;
        }
    }

    internal void Begin()
    {
        _collected.Clear();
        HasReleased = false;
        if (Dialect.BeginWrite is { } begin)
            Collect(begin, []);
    }

    internal void Commit() => Run(Dialect.Commit);

    /// <summary>
    /// Runs one change so that a check in it can refuse it without affecting the others in the transaction. Its last
    /// statements may still be waiting to be sent. If the database then rejects one of them, it is not known which
    /// change that belongs to, and the whole transaction is lost.
    /// </summary>
    internal void RunInSavepoint(Action change)
    {
        var releasedBefore = HasReleased;
        var start = _collected.Count;
        _savepointSent = false;
        try
        {
            Collect(Dialect.Savepoint, []);
            change();
            if (Dialect.ReleaseSavepoint is { } release)
                Collect(release, []);
        }
        catch (Exception ex) when (Dialect.IsRemote && (ex is DbException || IsConnectionFailure(ex)))
        {
            throw new TransactionLostException(ex);
        }
        catch
        {
            HasReleased = releasedBefore;
            if (_savepointSent)
            {
                _collected.Clear();
                UndoToSavepoint();
            }
            else
            {
                _collected.RemoveRange(start, _collected.Count - start);
            }

            throw;
        }
    }

    /// <summary>For changes that add rows to pending_deletes themselves.</summary>
    internal void MarkReleased() => HasReleased = true;

    private void UndoToSavepoint()
    {
        try
        {
            Run(Dialect.RollbackToSavepoint);
        }
        catch (Exception ex)
        {
            // Going on would commit the first half of a change that was refused.
            throw new TransactionLostException(ex);
        }
    }

    internal void Flush()
    {
        if (_collected.Count == 0)
            return;
        TakeBatch().ExecuteNonQuery();
    }

    protected override DbDataReader Open(string sql, ReadOnlySpan<object?> args)
    {
        DbDataReader reader;
        if (_collected.Count == 0)
        {
            reader = base.Open(sql, args);
        }
        else
        {
            var batch = TakeBatch();
            Add(batch, sql, args);
            reader = batch.ExecuteReader();
        }

        // Some drivers report statements without a result as results without columns.
        while (reader.FieldCount == 0 && reader.NextResult())
        {
        }

        return reader;
    }

    private void Collect(string sql, ReadOnlySpan<object?> args)
    {
        if (Dialect.IsRemote)
        {
            _collected.Add((sql, args.ToArray()));
            foreach (var arg in args)
                _collectedBytes += arg switch { string text => text.Length, byte[] bytes => bytes.Length, _ => 8 };
            if (_collected.Count >= MaxCollected || _collectedBytes >= MaxCollectedBytes)
                Flush();
            return;
        }

        _savepointSent = true;
        Run(sql, args);
    }

    private DbBatch TakeBatch()
    {
        _lastBatch?.Dispose();
        var batch = _lastBatch = Connection.CreateBatch();
        batch.Timeout = SqlDialect.CommandTimeout;
        foreach (var (sql, args) in _collected)
            Add(batch, sql, args);
        _collected.Clear();
        _collectedBytes = 0;
        _savepointSent = true;
        return batch;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Every caller passes a constant, enforced by ConstantExpected and rule CA1857.")]
    private void Add(DbBatch batch, string sql, ReadOnlySpan<object?> args)
    {
        var command = batch.CreateBatchCommand();
        command.CommandText = Dialect.Translate(sql);
        for (var index = 0; index < args.Length; index++)
            command.Parameters.Add(Dialect.Parameter(index + 1, args[index]));
        batch.BatchCommands.Add(command);
    }
}
