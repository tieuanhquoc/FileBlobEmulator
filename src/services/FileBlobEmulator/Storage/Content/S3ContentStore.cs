using Amazon.S3.Model;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Content as objects in S3 or a compatible service. An object gets a new random key, is written once and never
/// changed. S3 answers a write only after the object is stored for good, and shows it to every later read.
/// </summary>
internal sealed class S3ContentStore(S3Options options, ILogger<S3ContentStore> logger) : IContentStore
{
    private readonly S3Bucket _bucket = new(options);
    private readonly UploadBuffers _buffers = new();

    public string Description => _bucket.Description;

    public Task<NewChunk> WriteAsync(Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken) =>
        new S3Upload(_bucket, _buffers, logger).RunAsync(body, maxLength, withCrc64, cancellationToken);

    public async Task<Stream> OpenReadAsync(string id, long offset, long length, CancellationToken cancellationToken)
    {
        var stream = new S3RangeStream(_bucket, id, offset, length, logger);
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

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await _bucket.CallAsync((client, token) => client.DeleteObjectAsync(_bucket.Name, _bucket.KeyOf(id), token), cancellationToken);
        }
        catch (Exception ex) when (S3Bucket.IsMissing(ex))
        {
            // AWS does not report this, some compatible services do.
        }
    }

    public async Task<string?> ReadStoreIdAsync()
    {
        try
        {
            return await _bucket.CallAsync(async (client, token) =>
            {
                using var response = await client.GetObjectAsync(_bucket.Name, _bucket.StoreIdKey, token);
                using var reader = new StreamReader(response.ResponseStream);
                return (await reader.ReadToEndAsync(token)).Trim();
            }, CancellationToken.None);
        }
        catch (Exception ex) when (S3Bucket.IsMissing(ex))
        {
            return null;
        }
    }

    public async Task<bool> HasContentAsync()
    {
        // Two are enough to see something else than store.id, so this does not list a big bucket.
        var request = new ListObjectsV2Request { BucketName = _bucket.Name, Prefix = _bucket.Prefix, MaxKeys = 2 };
        var page = await _bucket.CallAsync((client, token) => client.ListObjectsV2Async(request, token), CancellationToken.None);
        return (page.S3Objects ?? []).Exists(item => !string.Equals(item.Key, _bucket.StoreIdKey, StringComparison.Ordinal));
    }

    public async Task PrepareAsync(string storeId)
    {
        if (await ReadStoreIdAsync() is null)
        {
            var request = new PutObjectRequest { BucketName = _bucket.Name, Key = _bucket.StoreIdKey, ContentBody = storeId, UseChunkEncoding = false };
            await _bucket.CallAsync((client, token) => client.PutObjectAsync(request, token), CancellationToken.None);
        }

        // Read back, because another store may have been created under the same prefix at the same moment.
        if (await ReadStoreIdAsync() is var found && !string.Equals(found, storeId, StringComparison.Ordinal))
            throw new StoreException($"{Description} belongs to another store. Use another S3_PREFIX for this one.");
    }

    /// <summary>
    /// Does nothing, because listing a big bucket takes minutes. An upload whose commit never happened leaves an object
    /// that costs space and nothing else. The command verify reports it.
    /// </summary>
    public Task<RecoveryReport> RecoverAsync(Func<Task<KnownChunks>> knownIds) => Task.FromResult(RecoveryReport.Nothing);

    public async IAsyncEnumerable<StoredContent> ListAsync()
    {
        await foreach (var item in _bucket.ListAsync(_bucket.ChunkPrefix))
            yield return new StoredContent(item.Key[_bucket.ChunkPrefix.Length..], item.Size ?? 0, item.LastModified?.ToUniversalTime() ?? DateTime.UtcNow);
    }

    public ValueTask DisposeAsync()
    {
        _bucket.Dispose();
        _buffers.Dispose();
        return ValueTask.CompletedTask;
    }
}
