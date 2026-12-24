using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Reads a range of a blob from its chunk files. Ranges without an extent are cleared pages and read as zeros.
/// The files stay pinned until the stream is disposed, so an overwrite or delete meanwhile does not disturb it.
/// </summary>
internal sealed class BlobContentStream(ChunkStore chunks, IReadOnlyList<Extent> extents, long offset, long length, IDisposable pin)
    : Stream
{
    private readonly long _start = offset;
    private readonly long _end = offset + length;
    private long _position = offset;
    private int _index;
    private FileStream? _file;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _position - _start; set => throw new NotSupportedException(); }

    /// <summary>Opens the first file, so a missing one fails the request before its status has been sent.</summary>
    public void OpenFirst()
    {
        if (extents.Count > 0)
            _file = Open(extents[0]);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= _end || buffer.Length == 0)
            return 0;
        while (_index < extents.Count && extents[_index].End <= _position)
        {
            _index++;
            if (_file is not null)
                await _file.DisposeAsync();
            _file = null;
        }

        var extent = _index < extents.Count ? extents[_index] : null;
        if (extent is null || extent.Offset > _position)
        {
            var zeros = (int)Math.Min(buffer.Length, Math.Min(extent?.Offset ?? _end, _end) - _position);
            buffer.Span[..zeros].Clear();
            _position += zeros;
            return zeros;
        }

        _file ??= Open(extent);
        var wanted = (int)Math.Min(buffer.Length, Math.Min(extent.End, _end) - _position);
        var read = await _file.ReadAsync(buffer[..wanted], cancellationToken);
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
            _file?.Dispose();
            pin.Dispose();
        }

        base.Dispose(disposing);
    }

    private FileStream Open(Extent extent)
    {
        var file = chunks.OpenRead(extent.ChunkId);
        file.Position = extent.ChunkOffset + Math.Max(0, _position - extent.Offset);
        return file;
    }
}
