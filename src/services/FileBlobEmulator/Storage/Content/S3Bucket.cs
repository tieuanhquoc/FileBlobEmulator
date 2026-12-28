using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace FileBlobEmulator.Storage.Content;

/// <summary>Where content is kept in S3. Credentials come from the usual places of the AWS SDK.</summary>
/// <param name="Bucket">An existing bucket, the server does not create one. Containers can choose others.</param>
/// <param name="Prefix">Beginning of all object keys. Empty, or ends with a slash.</param>
/// <param name="Region">Region of the bucket. A compatible service only needs it for signatures.</param>
/// <param name="Endpoint">Address of a compatible service, null for AWS.</param>
/// <param name="PathStyle">The bucket is part of the path and not of the host name.</param>
public sealed record S3Options(string Bucket, string Prefix, string? Region, Uri? Endpoint, bool PathStyle);

/// <summary>The part of a bucket that belongs to this store, and one way to deal with its errors.</summary>
/// <param name="options">The bucket, its prefix and how to reach it.</param>
/// <param name="client">Shared by all buckets of the store.</param>
internal sealed class S3Bucket(S3Options options, IAmazonS3 client)
{
    private const string DefaultRegion = "us-east-1";

    // For one request including its repetitions. Clients of Azure Storage give up after 100 seconds by default, and
    // should get an answer before that. Uploads get more time, enough for a line of 50 KB/s.
    private static readonly TimeSpan BaseTime = TimeSpan.FromSeconds(30);
    private const double SlowestBytesPerSecond = 50_000;

    public string Name => options.Bucket;
    public string Prefix => options.Prefix;
    private string StoreIdKey => options.Prefix + "store.id";

    // One left behind must not make the bucket look used by something else.
    private string ProbeKey => options.Prefix + "store.probe";

    public string Description =>
        $"S3 bucket '{options.Bucket}'{(options.Prefix.Length > 0 ? $", prefix '{options.Prefix}'" : "")}{(options.Endpoint is null ? "" : $" on {options.Endpoint.Authority}")}";

    public string KeyOf(ChunkAddress chunk) => options.Prefix + (chunk.Key ?? S3ObjectNames.Old(chunk.Id));

