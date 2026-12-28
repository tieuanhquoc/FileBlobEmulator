using System.Collections.Concurrent;
using Amazon.S3;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Content as objects in S3 or a compatible service. An object gets a new key, is written once and never changed. S3
/// answers a write only after the object is stored for good, and shows it to every later read. The content can be in
/// several buckets, see <see cref="ContentPlaces"/>.
/// </summary>
internal sealed class S3ContentStore(S3Options options, ILogger<S3ContentStore> logger) : IContentStore
{
    private readonly AmazonS3Client _client = S3Bucket.Connect(options);
    private readonly ConcurrentDictionary<long, S3Bucket> _places = new();
    private readonly UploadBuffers _buffers = new();

    /// <summary>The bucket and prefix of the settings.</summary>
    public S3Options Options => options;

    public string Description => At(options.Bucket, options.Prefix).Description;

    public IReadOnlyCollection<long?> Places => [.. _places.Keys.Select(place => (long?)place)];

    /// <summary>A part of any bucket that the same credentials reach.</summary>
    public S3Bucket At(string bucket, string prefix) => new(options with { Bucket = bucket, Prefix = prefix }, _client);

    /// <summary>Has to be called for a place before anything in it is used.</summary>
    public void Use(ContentPlace place) => _places.TryAdd(place.Id, At(place.Bucket, place.Prefix));

    public Task<NewChunk> WriteAsync(ContentOwner owner, long? place, Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken)
    {
        var bucket = BucketOf(place);
        var id = Guid.NewGuid().ToString("N");
        var chunk = new ChunkAddress(id, place, S3ObjectNames.Create(bucket.Prefix, owner, id));
        return new S3Upload(bucket, chunk, _buffers, logger).RunAsync(body, maxLength, withCrc64, cancellationToken);
    }

    public async Task<Stream> OpenReadAsync(ChunkAddress chunk, long offset, long length, CancellationToken cancellationToken)
    {
        var stream = new S3RangeStream(BucketOf(chunk.Place), chunk, offset, length, logger);
        try
        {
            await stream.OpenAsync(cancellationToken);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public Task DeleteAsync(ChunkAddress chunk, CancellationToken cancellationToken)
    {
        var bucket = BucketOf(chunk.Place);
        return bucket.DeleteAsync(bucket.KeyOf(chunk), cancellationToken);
    }

    public Task<string?> ReadStoreIdAsync() => At(options.Bucket, options.Prefix).ReadStoreIdAsync();

    public Task<bool> HasContentAsync() => At(options.Bucket, options.Prefix).HasContentAsync();

    public Task PrepareAsync(string storeId) => At(options.Bucket, options.Prefix).ClaimAsync(storeId);

    /// <summary>
    /// Does nothing, because listing a big bucket takes minutes. An upload whose commit never happened leaves an object
    /// that costs space and nothing else. The command verify reports it.
    /// </summary>
    public Task<RecoveryReport> RecoverAsync(Func<Task<KnownChunks>> knownIds) => Task.FromResult(RecoveryReport.Nothing);

    public async IAsyncEnumerable<StoredContent> ListAsync()
    {
        foreach (var (place, bucket) in _places)
        {
            const string mark = "/store.id";
            // Older servers did not refuse to put one store inside another. Everything here can belong to the outer one.
            // The same store may also have a place there, then it is no other one.
            var isInside = await bucket.FindOuterAsync(await bucket.ReadStoreIdAsync()) is not null;
            var found = new List<(string Key, StoredContent Content)>();
            // Known only at the end, because a listing does not have to be in the order of the keys.
            var others = new List<string>();
            await foreach (var item in bucket.ListAsync())
            {
                var key = item.Key[bucket.Prefix.Length..];
                if (key.EndsWith(mark, StringComparison.Ordinal))
                    others.Add(key[..^(mark.Length - 1)]);
                else if (S3ObjectNames.Parse(key) is var (id, stored))
                    found.Add((key, new StoredContent(new ChunkAddress(id, place, stored), item.Size ?? 0, item.LastModified?.ToUniversalTime() ?? DateTime.UtcNow)));
            }

            foreach (var (key, content) in found)
                yield return content with { IsInOtherStore = isInside || others.Exists(other => key.StartsWith(other, StringComparison.Ordinal)) };
        }
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _buffers.Dispose();
        return ValueTask.CompletedTask;
    }

    private S3Bucket BucketOf(long? place) => place is { } id && _places.TryGetValue(id, out var bucket)
        ? bucket
        : throw new InvalidOperationException($"The place {place} of the content is not in use.");
}
