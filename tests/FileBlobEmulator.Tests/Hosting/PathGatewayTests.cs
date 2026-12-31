using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Sas;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Queues;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Hosting;

/// <summary>All services under a single host name on one port, told apart by the path, behind a proxy that ends HTTPS.</summary>
public sealed class PathGatewayTests(PathGatewayTests.Server fixture) : IClassFixture<PathGatewayTests.Server>
{
    private const string Host = "https://" + GatewayServer.Domain;
    private const string Page = Host + "/_ui";
    private readonly GatewayServer _server = fixture.Gateway;

    /// <summary>What the web page shows, for every client that keeps the path of an address.</summary>
    private const string ConnectionString =
        $"DefaultEndpointsProtocol=https;AccountName={TestAccount.Name};AccountKey={TestAccount.Key};BlobEndpoint={Host};QueueEndpoint={Host}/_queue;TableEndpoint={Host}/_table;";

    /// <summary>For clients that lose the path: the name of the account says which service is meant.</summary>
    private static string ConnectionStringOf(string service) =>
        $"DefaultEndpointsProtocol=https;AccountName={TestAccount.Name}-{service.ToLowerInvariant()};AccountKey={TestAccount.Key};{service}Endpoint={Host};";

    private BlobServiceClient Blobs => new(ConnectionString, _server.Options(new BlobClientOptions()));
    private ShareServiceClient Shares => new(ConnectionStringOf("File"), _server.Options(new ShareClientOptions()));

    private static DateTimeOffset InAnHour => DateTimeOffset.UtcNow.AddHours(1);

