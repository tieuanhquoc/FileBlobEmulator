using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Reads a range of a blob from its chunks. Ranges without an extent are cleared pages and read as zeros. The chunks
/// stay pinned until the stream is disposed, so an overwrite or delete meanwhile does not disturb it.
/// </summary>
internal sealed class BlobContentStream(ChunkStore chunks, IReadOnlyList<Extent> extents, long offset, long length, IDisposable pin)
    : Stream
{
    private readonly long _start = offset;
    private readonly long _end = offset + length;
    private long _position = offset;
    private int _index;
    private Stream? _chunk;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position - _start; set => throw new NotSupportedException(); }

    /// <summary>Opens the first chunk, so a missing one fails the request before its status has been sent.</summary>
    public async Task OpenFirstAsync(CancellationToken cancellationToken)
    {
        if (extents.Count > 0)
            _chunk = await OpenAsync(extents[0], cancellationToken);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= _end || buffer.Length == 0)
            return 0;
        while (_index < extents.Count && extents[_index].End <= _position)
        {
            _index++;
            if (_chunk is not null)
                await _chunk.DisposeAsync();
            _chunk = null;
        }

        var extent = _index < extents.Count ? extents[_index] : null;
        if (extent is null || extent.Offset > _position)
        {
            var zeros = (int)Math.Min(buffer.Length, Math.Min(extent?.Offset ?? _end, _end) - _position);
            buffer.Span[..zeros].Clear();
            _position += zeros;
            return zeros;
        }

        _chunk ??= await OpenAsync(extent, cancellationToken);
        var wanted = (int)Math.Min(buffer.Length, Math.Min(extent.End, _end) - _position);
        var read = await _chunk.ReadAsync(buffer[..wanted], cancellationToken);
        if (read == 0)
            throw new EndOfStreamException($"Chunk {extent.ChunkId} is shorter than its metadata says.");
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _chunk?.Dispose();
            pin.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Opens exactly the part of the chunk that this stream will read.</summary>
    private Task<Stream> OpenAsync(Extent extent, CancellationToken cancellationToken)
    {
        var from = Math.Max(_position, extent.Offset);
        var to = Math.Min(extent.End, _end);
        return chunks.OpenReadAsync(extent.ChunkId, extent.ChunkOffset + from - extent.Offset, to - from, cancellationToken);
    }
}
