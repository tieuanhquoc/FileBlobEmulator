using System.Buffers;

namespace FileBlobEmulator.Storage;

/// <summary>A chunk that is on disk but not yet referenced by metadata.</summary>
public sealed record NewChunk(string? Id, long Length, byte[] Md5, byte[]? Crc64);

/// <summary>
/// Immutable content files named by GUID. A file is written once, never changed, and removed only after the
/// transaction that dropped its last reference has committed. There is no background sweep.
/// </summary>
public sealed class ChunkStore(DataDirectory directory, ILogger<ChunkStore> logger)
{
    private const int BufferSize = 128 * 1024;

    private readonly Lock _pinLock = new();
    private readonly Dictionary<string, int> _pins = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deleteWhenUnpinned = new(StringComparer.Ordinal);

    public string PathOf(string id) => Path.Combine(directory.Chunks, id[..2], id);

    /// <summary>
    /// Streams a body to a new chunk and flushes it to disk. An empty body creates no file and has a null id.
    /// </summary>
    /// <param name="body">Content to store.</param>
    /// <param name="maxLength">The body is rejected once it exceeds this many bytes.</param>
    /// <param name="withCrc64">Also compute the CRC-64 checksum.</param>
    /// <param name="cancellationToken">Aborts the copy. The partial file is removed.</param>
    public async Task<NewChunk> WriteAsync(Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var incoming = Path.Combine(directory.Incoming, id);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var digest = new BodyDigest(withCrc64);
        try
        {
            var file = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    digest.Append(buffer.AsSpan(0, read));
                    if (digest.Length > maxLength)
                        throw new BodyTooLargeException(maxLength);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                if (digest.Length > 0)
                    await Task.Run(() => file.Flush(flushToDisk: true), cancellationToken);
            }

            if (digest.Length == 0)
            {
                DeleteUnregistered(incoming);
                return new NewChunk(null, 0, digest.Md5(), digest.Crc64());
            }

            await Task.Run(() => DurableFileSystem.Move(incoming, PathOf(id)), CancellationToken.None);
            return new NewChunk(id, digest.Length, digest.Md5(), digest.Crc64());
        }
        catch
        {
            DeleteUnregistered(incoming);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Removes a chunk whose metadata was never committed.</summary>
    public void Discard(NewChunk chunk)
    {
        if (chunk.Id is not null)
            DeleteUnregistered(PathOf(chunk.Id));
    }

    /// <summary>
    /// Keeps chunk files on disk until the returned pin is disposed. After pinning, the caller must check in the
    /// database that the chunks are still referenced. Only then is any later delete guaranteed to see the pin.
    /// </summary>
    public IDisposable Pin(IReadOnlyCollection<string> ids)
    {
        lock (_pinLock)
        {
            foreach (var id in ids)
                _pins[id] = _pins.GetValueOrDefault(id) + 1;
        }

        return new PinHandle(this, ids);
    }

    public FileStream OpenRead(string id) =>
        new(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, useAsync: true);

    /// <summary>Deletes chunks after the commit that removed their last reference.</summary>
    internal void DeleteReleased(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            lock (_pinLock)
            {
                if (_pins.ContainsKey(id))
                {
                    _deleteWhenUnpinned.Add(id);
                    continue;
                }
            }

            DeleteUnreferencedFile(PathOf(id));
        }
    }

    private void Unpin(IReadOnlyCollection<string> ids)
    {
        List<string>? released = null;
        lock (_pinLock)
        {
            foreach (var id in ids)
            {
                if (_pins[id] > 1)
                {
                    _pins[id]--;
                    continue;
                }

                _pins.Remove(id);
                if (_deleteWhenUnpinned.Remove(id))
                    (released ??= []).Add(id);
            }
        }

        released?.ForEach(id => DeleteUnreferencedFile(PathOf(id)));
    }

    private void DeleteUnregistered(string path) => DeleteUnreferencedFile(path);

    /// <summary>
    /// The only place that deletes content. Callers guarantee that no committed metadata refers to the file.
    /// A failure leaves an extra file behind, which the next start moves to quarantine.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs",
        Justification = "The file was never registered, or the transaction that dropped its last reference has committed.")]
    private void DeleteUnreferencedFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete unreferenced file {Path}", path);
        }
    }

    private sealed class PinHandle(ChunkStore store, IReadOnlyCollection<string> ids) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                store.Unpin(ids);
        }
    }
}

public sealed class BodyTooLargeException(long maxLength) : Exception($"The body exceeds {maxLength} bytes.")
{
    public long MaxLength { get; } = maxLength;
}