    /// <summary>
    /// Runs a request. Whatever goes wrong becomes <see cref="StorageUnavailableException"/>, except that an object that
    /// does not exist stays an <see cref="AmazonS3Exception"/>, see <see cref="IsMissing"/>.
    /// </summary>
    /// <param name="request">Has to pass on the token it gets.</param>
    /// <param name="cancellationToken">Ends the request without turning that into a failure of S3.</param>
    /// <param name="uploadLength">Bytes that the request sends.</param>
    public async Task<T> CallAsync<T>(Func<IAmazonS3, CancellationToken, Task<T>> request, CancellationToken cancellationToken, long uploadLength = 0)
    {
        var time = BaseTime + TimeSpan.FromSeconds(uploadLength / SlowestBytesPerSecond);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(time);
        try
        {
            return await request(client, deadline.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !IsMissing(ex))
        {
            var reason = deadline.IsCancellationRequested ? $"no answer within {time.TotalSeconds:F0} seconds"
                : ex is AmazonServiceException { ErrorCode.Length: > 0 } refused ? $"{refused.ErrorCode}, {refused.Message}"
                : ex.GetBaseException().Message;
            throw new StorageUnavailableException($"{Description} did not accept a request: {reason}", ex);
        }
    }

    /// <summary>
    /// The object does not exist. Other answers with status 404 are failures, they are about the bucket, about a
    /// multipart upload that has ended already, or come from something in front of S3.
    /// </summary>
    public static bool IsMissing(Exception ex) =>
        ex is AmazonS3Exception { StatusCode: HttpStatusCode.NotFound, ErrorCode: "NoSuchKey" };

    /// <summary>The identity shared with the metadata, or null when none was written yet.</summary>
    public Task<string?> ReadStoreIdAsync() => ReadTextAsync(StoreIdKey);

    /// <summary>True when there is anything below the prefix that does not only mark the store.</summary>
    public async Task<bool> HasContentAsync()
    {
        // One more than the marks, so this does not list a big bucket.
        var request = new ListObjectsV2Request { BucketName = Name, Prefix = Prefix, MaxKeys = 3 };
        var page = await CallAsync((s3, token) => s3.ListObjectsV2Async(request, token), CancellationToken.None);
        return (page.S3Objects ?? []).Exists(item =>
            !string.Equals(item.Key, StoreIdKey, StringComparison.Ordinal) && !string.Equals(item.Key, ProbeKey, StringComparison.Ordinal));
    }

    /// <summary>
    /// True when this place belongs to the store already, false when it is empty and can become a part of it. Throws when
    /// it belongs to something else. Changes nothing.
    /// </summary>
    public async Task<bool> BelongsToAsync(string storeId)
    {
        if (await ReadStoreIdAsync() is { } found)
        {
            return string.Equals(found, storeId, StringComparison.Ordinal)
                ? true
                : throw new StoreException($"{Description} belongs to another store. Nothing was changed. Use another bucket or prefix for this one.");
        }

        if (await HasContentAsync())
            throw new StoreException($"{Description} contains data that does not belong to this store. Nothing was changed. Use an empty bucket or another prefix.");
        // Two stores inside each other could not tell their objects apart when someone looks for unused ones.
        if (await FindOuterAsync(storeId) is { } outer)
            throw new StoreException($"{Description} is inside another store, whose prefix is '{outer}'. Nothing was changed. Use a prefix that is not below it.");
        return false;
    }

    /// <summary>The prefix of a store that this place is a part of, null when there is none or nobody may know.</summary>
    /// <param name="except">Id of a store that does not count.</param>
    public async Task<string?> FindOuterAsync(string? except)
    {
        for (var end = 0; end < Prefix.Length; end = Prefix.IndexOf('/', end) + 1)
        {
            var outer = Prefix[..end];
            if (await ReadIfAllowedAsync(outer + "store.id") is { } other && !string.Equals(other, except, StringComparison.Ordinal))
                return outer;
        }

        return null;
    }

    /// <summary>Makes this place a part of the store. Fails like <see cref="BelongsToAsync"/>.</summary>
    public async Task ClaimAsync(string storeId)
    {
        if (await BelongsToAsync(storeId))
            return;
        await WriteTextAsync(StoreIdKey, storeId);
        // Read back, because another store may have been created under the same prefix at the same moment.
        if (!await BelongsToAsync(storeId))
            throw new StorageUnavailableException($"{Description} did not keep store.id, which was just written there.");
    }

    /// <summary>Throws unless the server may write, read and delete here.</summary>
    public async Task TryOutAsync()
    {
        var text = Guid.NewGuid().ToString("N");
        await WriteTextAsync(ProbeKey, text);
        if (!string.Equals(await ReadTextAsync(ProbeKey), text, StringComparison.Ordinal))
            throw new StorageUnavailableException($"{Description} did not return what was just written there.");
        await DeleteAsync(ProbeKey, CancellationToken.None);
    }

    /// <summary>Deletes an object. One that is already gone counts as deleted.</summary>
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync((s3, token) => s3.DeleteObjectAsync(Name, key, token), cancellationToken);
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            // AWS does not report this, some compatible services do.
        }
    }

    private async Task<string?> ReadTextAsync(string key)
    {
        try
        {
            return await CallAsync(async (s3, token) =>
            {
                using var response = await s3.GetObjectAsync(Name, key, token);
                using var reader = new StreamReader(response.ResponseStream);
                return (await reader.ReadToEndAsync(token)).Trim();
            }, CancellationToken.None);
        }
        catch (Exception ex) when (IsMissing(ex))
        {
            return null;
        }
    }

    /// <summary>The credentials may be limited to the prefix of the store, then nobody can tell what is outside.</summary>
    private async Task<string?> ReadIfAllowedAsync(string key)
    {
        try
        {
            return await ReadTextAsync(key);
        }
        catch (StorageUnavailableException ex) when (ex.InnerException is AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden })
        {
            return null;
        }
    }

    private async Task WriteTextAsync(string key, string text)
    {
        var request = new PutObjectRequest { BucketName = Name, Key = key, ContentBody = text, UseChunkEncoding = false };
        await CallAsync((s3, token) => s3.PutObjectAsync(request, token), CancellationToken.None);
    }

    /// <summary>All objects below the prefix.</summary>
    public async IAsyncEnumerable<S3Object> ListAsync()
    {
        string? next = null;
        do
        {
            var request = new ListObjectsV2Request { BucketName = Name, Prefix = Prefix, ContinuationToken = next };
            var page = await CallAsync((s3, token) => s3.ListObjectsV2Async(request, token), CancellationToken.None);
            foreach (var item in page.S3Objects ?? [])
                yield return item;
            next = page.IsTruncated is true ? page.NextContinuationToken : null;
        }
        while (next is not null);
    }

    public static AmazonS3Client Connect(S3Options options) => new(Configure(options));

    private static AmazonS3Config Configure(S3Options options)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.PathStyle,
            // Several compatible services refuse the newer checksum headers. Every upload carries Content-MD5 instead,
            // which is part of the original protocol.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
        if (options.Endpoint is null)
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region ?? DefaultRegion);
        }
        else
        {
            config.ServiceURL = options.Endpoint.ToString();
            config.AuthenticationRegion = options.Region ?? DefaultRegion;
        }

        return config;
    }
}
