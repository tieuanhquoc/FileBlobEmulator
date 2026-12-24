using System.Diagnostics;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Import;

/// <summary>
/// Runs the importer between two servers. The source is this emulator unless IMPORT_TEST_SOURCE names another one,
/// for example an Azurite with an empty data directory.
/// </summary>
public sealed class ImporterTests : IAsyncLifetime
{
    private readonly string _name = "import-" + Guid.NewGuid().ToString("N");
    private EmulatorProcess? _ownSource;
    private EmulatorProcess _targetServer = null!;
    private string _source = null!;

    public async ValueTask InitializeAsync()
    {
        _targetServer = await EmulatorProcess.StartAsync();
        _source = Environment.GetEnvironmentVariable("IMPORT_TEST_SOURCE") ?? "";
        if (_source.Length > 0)
            return;
        _ownSource = await EmulatorProcess.StartAsync();
        _source = _ownSource.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        await _targetServer.DisposeAsync();
        if (_ownSource is not null)
            await _ownSource.DisposeAsync();
    }

    [Fact]
    public async Task Everything_arrives_and_a_second_run_changes_nothing()
    {
        var large = Expect.RandomBytes(9 * 1024 * 1024 + 17);
        await FillSourceAsync(large);
        var (exitCode, output) = await RunAsync();
        Assert.True(exitCode == 0, output);
        await CheckBlobsAsync(large);
        await CheckQueueAndTableAsync();

        // Only the queue is left out the second time, because its messages would be there twice.
        (exitCode, output) = await RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains("not copied: 1", output, StringComparison.Ordinal);
        Assert.Contains("blobs already there: 7", output, StringComparison.Ordinal);
    }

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
        var table = new TableClient(_source, "T" + _name[7..]);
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
        var entity = (await new TableClient(_targetServer.ConnectionString, "T" + _name[7..]).GetEntityAsync<TableEntity>("p'1", "r 1")).Value;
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
        var (exitCode, output) = await RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains($"NOT COPIED  {_name}/a", output, StringComparison.Ordinal);
        Assert.Equal("target", (await to.GetBlobClient("a").DownloadContentAsync()).Value.Content.ToString());
        (exitCode, output) = await RunAsync("--overwrite");
        Assert.True(exitCode == 0, output);
        Assert.Equal("source", (await to.GetBlobClient("a").DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task Unreadable_blobs_are_reported_and_the_rest_is_copied()
    {
        Assert.SkipWhen(_ownSource is null, "Only possible when the files of the source are at hand.");
        var from = new BlobContainerClient(_source, _name);
        await from.CreateAsync();
        await from.GetBlobClient("good").UploadAsync(new BinaryData("good"));
        await from.GetBlobClient("lost").UploadAsync(new BinaryData("lost"));
        var damaged = Directory.EnumerateFiles(_ownSource!.DataRoot, "*", SearchOption.AllDirectories)
            .Single(path => new FileInfo(path).Length == 4 && File.ReadAllText(path) is "lost");
        File.Delete(damaged);
        var (exitCode, output) = await RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains($"NOT COPIED  {_name}/lost", output, StringComparison.Ordinal);
        var names = await new BlobContainerClient(_targetServer.ConnectionString, _name).GetBlobsAsync().ToListAsync();
        Assert.Equal(["good"], names.Select(blob => blob.Name));
    }

    private async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "AzuriteImporter.dll"), .. arguments])
        {
            UseShellExecute = false, RedirectStandardOutput = true
        };
        start.Environment["IMPORT_SOURCE"] = _source;
        start.Environment["IMPORT_TARGET"] = _targetServer.ConnectionString;
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }
}
