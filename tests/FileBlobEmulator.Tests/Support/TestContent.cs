using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// The content store of one server under test. By default that is its data directory. Set TEST_CONTENT to s3,
/// TEST_S3_ENDPOINT to a test service, and the usual AWS variables to its credentials to run the same tests there. Every
/// server gets its own prefix, which is emptied afterwards. The endpoint must use http, because
/// <see cref="FaultProxy"/> passes the requests on.
/// </summary>
public abstract class TestContent
{
    public static bool IsS3 { get; } = Environment.GetEnvironmentVariable("TEST_CONTENT") is "s3";

    public static TestContent Create(string dataRoot) => IsS3 ? new S3Content() : new DiskContent(dataRoot);

    /// <summary>Settings that make a server use this store.</summary>
    public abstract IEnumerable<(string Name, string Value)> Settings { get; }

    /// <summary>The ids of everything that is stored.</summary>
    public abstract Task<HashSet<string>> IdsAsync();

    /// <summary>Loses a piece of content behind the back of the server.</summary>
    public abstract Task LoseAsync(string id);

    /// <summary>Puts content there that no metadata knows.</summary>
    public abstract Task AddAsync(string id, string text);

    public abstract Task LoseStoreIdAsync();

    /// <summary>Replaces the store by something this server did not write.</summary>
    public abstract Task ReplaceByOtherDataAsync();

    /// <summary>Changes when anything in the store changes.</summary>
    public abstract Task<HashSet<string>> FingerprintAsync();

    public abstract Task DeleteAllAsync();
}

internal sealed class DiskContent(string root) : TestContent
{
    private string Chunks => Path.Combine(root, "chunks");

    public override IEnumerable<(string Name, string Value)> Settings => [];

    public override Task<HashSet<string>> IdsAsync() => Task.FromResult(
        Directory.GetFiles(Chunks, "*", SearchOption.AllDirectories).Select(path => Path.GetFileName(path)!).ToHashSet(StringComparer.Ordinal));

    public override Task LoseAsync(string id)
    {
        File.Delete(PathOf(id));
        return Task.CompletedTask;
    }

    public override Task AddAsync(string id, string text) => File.WriteAllTextAsync(PathOf(id), text);

    public override Task LoseStoreIdAsync()
    {
        File.Delete(Path.Combine(root, "store.id"));
        return Task.CompletedTask;
    }

    public override async Task ReplaceByOtherDataAsync()
    {
        Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(Path.Combine(root, "my-container"));
        await File.WriteAllTextAsync(Path.Combine(root, "my-container", "file.txt"), "old data");
    }

    public override Task<HashSet<string>> FingerprintAsync() => Task.FromResult(Fingerprint(root));

    public override Task DeleteAllAsync() => Task.CompletedTask;

