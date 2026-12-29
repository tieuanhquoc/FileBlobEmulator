using System.Buffers;
using System.Globalization;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace StorageMigrator;

/// <summary>Copies the current version of every object in S3 to a block blob. A bucket becomes a container.</summary>
internal sealed class S3Migrator(IAmazonS3 source, string? bucket, BlobServiceClient target, MigrationReport report, Journal journal, MigrationOptions options)
{
    private const string MetadataPrefix = "x-amz-meta-";
    private static readonly SearchValues<char> TagCharacters =
        SearchValues.Create(" +-./:=_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    /// <summary>Address, region and credentials come from the variables and profiles that every tool for AWS uses.</summary>
    /// <param name="login">Used instead of them. They may be those of the server, and must not be sent to an address that someone else has chosen.</param>
    /// <param name="connections">Null for the connections of the SDK.</param>
    public static AmazonS3Client CreateClient(S3Login? login, HostedConnections? connections)
    {
        var endpoint = login is not null ? login.Endpoint
            : Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL_S3") ?? Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
        var region = login is not null ? login.Region : Environment.GetEnvironmentVariable("AWS_REGION");
        var config = new AmazonS3Config
        {
            // Other services than AWS seldom have a host name for every bucket, and may not know the newer checksums.
            ForcePathStyle = endpoint is not null, ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
        if (endpoint is not null)
        {
            config.ServiceURL = endpoint;
            config.AuthenticationRegion = region ?? "us-east-1";
        }

        if (connections is not null)
            config.HttpClientFactory = connections.SourceFactory;
        if (login is null)
            return new AmazonS3Client(config);
        if (endpoint is null)
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region ?? "us-east-1");
        return new AmazonS3Client(new BasicAWSCredentials(login.AccessKey, login.SecretKey), config);
    }

    public async Task RunAsync()
    {
        var names = bucket is not null ? [bucket] : ((await source.ListBucketsAsync()).Buckets ?? []).Select(item => item.BucketName).ToList();
        foreach (var name in names)
        {
            if (options.Selection.Find(ItemKind.Container, name) is { } destination)
                await report.CopyItemAsync(ItemKind.Container, "bucket", name, () => CopyBucketAsync(name, destination));
        }
    }

    private async Task CopyBucketAsync(string name, Destination destination)
    {
        var container = destination.Name;
        if (!options.ChoosesNamesLater && !IsContainerName(container))
            throw new InvalidDataException($"'{container}' is not a valid name for a container. {options.Advice.Rename}");
        if (await IsOwnStoreAsync(name))
            throw new InvalidDataException("it holds the content of a FileBlobEmulator, which says nothing about names. Use the commands backup and restore of that server");

        var to = target.GetBlobContainerClient(container);
        TargetContainer? copies = null;
        if (!options.DryRun)
        {
            await TargetContainer.CreateMissingAsync(to, null, options);
            copies = await TargetContainer.OpenAsync(to, destination.Folder, name, report, journal, options);
        }

        report.Count("buckets");
        var folders = new FolderMarkers();
        await Parallel.ForEachAsync(ObjectsAsync(name).Where(item => !folders.Take(item.Key, item.Size)), report.AtOnce(BlobMigrator.ParallelBlobs), async (item, token) =>
            await report.GuardAsync($"{name}/{item.Key}", () => CopyObjectAsync(item, to, copies, token)));
        await folders.CopyAsync(name, copies, report, key => HasObjectAsync(name, key));
        copies?.ReportMissing();
    }

    private async Task<bool> HasObjectAsync(string name, string key)
    {
        // The first name with this beginning is the key itself, if there is one.
        var page = await source.ListObjectsV2Async(new ListObjectsV2Request { BucketName = name, Prefix = key, MaxKeys = 1 });
        return page.S3Objects is [var first, ..] && first.Key.Equals(key, StringComparison.Ordinal);
    }

    private async IAsyncEnumerable<S3Object> ObjectsAsync(string name)
    {
        var request = new ListObjectsV2Request { BucketName = name };
        ListObjectsV2Response page;
        do
        {
            page = await source.ListObjectsV2Async(request);
            foreach (var item in page.S3Objects ?? [])
            {
                item.BucketName = name;
                yield return item;
            }

            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);
    }

    private async Task CopyObjectAsync(S3Object item, BlobContainerClient container, TargetContainer? copies, CancellationToken cancellationToken)
    {
        if (item.StorageClass == S3StorageClass.Glacier || item.StorageClass == S3StorageClass.DeepArchive)
            throw new InvalidDataException($"it is in the storage class {item.StorageClass}, where nothing can be read. Restore it first");
        if (copies is null)
        {
            TargetContainer.CheckName(container, item.Key);
            // Fails for metadata and tags that cannot be copied.
            await DescribeAsync(item, cancellationToken);
            report.Count("blobs");
            report.Count("bytes", item.Size ?? 0);
            return;
        }

        // Tags do not change the ETag, and only a request for each object would tell.
        var signature = string.Create(CultureInfo.InvariantCulture, $"{item.ETag}|{item.Size}|{item.LastModified?.ToUniversalTime():O}");
        await copies.CopyAsync(item.Key, signature, [() => DescribeAsync(item, cancellationToken)]);
    }

    private async Task<SourceBlob> DescribeAsync(S3Object item, CancellationToken cancellationToken)
    {
        var head = await source.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = item.BucketName, Key = item.Key }, cancellationToken);
        var headers = new BlobHttpHeaders
        {
            ContentType = head.Headers.ContentType, ContentEncoding = head.Headers.ContentEncoding, ContentDisposition = head.Headers.ContentDisposition,
            CacheControl = head.Headers.CacheControl, ContentLanguage = head.Headers["Content-Language"]
        };
        var length = head.ContentLength;
        return new SourceBlob(BlobType.Block, length, headers, Metadata(head), async () =>
        {
            var response = await source.GetObjectAsync(new GetObjectRequest { BucketName = item.BucketName, Key = item.Key, EtagToMatch = head.ETag }, cancellationToken);
            return new CheckedStream(response.ResponseStream, length, Md5(head));
        })
        {
            Tags = await TagsAsync(item, cancellationToken)
        };
    }

    /// <summary>The ETag is the MD5 of the content, except after an upload in parts and with some kinds of encryption.</summary>
    private static byte[]? Md5(GetObjectMetadataResponse head)
    {
        var etag = head.ETag?.Trim('"') ?? "";
        var isPlain = head.ServerSideEncryptionMethod is null || head.ServerSideEncryptionMethod == ServerSideEncryptionMethod.None ||
                      head.ServerSideEncryptionMethod == ServerSideEncryptionMethod.AES256;
        return isPlain && etag.Length == 32 && etag.All(char.IsAsciiHexDigit) ? Convert.FromHexString(etag) : null;
    }

    /// <summary>Names of metadata in Azure follow the rules for identifiers in C#, so a hyphen becomes an underscore.</summary>
    private static Dictionary<string, string> Metadata(GetObjectMetadataResponse head)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in head.Metadata.Keys)
        {
            var name = (key.StartsWith(MetadataPrefix, StringComparison.OrdinalIgnoreCase) ? key[MetadataPrefix.Length..] : key).Replace('-', '_');
            if (name.Length == 0 || char.IsAsciiDigit(name[0]) || !name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '_'))
                throw new InvalidDataException($"the metadata '{key}' has a name that Azure does not allow");
            if (!metadata.TryAdd(name, head.Metadata[key]))
                throw new InvalidDataException($"two names of its metadata both become '{name}'");
        }

        return metadata;
    }

    private async Task<Dictionary<string, string>> TagsAsync(S3Object item, CancellationToken cancellationToken)
    {
        var response = await source.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = item.BucketName, Key = item.Key }, cancellationToken);
        var tags = (response.Tagging ?? []).ToDictionary(tag => tag.Key, tag => tag.Value, StringComparer.Ordinal);
        foreach (var (key, value) in tags)
        {
            if (key.Length == 0 || key.AsSpan().ContainsAnyExcept(TagCharacters) || value.AsSpan().ContainsAnyExcept(TagCharacters))
                throw new InvalidDataException($"the tag '{key}' has characters that Azure does not allow");
        }

        return tags;
    }

    private async Task<bool> IsOwnStoreAsync(string name)
    {
        // The server may keep its content under a prefix. How it names the objects there has changed, but this file has
        // always had an id of 32 digits and nothing else.
        await foreach (var item in ObjectsAsync(name))
        {
            if ((!item.Key.EndsWith("/store.id", StringComparison.Ordinal) && item.Key is not "store.id") || item.Size != 32)
                continue;
            using var response = await source.GetObjectAsync(name, item.Key);
            using var reader = new StreamReader(response.ResponseStream);
            if (Guid.TryParseExact(await reader.ReadToEndAsync(), "N", out _))
                return true;
        }

        return false;
    }

    private static bool IsContainerName(string name) => name.Length is >= 3 and <= 63 && !name.StartsWith('-') && !name.EndsWith('-') &&
        !name.Contains("--", StringComparison.Ordinal) && name.All(letter => char.IsAsciiLetterLower(letter) || char.IsAsciiDigit(letter) || letter == '-');
}
