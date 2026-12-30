using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Http;

/// <summary>
/// The body of a request that was allowed before it arrived. A client can take hours to send one, and somebody can lose
/// their access in that time. So the check runs again when the last byte is there, and whoever reads the body gets its
/// exception before anything is saved.
/// </summary>
internal sealed class RecheckedBody(Stream body, Func<Task> check) : Stream
{
    private bool _isChecked;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Does nothing for a request without a body, which is handled at once.</summary>
    public static void Attach(HttpContext http, Func<Task> check)
    {
        if (http.Features.Get<IHttpRequestBodyDetectionFeature>() is not { CanHaveBody: false })
            http.Request.Body = new RecheckedBody(http.Request.Body, check);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await body.ReadAsync(buffer, cancellationToken);
        if (read > 0 || buffer.IsEmpty || _isChecked)
            return read;
        await check();
        _isChecked = true;
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
}
