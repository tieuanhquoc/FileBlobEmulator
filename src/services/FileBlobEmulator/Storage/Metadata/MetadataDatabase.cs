namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// All metadata. Reads run in parallel, each on one consistent snapshot. Writes go through one thread and complete
/// only after their transaction is on stable storage.
/// </summary>
public sealed class MetadataDatabase : IAsyncDisposable
{
    private readonly MetadataWriter _writer;
    private readonly MetadataReaders _readers;

    /// <param name="dialect">A database whose tables are up to date.</param>
    /// <param name="clock">Continues after the last tick stored in the database.</param>
    /// <param name="logger">Receives failures that no request can report.</param>
    /// <param name="lost">Called when another server has taken over and this one has to stop.</param>
    public MetadataDatabase(SqlDialect dialect, StoreClock clock, ILogger logger, Action lost)
    {
        _writer = new MetadataWriter(dialect, clock, logger, () => ChunksReleased?.Invoke(this, EventArgs.Empty), lost);
        _readers = new MetadataReaders(dialect);
    }

    /// <summary>A transaction was committed that left content without a reference.</summary>
    internal event EventHandler? ChunksReleased;

    /// <summary>Runs a query against one consistent snapshot. The query may run twice when a connection breaks.</summary>
    public Task<T> ReadAsync<T>(Func<Db, T> query) => _readers.ReadAsync(query);

    /// <summary>
    /// Runs a change atomically. If the delegate throws, its changes are rolled back and the exception reaches the
    /// caller. Only <see cref="CommitUnknownException"/> leaves open whether the change took effect.
    /// </summary>
    public Task<T> WriteAsync<T>(Func<WriteDb, T> change) => _writer.Enqueue(change);

    /// <inheritdoc cref="WriteAsync{T}"/>
    public Task WriteAsync(Action<WriteDb> change) => WriteAsync(db =>
    {
        change(db);
        return true;
    });

    internal void ClearPendingDeletes(IEnumerable<long> sequences) => _writer.ClearPendingDeletes(sequences);

    public async ValueTask DisposeAsync()
    {
        await Task.Run(_writer.Dispose);
        await Task.Run(_readers.Dispose);
    }
}
