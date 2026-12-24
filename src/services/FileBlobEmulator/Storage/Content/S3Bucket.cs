using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace FileBlobEmulator.Storage.Content;

/// <summary>Where content is kept in S3. Credentials come from the usual places of the AWS SDK.</summary>
/// <param name="Bucket">An existing bucket, the server does not create one.</param>
/// <param name="Prefix">Beginning of all object keys. Empty, or ends with a slash.</param>
/// <param name="Region">Region of the bucket. A compatible service only needs it for signatures.</param>
/// <param name="Endpoint">Address of a compatible service, null for AWS.</param>
/// <param name="PathStyle">The bucket is part of the path and not of the host name.</param>
public sealed record S3Options(string Bucket, string Prefix, string? Region, Uri? Endpoint, bool PathStyle);

/// <summary>The part of a bucket that belongs to this store, and one way to deal with its errors.</summary>
internal sealed class S3Bucket(S3Options options) : IDisposable
{
    private const string DefaultRegion = "us-east-1";

    // For one request including its repetitions. Clients of Azure Storage give up after 100 seconds by default, and
    // should get an answer before that. Uploads get more time, enough for a line of 50 KB/s.
    private static readonly TimeSpan BaseTime = TimeSpan.FromSeconds(30);
    private const double SlowestBytesPerSecond = 50_000;

    private readonly AmazonS3Client _client = new(Configure(options));

    public string Name => options.Bucket;
    public string Prefix => options.Prefix;
    public string ChunkPrefix => options.Prefix + "chunks/";
    public string StoreIdKey => options.Prefix + "store.id";

    public string Description =>
        $"S3 bucket '{options.Bucket}'{(options.Prefix.Length > 0 ? $", prefix '{options.Prefix}'" : "")}{(options.Endpoint is null ? "" : $" on {options.Endpoint.Authority}")}";

    public string KeyOf(string chunkId) => ChunkPrefix + chunkId;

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
            return await request(_client, deadline.Token);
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

    /// <summary>All objects below a prefix.</summary>
    public async IAsyncEnumerable<S3Object> ListAsync(string prefix)
    {
        string? next = null;
        do
        {
            var request = new ListObjectsV2Request { BucketName = Name, Prefix = prefix, ContinuationToken = next };
            var page = await CallAsync((client, token) => client.ListObjectsV2Async(request, token), CancellationToken.None);
            foreach (var item in page.S3Objects ?? [])
                yield return item;
            next = page.IsTruncated is true ? page.NextContinuationToken : null;
        }
        while (next is not null);
    }

    public void Dispose() => _client.Dispose();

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
