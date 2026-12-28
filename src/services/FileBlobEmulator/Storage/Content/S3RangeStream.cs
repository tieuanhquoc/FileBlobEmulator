using Amazon.S3.Model;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Reads a range of an object. When the connection breaks on the way, it continues at the same position. That is safe
/// because objects are never changed.
/// </summary>
internal sealed class S3RangeStream(S3Bucket bucket, ChunkAddress chunk, long offset, long length, ILogger logger) : Stream
{
    // In a row, without a single byte in between.
    private const int MaxFailures = 4;

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly long _start = offset;
    private readonly long _end = offset + length;
    private long _position = offset;
    private GetObjectResponse? _response;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _end - _start;
    public override long Position { get => _position - _start; set => throw new NotSupportedException(); }

    /// <summary>Sends the first request, so that a missing object is noticed before the reply has begun.</summary>
    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest { BucketName = bucket.Name, Key = bucket.KeyOf(chunk), ByteRange = new ByteRange(_position, _end - 1) };
        try
        {
            _response = await bucket.CallAsync((client, token) => client.GetObjectAsync(request, token), cancellationToken);
        }
        catch (Exception ex) when (S3Bucket.IsMissing(ex))
        {
            throw new FileNotFoundException($"The content {chunk.Id} is missing in {bucket.Description}.", ex);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= _end || buffer.Length == 0)
            return 0;
        for (var failures = 1; ; failures++)
        {
            try
            {
                if (_response is null)
                    await OpenAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(StallTimeout);
                var read = await _response!.ResponseStream.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _end - _position)], timeout.Token);
                if (read == 0)
                    throw new EndOfStreamException($"The content {chunk.Id} in {bucket.Description} ended {_end - _position} bytes too early.");
                _position += read;
                return read;
            }
            catch (Exception ex) when (failures < MaxFailures && !cancellationToken.IsCancellationRequested && ex is not FileNotFoundException)
            {
                logger.LogWarning("Reading {Id} broke at byte {Position}, continuing there: {Message}", chunk.Id, _position, ex.Message);
                Close(ref _response);
                await Task.Delay(RetryDelay * failures, cancellationToken);
            }
        }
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
            Close(ref _response);
        base.Dispose(disposing);
    }

    private static void Close(ref GetObjectResponse? response)
    {
        response?.Dispose();
        response = null;
    }
}
