using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>Shared access signatures that are signed by a user of Entra ID, in the services besides blobs.</summary>
public sealed class UserDelegationTests(UserDelegationTests.Server fixture) : IClassFixture<UserDelegationTests.Server>
{
    private static DateTimeOffset Soon => DateTimeOffset.UtcNow.AddHours(1);

    [Fact]
    public async Task Queue()
    {
        var service = fixture.Queues();
        var queue = (await service.CreateQueueAsync("entra")).Value;
        var key = (await service.GetUserDelegationKeyAsync(new QueueGetUserDelegationKeyOptions(Soon))).Value;
        var sas = new QueueSasBuilder(QueueSasPermissions.Add, Soon) { QueueName = queue.Name }.ToSasQueryParameters(key, TestAccount.Name);
        var sender = new QueueClient(new Uri($"{queue.Uri}?{sas}"), fixture.Options(new QueueClientOptions()));

        await sender.SendMessageAsync("x");
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => sender.ReceiveMessagesAsync());
        Assert.Equal("x", (await queue.ReceiveMessageAsync()).Value.Body.ToString());

        // The queue is part of what was signed.
        await service.CreateQueueAsync("entra-other");
        var other = new QueueClient(new Uri($"{service.Uri}/entra-other?{sas}"), fixture.Options(new QueueClientOptions()));
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => other.SendMessageAsync("x"));
    }

    [Fact]
    public async Task File_share()
    {
        var service = fixture.Shares();
        var share = (await service.CreateShareAsync("entra")).Value;
        var file = share.GetRootDirectoryClient().GetFileClient("a b.txt");
        await file.CreateAsync(3);
        await file.UploadAsync(new MemoryStream([1, 2, 3]));
        var key = (await service.GetUserDelegationKeyAsync(new ShareGetUserDelegationKeyOptions(Soon))).Value;

        var forFile = new ShareSasBuilder(ShareFileSasPermissions.Read, Soon)
            { ShareName = share.Name, FilePath = "a b.txt", ContentType = "text/z" }.ToSasQueryParameters(key, TestAccount.Name);
        var reader = new ShareFileClient(new Uri($"{file.Uri}?{forFile}"), fixture.Options(new ShareClientOptions()));
        var download = (await reader.DownloadAsync()).Value;
        Assert.Equal((3, "text/z"), (download.ContentLength, download.ContentType));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => reader.DeleteAsync());

        var forShare = new ShareSasBuilder(ShareSasPermissions.Read, Soon) { ShareName = share.Name }.ToSasQueryParameters(key, TestAccount.Name);
        reader = new ShareFileClient(new Uri($"{file.Uri}?{forShare}"), fixture.Options(new ShareClientOptions()));
        Assert.Equal(3, (await reader.DownloadAsync()).Value.ContentLength);
    }

    [Fact]
    public async Task A_key_is_only_good_for_the_service_that_gave_it()
    {
        var blobs = fixture.Blobs();
        var container = (await blobs.CreateBlobContainerAsync("own-service")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        var foreign = (await fixture.Queues().GetUserDelegationKeyAsync(new QueueGetUserDelegationKeyOptions(Soon))).Value;
        foreach (var signedService in new[] { foreign.SignedService, "b" })
        {
            var key = BlobsModelFactory.UserDelegationKey(foreign.SignedObjectId, foreign.SignedTenantId, foreign.SignedStartsOn,
                foreign.SignedExpiresOn, signedService, foreign.SignedVersion, foreign.Value);
            var sas = new BlobSasBuilder(BlobSasPermissions.Read, Soon) { BlobContainerName = container.Name, BlobName = "x", Resource = "b" }
                .ToSasQueryParameters(key, TestAccount.Name);
            var reader = new BlobClient(new Uri($"{container.Uri}/x?{sas}"), fixture.Options(new BlobClientOptions()));
            await Expect.ErrorAsync(403, "AuthenticationFailed", () => reader.DownloadContentAsync());
        }
    }

    [Fact]
    public async Task A_signature_for_one_user_is_refused_because_nobody_checks_who_uses_it()
    {
        var blobs = fixture.Blobs();
        var container = (await blobs.CreateBlobContainerAsync("one-user")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        var key = (await blobs.GetUserDelegationKeyAsync(new BlobGetUserDelegationKeyOptions(Soon))).Value;
        var sas = new BlobSasBuilder(BlobSasPermissions.Read, Soon) { BlobContainerName = container.Name, BlobName = "x", Resource = "b" }
            .ToSasQueryParameters(key, TestAccount.Name);
        var reader = new BlobClient(new Uri($"{container.Uri}/x?{sas}&sduoid={Guid.NewGuid()}"), fixture.Options(new BlobClientOptions()));
        await Expect.ErrorAsync(501, "NotImplemented", () => reader.DownloadContentAsync());
    }

    public sealed class Server : IAsyncLifetime
    {
        private static readonly FakeCredential Credential = new("https://storage.azure.com");
        private EmulatorProcess? _process;
        private HttpClientHandler? _handler;
        private HttpClientTransport? _transport;

        public async ValueTask InitializeAsync()
        {
            Assert.SkipWhen(Environment.GetEnvironmentVariable("TEST_ENDPOINTS") is { Length: > 0 }, "Needs its own server with HTTPS.");
            _process = await EmulatorProcess.StartAsync(https: true);
            _handler = _process.CreateHandler();
            _transport = new HttpClientTransport(_handler);
        }

        public BlobServiceClient Blobs() => new(Endpoint(_process!.BlobPort), Credential, Options(new BlobClientOptions()));
        public QueueServiceClient Queues() => new(Endpoint(_process!.QueuePort), Credential, Options(new QueueClientOptions()));

        public ShareServiceClient Shares() =>
            new(Endpoint(_process!.FilePort), Credential, Options(new ShareClientOptions { ShareTokenIntent = ShareTokenIntent.Backup }));

        public T Options<T>(T options) where T : ClientOptions => ClientDefaults.Apply(options, _transport);

        public async ValueTask DisposeAsync()
        {
            _transport?.Dispose();
            _handler?.Dispose();
            if (_process is not null)
                await _process.DisposeAsync();
        }

        private static Uri Endpoint(int port) => new($"https://127.0.0.1:{port}/{TestAccount.Name}");
    }
}
