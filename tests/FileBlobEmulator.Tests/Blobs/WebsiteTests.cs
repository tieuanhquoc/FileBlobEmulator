using System.Net;
using System.Net.Http.Headers;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

/// <summary>The static website, read by a visitor without any credentials.</summary>
public sealed class WebsiteTests : IAsyncLifetime
{
    private readonly HttpClient _visitor = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private EmulatorProcess _server = null!;
    private BlobServiceClient _service = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("TEST_ENDPOINTS") is { Length: > 0 }, "Needs its own server.");
        _server = await EmulatorProcess.StartAsync();
        Connect();
    }

    public async ValueTask DisposeAsync()
    {
        _visitor.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task Files_are_served_with_the_index_of_each_directory_and_a_page_for_the_missing()
    {
        await TurnOnAsync(new BlobStaticWebsite { IndexDocument = "index.html", ErrorDocument404Path = "errors/404.html" });
        await UploadAsync(("index.html", "home"), ("docs/index.html", "docs"), ("errors/404.html", "lost"), ("a b/ü%.txt", "odd"), ("Case.txt", "case"));

        Assert.Equal((200, "home"), await GetAsync("/"));
        Assert.Equal((200, "home"), await GetAsync("/?any=thing&comp=list"));
        Assert.Equal((200, "docs"), await GetAsync("/docs/"));
        Assert.Equal((200, "docs"), await GetAsync("/docs/index.html"));
        Assert.Equal((200, "odd"), await GetAsync("/a%20b/%C3%BC%25.txt"));
        Assert.Equal((404, "lost"), await GetAsync("/docs"));
        Assert.Equal((404, "lost"), await GetAsync("/case.txt"));
        Assert.Equal((404, "lost"), await GetAsync("/missing/"));

        using var response = await _visitor.GetAsync(Address("/"));
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_default_document_answers_for_every_path_without_a_file()
    {
        await TurnOnAsync(new BlobStaticWebsite { DefaultIndexDocumentPath = "app/index.html", ErrorDocument404Path = "404.html" });
        await UploadAsync(("app/index.html", "app"), ("404.html", "lost"), ("style.css", "css"));
        Assert.Equal((200, "app"), await GetAsync("/"));
        Assert.Equal((200, "app"), await GetAsync("/orders/12"));
        Assert.Equal((200, "css"), await GetAsync("/style.css"));

        await _service.GetBlobContainerClient("$web").DeleteBlobAsync("app/index.html");
        Assert.Equal((404, "lost"), await GetAsync("/orders/12"));
    }

    [Fact]
    public async Task Conditions_ranges_and_methods_work_as_a_browser_expects()
    {
        await TurnOnAsync(new BlobStaticWebsite { IndexDocument = "index.html", ErrorDocument404Path = "404.html" });
        await UploadAsync(("index.html", "0123456789"), ("404.html", "lost"));
        using var full = await _visitor.GetAsync(Address("/"));
        var etag = full.Headers.ETag!;

        using var unchanged = await SendAsync(HttpMethod.Get, "/", request => request.Headers.IfNoneMatch.Add(etag));
        Assert.Equal((HttpStatusCode.NotModified, ""), (unchanged.StatusCode, await unchanged.Content.ReadAsStringAsync()));
        using var part = await SendAsync(HttpMethod.Get, "/", request => request.Headers.Range = new RangeHeaderValue(2, 4));
        Assert.Equal((HttpStatusCode.PartialContent, "234"), (part.StatusCode, await part.Content.ReadAsStringAsync()));
        using var tooFar = await SendAsync(HttpMethod.Get, "/", request => request.Headers.Range = new RangeHeaderValue(99, null));
        Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, "bytes */10"), (tooFar.StatusCode, tooFar.Content.Headers.ContentRange?.ToString()));

        // The storage protocol does not know the last bytes of a file. The whole file is a correct answer.
        using var suffix = await SendAsync(HttpMethod.Get, "/", request => request.Headers.Range = new RangeHeaderValue(null, 3));
        Assert.Equal((HttpStatusCode.OK, "0123456789"), (suffix.StatusCode, await suffix.Content.ReadAsStringAsync()));
        // What was asked about the missing page says nothing about the page that is sent instead.
        using var missing = await SendAsync(HttpMethod.Get, "/missing", request =>
        {
            request.Headers.Range = new RangeHeaderValue(99, null);
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        });
        Assert.Equal((HttpStatusCode.NotFound, "lost"), (missing.StatusCode, await missing.Content.ReadAsStringAsync()));

        using var head = await SendAsync(HttpMethod.Head, "/");
        Assert.Equal((HttpStatusCode.OK, 10L), (head.StatusCode, head.Content.Headers.ContentLength));
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Post, HttpMethod.Delete, HttpMethod.Options })
        {
            using var refused = await SendAsync(method, "/index.html");
            Assert.Equal((HttpStatusCode.MethodNotAllowed, "GET, HEAD"), (refused.StatusCode, string.Join(", ", refused.Content.Headers.Allow)));
        }
    }

    [Fact]
    public async Task Visitors_see_the_files_and_nothing_else()
    {
        await TurnOnAsync(new BlobStaticWebsite { IndexDocument = "index.html" });
        var web = _service.GetBlobContainerClient("$web");
        await web.GetBlobClient("index.html").UploadAsync(BinaryData.FromString("home"),
            new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["owner"] = "someone" } });
        var other = (await _service.CreateBlobContainerAsync("private")).Value;
        await other.GetBlobClient("secret.txt").UploadAsync(BinaryData.FromString("secret"));

        // Turning the website on created the container, and it stays private on the port of the Blob service.
        Assert.Equal(PublicAccessType.None, (await web.GetPropertiesAsync()).Value.PublicAccess);
        using var direct = await _visitor.GetAsync(new Uri($"{web.Uri}/index.html"));
        Assert.False(direct.IsSuccessStatusCode);

        using var home = await _visitor.GetAsync(Address("/"));
        Assert.DoesNotContain(home.Headers, header => header.Key.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase));
        foreach (var path in new[] { "/private/secret.txt", $"/{TestAccount.Name}/private/secret.txt", "/../private/secret.txt", "/%2e%2e/private/secret.txt", "/..%2Fprivate%2Fsecret.txt" })
            Assert.Equal(404, (await GetAsync(path)).Status);
        // A header of the storage protocol has no meaning here.
        using var range = await SendAsync(HttpMethod.Get, "/", request => request.Headers.Add("x-ms-range", "bytes=0-0"));
        Assert.Equal("home", await range.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_setting_is_kept_and_can_be_turned_off()
    {
        Assert.Equal(404, (await GetAsync("/")).Status);
        await TurnOnAsync(new BlobStaticWebsite { IndexDocument = "index.html" });
        await UploadAsync(("index.html", "home"));
        await _server.StopAsync();
        await _server.StartAgainAsync();
        Assert.Equal((200, "home"), await GetAsync("/"));

        // Both ways to answer for a directory at once would contradict each other.
        await Expect.ErrorAsync(400, "InvalidXmlDocument", () =>
            TurnOnAsync(new BlobStaticWebsite { IndexDocument = "index.html", DefaultIndexDocumentPath = "index.html" }));

        await SetAsync(new BlobStaticWebsite { Enabled = false });
        Assert.Equal(404, (await GetAsync("/index.html")).Status);
        Assert.Equal("home", (await _service.GetBlobContainerClient("$web").GetBlobClient("index.html").DownloadContentAsync()).Value.Content.ToString());

        await _server.StopAsync();
        _server.Settings["WEB_PORT"] = "off";
        await _server.StartAgainAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => GetAsync("/"));
    }

    private void Connect() => _service = new BlobServiceClient(new Uri($"http://127.0.0.1:{_server.BlobPort}/{TestAccount.Name}"),
        new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key), StorageFixture.BlobOptions());

    private async Task TurnOnAsync(BlobStaticWebsite website)
    {
        website.Enabled = true;
        await SetAsync(website);
    }

    private async Task SetAsync(BlobStaticWebsite website)
    {
        BlobServiceProperties properties = await _service.GetPropertiesAsync();
        properties.StaticWebsite = website;
        await _service.SetPropertiesAsync(properties);
    }

    private async Task UploadAsync(params (string Name, string Text)[] files)
    {
        foreach (var (name, text) in files)
        {
            await _service.GetBlobContainerClient("$web").GetBlobClient(name).UploadAsync(
                BinaryData.FromString(text), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "text/html" } });
        }
    }

    private Uri Address(string path) =>
        new($"http://127.0.0.1:{_server.WebPort}{path}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

    private async Task<(int Status, string Text)> GetAsync(string path)
    {
        using var response = await _visitor.GetAsync(Address(path));
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Action<HttpRequestMessage>? change = null)
    {
        using var request = new HttpRequestMessage(method, Address(path));
        change?.Invoke(request);
        return await _visitor.SendAsync(request);
    }
}
