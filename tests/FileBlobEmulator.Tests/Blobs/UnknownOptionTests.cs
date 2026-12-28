using System.Net;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

/// <summary>An option the server does not act on is refused. Reporting success would hide that it was not applied.</summary>
[Collection(StorageCollection.Name)]
public sealed class UnknownOptionTests(StorageFixture storage)
{
    [Theory]
    [InlineData("x-ms-encryption-scope", "scope")]
    [InlineData("x-ms-default-encryption-scope", "scope")]
    [InlineData("x-ms-access-tier-if-modified-since", "Thu, 01 Jan 2026 00:00:00 GMT")]
    [InlineData("x-ms-something-from-the-future", "1")]
    public async Task A_header_the_server_does_not_know_is_refused_and_nothing_changes(string name, string value)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        var url = blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        using (var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new StringContent("new") })
        {
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            request.Headers.Add(name, value);
            using var response = await storage.Http.SendAsync(request);
            Assert.Equal((HttpStatusCode.BadRequest, "UnsupportedHeader"),
                (response.StatusCode, response.Headers.GetValues("x-ms-error-code").Single()));
        }

        Assert.False(await blob.ExistsAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Queues_and_tables_refuse_unknown_headers_too(int service)
    {
        var endpoint = service == 1 ? storage.QueueEndpoint : storage.TableEndpoint;
        var sas = new AccountSasBuilder(AccountSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1), AccountSasServices.All, AccountSasResourceTypes.All)
            .ToSasQueryParameters(storage.Credential);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}{(service == 1 ? "?comp=list&" : "/Tables?")}{sas}");
        request.Headers.Add("x-ms-something-from-the-future", "1");
        using var response = await storage.Http.SendAsync(request);
        Assert.Equal((HttpStatusCode.BadRequest, "UnsupportedHeader"),
            (response.StatusCode, response.Headers.GetValues("x-ms-error-code").Single()));
    }

    [Fact]
    public async Task Unknown_things_to_include_in_a_listing_are_refused()
    {
        var container = await storage.NewContainerAsync();
        var url = container.GenerateSasUri(BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        using var refused = await storage.Http.GetAsync($"{url}&restype=container&comp=list&include=metadata,future");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var accepted = await storage.Http.GetAsync($"{url}&restype=container&comp=list&include=metadata,deleted,versions");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Tags_obey_conditions_on_the_blob()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        var etag = (await blob.UploadAsync(BinaryData.FromString("x"))).Value.ETag;
        await blob.SetTagsAsync(new Dictionary<string, string> { ["k"] = "old" });
        var url = blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(HttpStatusCode.PreconditionFailed, await SetAsync("x-ms-blob-if-match", "\"0x1\""));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await SetAsync("x-ms-blob-if-none-match", etag.ToString("H")));
        Assert.Equal(HttpStatusCode.PreconditionFailed, await SetAsync("x-ms-blob-if-unmodified-since", "Thu, 01 Jan 2015 00:00:00 GMT"));
        Assert.Equal("old", (await blob.GetTagsAsync()).Value.Tags["k"]);
        Assert.Equal(HttpStatusCode.NoContent, await SetAsync("x-ms-blob-if-match", etag.ToString("H")));
        Assert.Equal("new", (await blob.GetTagsAsync()).Value.Tags["k"]);

        async Task<HttpStatusCode> SetAsync(string name, string value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{url}&comp=tags")
            {
                Content = new StringContent("<Tags><TagSet><Tag><Key>k</Key><Value>new</Value></Tag></TagSet></Tags>")
            };
            Assert.True(request.Headers.TryAddWithoutValidation(name, value));
            using var response = await storage.Http.SendAsync(request);
            return response.StatusCode;
        }
    }
}
