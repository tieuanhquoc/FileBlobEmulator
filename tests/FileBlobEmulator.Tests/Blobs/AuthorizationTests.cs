using System.Text;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;
using static FileBlobEmulator.Tests.Blobs.BlobContentTests;

namespace FileBlobEmulator.Tests.Blobs;

[Collection(StorageCollection.Name)]
public sealed class AuthorizationTests(StorageFixture storage)
{
    private static DateTimeOffset Soon => DateTimeOffset.UtcNow.AddHours(1);

    [Fact]
    public async Task Requests_without_valid_credentials_are_refused()
    {
        var container = await storage.NewContainerAsync();
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        var wrongKey = new BlobServiceClient(storage.BlobEndpoint, new StorageSharedKeyCredential(TestAccount.Name, Convert.ToBase64String(new byte[64])), StorageFixture.BlobOptions());
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => wrongKey.GetPropertiesAsync());
        using var put = new HttpRequestMessage(HttpMethod.Put, new Uri($"{container.Uri}/y")) { Content = new StringContent("y") };
        put.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var response = await storage.Http.SendAsync(put);
        Assert.Equal(403, (int)response.StatusCode);
        using var get = await storage.Http.GetAsync(new Uri($"{container.Uri}/x"));
        Assert.False(get.IsSuccessStatusCode);
        Assert.Single(await container.GetBlobsAsync().ToListAsync());
    }

    [Fact]
    public async Task Account_sas_covers_services_types_and_permissions()
    {
        var container = await storage.NewContainerAsync();
        var full = new BlobServiceClient(Sas(AccountSasServices.Blobs, AccountSasResourceTypes.All, AccountSasPermissions.All), StorageFixture.BlobOptions());
        await full.GetBlobContainerClient(container.Name).GetBlobClient("a").UploadAsync(BinaryData.FromString("a"));
        Assert.Contains(await full.GetBlobContainersAsync().ToListAsync(), item => item.Name == container.Name);

        var reader = new BlobServiceClient(Sas(AccountSasServices.Blobs, AccountSasResourceTypes.Object, AccountSasPermissions.Read), StorageFixture.BlobOptions());
        var blob = reader.GetBlobContainerClient(container.Name).GetBlobClient("a");
        Assert.Equal("a", await TextAsync(blob));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => blob.DeleteAsync());
        await Expect.ErrorAsync(403, "AuthorizationResourceTypeMismatch", async () => await reader.GetBlobContainersAsync().ToListAsync());

        var queues = new BlobServiceClient(Sas(AccountSasServices.Queues, AccountSasResourceTypes.All, AccountSasPermissions.All), StorageFixture.BlobOptions());
        await Expect.ErrorAsync(403, "AuthorizationServiceMismatch", () => queues.GetPropertiesAsync());

        Uri Sas(AccountSasServices services, AccountSasResourceTypes types, AccountSasPermissions permissions) =>
            new($"{storage.BlobEndpoint}?{new AccountSasBuilder(permissions, Soon, services, types).ToSasQueryParameters(storage.Credential)}");
    }

    [Fact]
    public async Task Service_sas_is_limited_to_its_scope()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("dir/a b.txt");
        await blob.UploadAsync(new MemoryStream("1"u8.ToArray()));
        var reader = new BlockBlobClient(blob.GenerateSasUri(BlobSasPermissions.Read, Soon), StorageFixture.BlobOptions());
        Assert.Equal("1", await TextAsync(reader));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => reader.UploadAsync(new MemoryStream([1])));

        // The same token on another blob must not work.
        var other = new UriBuilder(container.GetBlobClient("other").Uri) { Query = blob.GenerateSasUri(BlobSasPermissions.Read, Soon).Query }.Uri;
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => new BlobClient(other, StorageFixture.BlobOptions()).DownloadContentAsync());
        var expired = new BlobClient(blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddMinutes(-1)), StorageFixture.BlobOptions());
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => expired.DownloadContentAsync());

        var lister = new BlobContainerClient(container.GenerateSasUri(BlobContainerSasPermissions.List | BlobContainerSasPermissions.Read, Soon), StorageFixture.BlobOptions());
        Assert.Single(await lister.GetBlobsAsync().ToListAsync());
        Assert.Equal("1", await TextAsync(lister.GetBlobClient("dir/a b.txt")));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => lister.GetBlobClient("dir/a b.txt").DeleteAsync());
    }

    [Fact]
    public async Task Create_permission_does_not_overwrite()
    {
        var container = await storage.NewContainerAsync();
        var client = new BlockBlobClient(container.GetBlockBlobClient("c").GenerateSasUri(BlobSasPermissions.Create, Soon), StorageFixture.BlobOptions());
        await client.UploadAsync(new MemoryStream("1"u8.ToArray()));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => client.UploadAsync(new MemoryStream("2"u8.ToArray())));
        Assert.Equal("1", await TextAsync(container.GetBlockBlobClient("c")));
    }

    [Fact]
    public async Task Stored_policy_snapshot_and_response_headers()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("p");
        await blob.UploadAsync(new MemoryStream("old"u8.ToArray()));
        var snapshot = blob.WithSnapshot((await blob.CreateSnapshotAsync()).Value.Snapshot);
        await blob.UploadAsync(new MemoryStream("new"u8.ToArray()));

        await container.SetAccessPolicyAsync(permissions: [new BlobSignedIdentifier { Id = "readers", AccessPolicy = new BlobAccessPolicy { PolicyExpiresOn = Soon, Permissions = "r" } }]);
        var byPolicy = new BlobClient(blob.GenerateSasUri(new BlobSasBuilder { BlobContainerName = container.Name, BlobName = "p", Resource = "b", Identifier = "readers" }), StorageFixture.BlobOptions());
        Assert.Equal("new", await TextAsync(byPolicy));
        await container.SetAccessPolicyAsync();
        Assert.Equal(403, (await Assert.ThrowsAnyAsync<RequestFailedException>(() => byPolicy.DownloadContentAsync())).Status);

        Assert.Equal("old", await TextAsync(new BlobClient(snapshot.GenerateSasUri(BlobSasPermissions.Read, Soon), StorageFixture.BlobOptions())));
        var builder = new BlobSasBuilder(BlobSasPermissions.Read, Soon)
            { BlobContainerName = container.Name, BlobName = "p", Resource = "b", ContentDisposition = "attachment; filename=x.txt", ContentType = "text/z" };
        var details = (await new BlobClient(blob.GenerateSasUri(builder), StorageFixture.BlobOptions()).DownloadContentAsync()).Value.Details;
        Assert.Equal(("attachment; filename=x.txt", "text/z"), (details.ContentDisposition, details.ContentType));
    }

    [Fact]
    public async Task Entra_token_and_user_delegation_sas_over_https()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("TEST_ENDPOINTS") is { Length: > 0 }, "Needs its own server with HTTPS.");
        await using var server = await EmulatorProcess.StartAsync(https: true);
        using var handler = server.CreateHandler();
        using var transport = new HttpClientTransport(handler);
        var options = StorageFixture.BlobOptions(transport);
        var endpoint = new Uri($"https://127.0.0.1:{server.BlobPort}/{TestAccount.Name}");
        var service = new BlobServiceClient(endpoint, new FakeCredential("https://storage.azure.com"), options);
        var container = (await service.CreateBlobContainerAsync("entra")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await container.GetBlobClient("copy").SyncCopyFromUriAsync(container.GetBlobClient("x").Uri);
        Assert.Equal("x", await TextAsync(container.GetBlobClient("copy")));

        var key = (await service.GetUserDelegationKeyAsync(new BlobGetUserDelegationKeyOptions(Soon))).Value;
        var builder = new BlobSasBuilder(BlobSasPermissions.Read, Soon) { BlobContainerName = "entra", BlobName = "x", Resource = "b" };
        var uri = new BlobUriBuilder(container.GetBlobClient("x").Uri) { Sas = builder.ToSasQueryParameters(key, TestAccount.Name) }.ToUri();
        Assert.Equal("x", await TextAsync(new BlobClient(uri, options)));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => new BlobClient(uri, options).DeleteAsync());

        var wrongAudience = new BlobServiceClient(endpoint, new FakeCredential("https://vault.azure.net"), options);
        await Expect.ErrorAsync(401, "AuthenticationFailed", () => wrongAudience.GetPropertiesAsync());
    }

    private sealed class FakeCredential(string audience) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var claims = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["aud"] = audience, ["iss"] = "https://sts.windows.net/tenant/", ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
                ["exp"] = now.AddHours(1).ToUnixTimeSeconds(), ["oid"] = Guid.Empty.ToString(), ["tid"] = Guid.Empty.ToString()
            };
            static string Encode(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
            var token = $"{Encode("{\"alg\":\"RS256\"}"u8.ToArray())}.{Encode(JsonSerializer.SerializeToUtf8Bytes(claims))}.{Encode(Encoding.ASCII.GetBytes("unsigned"))}";
            return new AccessToken(token, now.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
