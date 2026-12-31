using System.Globalization;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>The commands backup, check-backup and restore.</summary>
public sealed class BackupTests : IDisposable
{
    // Longer than what the key columns of a database server hold.
    private static readonly string LongName = string.Concat(Enumerable.Repeat("tiếng Việt 🚲/", 70));

    private readonly string _backup = Path.Combine(Path.GetTempPath(), "fbe-test-backup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var path in new[] { _backup, _backup + "-2", _backup + "-3" }.Where(Directory.Exists))
            Directory.Delete(path, recursive: true);
    }

    [Fact]
    public async Task A_restored_store_has_every_row_and_all_content_whatever_it_is_kept_in()
    {
        await using var server = await StartWithEverythingAsync();
        await SucceedsAsync(server, "backup", _backup);
        await SucceedsAsync(server, "check-backup", _backup);
        await server.StopAsync();
        var expected = BackupFiles.Rows(_backup);
        Assert.Equal(18, expected.Select(row => row.Split(':')[0]).Distinct(StringComparer.Ordinal).Count());

        // From the kind of store under test to files and back.
        await using var files = await EmulatorProcess.CreateAsync();
        files.UseFiles();
        await SucceedsAsync(files, "restore", _backup);
        await SucceedsAsync(files, "backup", _backup + "-2");
        Assert.Equal(expected, BackupFiles.Rows(_backup + "-2"));

        await using var again = await EmulatorProcess.CreateAsync();
        await SucceedsAsync(again, "restore", _backup + "-2");
        await SucceedsAsync(again, "backup", _backup + "-3");
        Assert.Equal(expected, BackupFiles.Rows(_backup + "-3"));

        await again.StartAgainAsync();
        await CheckAsync(again);
        await again.StopAsync();
        await StoreCheck.IsConsistentAsync(again);
    }

