using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace StorageMigrator;

/// <summary>
/// Passes the content of a source on and checks it on the way. When it is damaged, the last read fails, which is before
/// the target gets to know that the upload is complete.
/// </summary>
internal sealed class CheckedStream(Stream source, long length, byte[]? md5) : Stream
{
    private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash? _md5 = md5 is { Length: > 0 } ? CreateMd5() : null;
    private long _position;
    private byte[]? _hash;

    /// <summary>The SHA-256 of everything. Fails when the reader stopped early.</summary>
    public byte[] Hash => _hash ?? throw new InvalidDataException("the content of the source was not read to its end");

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || _hash is not null)
            return 0;
        var read = await source.ReadAsync(buffer, cancellationToken);
        if (read == 0)
        {
            Check();
            return 0;
        }

        _position += read;
        _sha256.AppendData(buffer.Span[..read]);
        _md5?.AppendData(buffer.Span[..read]);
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
            source.Dispose();
            _sha256.Dispose();
            _md5?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Check()
    {
        if (_position != length)
            throw new InvalidDataException($"the source returned {_position} of {length} bytes");
        if (_md5 is not null && !_md5.GetHashAndReset().AsSpan().SequenceEqual(md5))
            throw new InvalidDataException("the content in the source does not match its MD5");
        _hash = _sha256.GetHashAndReset();
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "The protocol defines Content-MD5 as a checksum against transfer errors, not as a security feature.")]
    private static IncrementalHash CreateMd5() => IncrementalHash.CreateHash(HashAlgorithmName.MD5);
}
