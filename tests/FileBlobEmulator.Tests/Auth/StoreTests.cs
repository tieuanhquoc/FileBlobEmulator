using System.Net;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>More than one store on a server: nothing of one is visible in another, and clients find the right one.</summary>
public sealed class StoreTests
{
    private const string Second = "secondstore";

    [Fact]
    public async Task Stores_have_containers_queues_tables_and_shares_of_the_same_name()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        var main = new Clients(server.ConnectionString);
        // The account key of the settings opens every store.
        var second = new Clients(server.ConnectionStringFor(Second, Second, TestAccount.Key));
        await main.WriteAsync("same", "of the first");
        await second.WriteAsync("same", "of the second");
        await second.WriteAsync("onlyhere", "of the second");
        Assert.Equal("of the first", await main.ReadAsync("same"));
        Assert.Equal("of the second", await second.ReadAsync("same"));
        Assert.Equal(["same"], await main.NamesAsync());
        Assert.Equal(["onlyhere", "same"], await second.NamesAsync());

        // Settings of a service belong to a store too.
        await second.Blobs.SetPropertiesAsync(new BlobServiceProperties
        {
            Cors = [new BlobCorsRule { AllowedOrigins = "https://second.example", AllowedMethods = "GET", AllowedHeaders = "*", ExposedHeaders = "*", MaxAgeInSeconds = 5 }]
        });
        Assert.Empty((await main.Blobs.GetPropertiesAsync()).Value.Cors);
        Assert.Single((await second.Blobs.GetPropertiesAsync()).Value.Cors);

        // A search by tags looks through a whole store.
        await main.Blobs.GetBlobContainerClient("same").GetBlobClient("item").SetTagsAsync(new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" });
        Assert.Empty(await second.Blobs.FindBlobsByTagsAsync("k = 'v'").ToListAsync());
        Assert.Single(await main.Blobs.FindBlobsByTagsAsync("k = 'v'").ToListAsync());

        await second.DeleteAsync("same");
        Assert.Equal("of the first", await main.ReadAsync("same"));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);

