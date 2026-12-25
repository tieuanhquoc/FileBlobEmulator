using System.Buffers;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Memory for uploads to S3, which needs the length and the checksum of a part before its first byte. All requests
/// share a fixed amount, further ones wait. A small buffer is only ever exchanged for a large one, and nobody waits
/// for a buffer while holding a large one that is not already on its way to S3. So uploads cannot block each other for
/// good.
/// </summary>
internal sealed class UploadBuffers : IDisposable
{
    /// <summary>Most blobs and blocks of small applications end within this size and never need a large buffer.</summary>
    public const int SmallSize = 256 * 1024;

    /// <summary>S3 wants at least 5 MB for every part but the last, and allows 10,000 parts.</summary>
    public const int PartSize = 8 * 1024 * 1024;

    private const int SmallCount = 256;

    private readonly SemaphoreSlim _small = new(SmallCount);
    private readonly SemaphoreSlim _large = new(LargeCount());

    public Task<UploadBuffer> RentSmallAsync(CancellationToken cancellationToken) => RentAsync(_small, SmallSize, cancellationToken);
    public Task<UploadBuffer> RentPartAsync(CancellationToken cancellationToken) => RentAsync(_large, PartSize, cancellationToken);

    public void Dispose()
    {
        _small.Dispose();
        _large.Dispose();
    }

    private static async Task<UploadBuffer> RentAsync(SemaphoreSlim free, int size, CancellationToken cancellationToken)
    {
        await free.WaitAsync(cancellationToken);
        return new UploadBuffer(free, size);
    }

    // At most a quarter of the memory, which is the limit of the container when there is one.
    private static int LargeCount() => (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4 / PartSize, 8, 64);
}

/// <summary>A piece of a body on its way to S3.</summary>
internal sealed class UploadBuffer(SemaphoreSlim free, int size) : IDisposable
{
    private byte[]? _bytes = ArrayPool<byte>.Shared.Rent(size);

    public int Length { get; private set; }
    public bool IsFull => Length == size;
    public ReadOnlySpan<byte> Content => _bytes.AsSpan(0, Length);

    public MemoryStream OpenRead() => new(_bytes!, 0, Length, writable: false);

    public void Append(ReadOnlySpan<byte> data)
    {
        data.CopyTo(_bytes.AsSpan(Length, size - Length));
        Length += data.Length;
    }

    /// <summary>Reads until the buffer is full or the body ends.</summary>
    public async Task FillAsync(Stream body, BodyDigest digest, long maxLength, CancellationToken cancellationToken)
    {
        while (!IsFull)
        {
            var read = await body.ReadAsync(_bytes.AsMemory(Length, size - Length), cancellationToken);
            if (read == 0)
                return;
            digest.Append(_bytes.AsSpan(Length, read));
            if (digest.Length > maxLength)
                throw new BodyTooLargeException(maxLength);
            Length += read;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _bytes, null) is not { } bytes)
            return;
        ArrayPool<byte>.Shared.Return(bytes);
        free.Release();
    }
}
