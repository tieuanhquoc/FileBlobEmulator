using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>
/// Migrates between two servers. The source is this emulator unless MIGRATION_TEST_SOURCE names another one,
/// for example an Azurite with an empty data directory.
/// </summary>
public sealed class AccountMigrationTests : IAsyncLifetime
{
    private readonly string _name = "migrate-" + Guid.NewGuid().ToString("N");
    private string Table => "T" + _name[8..];
    private EmulatorProcess? _ownSource;
    private EmulatorProcess _targetServer = null!;
    private string _source = null!;
    private Migrator _migrator = null!;

    public async ValueTask InitializeAsync()
    {
        _targetServer = await EmulatorProcess.StartAsync();
        _source = Environment.GetEnvironmentVariable("MIGRATION_TEST_SOURCE") ?? "";
        if (_source.Length == 0)
        {
            _ownSource = await EmulatorProcess.StartAsync();
            _source = _ownSource.ConnectionString;
        }

        // Another server may hold what other tests left there.
        _migrator = new Migrator(_source, _targetServer.ConnectionString, "--include", _name);
    }

    public async ValueTask DisposeAsync()
    {
        _migrator.Dispose();
        await _targetServer.DisposeAsync();
        if (_ownSource is not null)
            await _ownSource.DisposeAsync();
    }

    [Fact]
    public async Task Everything_arrives_and_a_second_run_changes_nothing()
    {
        var large = Expect.RandomBytes(9 * 1024 * 1024 + 17);
        await FillSourceAsync(large);
        Assert.Contains("40, stay in the source", await _migrator.SucceedsAsync("--dry-run", "--include", Table), StringComparison.Ordinal);
        Assert.Empty(await new BlobServiceClient(_targetServer.ConnectionString).GetBlobContainersAsync().ToListAsync());
        var output = await _migrator.SucceedsAsync("--queue-messages", "--include", Table);
        Assert.Contains("blobs: 7", output, StringComparison.Ordinal);
        await CheckBlobsAsync(large);
        await CheckQueueAndTableAsync();

        output = await _migrator.SucceedsAsync("--include", Table);
        Assert.Contains("blobs unchanged since the last run: 7", output, StringComparison.Ordinal);
        Assert.Contains("entities unchanged since the last run: 1", output, StringComparison.Ordinal);

        // Without the journal, everything is read and compared.
        File.Delete(_migrator.Journal);
        output = await _migrator.SucceedsAsync("--include", Table);
        Assert.Contains("blobs already there: 7", output, StringComparison.Ordinal);
        Assert.Contains("entities already there: 1", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_later_run_brings_what_changed_and_keeps_what_others_wrote()
    {
        var from = new BlobContainerClient(_source, _name);
        var to = new BlobContainerClient(_targetServer.ConnectionString, _name);
        await from.CreateAsync();
        foreach (var name in new[] { "same", "many//slashes/", "changed", "tagged", "gone", "touched", "log" })
            await from.GetBlobClient(name).UploadAsync(new BinaryData("1 " + name));
        var table = new TableClient(_source, Table);
        await table.CreateAsync();
        await table.AddEntityAsync(new TableEntity("p", "r") { ["Value"] = 1 });
        await _migrator.SucceedsAsync("--include", Table);

        await from.GetBlobClient("changed").UploadAsync(new BinaryData("2"), overwrite: true);
        await from.GetBlobClient("changed").CreateSnapshotAsync();
        await from.GetBlobClient("tagged").SetTagsAsync(new Dictionary<string, string> { ["a"] = "b" });
        await from.GetBlobClient("gone").DeleteAsync();
        await from.GetBlobClient("touched").UploadAsync(new BinaryData("2"), overwrite: true);
        await from.GetBlobClient("log").DeleteAsync();
        await from.GetAppendBlobClient("log").CreateAsync();
        await from.GetAppendBlobClient("log").AppendBlockAsync(new BinaryData("appended").ToStream());
        await table.UpsertEntityAsync(new TableEntity("p", "r") { ["Value"] = 2 });
        await to.GetBlobClient("touched").UploadAsync(new BinaryData("by a user"), overwrite: true);

        var (exitCode, output) = await _migrator.RunAsync("--include", Table);
        Assert.Equal(2, exitCode);
        Assert.Contains("not copied: 1", output, StringComparison.Ordinal);
        Assert.Contains($"NOT COPIED  {_name}/touched", output, StringComparison.Ordinal);
        Assert.Contains($"{_name}/gone is no longer in the source", output, StringComparison.Ordinal);
        Assert.Contains("blobs unchanged since the last run: 2", output, StringComparison.Ordinal);
        Assert.Equal(("2", "by a user", "1 gone", "appended"),
            (await ReadAsync(to, "changed"), await ReadAsync(to, "touched"), await ReadAsync(to, "gone"), await ReadAsync(to, "log")));
        Assert.Equal(2, (await to.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = "changed" }).ToListAsync()).Count);
        Assert.Equal("b", (await to.GetBlobClient("tagged").GetTagsAsync()).Value.Tags["a"]);
        Assert.Equal(2, (await new TableClient(_targetServer.ConnectionString, Table).GetEntityAsync<TableEntity>("p", "r")).Value["Value"]);
    }

