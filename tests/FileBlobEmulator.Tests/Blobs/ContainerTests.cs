using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

[Collection(StorageCollection.Name)]
public sealed class ContainerTests(StorageFixture storage)
{
    [Fact]
    public async Task Create_read_change_and_delete()
    {
        var container = storage.Blobs.GetBlobContainerClient("life-" + Guid.NewGuid().ToString("N"));
        Assert.False(await container.ExistsAsync());
        var created = await container.CreateAsync(PublicAccessType.None, new Dictionary<string, string> { ["Owner"] = "a b" });
        Assert.True(await container.ExistsAsync());
        await Expect.ErrorAsync(409, "ContainerAlreadyExists", () => container.CreateAsync());

        var properties = (await container.GetPropertiesAsync()).Value;
        Assert.Equal(created.Value.ETag, properties.ETag);
        Assert.Equal("a b", properties.Metadata["owner"]);

        await container.SetMetadataAsync(new Dictionary<string, string> { ["x"] = "1" });
        properties = (await container.GetPropertiesAsync()).Value;
        Assert.Equal(["x"], properties.Metadata.Keys);
        Assert.NotEqual(created.Value.ETag, properties.ETag);

        await container.DeleteAsync();
        await Expect.ErrorAsync(404, "ContainerNotFound", () => container.DeleteAsync());
        await Expect.ErrorAsync(404, "ContainerNotFound", () => container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x")));
    }

    [Theory]
    [InlineData("ab", "OutOfRangeInput")]
    [InlineData("Upper", "InvalidResourceName")]
    [InlineData("double--dash", "InvalidResourceName")]
    [InlineData("-start", "InvalidResourceName")]
    public async Task Invalid_names_are_refused(string name, string code) =>
        await Expect.ErrorAsync(400, code, () => storage.Blobs.GetBlobContainerClient(name).CreateAsync());

    [Fact]
    public async Task Account_lists_containers_in_pages()
    {
        var prefix = "list" + Guid.NewGuid().ToString("N")[..8] + "-";
        for (var index = 0; index < 5; index++)
            await storage.Blobs.CreateBlobContainerAsync(prefix + index, PublicAccessType.None, new Dictionary<string, string> { ["n"] = $"{index}" });

        var pages = new List<int>();
        var names = new List<string>();
        await foreach (var page in storage.Blobs.GetBlobContainersAsync(BlobContainerTraits.Metadata, prefix: prefix).AsPages(pageSizeHint: 2))
        {
            pages.Add(page.Values.Count);
            names.AddRange(page.Values.Select(item => item.Name + "=" + item.Properties.Metadata["n"]));
        }

        Assert.Equal([2, 2, 1], pages);
        Assert.Equal(Enumerable.Range(0, 5).Select(index => $"{prefix}{index}={index}"), names);
    }

    [Fact]
    public async Task Service_properties_and_account_info()
    {
        var info = (await storage.Blobs.GetAccountInfoAsync()).Value;
        Assert.Equal(AccountKind.StorageV2, info.AccountKind);
        var properties = (await storage.Blobs.GetPropertiesAsync()).Value;
        properties.Cors = [new BlobCorsRule { AllowedOrigins = "https://app.test", AllowedMethods = "GET,PUT", AllowedHeaders = "x-ms-*", ExposedHeaders = "etag", MaxAgeInSeconds = 60 }];
        await storage.Blobs.SetPropertiesAsync(properties);
        Assert.Equal("https://app.test", (await storage.Blobs.GetPropertiesAsync()).Value.Cors.Single().AllowedOrigins);

        using var preflight = new HttpRequestMessage(HttpMethod.Options, new Uri($"{storage.BlobEndpoint}/any/blob"));
        preflight.Headers.Add("Origin", "https://app.test");
        preflight.Headers.Add("Access-Control-Request-Method", "PUT");
        preflight.Headers.Add("Access-Control-Request-Headers", "x-ms-blob-type");
        using var allowed = await storage.Http.SendAsync(preflight);
        Assert.Equal(200, (int)allowed.StatusCode);
        Assert.Equal("https://app.test", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using var foreign = new HttpRequestMessage(HttpMethod.Options, new Uri($"{storage.BlobEndpoint}/any/blob"));
        foreign.Headers.Add("Origin", "https://other.test");
        foreign.Headers.Add("Access-Control-Request-Method", "PUT");
        using var refused = await storage.Http.SendAsync(foreign);
        Assert.Equal(403, (int)refused.StatusCode);
    }

    [Fact]
    public async Task Public_access_allows_exactly_what_it_says()
    {
        var container = await storage.NewContainerAsync();
        await container.GetBlobClient("a.txt").UploadAsync(BinaryData.FromString("hello"));
        var anonymous = new BlobContainerClient(container.Uri, StorageFixture.BlobOptions());
        await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(() => anonymous.GetBlobClient("a.txt").DownloadContentAsync());

        await container.SetAccessPolicyAsync(PublicAccessType.Blob);
        Assert.Equal("hello", (await anonymous.GetBlobClient("a.txt").DownloadContentAsync()).Value.Content.ToString());
        await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(async () => await anonymous.GetBlobsAsync().ToListAsync());

        await container.SetAccessPolicyAsync(PublicAccessType.BlobContainer);
        Assert.Single(await anonymous.GetBlobsAsync().ToListAsync());
        await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(() => anonymous.GetBlobClient("b").UploadAsync(BinaryData.FromString("x")));
    }

    [Fact]
    public async Task Container_lease_protects_against_deletion()
    {
        var container = await storage.NewContainerAsync();
        var lease = container.GetBlobLeaseClient();
        await lease.AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration);
        Assert.Equal(LeaseState.Leased, (await container.GetPropertiesAsync()).Value.LeaseState);
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => container.DeleteAsync());
        await container.DeleteAsync(new BlobRequestConditions { LeaseId = lease.LeaseId });
        Assert.False(await container.ExistsAsync());
    }

    /// <summary>Each request changes one setting and keeps the others, also when they arrive together.</summary>
    [Fact]
    public async Task Service_settings_that_are_changed_at_once_do_not_undo_each_other()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var account = new AccountSasBuilder(AccountSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1), AccountSasServices.Blobs, AccountSasResourceTypes.All)
            .ToSasQueryParameters(storage.Credential);
        var url = $"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}?restype=service&comp=properties&{account}";
        for (var days = 1; days <= 40; days++)
        {
            await Task.WhenAll(
                SetAsync($"<DeleteRetentionPolicy><Enabled>true</Enabled><Days>{days}</Days></DeleteRetentionPolicy>"),
                SetAsync($"<Cors><CorsRule><AllowedOrigins>http://{days}</AllowedOrigins><AllowedMethods>GET</AllowedMethods><AllowedHeaders /><ExposedHeaders /><MaxAgeInSeconds>{days}</MaxAgeInSeconds></CorsRule></Cors>"));
            var saved = await storage.Http.GetStringAsync(url);
            Assert.Contains($"<Days>{days}</Days>", saved, StringComparison.Ordinal);
            Assert.Contains($"http://{days}<", saved, StringComparison.Ordinal);
        }

        async Task SetAsync(string settings)
        {
            using var response = await storage.Http.PutAsync(url, new StringContent($"<StorageServiceProperties>{settings}</StorageServiceProperties>"));
            Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        }
    }
}
