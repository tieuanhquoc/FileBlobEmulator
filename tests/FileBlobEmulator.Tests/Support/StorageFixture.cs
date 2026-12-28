using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// The storage service under test, shared by all conformance tests. Set TEST_ENDPOINTS to
/// "blob-url,queue-url,table-url,file-url" to run the same tests against a container instead. Azurite has no file shares, without
/// their URL the tests of them fail.
/// </summary>
public sealed class StorageFixture : IAsyncLifetime
{
    private EmulatorProcess? _server;

    public Uri BlobEndpoint { get; private set; } = null!;
    public Uri QueueEndpoint { get; private set; } = null!;
    public Uri TableEndpoint { get; private set; } = null!;
    public Uri FileEndpoint { get; private set; } = null!;
    public StorageSharedKeyCredential Credential { get; } = new(TestAccount.Name, TestAccount.Key);
    public BlobServiceClient Blobs { get; private set; } = null!;

    /// <summary>For requests that an SDK would not send.</summary>
    public HttpClient Http { get; } = new();

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("TEST_ENDPOINTS") is { Length: > 0 } external)
        {
            var urls = external.Split(',');
            (BlobEndpoint, QueueEndpoint, TableEndpoint) = (new Uri(urls[0]), new Uri(urls[1]), new Uri(urls[2]));
            FileEndpoint = urls.Length > 3 ? new Uri(urls[3]) : null!;
        }
        else
        {
            _server = await EmulatorProcess.StartAsync();
            BlobEndpoint = Endpoint(_server.BlobPort);
            QueueEndpoint = Endpoint(_server.QueuePort);
            TableEndpoint = Endpoint(_server.TablePort);
            FileEndpoint = Endpoint(_server.FilePort);
        }

        Blobs = new BlobServiceClient(BlobEndpoint, Credential, BlobOptions());
    }

    public static BlobClientOptions BlobOptions(HttpPipelineTransport? transport = null) => ClientDefaults.Apply(new BlobClientOptions(), transport);

    public async Task<BlobContainerClient> NewContainerAsync()
    {
        var container = Blobs.GetBlobContainerClient("test-" + Guid.NewGuid().ToString("N"));
        await container.CreateAsync();
        return container;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        if (_server is not null)
            await _server.DisposeAsync();
    }

    private static Uri Endpoint(int port) => new($"http://127.0.0.1:{port}/{TestAccount.Name}");
}

[CollectionDefinition(Name)]
public sealed class StorageCollection : ICollectionFixture<StorageFixture>
{
    public const string Name = "storage";
}