    [Fact]
    public async Task Two_sources_for_one_container_do_not_replace_each_other()
    {
        var names = new[] { _name + "-1", _name + "-2" };
        foreach (var name in names)
        {
            await new BlobContainerClient(_source, name).CreateAsync();
            await new BlobContainerClient(_source, name).GetBlobClient("same").UploadAsync(new BinaryData(name));
        }

        using var migrator = new Migrator(_source, _targetServer.ConnectionString, "--container", "both");
        await migrator.SucceedsAsync("--include", names[0]);
        var (exitCode, output) = await migrator.RunAsync("--include", names[1]);
        Assert.Equal(2, exitCode);
        Assert.Contains($"NOT COPIED  {names[1]}/same", output, StringComparison.Ordinal);
        Assert.Equal(names[0], await ReadAsync(new BlobContainerClient(_targetServer.ConnectionString, "both"), "same"));
    }

    [Fact]
    public async Task A_name_that_is_not_in_the_source_is_reported()
    {
        await new BlobContainerClient(_source, _name).CreateAsync();
        using var migrator = new Migrator(_source, _targetServer.ConnectionString, "--include", _name, "--include", "typo");
        var (exitCode, output) = await migrator.RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains("NOT COPIED  typo", output, StringComparison.Ordinal);
        Assert.Contains("not copied: 1", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_that_was_killed_is_continued()
    {
        var from = new BlobContainerClient(_source, _name);
        await from.CreateAsync();
        var content = Expect.RandomBytes(5 * 1024 * 1024);
        for (var index = 0; index < 60; index++)
        {
            if (index % 2 == 0)
            {
                await from.GetBlobClient($"{index}").UploadAsync(new BinaryData(content));
                if (index % 4 == 0)
                    continue;
                await from.GetBlobClient($"{index}").CreateSnapshotAsync();
                await from.GetBlobClient($"{index}").UploadAsync(new BinaryData(content.AsMemory(1)), overwrite: true);
                continue;
            }

            if (index % 4 == 1)
            {
                await from.GetPageBlobClient($"{index}").CreateAsync(8 * 1024 * 1024);
                await from.GetPageBlobClient($"{index}").UploadPagesAsync(new MemoryStream(content, 0, 4 * 1024 * 1024), 0);
                continue;
            }

            var log = from.GetAppendBlobClient($"{index}");
            await log.CreateAsync();
            await log.AppendBlockAsync(new MemoryStream(content, 0, 3_000_000));
            await log.AppendBlockAsync(new MemoryStream(content, 0, 3_000_000));
        }

        for (var delay = 700; delay < 1600; delay += 200)
        {
            using var process = _migrator.Start();
            await Task.Delay(delay);
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync();
        }

        await _migrator.SucceedsAsync();
        Assert.Contains("blobs unchanged since the last run: 60", await _migrator.SucceedsAsync(), StringComparison.Ordinal);
        File.Delete(_migrator.Journal);
        Assert.Contains("blobs already there: 60", await _migrator.SucceedsAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_only_sas_for_one_container_is_enough()
    {
        Assert.SkipWhen(_ownSource is null, "Azurite shows tags without the permission for them.");
        var from = new BlobContainerClient(_source, _name);
        await from.CreateAsync();
        await new BlobContainerClient(_source, _name + "-other").CreateAsync();
        await from.GetBlobClient("dir/a b#").UploadAsync(new BinaryData("x"), new BlobUploadOptions { Tags = new Dictionary<string, string> { ["k"] = "v" } });
        foreach (var (permissions, problems) in new[]
                 {
                     (Azure.Storage.Sas.BlobContainerSasPermissions.Read | Azure.Storage.Sas.BlobContainerSasPermissions.List, 2),
                     (Azure.Storage.Sas.BlobContainerSasPermissions.Read | Azure.Storage.Sas.BlobContainerSasPermissions.List | Azure.Storage.Sas.BlobContainerSasPermissions.Tag, 1)
                 })
        {
            using var migrator = new Migrator(from.GenerateSasUri(permissions, DateTimeOffset.UtcNow.AddHours(1)).ToString(), _targetServer.ConnectionString);
            var (exitCode, output) = await migrator.RunAsync("--container", $"copy-{problems}");
            Assert.True(exitCode == 2 && output.Contains($"not copied: {problems}", StringComparison.Ordinal), output);
            Assert.DoesNotContain("sig=", output + await File.ReadAllTextAsync(migrator.Journal), StringComparison.Ordinal);
            var copy = new BlobContainerClient(_targetServer.ConnectionString, $"copy-{problems}");
            Assert.Equal("x", await ReadAsync(copy, "dir/a b#"));
            Assert.Equal(2 - problems, (await copy.GetBlobClient("dir/a b#").GetTagsAsync()).Value.Tags.Count);
        }
    }

    private static async Task<string> ReadAsync(BlobContainerClient container, string name) =>
        (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString();

    private async Task FillSourceAsync(byte[] large)
    {
        var container = new BlobContainerClient(_source, _name);
        await container.CreateAsync(PublicAccessType.Blob, new Dictionary<string, string> { ["team"] = "a" });
        await container.GetBlobClient("dir/tiếng Việt #1.bin").UploadAsync(new BinaryData(large), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "image/png", CacheControl = "no-store", ContentDisposition = "inline" },
            Metadata = new Dictionary<string, string> { ["k"] = "v" }, Tags = new Dictionary<string, string> { ["project"] = "x y" }
        });
        var versioned = container.GetBlobClient("versioned.txt");
        await versioned.UploadAsync(new BinaryData("one"));
        await versioned.CreateSnapshotAsync();
        await versioned.UploadAsync(new BinaryData("two"), overwrite: true);
        // Snapshots of blobs that were not touched afterwards, one of them on the last name of the container.
        foreach (var name in new[] { "kept", "zz-last" })
        {
            await container.GetBlobClient(name).UploadAsync(new BinaryData(name));
            await container.GetBlobClient(name).CreateSnapshotAsync();
        }

        await container.GetBlobClient("empty").UploadAsync(new BinaryData(""));
        var append = container.GetAppendBlobClient("log");
        await append.CreateAsync();
        await append.AppendBlockAsync(new BinaryData("line 1\n").ToStream());
        await append.AppendBlockAsync(new BinaryData("line 2\n").ToStream());
        var page = container.GetPageBlobClient("disk");
        await page.CreateAsync(10 * 1024 * 1024);
        await page.UploadPagesAsync(new MemoryStream(large, 0, 1024), 8 * 1024 * 1024);

        var queue = new QueueClient(_source, _name);
        await queue.CreateAsync();
        for (var index = 0; index < 40; index++)
            await queue.SendMessageAsync($"message {index}");
        var table = new TableClient(_source, Table);
        await table.CreateAsync();
        var row = new TableEntity("p'1", "r 1") { ["Long"] = long.MaxValue, ["Bytes"] = new byte[] { 1, 2 }, ["When"] = DateTimeOffset.UnixEpoch, ["Text"] = "é" };
        await table.AddEntityAsync(row);
    }

    private async Task CheckBlobsAsync(byte[] large)
    {
        var copy = new BlobContainerClient(_targetServer.ConnectionString, _name);
        var containerProperties = (await copy.GetPropertiesAsync()).Value;
        Assert.Equal(("a", PublicAccessType.Blob), (containerProperties.Metadata["team"], containerProperties.PublicAccess));
        var copied = (await copy.GetBlobClient("dir/tiếng Việt #1.bin").DownloadContentAsync()).Value;
        Assert.Equal(large, copied.Content.ToArray());
        Assert.Equal(("image/png", "no-store", "inline", "v"),
            (copied.Details.ContentType, copied.Details.CacheControl, copied.Details.ContentDisposition, copied.Details.Metadata["k"]));
        Assert.Equal("x y", (await copy.GetBlobClient("dir/tiếng Việt #1.bin").GetTagsAsync()).Value.Tags["project"]);
        var versions = await copy.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = "versioned.txt" }).ToListAsync();
        Assert.Equal("one", (await copy.GetBlobClient("versioned.txt").WithSnapshot(versions[0].Snapshot).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal("two", (await copy.GetBlobClient("versioned.txt").DownloadContentAsync()).Value.Content.ToString());
        foreach (var name in new[] { "kept", "zz-last" })
            Assert.Equal(2, (await copy.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = name }).ToListAsync()).Count);
        Assert.Equal("line 1\nline 2\n", (await copy.GetBlobClient("log").DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(BlobType.Append, (await copy.GetBlobClient("log").GetPropertiesAsync()).Value.BlobType);
        var pages = (await copy.GetBlobClient("disk").DownloadContentAsync()).Value.Content.ToArray();
        Assert.Equal((10 * 1024 * 1024, large[0], large[1023]), (pages.Length, pages[8 * 1024 * 1024], pages[8 * 1024 * 1024 + 1023]));
    }

    private async Task CheckQueueAndTableAsync()
    {
        var messages = new List<string>();
        var queueCopy = new QueueClient(_targetServer.ConnectionString, _name);
        while ((await queueCopy.ReceiveMessagesAsync(32)).Value is { Length: > 0 } batch)
            messages.AddRange(batch.Select(message => message.Body.ToString()));
        Assert.Equal(Enumerable.Range(0, 40).Select(index => $"message {index}"), messages);
        Assert.Equal(32, (await new QueueClient(_source, _name).PeekMessagesAsync(32)).Value.Length);
        var entity = (await new TableClient(_targetServer.ConnectionString, Table).GetEntityAsync<TableEntity>("p'1", "r 1")).Value;
        Assert.Equal((long.MaxValue, "é"), (entity["Long"], entity["Text"]));
    }

    [Fact]
    public async Task Different_data_in_the_target_is_kept_unless_told_otherwise()
    {
        var from = new BlobContainerClient(_source, _name);
        var to = new BlobContainerClient(_targetServer.ConnectionString, _name);
        await from.CreateAsync();
        await to.CreateAsync();
        await from.GetBlobClient("a").UploadAsync(new BinaryData("source"));
        await to.GetBlobClient("a").UploadAsync(new BinaryData("target"));
        var (exitCode, output) = await _migrator.RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains($"NOT COPIED  {_name}/a", output, StringComparison.Ordinal);
        Assert.Equal("target", (await to.GetBlobClient("a").DownloadContentAsync()).Value.Content.ToString());
        (exitCode, output) = await _migrator.RunAsync("--overwrite");
        Assert.True(exitCode == 0, output);
        Assert.Equal("source", (await to.GetBlobClient("a").DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task Unreadable_blobs_are_reported_and_the_rest_is_copied()
    {
        Assert.SkipWhen(_ownSource is null, "Only possible when the content of the source is at hand.");
        var from = new BlobContainerClient(_source, _name);
        await from.CreateAsync();
        await from.GetBlobClient("good").UploadAsync(new BinaryData("good"));
        var content = _ownSource!.Content;
        var others = await content.IdsAsync();
        await from.GetBlobClient("lost").UploadAsync(new BinaryData("lost"));
        await content.LoseAsync((await content.IdsAsync()).Except(others, StringComparer.Ordinal).Single());
        var (exitCode, output) = await _migrator.RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains($"NOT COPIED  {_name}/lost", output, StringComparison.Ordinal);
        var names = await new BlobContainerClient(_targetServer.ConnectionString, _name).GetBlobsAsync().ToListAsync();
        Assert.Equal(["good"], names.Select(blob => blob.Name));
    }
}
