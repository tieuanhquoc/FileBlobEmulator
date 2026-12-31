using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Hosting;

/// <summary>All services on one port, told apart by the host name, behind a proxy that ends HTTPS.</summary>
public sealed class GatewayTests(GatewayTests.Server fixture) : IClassFixture<GatewayTests.Server>
{
    private const string Domain = GatewayServer.Domain;
    private const string Suffix = GatewayServer.Suffix;
    private const string BlobHost = $"https://{TestAccount.Name}.blob.{Suffix}";
    private const string FileHost = $"https://{TestAccount.Name}.file.{Suffix}";
    private const string PageHost = $"https://{Domain}";
    private readonly GatewayServer _server = fixture.Gateway;

    private BlobServiceClient Blobs => new(_server.ConnectionString, _server.Options(new BlobClientOptions()));
    private ShareServiceClient Shares => new(_server.ConnectionString, _server.Options(new ShareClientOptions()));

    [Fact]
    public async Task Blobs_work_with_the_short_connection_string()
    {
        var container = (await Blobs.CreateBlobContainerAsync("gate-blobs")).Value;
        var blob = container.GetBlobClient("a b/ü%.txt");
        await blob.UploadAsync(BinaryData.FromString("hello"), new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["MyKey"] = "1" } });

        // SDKs read these from the address, and that goes wrong when the services are told apart by the path.
        var same = new BlobClient(blob.Uri);
        Assert.Equal((TestAccount.Name, "gate-blobs", "a b/ü%.txt"), (same.AccountName, same.BlobContainerName, same.Name));
        Assert.Equal("a b/ü%.txt", Assert.Single(await container.GetBlobsAsync().ToListAsync()).Name);
        Assert.Equal("MyKey", Assert.Single((await blob.GetPropertiesAsync()).Value.Metadata).Key);

        // The token is only good over HTTPS, which ends at the proxy.
        var link = blob.GenerateSasUri(new BlobSasBuilder(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)) { Protocol = SasProtocol.Https });
        Assert.Equal((200, "hello"), await _server.GetAsync(link.AbsoluteUri));
        Assert.Equal((200, "hello"), await _server.GetAsync(link.AbsoluteUri, ("X-Forwarded-Proto", "https")));
        Assert.Equal(403, (await _server.GetAsync(link.AbsoluteUri, ("X-Forwarded-Proto", "http"))).Status);

        var copy = container.GetBlobClient("copy");
        await copy.SyncCopyFromUriAsync(blob.Uri);
        Assert.Equal("hello", (await copy.DownloadContentAsync()).Value.Content.ToString());
        var answers = await new BlobBatchClient(Blobs).DeleteBlobsAsync([blob.Uri, copy.Uri]);
        Assert.All(answers, answer => Assert.Equal(202, answer.Status));
    }

    [Fact]
    public async Task Data_Lake_has_a_name_of_its_own_for_the_same_data()
    {
        const string host = $"https://{TestAccount.Name}.dfs.{Suffix}";
        var service = new DataLakeServiceClient(new Uri(host), new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key),
            _server.Options(new DataLakeClientOptions()));
        var files = (await service.CreateFileSystemAsync("gate-lake")).Value;
        var directory = (await files.CreateDirectoryAsync("old")).Value;
        await directory.GetFileClient("x").UploadAsync(BinaryData.FromString("lake").ToStream());
        await directory.RenameAsync("new");
        Assert.Equal("lake", (await Blobs.GetBlobContainerClient("gate-lake").GetBlobClient("new/x").DownloadContentAsync()).Value.Content.ToString());

        // The address of one name is a valid source for the other.
        var copy = Blobs.GetBlobContainerClient("gate-lake").GetBlobClient("copy");
        await copy.SyncCopyFromUriAsync(new Uri(host + "/gate-lake/new/x"));
        Assert.Equal("lake", (await copy.DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task Queues_and_tables_work_with_the_short_connection_string()
    {
        var queue = new QueueClient(_server.ConnectionString, "gate-queue", _server.Options(new QueueClientOptions()));
        await queue.CreateAsync();
        await queue.SendMessageAsync("hello");
        Assert.Equal("hello", (await queue.ReceiveMessageAsync()).Value.Body.ToString());

        var table = new TableClient(_server.ConnectionString, "GateTable", _server.Options(new TableClientOptions()));
        await table.CreateAsync();
        await table.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "1") { ["Total"] = 1 }),
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "2") { ["Total"] = 2 })
        ]);
        Assert.Equal("2", Assert.Single(await table.QueryAsync<TableEntity>("Total gt 1").ToListAsync()).RowKey);
    }

    [Fact]
    public async Task A_file_is_copied_from_a_blob_under_another_name_of_the_gateway()
    {
        var container = (await Blobs.CreateBlobContainerAsync("gate-source")).Value;
        var blob = container.GetBlobClient("x");
        await blob.UploadAsync(BinaryData.FromString("across"));
        var share = (await Shares.CreateShareAsync("gate-share")).Value;
        var file = share.GetRootDirectoryClient().GetFileClient("copy");
        await file.StartCopyAsync(blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)));
        using var reader = new StreamReader((await file.DownloadAsync()).Value.Content);
        Assert.Equal("across", await reader.ReadToEndAsync());

        // Names that only look similar are other servers.
        foreach (var host in new[] { $"{TestAccount.Name}.blob.{Suffix}.evil.test", $"other.blob.{Suffix}", $"{TestAccount.Name}.blob.x{Suffix}", Domain })
        {
            var foreign = new UriBuilder(blob.Uri) { Host = host }.Uri;
            await Expect.ErrorAsync(400, "CannotVerifyCopySource", () => file.StartCopyAsync(foreign));
            await Expect.ErrorAsync(400, "CannotVerifyCopySource", () => container.GetBlobClient("y").SyncCopyFromUriAsync(foreign));
        }
    }

    [Fact]
    public async Task Other_names_lead_nowhere()
    {
        foreach (var host in new[]
                 {
                     "elsewhere.test", $"blob.{Suffix}", $"{TestAccount.Name}.blob.{Domain}", $"other.blob.{Suffix}", $"{TestAccount.Name}.other.{Suffix}", $"x.{TestAccount.Name}.blob.{Suffix}",
                     $"{TestAccount.Name}.blob.x{Suffix}", "127.0.0.1"
                 })
        {
            var (status, text) = await _server.GetAsync($"https://{host}/{TestAccount.Name}?comp=list");
            Assert.True(status == 404 && text.Contains("does not know this host name", StringComparison.Ordinal), host + ": " + text);
        }

        // Without any credentials the right name is as closed as the port of the service.
        Assert.Equal(403, (await _server.GetAsync($"{BlobHost}/?comp=list")).Status);
        Assert.Equal(403, (await _server.GetAsync($"{FileHost}/?comp=list")).Status);
    }

    [Fact]
    public async Task The_health_check_answers_where_it_hides_no_data()
    {
        foreach (var host in new[] { "127.0.0.1", Domain })
            Assert.Equal((200, "ok"), await _server.GetAsync($"https://{host}/health"));

        var root = Blobs.GetBlobContainerClient("$root");
        await root.CreateIfNotExistsAsync(PublicAccessType.Blob);
        await root.GetBlobClient("health").UploadAsync(BinaryData.FromString("a blob"), overwrite: true);
        Assert.Equal((200, "a blob"), await _server.GetAsync($"{BlobHost}/health"));

        var properties = (await Blobs.GetPropertiesAsync()).Value;
        properties.StaticWebsite = new BlobStaticWebsite { Enabled = true, IndexDocument = "index.html" };
        await Blobs.SetPropertiesAsync(properties);
        var web = Blobs.GetBlobContainerClient("$web");
        await web.CreateIfNotExistsAsync();
        await web.GetBlobClient("health").UploadAsync(BinaryData.FromString("a page"), overwrite: true);
        Assert.Equal((200, "a page"), await _server.GetAsync($"https://{TestAccount.Name}.web.{Suffix}/health"));
    }

    [Fact]
    public async Task The_web_page_shows_addresses_of_the_gateway()
    {
        using var answer = await SignInAsync(_server.Http, PageHost);
        var cookie = Assert.Single(answer.Headers.GetValues("Set-Cookie"));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        var session = await answer.Content.ReadFromJsonAsync<JsonElement>();
        var addresses = session.GetProperty("stores")[0].GetProperty("addresses");
        Assert.Equal(BlobHost, addresses.GetProperty("blob").GetString());
        Assert.Equal($"https://{TestAccount.Name}.table.{Suffix}", addresses.GetProperty("table").GetString());

        var name = cookie.Split(';')[0];
        Assert.Equal(200, (await _server.GetAsync($"{PageHost}/api/blob/{TestAccount.Name}?comp=list", ("Cookie", name), ("Sec-Fetch-Site", "same-origin"))).Status);
        // A stored page under the name of the blobs belongs to the same site for a browser, and must not use the session.
        Assert.Equal(403, (await _server.GetAsync($"{PageHost}/api/blob/{TestAccount.Name}?comp=list", ("Cookie", name), ("Sec-Fetch-Site", "same-site"))).Status);
        Assert.Equal(403, (await _server.GetAsync($"{BlobHost}/?comp=list", ("Cookie", name))).Status);

        // Someone who uses the port of the page may not know the names of the gateway.
        using var direct = new HttpClient();
        using var other = await SignInAsync(direct, $"http://localhost:{_server.Process.UiPort}");
        Assert.Equal(JsonValueKind.Null, (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("stores")[0].GetProperty("addresses").ValueKind);
    }

    [Fact]
    public async Task A_forged_token_opens_nothing_unless_tokens_are_turned_on()
    {
        await using var open = await GatewayServer.StartAsync(("ENTRA_TOKENS", "true"));
        foreach (var (server, isOpen) in new[] { (_server, false), (open, true) })
        {
            var blobs = new BlobServiceClient(new Uri(BlobHost), new FakeCredential("https://storage.azure.com"), server.Options(new BlobClientOptions()));
            if (isOpen)
                await blobs.CreateBlobContainerAsync("tokens");
            else
                await Expect.ErrorAsync(403, "AuthenticationFailed", () => blobs.CreateBlobContainerAsync("tokens"));
        }

        // The token of a copy source takes another way through the server.
        var container = (await Blobs.CreateBlobContainerAsync("gate-token")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        var writer = new BlobClient(
            container.GetBlobClient("y").GenerateSasUri(BlobSasPermissions.Write | BlobSasPermissions.Create, DateTimeOffset.UtcNow.AddHours(1)),
            _server.Options(new BlobClientOptions()));
        var token = (await new FakeCredential("https://storage.azure.com").GetTokenAsync(default, default)).Token;
        await Expect.ErrorAsync(403, "CannotVerifyCopySource", () => writer.SyncCopyFromUriAsync(container.GetBlobClient("x").Uri,
            new BlobCopyFromUriOptions { SourceAuthentication = new HttpAuthorization("Bearer", token) }));
    }

    [Fact]
    public async Task An_account_name_with_capitals_works_although_host_names_are_lower_case()
    {
        await using var server = await GatewayServer.StartAsync(("BLOB_ACCOUNT_NAME", "DevStore"));
        var service = new BlobServiceClient(server.ConnectionString, server.Options(new BlobClientOptions()));
        await service.CreateBlobContainerAsync("caps");
        Assert.Equal("caps", Assert.Single(await service.GetBlobContainersAsync().ToListAsync()).Name);
    }

    [Fact]
    public async Task What_is_turned_off_is_not_in_the_gateway_either()
    {
        await using var server = await GatewayServer.StartAsync(("UI_PORT", "off"), ("WEB_PORT", "off"));
        Assert.Equal(404, (await server.GetAsync(PageHost + "/")).Status);
        Assert.Contains("does not know", (await server.GetAsync($"https://{TestAccount.Name}.web.{Suffix}/")).Text, StringComparison.Ordinal);
        Assert.Equal((200, "ok"), await server.GetAsync(PageHost + "/health"));
    }

    [Theory]
    [InlineData("GATEWAY_URL", "storage.example.com")]
    [InlineData("GATEWAY_URL", "https://192.168.1.5")]
    [InlineData("GATEWAY_URL", "https://example.com/storage")]
    [InlineData("GATEWAY_URL", "ftp://example.com")]
    [InlineData("GATEWAY_PORT", "10006")]
    [InlineData("ENTRA_TOKENS", "yes")]
    public async Task A_wrong_setting_stops_the_start(string name, string value)
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings[name] = value;
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains(name, server.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_port_of_a_service_cannot_be_the_gateway()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["GATEWAY_URL"] = PageHost;
        server.Settings["GATEWAY_PORT"] = server.WebPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains("already used", server.Output, StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient http, string page)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(page + "/api/session"));
        request.Content = JsonContent.Create(new { key = TestAccount.Key });
        request.Headers.Add("Origin", page);
        return await http.SendAsync(request);
    }

    public sealed class Server : IAsyncLifetime
    {
        public GatewayServer Gateway { get; private set; } = null!;
        public async ValueTask InitializeAsync() => Gateway = await GatewayServer.StartAsync();
        public ValueTask DisposeAsync() => Gateway.DisposeAsync();
    }
}
