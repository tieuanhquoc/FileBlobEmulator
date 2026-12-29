using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Ui;

/// <summary>The port of the web page: who gets in, and what a page from elsewhere can do with the session of a visitor.</summary>
public sealed class UiPortTests(UiPortTests.Server fixture) : IClassFixture<UiPortTests.Server>
{
    private const string Account = TestAccount.Name;
    private readonly EmulatorProcess _server = fixture.Process;

    [Fact]
    public async Task Only_the_account_key_signs_in_and_signing_out_ends_the_session()
    {
        using var browser = new Browser(_server);
        Assert.Equal(HttpStatusCode.Unauthorized, await browser.StatusAsync(HttpMethod.Get, $"/api/blob/{Account}?comp=list"));
        Assert.Equal("{\"signedIn\":false}", await browser.Http.GetStringAsync(new Uri("/api/session", UriKind.Relative)));

        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInAsync(Convert.ToBase64String(new byte[64])));
        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInAsync("not base64"));
        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInAsync(""));
        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInAsync(TestAccount.Key, "someoneelse"));
        Assert.Equal(HttpStatusCode.Unauthorized, await browser.StatusAsync(HttpMethod.Get, $"/api/blob/{Account}?comp=list"));

        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(TestAccount.Key, Account));
        var session = await browser.Http.GetFromJsonAsync<JsonElement>(new Uri("/api/session", UriKind.Relative));
        Assert.Equal(Account, session.GetProperty("account").GetString());
        Assert.DoesNotContain(TestAccount.Key, session.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Get, $"/api/blob/{Account}?comp=list"));

        // The old cookie must be worthless, not only forgotten by the browser.
        var cookie = browser.Cookie;
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Delete, "/api/session"));
        using var thief = new Browser(_server);
        Assert.Equal(HttpStatusCode.Unauthorized, await thief.StatusAsync(HttpMethod.Get, $"/api/blob/{Account}?comp=list", ("Cookie", cookie)));
    }

    [Fact]
    public async Task The_session_cookie_is_out_of_reach_for_scripts_and_other_sites()
    {
        using var browser = new Browser(_server);
        using var response = await browser.SendAsync(HttpMethod.Post, "/api/session", JsonContent.Create(new { key = TestAccount.Key }));
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith($"storage-ui-{_server.UiPort}=", cookie, StringComparison.Ordinal);
    }

    /// <summary>With HTTP/2 a browser would send the names of metadata in lower case, and they would be stored like that.</summary>
    [Fact]
    public async Task No_port_agrees_to_http_2_over_https()
    {
        await using var server = await EmulatorProcess.StartAsync(https: true);
        using var handler = server.CreateHandler();
        using var http = new HttpClient(handler);
        http.DefaultRequestVersion = HttpVersion.Version20;
        http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        foreach (var port in new[] { server.BlobPort, server.QueuePort, server.TablePort, server.UiPort })
        {
            using var response = await http.GetAsync(new Uri($"https://127.0.0.1:{port}/health"));
            Assert.Equal(HttpVersion.Version11, response.Version);
        }
    }

    /// <summary>For a browser every port of localhost is the same site, so it adds the cookie to all of these.</summary>
    [Theory]
    [InlineData("PUT", "blob", "Sec-Fetch-Site", "same-site")]
    [InlineData("PUT", "blob", "Sec-Fetch-Site", "cross-site")]
    [InlineData("PUT", "blob", "Sec-Fetch-Site", "none")]
    [InlineData("PUT", "blob", "Origin", "http://127.0.0.1:1")]
    [InlineData("PUT", "blob", "Origin", "null")]
    [InlineData("PUT", "blob", "X-Other", "neither header is there")]
    [InlineData("GET", "blob", "Sec-Fetch-Site", "same-site")]
    [InlineData("GET", "blob", "Origin", "https://example.com")]
    [InlineData("GET", "queue", "Sec-Fetch-Site", "none")]
    [InlineData("GET", "queue", "X-Other", "neither header is there")]
    [InlineData("OPTIONS", "blob", "Origin", "https://example.com")]
    [InlineData("PUT", "file", "Sec-Fetch-Site", "same-site")]
    [InlineData("PUT", "file", "X-Other", "neither header is there")]
    [InlineData("GET", "file", "Origin", "https://example.com")]
    public async Task Requests_of_other_pages_are_refused(string method, string service, string header, string value)
    {
        using var browser = await Browser.SignedInAsync(_server);
        using var response = await browser.SendAsync(new HttpMethod(method), $"/api/{service}/{Account}/victim?restype={(service == "file" ? "share" : "container")}", null, (header, value));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(await _server.Blobs().GetBlobContainerClient("victim").ExistsAsync());
        Assert.False(await _server.Shares().GetShareClient("victim").ExistsAsync());
    }

    [Fact]
    public async Task Rules_for_other_sites_on_the_storage_ports_do_not_open_this_one()
    {
        await _server.Blobs().SetPropertiesAsync(new BlobServiceProperties
        {
            Cors = [new BlobCorsRule { AllowedOrigins = "*", AllowedMethods = "GET,PUT", AllowedHeaders = "*", ExposedHeaders = "*", MaxAgeInSeconds = 60 }]
        });
        using var browser = await Browser.SignedInAsync(_server);
        var own = new Uri($"http://127.0.0.1:{_server.UiPort}").GetLeftPart(UriPartial.Authority);
        foreach (var method in new[] { HttpMethod.Options, HttpMethod.Get })
        {
            using var response = await browser.SendAsync(method, $"/api/blob/{Account}?comp=list", null, ("Origin", own), ("Access-Control-Request-Method", "PUT"));
            Assert.DoesNotContain(response.Headers, header => header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("plain.txt")]
    [InlineData("folder/sub folder/a.txt")]
    [InlineData("100% #1 ?x=y&z+w.txt")]
    [InlineData("thư mục/hóa đơn tháng 12.txt")]
    [InlineData("a%2Fb.txt")]
    public async Task Blobs_are_the_same_on_both_ports(string name)
    {
        using var browser = await Browser.SignedInAsync(_server);
        var direct = _server.Blobs().GetBlobContainerClient("both-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Created, await browser.StatusAsync(HttpMethod.Put, $"/api/blob/{Account}/{direct.Name}?restype=container",
            ("Sec-Fetch-Site", "same-origin"), ("x-ms-blob-public-access", "blob")));
        var path = $"/api/blob/{Account}/{direct.Name}/{string.Join('/', name.Split('/').Select(Uri.EscapeDataString))}";
        using (var upload = await browser.SendAsync(HttpMethod.Put, path, new StringContent("content of " + name),
                   ("Sec-Fetch-Site", "same-origin"), ("x-ms-blob-type", "BlockBlob")))
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        Assert.Equal(name, Assert.Single(direct.GetBlobs().Select(blob => blob.Name)));
        Assert.Equal("content of " + name, (await direct.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal("content of " + name, await browser.Http.GetStringAsync(new Uri(path, UriKind.Relative)));
        Assert.Equal(PublicAccessType.Blob, (await direct.GetAccessPolicyAsync()).Value.BlobPublicAccess);
    }

    /// <summary>Links and pictures of the page cannot say that the dots at the end of a name count, so the port does.</summary>
    [Theory]
    [InlineData("plain.txt")]
    [InlineData("100% #1 x=y&z+w.txt")]
    [InlineData("hóa đơn tháng 12.txt")]
    [InlineData("a%2Fb.txt")]
    [InlineData("with dots...")]
    public async Task Files_are_the_same_on_both_ports(string name)
    {
        using var browser = await Browser.SignedInAsync(_server);
        var share = _server.Shares().GetShareClient("both-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Created, await browser.StatusAsync(HttpMethod.Put, $"/api/file/{Account}/{share.Name}?restype=share"));
        Assert.Equal(HttpStatusCode.Created, await browser.StatusAsync(HttpMethod.Put, $"/api/file/{Account}/{share.Name}/docs?restype=directory"));
        string PathOf(string file) => $"/api/file/{Account}/{share.Name}/docs/{Uri.EscapeDataString(file)}";
        var content = "content of " + name;
        using (var upload = await browser.SendAsync(HttpMethod.Put, PathOf(name), new StringContent(content), ("x-ms-version", "2022-11-02"),
                   ("x-ms-type", "file"), ("x-ms-content-length", System.Text.Encoding.UTF8.GetByteCount(content).ToString(System.Globalization.CultureInfo.InvariantCulture))))
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        var folder = share.GetDirectoryClient("docs");
        Assert.Equal(name, Assert.Single(await folder.GetFilesAndDirectoriesAsync().ToListAsync()).Name);
        Assert.Equal(content, await ReadAsync(folder.GetFileClient(name)));
        Assert.Equal(content, await browser.Http.GetStringAsync(new Uri(PathOf(name), UriKind.Relative)));

        // The port gives every request the name localhost, so that is where the page says the source is.
        var source = $"http://localhost:{_server.UiPort}/{Account}/{share.Name}/docs/{Uri.EscapeDataString(name)}";
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Put, PathOf("new " + name) + "?comp=rename",
            ("x-ms-version", "2022-11-02"), ("x-ms-file-rename-source", source)));
        Assert.Equal("new " + name, Assert.Single(await folder.GetFilesAndDirectoriesAsync().ToListAsync()).Name);
        Assert.Equal(content, await ReadAsync(folder.GetFileClient("new " + name)));
    }

    [Fact]
    public async Task Queues_and_tables_work_through_this_port()
    {
        using var browser = await Browser.SignedInAsync(_server);
        var queue = new QueueServiceClient(browser.Endpoint("queue"), browser.Options(new QueueClientOptions())).GetQueueClient("ui-queue");
        await queue.CreateAsync();
        await queue.SendMessageAsync("hello");
        Assert.Equal("hello", (await queue.PeekMessageAsync()).Value.Body.ToString());

        var table = new TableServiceClient(_server.ConnectionString, ClientDefaults.Apply(new TableClientOptions())).GetTableClient("UiTable");
        await table.CreateAsync();
        const string entity = """{"PartitionKey":"p","RowKey":"r","Total":12.0,"Big":"9223372036854775807","Big@odata.type":"Edm.Int64"}""";
        using (var added = await browser.SendAsync(HttpMethod.Post, $"/api/table/{Account}/UiTable", new StringContent(entity, null, "application/json")))
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var stored = (await table.GetEntityAsync<TableEntity>("p", "r")).Value;
        Assert.Equal(12.0, Assert.IsType<double>(stored["Total"]));
        Assert.Equal(long.MaxValue, stored["Big"]);
    }

    [Fact]
    public async Task A_key_for_delegation_still_needs_a_token()
    {
        using var browser = await Browser.SignedInAsync(_server);
        using var response = await browser.SendAsync(HttpMethod.Post, $"/api/blob/{Account}?restype=service&comp=userdelegationkey",
            new StringContent("<KeyInfo><Start>2026-01-01T00:00:00Z</Start><Expiry>2026-01-02T00:00:00Z</Expiry></KeyInfo>"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_stored_page_cannot_act_for_the_visitor()
    {
        using var browser = await Browser.SignedInAsync(_server);
        var container = (await _server.Blobs().CreateBlobContainerAsync("pages-" + Guid.NewGuid().ToString("N"))).Value;
        var headers = new BlobHttpHeaders { ContentType = "text/html", ContentDisposition = "inline; filename=\"report 1.html\"" };
        await container.GetBlobClient("a.html").UploadAsync(BinaryData.FromString("<script>1</script>"), new BlobUploadOptions { HttpHeaders = headers });

        using var opened = await browser.SendAsync(HttpMethod.Get, $"/api/blob/{Account}/{container.Name}/a.html", null,
            ("Sec-Fetch-Site", "none"), ("Sec-Fetch-Mode", "navigate"));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.StartsWith("sandbox;", Assert.Single(opened.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(opened.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("attachment; filename=\"report 1.html\"", Assert.Single(opened.Content.Headers.GetValues("Content-Disposition")));

        // The page itself has to see what is really stored.
        using var read = await browser.SendAsync(HttpMethod.Head, $"/api/blob/{Account}/{container.Name}/a.html");
        Assert.Equal(headers.ContentDisposition, Assert.Single(read.Content.Headers.GetValues("Content-Disposition")));
    }

    [Fact]
    public async Task A_page_in_a_file_share_cannot_act_for_the_visitor_either()
    {
        using var browser = await Browser.SignedInAsync(_server);
        var share = (await _server.Shares().CreateShareAsync("pages-" + Guid.NewGuid().ToString("N"))).Value;
        var content = "<script>1</script>"u8.ToArray();
        var file = share.GetRootDirectoryClient().GetFileClient("a.html");
        await file.CreateAsync(content.Length, new ShareFileCreateOptions { HttpHeaders = new ShareFileHttpHeaders { ContentType = "text/html" } });
        await file.UploadAsync(new MemoryStream(content));

        using var opened = await browser.SendAsync(HttpMethod.Get, $"/api/file/{Account}/{share.Name}/a.html", null,
            ("Sec-Fetch-Site", "none"), ("Sec-Fetch-Mode", "navigate"));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.StartsWith("sandbox;", Assert.Single(opened.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(opened.Headers.GetValues("X-Content-Type-Options")));
        Assert.StartsWith("attachment", Assert.Single(opened.Content.Headers.GetValues("Content-Disposition")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tháng 12/a b+c%.txt")]
    [InlineData(null)]
    public async Task A_link_gives_what_was_chosen_and_nothing_else(string? blob)
    {
        using var browser = await Browser.SignedInAsync(_server);
        var container = (await _server.Blobs().CreateBlobContainerAsync("links-" + Guid.NewGuid().ToString("N"))).Value;
        const string name = "tháng 12/a b+c%.txt";
        await container.GetBlobClient(name).UploadAsync(BinaryData.FromString("shared"));

        using var response = await browser.SendAsync(HttpMethod.Post, "/api/sas",
            JsonContent.Create(new { container = container.Name, blob, permissions = blob is null ? "lr" : "r", hours = 1 }));
        var link = await response.Content.ReadFromJsonAsync<JsonElement>();
        var url = new Uri($"http://127.0.0.1:{_server.BlobPort}{link.GetProperty("path").GetString()}?{link.GetProperty("query").GetString()}");

        var shared = blob is null
            ? new BlobContainerClient(url, StorageFixture.BlobOptions()).GetBlobClient(name)
            : new BlobClient(url, StorageFixture.BlobOptions());
        Assert.Equal("shared", (await shared.DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(403, (await Assert.ThrowsAsync<Azure.RequestFailedException>(() => shared.DeleteAsync())).Status);
    }

    [Theory]
    [InlineData("c", "r", 0)]
    [InlineData("c", "r", 100_000)]
    [InlineData("c", "", 1)]
    [InlineData("c", "rx", 1)]
    [InlineData("c", "l", 1)]
    [InlineData("", "r", 1)]
    public async Task A_link_that_makes_no_sense_is_refused(string container, string permissions, int hours)
    {
        using var browser = await Browser.SignedInAsync(_server);
        using var response = await browser.SendAsync(HttpMethod.Post, "/api/sas", JsonContent.Create(new { container, blob = "b", permissions, hours }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_page_loads_nothing_from_elsewhere()
    {
        using var browser = new Browser(_server);
        using var response = await browser.SendAsync(HttpMethod.Get, "/containers/any");
        var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("script-src 'self';", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_can_be_turned_off()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.UiSetting = "off";
        await server.StartAgainAsync();
        using var browser = new Browser(server);
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.StatusAsync(HttpMethod.Get, "/"));
    }

    [Fact]
    public async Task A_port_that_is_taken_by_a_service_is_reported()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.UiSetting = server.QueuePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains("UI_PORT", server.Output, StringComparison.Ordinal);
    }

    private static async Task<string> ReadAsync(ShareFileClient file)
    {
        ShareFileDownloadInfo download = await file.DownloadAsync();
        using var reader = new StreamReader(download.Content);
        return await reader.ReadToEndAsync();
    }

    public sealed class Server : IAsyncLifetime
    {
        public EmulatorProcess Process { get; private set; } = null!;
        public async ValueTask InitializeAsync() => Process = await EmulatorProcess.StartAsync();
        public ValueTask DisposeAsync() => Process.DisposeAsync();
    }

    /// <summary>Keeps cookies like a browser. Requests say that they come from the page itself, unless a test says otherwise.</summary>
}

file static class ServerClients
{
    public static BlobServiceClient Blobs(this EmulatorProcess server) => new(server.ConnectionString, StorageFixture.BlobOptions());

    public static ShareServiceClient Shares(this EmulatorProcess server) => new(server.ConnectionString,
        ClientDefaults.Apply(new ShareClientOptions { AllowTrailingDot = true, AllowSourceTrailingDot = true }));
}
