using System.Net;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

/// <summary>
/// Some clients send every option they have, the unused ones without a value. The Azure CLI does it with the lease of a
/// path that it renames. Such an option is the same as one that was not sent, except where empty means to clear something.
/// </summary>
[Collection(StorageCollection.Name)]
public sealed class EmptyOptionTests(StorageFixture storage)
{
    [Theory]
    [InlineData("PUT", "x-ms-lease-id", "x-ms-proposed-lease-id", "x-ms-access-tier", "x-ms-tags", "x-ms-blob-content-md5", "If-None-Match", "x-ms-if-tags")]
    [InlineData("GET", "x-ms-lease-id", "x-ms-range", "If-Match", "If-Modified-Since", "x-ms-version", "Origin")]
    [InlineData("HEAD", "x-ms-lease-id", "If-None-Match", "x-ms-client-request-id")]
    [InlineData("DELETE", "x-ms-lease-id", "x-ms-delete-snapshots", "If-Unmodified-Since")]
    public async Task Blobs(string method, params string[] headers)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("x");
        await blob.UploadAsync(BinaryData.FromString("x"));
        var uri = blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        using var response = await SendAsync(new HttpMethod(method), uri, headers, ("x-ms-blob-type", method == "PUT" ? "BlockBlob" : ""));
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {response.ReasonPhrase}");
    }

    [Fact]
    public async Task Sources_of_a_copy_and_a_rename()
    {
        var container = await storage.NewContainerAsync();
        await container.GetBlobClient("dir/x").UploadAsync(BinaryData.FromString("x"));
        // Only the SDK for Data Lake makes a signature that allows moving.
        var sas = new DataLakeFileSystemClient(container.Uri, storage.Credential)
            .GenerateSasUri(DataLakeFileSystemSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
        string[] unused = ["x-ms-lease-id", "x-ms-source-lease-id", "x-ms-source-if-match", "x-ms-source-if-modified-since"];
        using var copied = await SendAsync(HttpMethod.Put, new Uri($"{container.Uri}/copy{sas}"), unused, ("x-ms-copy-source", $"{container.Uri}/dir/x{sas}"));
        Assert.Equal(HttpStatusCode.Accepted, copied.StatusCode);
        using var renamed = await SendAsync(HttpMethod.Put, new Uri($"{container.Uri}/moved{sas}&mode=legacy"), unused, ("x-ms-rename-source", $"/{container.Name}/dir{sas}"));
        Assert.Equal(HttpStatusCode.Created, renamed.StatusCode);
        Assert.Equal(["copy", "moved/x"], (await container.GetBlobsAsync().ToListAsync()).Select(item => item.Name));
    }

    [Fact]
    public async Task An_empty_content_header_clears_what_is_stored()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("x");
        await blob.UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentLanguage = "vi", CacheControl = "no-cache" }, Metadata = new Dictionary<string, string> { ["a"] = "1" }
        });
        var sas = container.GenerateSasUri(BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
        using var changed = await SendAsync(HttpMethod.Patch, new Uri($"{blob.Uri}{sas}&action=setProperties"), ["x-ms-content-language", "x-ms-properties"]);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var properties = (await blob.GetPropertiesAsync()).Value;
        Assert.Equal((null, "no-cache", 0), (properties.ContentLanguage, properties.CacheControl, properties.Metadata.Count));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, string[] empty, params (string Name, string Value)[] others)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (method == HttpMethod.Put || method == HttpMethod.Patch)
            request.Content = new ByteArrayContent([]);
        foreach (var name in empty)
            Assert.True(request.Headers.TryAddWithoutValidation(name, ""));
        foreach (var (name, value) in others)
            request.Headers.Add(name, value);
        return await storage.Http.SendAsync(request);
    }
}