    [Fact]
    public async Task Blobs_are_at_the_root()
    {
        var container = (await Blobs.CreateBlobContainerAsync("path-blobs")).Value;
        var blob = container.GetBlobClient("a b/ü%.txt");
        await blob.UploadAsync(BinaryData.FromString("hello"), new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["MyKey"] = "1" } });
        Assert.Equal("a b/ü%.txt", Assert.Single(await container.GetBlobsAsync().ToListAsync()).Name);
        Assert.Equal("MyKey", Assert.Single((await blob.GetPropertiesAsync()).Value.Metadata).Key);

        var link = blob.GenerateSasUri(new BlobSasBuilder(BlobSasPermissions.Read, InAnHour) { Protocol = SasProtocol.Https });
        Assert.Equal((200, "hello"), await _server.GetAsync(link.AbsoluteUri));
        Assert.Equal(403, (await _server.GetAsync(blob.Uri.AbsoluteUri)).Status);

        var copy = container.GetBlobClient("copy");
        await copy.SyncCopyFromUriAsync(blob.Uri);
        Assert.Equal("hello", (await copy.DownloadContentAsync()).Value.Content.ToString());
        var answers = await new BlobBatchClient(Blobs).DeleteBlobsAsync([blob.Uri, copy.Uri]);
        Assert.All(answers, answer => Assert.Equal(202, answer.Status));
    }

    [Fact]
    public async Task Data_Lake_is_at_the_root_too()
    {
        var service = new DataLakeServiceClient(new Uri(Host), new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key),
            _server.Options(new DataLakeClientOptions()));
        var files = (await service.CreateFileSystemAsync("path-lake")).Value;
        var directory = (await files.CreateDirectoryAsync("old")).Value;
        await directory.GetFileClient("x").UploadAsync(BinaryData.FromString("lake").ToStream());
        await directory.RenameAsync("new");
        Assert.Equal("lake", (await Blobs.GetBlobContainerClient("path-lake").GetBlobClient("new/x").DownloadContentAsync()).Value.Content.ToString());
    }

    [Theory]
    [InlineData(ConnectionString)]
    [InlineData(null)]
    public async Task Tables_work_with_the_path_and_with_the_name_of_the_account(string? connection)
    {
        connection ??= ConnectionStringOf("Table");
        var service = new TableServiceClient(connection, _server.Options(new TableClientOptions()));
        var name = "T" + Guid.NewGuid().ToString("N");
        var table = service.GetTableClient(name);
        await table.CreateAsync();
        await table.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "1") { ["Total"] = 1 }),
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "2") { ["Total"] = 2 })
        ]);
        await table.UpsertEntityAsync(new TableEntity("p", "3") { ["Total"] = 0 });
        Assert.Equal("2", Assert.Single(await table.QueryAsync<TableEntity>("Total gt 1").ToListAsync()).RowKey);
        Assert.NotNull((await service.GetPropertiesAsync()).Value);

        // Not from the address of the token, where the SDK takes the prefix for the name of the table.
        var token = new AzureSasCredential(table.GenerateSasUri(TableSasPermissions.Read, InAnHour).Query);
        foreach (var address in new[] { Host, Host + "/_table" })
        {
            var reader = new TableServiceClient(new Uri(address), token, _server.Options(new TableClientOptions())).GetTableClient(name);
            Assert.Equal(3, (await reader.QueryAsync<TableEntity>().ToListAsync()).Count);
        }

        await service.DeleteTableAsync(name);
    }

    [Fact]
    public async Task Queues_work_with_the_path_and_with_the_name_of_the_account()
    {
        var byPath = new QueueServiceClient(ConnectionString, _server.Options(new QueueClientOptions())).GetQueueClient("path-queue");
        await byPath.CreateAsync();
        await byPath.SendMessageAsync("hello");
        var byName = new QueueClient(ConnectionStringOf("Queue"), "path-queue", _server.Options(new QueueClientOptions()));
        Assert.Equal("hello", (await byName.PeekMessageAsync()).Value.Body.ToString());

        var reader = new QueueClient(byName.GenerateSasUri(QueueSasPermissions.Read, InAnHour), _server.Options(new QueueClientOptions()));
        Assert.Equal("hello", (await reader.PeekMessageAsync()).Value.Body.ToString());

        // With a path, the SDK takes the prefix for the name of the queue and signs for that. Nothing may open with it.
        Assert.Equal("_queue", byPath.Name);
        var token = byPath.GenerateSasUri(QueueSasPermissions.Read, InAnHour).Query;
        foreach (var path in new[] { "/_queue/path-queue/messages", "/path-queue/messages" })
            Assert.Equal(403, (await _server.GetAsync($"{Host}{path}{token}&peekonly=true")).Status);
    }

    [Fact]
    public async Task File_shares_work_with_the_name_of_the_account()
    {
        var share = (await Shares.CreateShareAsync("path-share")).Value;
        var directory = (await share.CreateDirectoryAsync("d")).Value;
        var file = directory.GetFileClient("f");
        await using (var content = BinaryData.FromString("shared").ToStream())
        {
            await file.CreateAsync(content.Length);
            await file.UploadAsync(content);
        }

        // Addresses of the same service in a header.
        var renamed = (await file.RenameAsync("d/g")).Value;
        var copy = directory.GetFileClient("copy");
        await copy.StartCopyAsync(renamed.Uri);
        var link = new ShareFileClient(copy.GenerateSasUri(ShareFileSasPermissions.Read, InAnHour), _server.Options(new ShareClientOptions()));
        Assert.Equal("shared", await ReadAsync(link));

        // And of another one. The token says that the source is a blob.
        var container = (await Blobs.CreateBlobContainerAsync("path-source")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("across"));
        await copy.StartCopyAsync(container.GetBlobClient("x").GenerateSasUri(BlobSasPermissions.Read, InAnHour));
        Assert.Equal("across", await ReadAsync(copy));

        var foreign = new UriBuilder(renamed.Uri) { Host = "elsewhere.test" }.Uri;
        await Expect.ErrorAsync(400, "CannotVerifyCopySource", () => copy.StartCopyAsync(foreign));
    }

    [Fact]
    public async Task The_old_SDK_for_file_shares_works_with_the_name_of_the_account()
    {
        // It cannot go through the proxy of the tests. The name in the address does not matter to the gateway.
        var client = new Microsoft.Azure.Storage.File.CloudFileClient(new Uri($"http://localhost:{_server.Process.GatewayPort}"),
            new Microsoft.Azure.Storage.Auth.StorageCredentials(TestAccount.Name + "-file", TestAccount.Key));
        var share = client.GetShareReference("path-old");
        await share.CreateAsync();
        var directory = share.GetRootDirectoryReference().GetDirectoryReference("d");
        await directory.CreateAsync();
        await directory.GetFileReference("f").UploadTextAsync("old");
        Assert.Equal("old", await directory.GetFileReference("f").DownloadTextAsync());
        await Shares.GetShareClient("path-old").GetDirectoryClient("d").GetFileClient("f").DeleteAsync();
        await share.DeleteAsync();
    }

    /// <summary>The old SDKs name themselves alike for every service, and a file has the same address as a blob here.</summary>
    [Fact]
    public async Task A_client_that_does_not_tell_its_service_changes_nothing()
    {
        var container = Blobs.GetBlobContainerClient("path-unclear");
        await container.CreateAsync();
        await container.GetBlobClient("d/f").UploadAsync(BinaryData.FromString("blob"));

        foreach (var service in (string[])["", "-queue", "-table"])
        {
            var error = await Assert.ThrowsAsync<Microsoft.Azure.Storage.StorageException>(() => OldFile(service).DeleteAsync());
            Assert.InRange(error.RequestInformation.HttpStatusCode, 400, 499);
        }

        var unclear = await Assert.ThrowsAsync<Microsoft.Azure.Storage.StorageException>(() => OldFile("").DeleteAsync());
        Assert.Equal("InvalidUri", unclear.RequestInformation.ErrorCode);
        var missing = await Assert.ThrowsAsync<Microsoft.Azure.Storage.StorageException>(() => OldFile("-file").DeleteAsync());
        Assert.Equal(404, missing.RequestInformation.HttpStatusCode);
        Assert.Equal("blob", (await container.GetBlobClient("d/f").DownloadContentAsync()).Value.Content.ToString());

        Microsoft.Azure.Storage.File.CloudFile OldFile(string service)
        {
            var client = new Microsoft.Azure.Storage.File.CloudFileClient(new Uri($"http://localhost:{_server.Process.GatewayPort}"),
                new Microsoft.Azure.Storage.Auth.StorageCredentials(TestAccount.Name + service, TestAccount.Key));
            client.DefaultRequestOptions.RetryPolicy = new Microsoft.Azure.Storage.RetryPolicies.NoRetry();
            return client.GetShareReference("path-unclear").GetRootDirectoryReference().GetDirectoryReference("d").GetFileReference("f");
        }
    }

    [Fact]
    public async Task An_old_client_for_blobs_works_when_it_names_the_service()
    {
        var container = Blobs.GetBlobContainerClient("path-old-blobs");
        await container.CreateAsync();
        await container.GetBlobClient("a").UploadAsync(BinaryData.FromString("blob"));
        var link = container.GetBlobClient("a").GenerateSasUri(Azure.Storage.Sas.BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1));
        using var http = new HttpClient();
        foreach (var (name, status) in ((string, HttpStatusCode)[])[(TestAccount.Name + "-blob", HttpStatusCode.OK), (TestAccount.Name, HttpStatusCode.BadRequest)])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{_server.Process.GatewayPort}/path-old-blobs/a");
            request.Headers.TryAddWithoutValidation("User-Agent", "Azure-Storage/11.2.3 (.NET Core)");
            request.Headers.TryAddWithoutValidation("x-ms-version", "2019-07-07");
            request.Headers.TryAddWithoutValidation("x-ms-date", DateTimeOffset.UtcNow.ToString("R"));
            var text = $"GET\n\n\n\n\n\n\n\n\n\n\n\nx-ms-date:{request.Headers.GetValues("x-ms-date").Single()}\nx-ms-version:2019-07-07\n/{name}/path-old-blobs/a";
            var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Convert.FromBase64String(TestAccount.Key), System.Text.Encoding.UTF8.GetBytes(text)));
            request.Headers.TryAddWithoutValidation("Authorization", $"SharedKey {name}:{signature}");
            using var answer = await http.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(status, answer.StatusCode);
        }

        // A link says by itself that it is for a blob.
        using var read = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{_server.Process.GatewayPort}{link.PathAndQuery}");
        read.Headers.TryAddWithoutValidation("User-Agent", "Azure-Storage/11.2.3 (.NET Core)");
        using var linked = await http.SendAsync(read, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
    }

    [Fact]
    public async Task An_account_token_reaches_its_service_with_and_without_the_path()
    {
        await new QueueServiceClient(ConnectionString, _server.Options(new QueueClientOptions())).CreateQueueAsync("path-token");
        foreach (var name in new[] { TestAccount.Name, TestAccount.Name + "-queue" })
        {
            var token = new AccountSasBuilder(AccountSasPermissions.All, InAnHour, AccountSasServices.Queues, AccountSasResourceTypes.All)
                .ToSasQueryParameters(new StorageSharedKeyCredential(name, TestAccount.Key)).ToString();
            foreach (var prefix in new[] { "/_queue", "" })
            {
                var (status, text) = await _server.GetAsync($"{Host}{prefix}/?comp=list&{token}");
                Assert.True(status == 200 && text.Contains("path-token", StringComparison.Ordinal), $"{name} {prefix}: {text}");
            }

            // The path decides, so the same token is refused by another service.
            Assert.Equal(403, (await _server.GetAsync($"{Host}/_table/Tables?{token}")).Status);
        }
    }

    [Fact]
    public async Task A_client_that_loses_the_path_cannot_touch_blobs_of_the_same_name()
    {
        // There is no path for file shares, because most SDKs would take it for the name of the share.
        const string guessed = ConnectionString + $"FileEndpoint={Host}/_file;";
        var container = (await Blobs.CreateBlobContainerAsync("docs")).Value;
        var blob = container.GetBlobClient("report");
        await blob.UploadAsync(BinaryData.FromString("keep me"));

        var share = new ShareClient(guessed, "docs", _server.Options(new ShareClientOptions()));
        await Expect.ErrorAsync(400, "InvalidUri", () => share.GetRootDirectoryClient().GetFileClient("report").DeleteAsync());
        await Expect.ErrorAsync(400, "InvalidUri", () => share.DeleteAsync());
        var viaService = new ShareServiceClient(guessed, _server.Options(new ShareClientOptions())).GetShareClient("docs");
        var error = await Assert.ThrowsAsync<RequestFailedException>(() => viaService.CreateAsync());
        Assert.Equal((400, "InvalidUri"), (error.Status, error.ErrorCode));
        Assert.Contains($"{TestAccount.Name}-file", error.Message, StringComparison.Ordinal);
        await Expect.ErrorAsync(400, "InvalidUri",
            () => new QueueClient(ConnectionString, "docs", _server.Options(new QueueClientOptions())).DeleteAsync());

        Assert.Equal("keep me", (await blob.DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task The_name_of_a_service_opens_only_that_service()
    {
        // The signature is right, but for tables.
        var wrong = new BlobServiceClient(new Uri(Host + "/_queue"), new StorageSharedKeyCredential(TestAccount.Name + "-table", TestAccount.Key),
            _server.Options(new BlobClientOptions()));
        var error = await Assert.ThrowsAsync<RequestFailedException>(() => wrong.GetBlobContainersAsync().ToListAsync().AsTask());
        Assert.Equal(403, error.Status);

        // On its own port, the service knows only the real name.
        var port = new BlobServiceClient(new Uri($"http://127.0.0.1:{_server.Process.BlobPort}/{TestAccount.Name}"),
            new StorageSharedKeyCredential(TestAccount.Name + "-blob", TestAccount.Key), ClientDefaults.Apply(new BlobClientOptions()));
        error = await Assert.ThrowsAsync<RequestFailedException>(() => port.GetBlobContainersAsync().ToListAsync().AsTask());
        Assert.Equal(403, error.Status);
    }

    [Fact]
    public async Task The_host_name_that_a_proxy_passes_on_does_not_matter()
    {
        using var http = new HttpClient();
        var direct = $"http://127.0.0.1:{_server.Process.GatewayPort}";
        Assert.Equal("ok", await http.GetStringAsync(new Uri(direct + "/_health")));

        var container = (await Blobs.CreateBlobContainerAsync("path-host")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        var link = container.GetBlobClient("x").GenerateSasUri(BlobSasPermissions.Read, InAnHour);
        Assert.Equal("x", await http.GetStringAsync(new Uri(direct + link.PathAndQuery)));

        // "health" is the name of a blob here.
        var root = Blobs.GetBlobContainerClient("$root");
        await root.CreateIfNotExistsAsync(PublicAccessType.Blob);
        await root.GetBlobClient("health").UploadAsync(BinaryData.FromString("a blob"), overwrite: true);
        Assert.Equal((200, "a blob"), await _server.GetAsync(Host + "/health"));
    }

    [Fact]
    public async Task The_web_page_is_below_its_prefix()
    {
        foreach (var address in new[] { Host + "/", Page })
        {
            using var redirect = await _server.Http.GetAsync(new Uri(address));
            Assert.Equal((302, "/_ui/"), ((int)redirect.StatusCode, redirect.Headers.Location?.OriginalString));
        }

        using var answer = await SignInAsync();
        var cookie = Assert.Single(answer.Headers.GetValues("Set-Cookie"));
        Assert.Contains("path=/_ui;", cookie, StringComparison.OrdinalIgnoreCase);
        var session = await answer.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(session.GetProperty("goesByPath").GetBoolean());
        var addresses = session.GetProperty("stores")[0].GetProperty("addresses");
        Assert.Equal((Host, Host + "/_queue", Host + "/_table", Host),
            (addresses.GetProperty("blob").GetString(), addresses.GetProperty("queue").GetString(), addresses.GetProperty("table").GetString(), addresses.GetProperty("file").GetString()));

        var name = cookie.Split(';')[0];
        var list = $"{Page}/api/blob/{TestAccount.Name}?comp=list";
        Assert.Equal(200, (await _server.GetAsync(list, ("Cookie", name), ("Sec-Fetch-Site", "same-origin"))).Status);
        Assert.Equal(403, (await _server.GetAsync(list, ("Cookie", name), ("Sec-Fetch-Site", "cross-site"))).Status);
        // Not at the root, even with the cookie.
        Assert.Equal(403, (await _server.GetAsync($"{Host}/?comp=list", ("Cookie", name), ("Sec-Fetch-Site", "same-origin"))).Status);
    }

    [Fact]
    public async Task Stored_content_does_not_share_the_origin_of_the_web_page()
    {
        var container = (await Blobs.CreateBlobContainerAsync("path-html", PublicAccessType.Blob)).Value;
        foreach (var (name, type, isSandboxed) in new[] { ("page.html", "text/html", true), ("image.svg", "image/svg+xml", true), ("script.js", "text/javascript", true), ("file.pdf", "application/pdf", false) })
        {
            var blob = container.GetBlobClient(name);
            await blob.UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = type } });
            using var answer = await _server.Http.GetAsync(blob.Uri);
            Assert.Equal(200, (int)answer.StatusCode);
            Assert.Equal("nosniff", Assert.Single(answer.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal(isSandboxed, answer.Headers.TryGetValues("Content-Security-Policy", out var policy) && string.Equals(policy.Single(), "sandbox", StringComparison.Ordinal));
        }

        using var page = await _server.Http.GetAsync(new Uri(Page + "/"));
        var rules = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains($"script-src {Page}/assets/;", rules, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GATEWAY_ROUTING", "path", null)]
    [InlineData("GATEWAY_ROUTING", "header", Host)]
    public async Task A_wrong_setting_stops_the_start(string name, string value, string? url)
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings[name] = value;
        if (url is not null)
            server.Settings["GATEWAY_URL"] = url;
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains(name, server.Output, StringComparison.Ordinal);
    }

    private static async Task<string> ReadAsync(ShareFileClient file)
    {
        using var reader = new StreamReader((await file.DownloadAsync()).Value.Content);
        return await reader.ReadToEndAsync();
    }

    private async Task<HttpResponseMessage> SignInAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Page + "/api/session"));
        request.Content = JsonContent.Create(new { key = TestAccount.Key });
        request.Headers.Add("Origin", Host);
        return await _server.Http.SendAsync(request);
    }

    public sealed class Server : IAsyncLifetime
    {
        public GatewayServer Gateway { get; private set; } = null!;
        public async ValueTask InitializeAsync() => Gateway = await GatewayServer.StartAsync(("GATEWAY_ROUTING", "path"));
        public ValueTask DisposeAsync() => Gateway.DisposeAsync();
    }
}
