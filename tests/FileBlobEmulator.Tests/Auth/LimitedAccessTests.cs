using System.Globalization;
using System.Net;
using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Sas;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>What somebody with a role for some names can find out or reach in a roundabout way.</summary>
public sealed class LimitedAccessTests(LimitedAccessTests.Server fixture) : IClassFixture<LimitedAccessTests.Server>
{
    private const string Mismatch = "AuthorizationPermissionMismatch";
    private readonly EmulatorProcess _server = fixture.Process;
    private readonly Browser _admin = fixture.Admin;

    private BlobServiceClient Root => new(_server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));

    [Fact]
    public async Task Lists_have_only_what_can_be_reached_on_pages_of_the_right_size()
    {
        var (prefix, other) = (NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, NewName(), "Reader", prefix + "*");
        var queues = new QueueServiceClient(_server.ConnectionString, ClientDefaults.Apply(new QueueClientOptions()));
        var tables = new TableServiceClient(_server.ConnectionString, ClientDefaults.Apply(new TableClientOptions()));
        var shares = new ShareServiceClient(_server.ConnectionString, ClientDefaults.Apply(new ShareClientOptions()));
        // The names that nobody may see stand between the others in every list.
        string[] visible = [prefix + "a", prefix + "b", prefix + "c", prefix + "d", prefix + "e"];
        foreach (var name in visible.Concat([other, "aaa" + other, "zzz" + other]))
        {
            await Root.CreateBlobContainerAsync(name);
            await Root.GetBlobContainerClient(name).GetBlobClient("item").UploadAsync(BinaryData.FromString("x"),
                new BlobUploadOptions { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["run"] = prefix } });
            await queues.CreateQueueAsync(name);
            await tables.CreateTableAsync(name);
            await shares.CreateShareAsync(name);
        }

        static async Task<List<string>> NamesAsync<T>(AsyncPageable<T> list, Func<T, string> nameOf) where T : notnull
        {
            var pages = new List<Page<T>>();
            await foreach (var page in list.AsPages(pageSizeHint: 2))
                pages.Add(page);
            Assert.Equal([2, 2, 1], pages.Select(page => page.Values.Count).Where(count => count > 0));
            return pages.SelectMany(page => page.Values).Select(nameOf).ToList();
        }

        Assert.Equal(visible, await NamesAsync(new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions())).GetBlobContainersAsync(), item => item.Name));
        Assert.Equal(visible, await NamesAsync(new QueueServiceClient(app, ClientDefaults.Apply(new QueueClientOptions())).GetQueuesAsync(), item => item.Name));
        Assert.Equal(visible, await NamesAsync(new TableServiceClient(app, ClientDefaults.Apply(new TableClientOptions())).QueryAsync(maxPerPage: 2), item => item.Name));
        Assert.Equal(visible, (await new ShareServiceClient(app, ClientDefaults.Apply(new ShareClientOptions())).GetSharesAsync().ToListAsync()).Select(item => item.Name));
        Assert.Equal(visible, (await new DataLakeServiceClient(app, ClientDefaults.Apply(new DataLakeClientOptions())).GetFileSystemsAsync().ToListAsync()).Select(item => item.Name));
        Assert.Equal(visible, (await new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions())).FindBlobsByTagsAsync($"run = '{prefix}'").ToListAsync())
            .Select(item => item.BlobContainerName));
        Assert.Equal(8, (await Root.FindBlobsByTagsAsync($"run = '{prefix}'").ToListAsync()).Count);
    }

    /// <summary>Many programs create what they need at every start. That must go on working without the right to create.</summary>
    [Fact]
    public async Task Creating_what_exists_says_so_and_does_not_tell_about_other_names()
    {
        var (mine, other) = (NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, NewName(), "Writer", mine + "*");
        var root = new BlobServiceClient(_server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));
        var blobs = new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions()));
        var queues = new QueueServiceClient(app, ClientDefaults.Apply(new QueueClientOptions()));
        var tables = new TableServiceClient(app, ClientDefaults.Apply(new TableClientOptions()));
        var shares = new ShareServiceClient(app, ClientDefaults.Apply(new ShareClientOptions()));
        foreach (var name in new[] { mine, other })
        {
            await root.CreateBlobContainerAsync(name);
            await new QueueServiceClient(_server.ConnectionString, ClientDefaults.Apply(new QueueClientOptions())).CreateQueueAsync(name);
            await new TableServiceClient(_server.ConnectionString, ClientDefaults.Apply(new TableClientOptions())).CreateTableAsync(name);
            await new ShareServiceClient(_server.ConnectionString, ClientDefaults.Apply(new ShareClientOptions())).CreateShareAsync(name);
        }

        await blobs.GetBlobContainerClient(mine).CreateIfNotExistsAsync();
        await queues.GetQueueClient(mine).CreateIfNotExistsAsync();
        await tables.GetTableClient(mine).CreateIfNotExistsAsync();
        await shares.GetShareClient(mine).CreateIfNotExistsAsync();
        // The answer is the same whether such a name exists or not.
        foreach (var name in new[] { other, NewName(), mine + "new" })
        {
            await Expect.ErrorAsync(403, Mismatch, () => blobs.GetBlobContainerClient(name).CreateAsync());
            await Expect.ErrorAsync(403, Mismatch, () => queues.GetQueueClient(name).CreateAsync());
            await Expect.ErrorAsync(403, Mismatch, () => tables.GetTableClient(name).CreateAsync());
            await Expect.ErrorAsync(403, Mismatch, () => shares.GetShareClient(name).CreateAsync());
        }
    }

    [Fact]
    public async Task Copies_and_renames_need_rights_on_both_ends()
    {
        var (mine, readable, other) = (NewName(), NewName(), NewName());
        var user = NewName();
        var app = await _admin.AddAppAsync(_server, user, "Writer", mine);
        await _admin.AllowAsync(user, "Reader", readable);
        var blobs = new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions()));
        var lake = new DataLakeServiceClient(app, ClientDefaults.Apply(new DataLakeClientOptions()));
        var shares = new ShareServiceClient(app, ClientDefaults.Apply(new ShareClientOptions()));
        var rootShares = new ShareServiceClient(_server.ConnectionString, ClientDefaults.Apply(new ShareClientOptions()));
        foreach (var name in new[] { mine, readable, other })
        {
            await Root.CreateBlobContainerAsync(name);
            await Root.GetBlobContainerClient(name).GetBlobClient("item").UploadAsync(BinaryData.FromString(name));
            await rootShares.CreateShareAsync(name);
            await rootShares.GetShareClient(name).GetRootDirectoryClient().GetFileClient("item").CreateAsync(0);
        }

        Uri Item(string name) => blobs.GetBlobContainerClient(name).GetBlobClient("item").Uri;
        var target = blobs.GetBlobContainerClient(mine).GetBlockBlobClient("copy");
        await target.SyncCopyFromUriAsync(Item(readable));
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => target.SyncCopyFromUriAsync(Item(other)));
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => target.StartCopyFromUriAsync(Item(other)));
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => target.SyncUploadFromUriAsync(Item(other)));
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => target.StageBlockFromUriAsync(Item(other), Convert.ToBase64String("a"u8)));
        Assert.Equal(readable, (await target.DownloadContentAsync()).Value.Content.ToString());
        await Expect.ErrorAsync(403, Mismatch, () => blobs.GetBlobContainerClient(readable).GetBlockBlobClient("copy").SyncCopyFromUriAsync(Item(mine)));

        // Moving something away changes the place it comes from.
        foreach (var name in new[] { readable, other })
        {
            await Assert.ThrowsAnyAsync<RequestFailedException>(() => lake.GetFileSystemClient(name).GetFileClient("item").RenameAsync("moved", mine));
            await Assert.ThrowsAnyAsync<RequestFailedException>(() => lake.GetFileSystemClient(mine).GetFileClient("item").RenameAsync("moved", name));
            Assert.True(await Root.GetBlobContainerClient(name).GetBlobClient("item").ExistsAsync());
        }

        Assert.True(await Root.GetBlobContainerClient(mine).GetBlobClient("item").ExistsAsync());
        await lake.GetFileSystemClient(mine).GetFileClient("item").RenameAsync("moved");

        // Files can be copied from blobs as well.
        var file = shares.GetShareClient(mine).GetRootDirectoryClient().GetFileClient("copy");
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => file.StartCopyAsync(Item(other)));
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => file.StartCopyAsync(rootShares.GetShareClient(other).GetRootDirectoryClient().GetFileClient("item").Uri));
        await file.StartCopyAsync(rootShares.GetShareClient(readable).GetRootDirectoryClient().GetFileClient("item").Uri);
    }

    [Fact]
    public async Task Every_part_of_a_batch_is_checked()
    {
        var (mine, other) = (NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, NewName(), "Writer", mine);
        foreach (var name in new[] { mine, other })
        {
            await Root.CreateBlobContainerAsync(name);
            await Root.GetBlobContainerClient(name).GetBlobClient("item").UploadAsync(BinaryData.FromString(name));
        }

        // Signed parts, and parts that rely on the signature of the whole request, which the SDK never sends.
        var blobs = new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions()));
        var uris = new[] { mine, other }.Select(name => Root.GetBlobContainerClient(name).GetBlobClient("item").Uri).ToArray();
        var error = await Assert.ThrowsAsync<AggregateException>(() => blobs.GetBlobBatchClient().DeleteBlobsAsync(uris));
        Assert.Equal(Mismatch, Assert.IsType<RequestFailedException>(Assert.Single(error.InnerExceptions)).ErrorCode);
        Assert.False(await Root.GetBlobContainerClient(mine).GetBlobClient("item").ExistsAsync());
        Assert.True(await Root.GetBlobContainerClient(other).GetBlobClient("item").ExistsAsync());

        var user = NewName();
        await _admin.AddUserAsync(_server, user);
        await _admin.AllowAsync(user, "Writer", mine);
        using var browser = await Browser.SignedInAsync(_server, user, People.Password);
        using var body = new StringContent($"--b\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: 0\r\n\r\nDELETE /{TestAccount.Name}/{other}/item HTTP/1.1\r\nContent-Length: 0\r\n\r\n--b--\r\n");
        body.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/mixed; boundary=b");
        using var answer = await browser.SendAsync(HttpMethod.Post, $"/api/blob/{TestAccount.Name}/?comp=batch", body);
        Assert.Contains("403", await answer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(await Root.GetBlobContainerClient(other).GetBlobClient("item").ExistsAsync());

        // A batch of a table is about one table, whose name is only in its parts.
        var rootTables = new TableServiceClient(_server.ConnectionString, ClientDefaults.Apply(new TableClientOptions()));
        var tables = new TableServiceClient(app, ClientDefaults.Apply(new TableClientOptions()));
        foreach (var name in new[] { mine, other })
            await rootTables.CreateTableAsync(name);
        TableTransactionAction[] actions = [new(TableTransactionActionType.Add, new TableEntity("p", "r"))];
        await tables.GetTableClient(mine).SubmitTransactionAsync(actions);
        await Assert.ThrowsAnyAsync<RequestFailedException>(() => tables.GetTableClient(other).SubmitTransactionAsync(actions));
        Assert.Empty(await rootTables.GetTableClient(other).QueryAsync<TableEntity>().ToListAsync());
    }

    [Fact]
    public async Task A_token_never_allows_more_than_the_key_it_was_made_with()
    {
        var (mine, other, user) = (NewName(), NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, user, "Reader", mine);
        var blobs = new BlobServiceClient(app, ClientDefaults.Apply(new BlobClientOptions()));
        foreach (var name in new[] { mine, other })
        {
            await Root.CreateBlobContainerAsync(name);
            await Root.GetBlobContainerClient(name).GetBlobClient("item").UploadAsync(BinaryData.FromString(name));
        }

        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        BlobClient With(Uri uri) => new(uri, ClientDefaults.Apply(new BlobClientOptions()));
        var link = With(blobs.GetBlobContainerClient(mine).GetBlobClient("item").GenerateSasUri(BlobSasPermissions.All, expiry));
        Assert.Equal(mine, (await link.DownloadContentAsync()).Value.Content.ToString());
        await Expect.ErrorAsync(403, Mismatch, () => link.DeleteAsync());
        await Expect.ErrorAsync(403, Mismatch, () => With(blobs.GetBlobContainerClient(other).GetBlobClient("item").GenerateSasUri(BlobSasPermissions.Read, expiry)).DownloadContentAsync());

        // A token for the whole account is limited in the same way, also in its lists.
        var account = blobs.GenerateAccountSasUri(AccountSasPermissions.All, expiry, AccountSasResourceTypes.All);
        var everything = new BlobServiceClient(account, ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Equal([mine], (await everything.GetBlobContainersAsync().ToListAsync()).Select(item => item.Name));
        await Expect.ErrorAsync(403, Mismatch, () => everything.GetBlobContainerClient(other).GetBlobClient("item").DownloadContentAsync());
        await Expect.ErrorAsync(403, Mismatch, () => everything.CreateBlobContainerAsync(mine + "new"));

        // A policy that is stored on a container belongs to whoever may change it, but the signer still counts.
        await Root.GetBlobContainerClient(other).SetAccessPolicyAsync(PublicAccessType.None,
            [new BlobSignedIdentifier { Id = "all", AccessPolicy = new BlobAccessPolicy { Permissions = "racwdl", PolicyExpiresOn = expiry } }]);
        var byPolicy = new BlobSasBuilder { BlobContainerName = other, Resource = "c", Identifier = "all" };
        await Expect.ErrorAsync(403, Mismatch, () => With(new Uri(blobs.GetBlobContainerClient(other).GenerateSasUri(byPolicy).ToString().Replace("?", "/item?", StringComparison.Ordinal))).DownloadContentAsync());

        // What was given out ends with the role, and comes back with it.
        var permission = (await _admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == user)
            .GetProperty("permissions")[0].GetProperty("id").GetInt64();
        await _admin.DoAsync(HttpMethod.Put, string.Create(CultureInfo.InvariantCulture, $"users/{user}/permissions/{permission}"), new { role = "Writer" });
        await link.SetMetadataAsync(new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "b" });
        await _admin.DoAsync(HttpMethod.Delete, string.Create(CultureInfo.InvariantCulture, $"users/{user}/permissions/{permission}"));
        await Expect.ErrorAsync(403, Mismatch, () => link.DownloadContentAsync());
        await _admin.AllowAsync(user, "Reader", mine);
        await link.DownloadContentAsync();
        await _admin.DoAsync(HttpMethod.Post, $"users/{user}/state", new { isDisabled = true });
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => link.DownloadContentAsync());
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await blobs.GetPropertiesAsync());
        await _admin.DoAsync(HttpMethod.Post, $"users/{user}/state", new { isDisabled = false });
        await link.DownloadContentAsync();
        await _admin.DoAsync(HttpMethod.Delete, $"users/{user}/keys/{user}key");
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => link.DownloadContentAsync());
    }

    [Fact]
    public async Task Tokens_of_the_other_services_are_limited_too()
    {
        var (mine, other) = (NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, NewName(), "Reader", mine);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        foreach (var name in new[] { mine, other })
        {
            var isMine = name == mine;
            async Task CheckAsync(Func<Task> action)
            {
                if (isMine)
                    await action();
                else
                    await Expect.ErrorAsync(403, Mismatch, action);
            }

            await new QueueClient(_server.ConnectionString, name, ClientDefaults.Apply(new QueueClientOptions())).CreateAsync();
            await new TableClient(_server.ConnectionString, name, ClientDefaults.Apply(new TableClientOptions())).CreateAsync();
            await new ShareClient(_server.ConnectionString, name, ClientDefaults.Apply(new ShareClientOptions())).CreateAsync();

            var queue = new QueueClient(new QueueClient(app, name, ClientDefaults.Apply(new QueueClientOptions())).GenerateSasUri(QueueSasPermissions.All, expiry), ClientDefaults.Apply(new QueueClientOptions()));
            await CheckAsync(async () => await queue.PeekMessagesAsync());
            await Expect.ErrorAsync(403, Mismatch, () => queue.SendMessageAsync("x"));
            var table = new TableClient(new TableClient(app, name, ClientDefaults.Apply(new TableClientOptions())).GenerateSasUri(TableSasPermissions.All, expiry), ClientDefaults.Apply(new TableClientOptions()));
            await CheckAsync(async () => await table.QueryAsync<TableEntity>().ToListAsync());
            await Expect.ErrorAsync(403, Mismatch, () => table.AddEntityAsync(new TableEntity("a", "b")));
            var share = new ShareClient(new ShareClient(app, name, ClientDefaults.Apply(new ShareClientOptions())).GenerateSasUri(ShareSasPermissions.All, expiry), ClientDefaults.Apply(new ShareClientOptions()));
            await CheckAsync(async () => await share.GetRootDirectoryClient().GetFilesAndDirectoriesAsync().ToListAsync());
            await Expect.ErrorAsync(403, Mismatch, () => share.GetRootDirectoryClient().CreateSubdirectoryAsync("x"));
        }
    }

    [Fact]
    public async Task A_deleted_container_is_restored_only_by_who_manages_both_names()
    {
        var (mine, other) = (NewName(), NewName());
        await Root.CreateBlobContainerAsync(other);
        await Root.DeleteBlobContainerAsync(other);
        var deleted = (await Root.GetBlobContainersAsync(BlobContainerTraits.None, BlobContainerStates.Deleted, other, default).ToListAsync()).Single();
        var blobs = new BlobServiceClient(await _admin.AddAppAsync(_server, NewName(), "Manager", mine), ClientDefaults.Apply(new BlobClientOptions()));
        await Expect.ErrorAsync(403, Mismatch, () => blobs.UndeleteBlobContainerAsync(other, deleted.VersionId));
        Assert.Empty(await blobs.GetBlobContainersAsync(BlobContainerTraits.None, BlobContainerStates.Deleted, null, default).ToListAsync());
        // Under a name of its own, with the name of the other in a header.
        var user = NewName();
        await _admin.AddUserAsync(_server, user);
        await _admin.AllowAsync(user, "Manager", mine);
        using var person = await Browser.SignedInAsync(_server, user, People.Password);
        (string, string)[] headers = [("Sec-Fetch-Site", "same-origin"), ("x-ms-version", "2020-10-02"), ("x-ms-deleted-container-name", other), ("x-ms-deleted-container-version", deleted.VersionId)];
        Assert.Equal(HttpStatusCode.Forbidden, await person.StatusAsync(HttpMethod.Put, $"/api/blob/{TestAccount.Name}/{mine}?restype=container&comp=undelete", headers));
        await Root.UndeleteBlobContainerAsync(other, deleted.VersionId);
    }

    /// <summary>Some clients take the name of the account from the address, so it is that of the store next to the key of an app.</summary>
    [Fact]
    public async Task The_key_of_an_app_counts_under_the_name_of_the_store_too()
    {
        var (mine, other, user) = (NewName(), NewName(), NewName());
        var app = await _admin.AddAppAsync(_server, user, "Manager", mine);
        var byStore = app.Replace($"AccountName={user}key;", $"AccountName={TestAccount.Name};", StringComparison.Ordinal);
        Assert.NotEqual(app, byStore);
        var blobs = new BlobServiceClient(byStore, ClientDefaults.Apply(new BlobClientOptions()));
        await blobs.CreateBlobContainerAsync(mine);
        await blobs.GetBlobContainerClient(mine).GetBlobClient("item").UploadAsync(BinaryData.FromString("x"));
        await new DataLakeServiceClient(byStore, ClientDefaults.Apply(new DataLakeClientOptions())).GetFileSystemClient(mine).GetFileClient("lake").UploadAsync(BinaryData.FromString("y").ToStream());
        await new QueueServiceClient(byStore, ClientDefaults.Apply(new QueueClientOptions())).CreateQueueAsync(mine);
        await new TableServiceClient(byStore, ClientDefaults.Apply(new TableClientOptions())).CreateTableAsync(mine);
        await new ShareServiceClient(byStore, ClientDefaults.Apply(new ShareClientOptions())).CreateShareAsync(mine);

        // The name says nothing about the rights, only the key does.
        await Expect.ErrorAsync(403, Mismatch, () => blobs.CreateBlobContainerAsync(other));
        await _admin.DoAsync(HttpMethod.Post, $"users/{user}/state", new { isDisabled = true });
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await blobs.GetBlobContainerClient(mine).GetPropertiesAsync());
    }

    /// <summary>Anybody can make up such a token, which is harmless only while everybody may do everything.</summary>
    [Fact]
    public async Task Entra_tokens_stop_with_the_first_user()
    {
        await using var server = await EmulatorProcess.StartAsync(https: true);
        using var handler = server.CreateHandler();
        using var http = new HttpClient(handler);
        var blobs = new BlobServiceClient(new Uri($"https://127.0.0.1:{server.BlobPort}/{TestAccount.Name}"), new FakeCredential("https://storage.azure.com"),
            ClientDefaults.Apply(new BlobClientOptions(), new Azure.Core.Pipeline.HttpClientTransport(http)));
        await blobs.GetPropertiesAsync();
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "users", new { name = "app", isApp = true });
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await blobs.GetPropertiesAsync());

        await server.StopAsync();
        server.Settings["ENTRA_TOKENS"] = "true";
        await server.StartAgainAsync();
        await blobs.GetPropertiesAsync();
    }

    // Names of users, keys and stores have at most 24 characters, and those of tables no dash.
    private static string NewName() => "n" + Guid.NewGuid().ToString("N")[..16];

    public sealed class Server : IAsyncLifetime
    {
        public EmulatorProcess Process { get; private set; } = null!;
        internal Browser Admin { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Process = await EmulatorProcess.CreateAsync();
            Process.Settings["CONTAINER_RETENTION_DAYS"] = "2";
            await Process.StartAgainAsync();
            Admin = await Browser.SignedInAsync(Process);
        }

        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Process.DisposeAsync();
        }
    }
}