    /// <summary>All files with their content, except those that SQLite and the lock change by being opened.</summary>
    public static HashSet<string> Fingerprint(string directory) => !Directory.Exists(directory) ? [] : Directory
        .GetFiles(directory, "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) is not (".lock" or "metadata.db-shm" or "metadata.db-wal"))
        .Select(path => path + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToHashSet(StringComparer.Ordinal);

    private string PathOf(string id) => Path.Combine(Chunks, id[..2], id);
}

/// <summary>A prefix in a bucket, and the same one in a second bucket that containers can choose. The endpoint can be a proxy that breaks on demand.</summary>
internal sealed class S3Content : TestContent
{
    public const string Bucket = "fbe-test";
    public const string OtherBucket = "fbe-test-2";
    private static readonly Uri Endpoint = new(Environment.GetEnvironmentVariable("TEST_S3_ENDPOINT") ?? "http://127.0.0.1:8333");
    private static readonly AmazonS3Client Client = new(new AmazonS3Config { ServiceURL = Endpoint.ToString(), ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
    private static readonly Lazy<Task> BucketCreated = new(CreateBucketAsync);

    // Of content that was lost, so that something else can be put in its place.
    private readonly Dictionary<string, (string Bucket, string Key)> _lost = new(StringComparer.Ordinal);
    private readonly string _prefix;
    private readonly Uri _endpoint;

    public S3Content() : this("run-" + Guid.NewGuid().ToString("N") + "/", Endpoint)
    {
    }

    private S3Content(string prefix, Uri endpoint) => (_prefix, _endpoint) = (prefix, endpoint);

    public override IEnumerable<(string Name, string Value)> Settings =>
        [("CONTENT_STORE", "s3"), ("S3_BUCKET", Bucket), ("S3_PREFIX", _prefix), ("S3_ENDPOINT", _endpoint.ToString())];

    public static FaultProxy CreateProxy() => new(Endpoint.Host, Endpoint.Port);

    /// <summary>The same store, reached through a proxy.</summary>
    public S3Content Through(FaultProxy proxy) => new(_prefix, new UriBuilder(_endpoint) { Host = "127.0.0.1", Port = proxy.Port }.Uri);

    /// <summary>Has to run once before the first server starts, which does not create a bucket itself.</summary>
    public static Task PrepareAsync() => BucketCreated.Value;

    /// <summary>The start of every key of this server.</summary>
    public string Prefix => _prefix;

    /// <summary>Everything except store.id, without the prefix.</summary>
    public async Task<List<string>> KeysAsync(string bucket = Bucket) => [.. (await ListAsync())
        .Where(item => item.BucketName == bucket && item.Key != _prefix + "store.id").Select(item => item.Key[_prefix.Length..]).Order(StringComparer.Ordinal)];

    // The id is at the end of every key, whatever comes before it.
    public override async Task<HashSet<string>> IdsAsync() =>
        [.. (await KeysAsync()).Concat(await KeysAsync(OtherBucket)).Select(key => key[Math.Max(key.Length - 32, 0)..])];

    public override async Task LoseAsync(string id)
    {
        var item = (await ListAsync()).Single(item => item.Key.EndsWith(id, StringComparison.Ordinal));
        _lost[id] = (item.BucketName, item.Key[_prefix.Length..]);
        await Client.DeleteObjectAsync(item.BucketName, item.Key);
    }

    public override Task AddAsync(string id, string text)
    {
        var (bucket, key) = _lost.GetValueOrDefault(id, (Bucket, "box/somewhere~" + id));
        return PutAsync(key, text, bucket);
    }

    public override Task LoseStoreIdAsync() => LoseStoreIdAsync(Bucket);
    public Task LoseStoreIdAsync(string bucket) => DeleteAsync("store.id", bucket);
    public Task DeleteAsync(string key, string bucket) => Client.DeleteObjectAsync(bucket, _prefix + key);

    public override async Task ReplaceByOtherDataAsync()
    {
        await DeleteAllAsync();
        await PutAsync("my-container/file.txt", "old data");
    }

    public override async Task<HashSet<string>> FingerprintAsync() =>
        (await ListAsync()).Select(item => $"{item.Key}:{item.ETag}:{item.Size}").ToHashSet(StringComparer.Ordinal);

    public override async Task DeleteAllAsync() =>
        await Parallel.ForEachAsync(await ListAsync(), async (item, cancellation) => await Client.DeleteObjectAsync(item.BucketName, item.Key, cancellation));

    public Task PutFileAsync(string key, string path) =>
        Client.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = _prefix + key, FilePath = path, UseChunkEncoding = false });

    public Task PutAsync(string key, string text, string bucket = Bucket) =>
        Client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = _prefix + key, ContentBody = text, UseChunkEncoding = false });

    private async Task<List<S3Object>> ListAsync()
    {
        var found = new List<S3Object>();
        foreach (var bucket in new[] { Bucket, OtherBucket })
        {
            var request = new ListObjectsV2Request { BucketName = bucket, Prefix = _prefix };
            ListObjectsV2Response page;
            do
            {
                page = await Client.ListObjectsV2Async(request);
                found.AddRange((page.S3Objects ?? []).Select(item =>
                {
                    item.BucketName = bucket;
                    return item;
                }));
                request.ContinuationToken = page.NextContinuationToken;
            }
            while (page.IsTruncated is true);
        }

        return found;
    }

    private static async Task CreateBucketAsync()
    {
        foreach (var bucket in new[] { Bucket, OtherBucket })
        {
            try
            {
                await Client.PutBucketAsync(bucket);
            }
            catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
            {
                // Left from an earlier run.
            }
        }
    }
}