        await server.StartAgainAsync();
        Assert.Equal("of the first", await main.ReadAsync("same"));
        Assert.Equal("of the second", await second.ReadAsync("onlyhere"));
        Assert.Equal(["onlyhere"], await second.NamesAsync());
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task A_store_that_does_not_exist_is_refused_and_one_with_content_is_not_deleted()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var admin = await Browser.SignedInAsync(server);
        var clients = new Clients(server.ConnectionStringFor(Second, Second, TestAccount.Key));
        // Azure has no code for this, its name would not resolve.
        Assert.Equal(404, (await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(async () => await clients.Blobs.CreateBlobContainerAsync("early"))).Status);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        await clients.WriteAsync("full", "content");
        var properties = (await clients.Blobs.GetPropertiesAsync()).Value;
        properties.DefaultServiceVersion = "2020-10-02";
        await clients.Blobs.SetPropertiesAsync(properties);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.CallAsync(HttpMethod.Delete, "stores/" + Second)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.CallAsync(HttpMethod.Delete, "stores/" + TestAccount.Name)).Status);
        var stores = await admin.DoAsync(HttpMethod.Get, "stores");
        Assert.Equal((TestAccount.Name, true, 0), (stores[0].GetProperty("name").GetString(), stores[0].GetProperty("isMain").GetBoolean(), stores[0].GetProperty("containers").GetInt32()));
        Assert.Equal((Second, 1, 1, 1, 1, 14), (stores[1].GetProperty("name").GetString(), stores[1].GetProperty("containers").GetInt32(), stores[1].GetProperty("shares").GetInt32(),
            stores[1].GetProperty("queues").GetInt32(), stores[1].GetProperty("tables").GetInt32(), stores[1].GetProperty("bytes").GetInt64()));

        await clients.DeleteAsync("full");
        await admin.DoAsync(HttpMethod.Delete, "stores/" + Second);
        Assert.Equal(404, (await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(async () => await clients.Blobs.GetPropertiesAsync())).Status);
        // A new store of the same name starts without the settings of the old one.
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        Assert.Null((await clients.Blobs.GetPropertiesAsync()).Value.DefaultServiceVersion);
    }

    /// <summary>The name of the store and the time of the deletion are saved together with the name of a container.</summary>
    [Fact]
    public async Task The_longest_names_fit_also_when_a_container_is_deleted_and_restored()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["CONTAINER_RETENTION_DAYS"] = "2";
        await server.StartAgainAsync();
        using var admin = await Browser.SignedInAsync(server);
        var (store, name) = (new string('s', 24), new string('c', 63));
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = store });
        var clients = new Clients(server.ConnectionStringFor(store, store, TestAccount.Key));
        await clients.WriteAsync(name, "content");
        await clients.Blobs.DeleteBlobContainerAsync(name);
        Assert.DoesNotContain(name, await clients.Blobs.GetBlobContainersAsync().Select(container => container.Name).ToListAsync());
        var deleted = await clients.Blobs.GetBlobContainersAsync(BlobContainerTraits.None, BlobContainerStates.Deleted).SingleAsync(container => container.Name == name);
        await clients.Blobs.UndeleteBlobContainerAsync(name, deleted.VersionId);
        Assert.Equal("content", await clients.ReadAsync(name));
    }

    /// <summary>The name of a key stands where clients expect the name of the account, and the address says which store.</summary>
    [Theory]
    [InlineData("ports")]
    [InlineData("hosts")]
    [InlineData("path")]
    public async Task A_key_of_an_app_opens_its_store_with_every_kind_of_address(string kind)
    {
        await using var gateway = await GatewayServer.StartAsync(("GATEWAY_ROUTING", kind is "path" ? "path" : "host"));
        var server = gateway.Process;
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        await admin.DoAsync(HttpMethod.Post, "users", new { name = "app", isApp = true });
        var clients = new List<(Clients Clients, string Text)>();
        foreach (var (store, keyName) in new[] { (TestAccount.Name, "mainkey"), (Second, "secondkey") })
        {
            await admin.AllowAsync("app", "Manager", "*", store: store);
            var key = (await admin.DoAsync(HttpMethod.Post, "users/app/keys", new { name = keyName, store })).GetProperty("key").GetString()!;
            string Address(string service) => $"https://{store}.{service}.{GatewayServer.Suffix}";
            const string root = "https://" + GatewayServer.Domain;
            clients.Add(kind switch
            {
                "ports" => (new Clients(server.ConnectionStringFor(store, keyName, key)), store),
                "hosts" => (new Clients($"DefaultEndpointsProtocol=https;AccountName={keyName};AccountKey={key};BlobEndpoint={Address("blob")};QueueEndpoint={Address("queue")};" +
                                        $"TableEndpoint={Address("table")};FileEndpoint={Address("file")};", gateway), store),
                // Clients of file shares sign with a name that says so, because they have the same address as blobs.
                _ => (new Clients($"DefaultEndpointsProtocol=https;AccountName={keyName};AccountKey={key};BlobEndpoint={root};QueueEndpoint={root}/_queue;TableEndpoint={root}/_table;", gateway,
                    $"DefaultEndpointsProtocol=https;AccountName={keyName}-file;AccountKey={key};FileEndpoint={root};"), store)
            });
        }

        foreach (var (client, text) in clients)
            await client.WriteAsync("same", text);
        foreach (var (client, text) in clients)
        {
            Assert.Equal(text, await client.ReadAsync("same"));
            Assert.Equal(["same"], await client.NamesAsync());
            // The SDK signs links with the name it knows, which is that of the key.
            var blob = client.Blobs.GetBlobContainerClient("same").GetBlobClient("item");
            Assert.Equal(text, (await new BlobClient(blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)), client.Options(new BlobClientOptions()))
                .DownloadContentAsync()).Value.Content.ToString());
        }
    }

    [Fact]
    public async Task Copies_between_stores_need_a_key_or_a_link_for_both()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        var root = new Clients(server.ConnectionString);
        await root.WriteAsync("source", "content");
        var source = root.Blobs.GetBlobContainerClient("source").GetBlobClient("item");
        var key = (await admin.DoAsync(HttpMethod.Post, "me/keys", new { name = "wholestore", store = Second })).GetProperty("key").GetString()!;
        var target = new BlobServiceClient(server.ConnectionStringFor(Second, "wholestore", key), ClientDefaults.Apply(new BlobClientOptions())).GetBlobContainerClient("target");
        await target.CreateAsync();
        await Assert.ThrowsAnyAsync<Azure.RequestFailedException>(() => target.GetBlobClient("copy").StartCopyFromUriAsync(source.Uri));
        await (await target.GetBlobClient("copy").StartCopyFromUriAsync(source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)))).WaitForCompletionAsync();
        Assert.Equal("content", (await target.GetBlobClient("copy").DownloadContentAsync()).Value.Content.ToString());
        // A key without a user has its whole store, and nothing else.
        var elsewhere = new BlobServiceClient(server.ConnectionStringFor(TestAccount.Name, "wholestore", key), ClientDefaults.Apply(new BlobClientOptions()));
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await elsewhere.GetPropertiesAsync());
    }

    [Fact]
    public async Task Only_the_main_store_can_have_a_website()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = Second });
        var second = new Clients(server.ConnectionStringFor(Second, Second, TestAccount.Key));
        var properties = (await second.Blobs.GetPropertiesAsync()).Value;
        properties.StaticWebsite = new BlobStaticWebsite { Enabled = true, IndexDocument = "index.html" };
        await Expect.ErrorAsync(501, "NotImplemented", () => second.Blobs.SetPropertiesAsync(properties));
        await new Clients(server.ConnectionString).Blobs.SetPropertiesAsync(properties);
    }

    /// <summary>One client of each service.</summary>
    private sealed class Clients(string connection, GatewayServer? gateway = null, string? fileConnection = null)
    {
        public T Options<T>(T options) where T : ClientOptions => gateway is null ? ClientDefaults.Apply(options) : gateway.Options(options);

        public BlobServiceClient Blobs => new(connection, Options(new BlobClientOptions()));
        private QueueServiceClient Queues => new(connection, Options(new QueueClientOptions()));
        private TableServiceClient Tables => new(connection, Options(new TableClientOptions()));
        private ShareServiceClient Shares => new(fileConnection ?? connection, Options(new ShareClientOptions()));

        public async Task WriteAsync(string name, string text)
        {
            await Blobs.GetBlobContainerClient(name).CreateAsync();
            await Blobs.GetBlobContainerClient(name).GetBlobClient("item").UploadAsync(BinaryData.FromString(text));
            await Queues.GetQueueClient(name).CreateAsync();
            await Queues.GetQueueClient(name).SendMessageAsync(text);
            await Tables.CreateTableAsync(name);
            await Tables.GetTableClient(name).AddEntityAsync(new TableEntity("p", "r") { ["Text"] = text });
            await Shares.GetShareClient(name).CreateAsync();
            var file = Shares.GetShareClient(name).GetRootDirectoryClient().GetFileClient("item");
            await file.CreateAsync(text.Length);
            await file.UploadAsync(BinaryData.FromString(text).ToStream());
        }

        /// <summary>The text in all four services, which has to be the same.</summary>
        public async Task<string> ReadAsync(string name)
        {
            string[] texts =
            [
                (await Blobs.GetBlobContainerClient(name).GetBlobClient("item").DownloadContentAsync()).Value.Content.ToString(),
                (await Queues.GetQueueClient(name).PeekMessageAsync()).Value.Body.ToString(),
                (await Tables.GetTableClient(name).GetEntityAsync<TableEntity>("p", "r")).Value.GetString("Text"),
                (await BinaryData.FromStreamAsync((await Shares.GetShareClient(name).GetRootDirectoryClient().GetFileClient("item").DownloadAsync()).Value.Content)).ToString()
            ];
            return Assert.Single(texts.Distinct(StringComparer.Ordinal));
        }

        public async Task<List<string>> NamesAsync()
        {
            var names = (await Blobs.GetBlobContainersAsync().ToListAsync()).Select(item => item.Name).ToList();
            Assert.Equal(names, (await Queues.GetQueuesAsync().ToListAsync()).Select(item => item.Name));
            Assert.Equal(names, (await Tables.QueryAsync().ToListAsync()).Select(item => item.Name));
            Assert.Equal(names, (await Shares.GetSharesAsync().ToListAsync()).Select(item => item.Name));
            return names;
        }

        public async Task DeleteAsync(string name)
        {
            await Blobs.GetBlobContainerClient(name).DeleteAsync();
            await Queues.GetQueueClient(name).DeleteAsync();
            await Tables.DeleteTableAsync(name);
            await Shares.GetShareClient(name).DeleteAsync();
        }
    }
}