    [Fact]
    public async Task Every_column_of_the_database_is_in_a_backup()
    {
        Assert.SkipUnless(TestDatabase.IsLocal, "The tables are the same in every database.");
        await using var server = await EmulatorProcess.StartAsync();
        await SucceedsAsync(server, "backup", _backup);
        var stored = server.Database.Column(
            "SELECT tables.name || '.' || columns.name FROM sqlite_master AS tables, pragma_table_info(tables.name) AS columns WHERE tables.type = 'table'");
        // These belong to one store, or are made from the name in the column next to them.
        stored.RemoveWhere(column => column.Split('.')[0] is "meta" or "writer" or "pending_deletes" or "sqlite_sequence" or "content_places");
        // Where the content is. A restored store has its own places.
        stored.ExceptWith(["containers.place_id", "chunks.place_id", "chunks.object_key"]);
        stored.ExceptWith(["blobs.full_name", "blocks.full_name", "entities.full_partition", "entities.full_row", "tables.name", "share_items.name", "messages.sequence"]);
        var saved = BackupFiles.Columns(_backup);
        saved.Remove("chunks.sha256");
        Assert.Equal(stored.Order(StringComparer.Ordinal), saved.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_backup_of_a_busy_store_shows_one_moment()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        using var stopping = new CancellationTokenSource();
        var done = 0;
        // Each writer replaces two blobs in turn. At any moment, the first is at most one step ahead.
        var writing = Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
        {
            for (var step = 1; !stopping.IsCancellationRequested; step++)
            {
                foreach (var name in new[] { $"{writer}-first", $"{writer}-second" })
                    await PutAsync(container.GetBlobClient(name), step);
                Interlocked.Increment(ref done);
            }
        })));
        await Task.WhenAny(writing, WaitUntilAsync(() => Volatile.Read(ref done) > 50));
        try
        {
            for (var run = 0; run < 4; run++)
            {
                await SucceedsAsync(server, "backup", _backup);
                await SucceedsAsync(server, "check-backup", _backup);
            }
        }
        finally
        {
            await stopping.CancelAsync();
            await writing;
        }

        Assert.Equal(4, Directory.GetDirectories(Path.Combine(_backup, "snapshots")).Length);
        await using var restored = await EmulatorProcess.CreateAsync();
        await SucceedsAsync(restored, "restore", _backup);
        await restored.StartAgainAsync();
        var copy = Blobs(restored).GetBlobContainerClient("box");
        for (var writer = 0; writer < 8; writer++)
        {
            var (first, second) = (await StepAsync(copy, $"{writer}-first"), await StepAsync(copy, $"{writer}-second"));
            Assert.InRange(first - second, 0, 1);
            Assert.True(second > 0);
        }
    }

    [Fact]
    public async Task Interrupted_commands_leave_nothing_that_counts()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        await Parallel.ForEachAsync(Enumerable.Range(0, 300), async (index, token) =>
            await container.GetBlobClient($"{index}").UploadAsync(new BinaryData(new byte[20_000 + index]), token));
        for (var delay = 150; delay < 1000; delay += 150)
            await KillAfterAsync(server, delay, "backup", _backup);
        await SucceedsAsync(server, "backup", _backup);
        await SucceedsAsync(server, "check-backup", _backup);

        for (var delay = 200; delay < 1400; delay += 300)
        {
            await using var restored = await EmulatorProcess.CreateAsync();
            await KillAfterAsync(restored, delay, "restore", _backup);
            var (code, output) = await restored.RunCommandAsync("restore", _backup);
            // The one before may have been quick enough to finish.
            Assert.True(code == 0 || output.Contains("The store is not empty", StringComparison.Ordinal), output);
            await restored.StartAgainAsync();
            Assert.Equal(300, await Blobs(restored).GetBlobContainerClient("box").GetBlobsAsync().CountAsync());
            await restored.StopAsync();
            var (verified, report) = await restored.VerifyAsync();
            Assert.True(verified == 0, report);
        }
    }

    [Theory]
    [InlineData("chunks", "missing or damaged in the backup")]
    [InlineData("snapshots", "is damaged")]
    public async Task A_damaged_backup_is_noticed_and_not_restored(string part, string message)
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("content"));
        await SucceedsAsync(server, "backup", _backup);
        var file = part is "chunks" ? Directory.GetFiles(Path.Combine(_backup, part), "*", SearchOption.AllDirectories).Single()
            : Path.Combine(BackupFiles.Newest(_backup), "blobs.jsonl");
        var good = await File.ReadAllBytesAsync(file);
        var bad = good.ToArray();
        bad[^2] ^= 1;
        await File.WriteAllBytesAsync(file, bad);

        var (checkCode, checkOutput) = await server.RunCommandAsync("check-backup", _backup);
        Assert.Equal(1, checkCode);
        Assert.Contains(message, checkOutput, StringComparison.Ordinal);
        await using var restored = await EmulatorProcess.CreateAsync();
        var (code, output) = await restored.RunCommandAsync("restore", _backup);
        Assert.Equal(1, code);
        Assert.Contains(message, output, StringComparison.Ordinal);

        // The store is still empty, so the repaired backup fits.
        if (part is "chunks")
        {
            File.Delete(file);
            Assert.Contains("of which 1 with 7 bytes are new", await SucceedsAsync(server, "backup", _backup), StringComparison.Ordinal);
            await SucceedsAsync(server, "check-backup", _backup);
        }
        else
        {
            await File.WriteAllBytesAsync(file, good);
        }

        await SucceedsAsync(restored, "restore", _backup);
    }

    /// <summary>The server refuses to start with such a store, so a restore must not make one.</summary>
    [Fact]
    public async Task A_backup_with_another_store_of_the_main_name_is_not_restored()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using (var admin = await Browser.SignedInAsync(server))
            await admin.DoAsync(HttpMethod.Post, "stores", new { name = "secondstore" });
        await SucceedsAsync(server, "backup", _backup);
        await using var restored = await EmulatorProcess.CreateAsync();
        restored.Settings["BLOB_ACCOUNT_NAME"] = "secondstore";
        var (code, output) = await restored.RunCommandAsync("restore", _backup);
        Assert.Equal(1, code);
        Assert.Contains("'secondstore' is already the name of another store", output, StringComparison.Ordinal);
        // The store is still empty.
        restored.Settings["BLOB_ACCOUNT_NAME"] = TestAccount.Name;
        await SucceedsAsync(restored, "restore", _backup);
    }

    [Fact]
    public async Task Content_the_store_has_lost_is_named_and_everything_else_is_saved()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        await container.GetBlobClient("lost").UploadAsync(BinaryData.FromString("lost"));
        await server.Content.LoseAsync((await server.Content.IdsAsync()).Single());
        await container.GetBlobClient("good").UploadAsync(BinaryData.FromString("good"));

        var (code, output) = await server.RunCommandAsync("backup", _backup);
        Assert.Equal(1, code);
        Assert.Contains("is used by box/lost", output, StringComparison.Ordinal);
        await SucceedsAsync(server, "check-backup", _backup);
        await using var restored = await EmulatorProcess.CreateAsync();
        (code, output) = await restored.RunCommandAsync("restore", _backup);
        Assert.Equal(1, code);
        Assert.Contains("is used by box/lost", output, StringComparison.Ordinal);
        await restored.StartAgainAsync();
        var copy = Blobs(restored).GetBlobContainerClient("box");
        Assert.Equal("good", (await copy.GetBlobClient("good").DownloadContentAsync()).Value.Content.ToString());
        await Expect.ErrorAsync(500, "InternalError", () => copy.GetBlobClient("lost").DownloadContentAsync());
    }

    [Fact]
    public async Task Commands_refuse_what_could_lose_or_mix_data()
    {
        await using var server = await EmulatorProcess.StartAsync();
        await NewContainerAsync(server);
        await SucceedsAsync(server, "backup", _backup);
        await RefusesAsync(server, "in use by another", "restore", _backup);
        await RefusesAsync(server, "Usage:", "backup");
        await RefusesAsync(server, "There is no backup 'x'", "check-backup", _backup, "x");
        if (TestDatabase.IsLocal || !TestContent.IsS3)
            await RefusesAsync(server, "inside the data directory", "backup", Path.Combine(server.DataRoot, "backup"));
        Directory.CreateDirectory(_backup + "-2");
        await File.WriteAllTextAsync(Path.Combine(_backup + "-2", "thesis.txt"), "x");
        await RefusesAsync(server, "contains something else", "backup", _backup + "-2");
        await RefusesAsync(server, "no finished backup", "restore", _backup + "-2");

        await server.StopAsync();
        await RefusesAsync(server, "The store is not empty", "restore", _backup);
        await using var other = await EmulatorProcess.StartAsync();
        await RefusesAsync(other, "backups of another store", "backup", _backup);
        Assert.Single(Directory.GetDirectories(Path.Combine(_backup, "snapshots")));
    }

    [Fact]
    public async Task The_next_backup_copies_only_new_content_and_older_ones_stay_usable()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("old"));
        await SucceedsAsync(server, "backup", _backup);
        var first = Path.GetFileName(BackupFiles.Newest(_backup));
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("new"), overwrite: true);
        await container.GetBlobClient("y").UploadAsync(BinaryData.FromString("more"));
        Assert.Contains("of which 2 with 7 bytes are new", await SucceedsAsync(server, "backup", _backup), StringComparison.Ordinal);
        Assert.Contains("of which 0 with 0 bytes are new", await SucceedsAsync(server, "backup", _backup), StringComparison.Ordinal);

        await using var restored = await EmulatorProcess.CreateAsync();
        await SucceedsAsync(restored, "restore", _backup, first);
        await restored.StartAgainAsync();
        var copy = Blobs(restored).GetBlobContainerClient("box");
        Assert.Equal("old", (await copy.GetBlobClient("x").DownloadContentAsync()).Value.Content.ToString());
        Assert.False(await copy.GetBlobClient("y").ExistsAsync());
    }

    private static async Task<string> SucceedsAsync(EmulatorProcess server, params string[] command)
    {
        var (code, output) = await server.RunCommandAsync(command);
        Assert.True(code == 0, output);
        return output;
    }

    private static async Task RefusesAsync(EmulatorProcess server, string message, params string[] command)
    {
        var (code, output) = await server.RunCommandAsync(command);
        Assert.Equal(1, code);
        Assert.Contains(message, output, StringComparison.Ordinal);
    }

    private static async Task KillAfterAsync(EmulatorProcess server, int milliseconds, params string[] command)
    {
        using var process = server.StartCommand(command);
        await Task.Delay(milliseconds);
        if (!process.HasExited)
            process.Kill();
        await process.WaitForExitAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var tries = 0; tries < 600 && !condition(); tries++)
            await Task.Delay(50);
    }

    private static Task<Response<BlobContentInfo>> PutAsync(BlobClient blob, int step) => blob.UploadAsync(BinaryData.FromString($"step {step}"),
        new BlobUploadOptions { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["step"] = $"{step}" } });

    /// <summary>What the content says. The metadata of the blob has to say the same.</summary>
    private static async Task<int> StepAsync(BlobContainerClient container, string name)
    {
        var blob = (await container.GetBlobClient(name).DownloadContentAsync()).Value;
        Assert.Equal("step " + blob.Details.Metadata["step"], blob.Content.ToString());
        return int.Parse(blob.Details.Metadata["step"], CultureInfo.InvariantCulture);
    }

    private static BlobServiceClient Blobs(EmulatorProcess server) => new(server.ConnectionString, StorageFixture.BlobOptions());

    private static async Task<BlobContainerClient> NewContainerAsync(EmulatorProcess server) =>
        (await Blobs(server).CreateBlobContainerAsync("box")).Value;

    /// <summary>A store with rows in every table and a value in every column that can be empty.</summary>
    private static async Task<EmulatorProcess> StartWithEverythingAsync()
    {
        var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        server.Settings["CONTAINER_RETENTION_DAYS"] = "7";
        await server.StartAgainAsync();
        var service = Blobs(server);
        var properties = (await service.GetPropertiesAsync()).Value;
        properties.DeleteRetentionPolicy = new BlobRetentionPolicy { Enabled = true, Days = 5 };
        await service.SetPropertiesAsync(properties);
        await FillBlobsAsync(service);
        await FillLakeAsync(server);
        await FillQueueAndTableAsync(server);
        await FillShareAsync(server);
        await FillAccountsAsync(server);
        return server;
    }

    private static async Task FillBlobsAsync(BlobServiceClient service)
    {
        var gone = await service.CreateBlobContainerAsync("gone");
        await gone.Value.GetBlobClient("in it").UploadAsync(BinaryData.FromString("gone"));
        await gone.Value.DeleteAsync();
        var box = (await service.CreateBlobContainerAsync("box", Azure.Storage.Blobs.Models.PublicAccessType.Blob, new Dictionary<string, string>(StringComparer.Ordinal) { ["Team"] = "a" })).Value;
        await box.GetBlobClient(LongName).UploadAsync(BinaryData.FromString("long name"));
        var replaced = box.GetBlobClient("replaced");
        await replaced.UploadAsync(BinaryData.FromString("one"));
        await replaced.CreateSnapshotAsync();
        await replaced.UploadAsync(BinaryData.FromString("two"), new BlobUploadOptions
        {
            Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = "x" }, HttpHeaders = new BlobHttpHeaders { ContentType = "text/plain", CacheControl = "no-cache" }
        });
        await box.GetBlobClient("deleted").UploadAsync(BinaryData.FromString("deleted"));
        await box.GetBlobClient("deleted").DeleteAsync();
        await box.GetBlobClient("held").UploadAsync(BinaryData.FromString("held"));
        await box.GetBlobClient("held").SetLegalHoldAsync(true);
        await box.GetBlobClient("leased").UploadAsync(BinaryData.FromString("leased"));
        await box.GetBlobClient("leased").GetBlobLeaseClient().AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration);
        var log = box.GetAppendBlobClient("log");
        await log.CreateAsync();
        foreach (var line in new[] { "one\n", "two\n" })
            await log.AppendBlockAsync(new MemoryStream(Encoding.UTF8.GetBytes(line)));
        var disk = box.GetPageBlobClient("disk");
        await disk.CreateAsync(4096, new PageBlobCreateOptions { SequenceNumber = 3 });
        await disk.UploadPagesAsync(new MemoryStream(Enumerable.Repeat((byte)7, 512).ToArray()), 1024);
        await box.GetBlockBlobClient("staged").StageBlockAsync(Convert.ToBase64String("block 1"u8), new MemoryStream("staged"u8.ToArray()));
    }

    private static async Task FillLakeAsync(EmulatorProcess server)
    {
        var lake = new DataLakeFileSystemClient(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}/lake"),
            new Azure.Storage.StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));
        await lake.CreateAsync();
        await lake.GetDirectoryClient("/").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList("user::rwx,group::r-x,other::--x"));
        await (await lake.CreateDirectoryAsync("dir")).Value.GetFileClient("file").UploadAsync(new MemoryStream("in a directory"u8.ToArray()));
    }

    private static async Task FillQueueAndTableAsync(EmulatorProcess server)
    {
        var queue = new QueueClient(server.ConnectionString, "jobs", ClientDefaults.Apply(new QueueClientOptions()));
        await queue.CreateAsync(new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "v" });
        for (var index = 0; index < 12; index++)
            await queue.SendMessageAsync($"job {index} & <more>");
        await queue.ReceiveMessageAsync(TimeSpan.FromHours(1));

        var table = new TableClient(server.ConnectionString, "MixedCase", ClientDefaults.Apply(new TableClientOptions()));
        await table.CreateAsync();
        await table.AddEntityAsync(new TableEntity("Phần 🚲", new string('ỹ', 300)) { ["Number"] = 1L << 60, ["Double"] = 3.0, ["Bytes"] = new byte[] { 0, 255 }, ["Text"] = "a\r\n\"b\"\0" });
    }

    private static async Task FillShareAsync(EmulatorProcess server)
    {
        var share = new ShareClient(server.ConnectionString, "files", ClientDefaults.Apply(new ShareClientOptions()));
        await share.CreateAsync();
        var folder = (await share.CreateDirectoryAsync("Thư mục")).Value;
        var file = folder.GetFileClient("Báo cáo.txt");
        await file.CreateAsync(1000);
        await file.UploadRangeAsync(new HttpRange(100, 5), new MemoryStream("hello"u8.ToArray()));
        await share.CreateSnapshotAsync();
        await file.UploadRangeAsync(new HttpRange(100, 5), new MemoryStream("world"u8.ToArray()));
    }

    private static async Task FillAccountsAsync(EmulatorProcess server)
    {
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = "secondstore" });
        await admin.AddUserAsync(server, "person");
        await admin.AllowAsync("person", "Writer", "box", "blob");
        await admin.AddAppAsync(server, "robot", "Reader", "bo*", store: "secondstore");
        var second = new BlobServiceClient(server.ConnectionStringFor("secondstore", "secondstore", TestAccount.Key), ClientDefaults.Apply(new BlobClientOptions()));
        await (await second.CreateBlobContainerAsync("box")).Value.GetBlobClient("replaced").UploadAsync(BinaryData.FromString("in the other store"));
    }

    private static async Task CheckAccountsAsync(EmulatorProcess server)
    {
        using var person = await Browser.SignedInAsync(server, "person", People.Password);
        Assert.Equal(System.Net.HttpStatusCode.OK, await person.StatusAsync(HttpMethod.Get, $"/api/blob/{TestAccount.Name}/box/replaced"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, await person.StatusAsync(HttpMethod.Get, "/api/blob/secondstore/box/replaced"));
        using var admin = await Browser.SignedInAsync(server);
        var robot = (await admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() is "robot");
        Assert.True(robot.GetProperty("keys")[0].GetProperty("isUsable").GetBoolean());
        var second = new BlobServiceClient(server.ConnectionStringFor("secondstore", "secondstore", TestAccount.Key), ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Equal("in the other store", (await second.GetBlobContainerClient("box").GetBlobClient("replaced").DownloadContentAsync()).Value.Content.ToString());
    }

    private static async Task CheckAsync(EmulatorProcess server)
    {
        await CheckAccountsAsync(server);
        var box = Blobs(server).GetBlobContainerClient("box");
        Assert.Equal("long name", (await box.GetBlobClient(LongName).DownloadContentAsync()).Value.Content.ToString());
        await box.GetBlobClient("deleted").UndeleteAsync();
        await Expect.ErrorAsync(409, "BlobImmutableDueToLegalHold", () => box.GetBlobClient("held").DeleteAsync());
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => box.GetBlobClient("leased").DeleteAsync());
        await box.GetBlockBlobClient("staged").CommitBlockListAsync([Convert.ToBase64String("block 1"u8)]);
        Assert.Equal("staged", (await box.GetBlobClient("staged").DownloadContentAsync()).Value.Content.ToString());

        var queue = new QueueClient(server.ConnectionString, "jobs", ClientDefaults.Apply(new QueueClientOptions()));
        // The first one was received before the backup and is still hidden.
        var messages = (await queue.ReceiveMessagesAsync(32)).Value;
        Assert.Equal(Enumerable.Range(1, 11).Select(index => $"job {index} & <more>"), messages.Select(message => message.MessageText));
        var table = new TableClient(server.ConnectionString, "mixedcase", ClientDefaults.Apply(new TableClientOptions()));
        Assert.Equal(3.0, (await table.GetEntityAsync<TableEntity>("Phần 🚲", new string('ỹ', 300))).Value["Double"]);
        var share = new ShareClient(server.ConnectionString, "files", ClientDefaults.Apply(new ShareClientOptions()));
        var content = (await share.GetDirectoryClient("thư MỤC").GetFileClient("báo cáo.TXT").DownloadAsync()).Value.Content;
        using var reader = new StreamReader(content);
        Assert.Equal("world", (await reader.ReadToEndAsync()).Substring(100, 5));
    }
}
