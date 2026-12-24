using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Content of blobs. A chunk is written once, never changed, and deleted only after the transaction that dropped its
/// last reference has committed. There is no background sweep.
/// </summary>
public sealed class ChunkStore : IAsyncDisposable
{
    private readonly IContentStore _content;
    private readonly MetadataDatabase _database;
    private readonly ILogger<ChunkStore> _logger;
    private readonly ChunkPins _pins = new();
    private readonly ReleasedChunks _released;

    internal ChunkStore(IContentStore content, MetadataDatabase database, ILogger<ChunkStore> logger)
    {
        _content = content;
        _database = database;
        _logger = logger;
        _released = new ReleasedChunks(content, database, _pins, logger);
    }

    /// <inheritdoc cref="IContentStore.WriteAsync"/>
    public Task<NewChunk> WriteAsync(Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken) =>
        _content.WriteAsync(body, maxLength, withCrc64, cancellationToken);

    /// <inheritdoc cref="IContentStore.OpenReadAsync"/>
    public Task<Stream> OpenReadAsync(string id, long offset, long length, CancellationToken cancellationToken) =>
        _content.OpenReadAsync(id, offset, length, cancellationToken);

    /// <summary>
    /// Removes a chunk whose metadata is known not to be committed. Never call it when the outcome of a commit is
    /// unknown.
    /// </summary>
    public async Task DiscardAsync(NewChunk chunk)
    {
        if (chunk.Id is not { } id)
            return;
        try
        {
            await _content.DeleteAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete the content {Id} of a failed request, it is put on the list of deletions", id);
            await PostponeAsync(id);
        }
    }

    /// <summary>
    /// Keeps chunks until the returned pin is disposed. After pinning, the caller must check in the database that the
    /// chunks are still referenced. Only then is any later delete guaranteed to see the pin.
    /// </summary>
    public IDisposable Pin(IReadOnlyCollection<string> ids) => _pins.Pin(ids);

    public ValueTask DisposeAsync() => _released.DisposeAsync();

    private async Task PostponeAsync(string id)
    {
        try
        {
            await _database.WriteAsync(db =>
            {
                db.Execute("INSERT INTO pending_deletes(chunk_id) VALUES(?1)", id);
                db.MarkReleased();
            });
        }
        catch (Exception ex)
        {
            // The content stays behind without a reference. That wastes space but loses nothing.
            _logger.LogWarning(ex, "The content {Id} is not referenced and could not be put on the list of deletions", id);
        }
    }
}

/// <summary>Counts who is reading which chunk.</summary>
internal sealed class ChunkPins
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _pins = new(StringComparer.Ordinal);
    private readonly HashSet<string> _awaited = new(StringComparer.Ordinal);

    /// <summary>A chunk that <see cref="IsPinned"/> reported as pinned is free now.</summary>
    public event EventHandler? ReleasedChunkUnpinned;

    public IDisposable Pin(IReadOnlyCollection<string> ids)
    {
        lock (_lock)
        {
            foreach (var id in ids)
                _pins[id] = _pins.GetValueOrDefault(id) + 1;
        }

        return new Handle(this, ids);
    }

    /// <summary>Asked before deleting. If the answer is yes, the event is raised once the chunk is free.</summary>
    public bool IsPinned(string id)
    {
        lock (_lock)
        {
            if (!_pins.ContainsKey(id))
                return false;
            _awaited.Add(id);
            return true;
        }
    }

    private void Unpin(IReadOnlyCollection<string> ids)
    {
        var notify = false;
        lock (_lock)
        {
            foreach (var id in ids)
            {
                if (_pins[id] > 1)
                {
                    _pins[id]--;
                    continue;
                }

                _pins.Remove(id);
                notify |= _awaited.Remove(id);
            }
        }

        if (notify)
            ReleasedChunkUnpinned?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Handle(ChunkPins pins, IReadOnlyCollection<string> ids) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                pins.Unpin(ids);
        }
    }
}
