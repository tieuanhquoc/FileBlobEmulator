using System.IO.Compression;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>
/// Fixtures/store-version-1.zip was written on 2026-12-24 by the server of commit 56535fe, the only release with
/// schema version 1, and store-version-2.zip on 2026-12-25 by the server of commit e49753c, with the same content. They
/// are not generated here, because then they would show what the current code believes those versions looked like.
/// </summary>
public sealed class UpgradeTests
{
    [Theory]
    [InlineData("store-version-1.zip")]
    [InlineData("store-version-2.zip")]
    public async Task A_store_of_an_older_version_opens_with_everything_in_it(string fixture)
    {
        Assert.SkipUnless(TestDatabase.IsLocal && !TestContent.IsS3, "The stores were written with files and SQLite.");
        await using var server = await EmulatorProcess.CreateAsync();
        await ZipFile.ExtractToDirectoryAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), server.DataRoot);
        await server.StartAgainAsync();
        await CheckBlobsAsync(server);
        await CheckQueueAndTableAsync(server);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);

        // The second start finds the new version.
        await server.StartAgainAsync();
        await ChangeAsync(server);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    private static async Task CheckBlobsAsync(EmulatorProcess server)
    {
        var service = new BlobServiceClient(server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Equal("https://old.example", (await service.GetPropertiesAsync()).Value.Cors.Single().AllowedOrigins);
        var container = service.GetBlobContainerClient("old");
        var properties = (await container.GetPropertiesAsync()).Value;
        Assert.Equal(("a", PublicAccessType.Blob), (properties.Metadata["team"], properties.PublicAccess));

        var listed = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots | BlobStates.Uncommitted }).ToListAsync();
        Assert.Equal(["blocks", "copy", "dir/tiếng Việt.txt", "dir/tiếng Việt.txt", "disk", "log", new string('n', 900), "staged"],
            listed.Select(blob => blob.Name));
        var versioned = container.GetBlobClient("dir/tiếng Việt.txt");
        Assert.Equal("first", await ReadAsync(versioned.WithSnapshot(listed[2].Snapshot)));
        Assert.Equal("second", await ReadAsync(versioned));
        Assert.Equal("v", (await versioned.GetPropertiesAsync()).Value.Metadata["k"]);
        Assert.Equal("dir/tiếng Việt.txt", (await service.FindBlobsByTagsAsync("project = 'x'").ToListAsync()).Single().BlobName);
        Assert.Equal("block a,block b", await ReadAsync(container.GetBlobClient("blocks")));
        Assert.Equal("block a,block b", await ReadAsync(container.GetBlobClient("copy")));
        Assert.Equal("line 1\nline 2\n", await ReadAsync(container.GetBlobClient("log")));
        Assert.Equal("long name", await ReadAsync(container.GetBlobClient(new string('n', 900))));
        var disk = (await container.GetBlobClient("disk").DownloadContentAsync()).Value.Content.ToArray();
        Assert.Equal([.. new byte[1024], .. Enumerable.Repeat((byte)7, 512), .. new byte[2560]], disk);

        // Blocks that were staged before the upgrade can be committed after it.
        var staged = container.GetBlockBlobClient("staged");
        await staged.CommitBlockListAsync([(await staged.GetBlockListAsync(BlockListTypes.Uncommitted)).Value.UncommittedBlocks.Single().Name]);
        Assert.Equal("staged", await ReadAsync(container.GetBlobClient("staged")));
    }

    private static async Task CheckQueueAndTableAsync(EmulatorProcess server)
    {
        var queue = new QueueClient(server.ConnectionString, "old-queue", ClientDefaults.Apply(new QueueClientOptions()));
        Assert.Equal(["m1", "m2", "m3"], (await queue.PeekMessagesAsync(32)).Value.Select(message => message.Body.ToString()));
        // Table names do not depend on case, and a listing returns the spelling of the creation.
        var tables = new TableServiceClient(server.ConnectionString, ClientDefaults.Apply(new TableClientOptions()));
        Assert.Equal("MixedCase", (await tables.QueryAsync().ToListAsync()).Single().Name);
        var rows = await tables.GetTableClient("mixedcase").QueryAsync<TableEntity>().ToListAsync();
        Assert.Equal(["P/2", "p/1", "p/é", "q'/"], rows.Select(row => row.GetString("Value")));
        Assert.All(rows, row => Assert.Equal(long.MaxValue, row.GetInt64("Long")));
    }

    private static async Task ChangeAsync(EmulatorProcess server)
    {
        var container = new BlobContainerClient(server.ConnectionString, "old", ClientDefaults.Apply(new BlobClientOptions()));
        await container.GetBlobClient("blocks").DeleteAsync();
        Assert.Equal("block a,block b", await ReadAsync(container.GetBlobClient("copy")));
        await container.GetBlobClient("dir/tiếng Việt.txt").UploadAsync(new BinaryData("third"), overwrite: true);
        Assert.Equal("third", await ReadAsync(container.GetBlobClient("dir/tiếng Việt.txt")));
        var table = new TableClient(server.ConnectionString, "MIXEDCASE", ClientDefaults.Apply(new TableClientOptions()));
        await table.UpsertEntityAsync(new TableEntity("p", "1") { ["Value"] = "changed" }, TableUpdateMode.Replace);
        Assert.Equal("changed", (await table.GetEntityAsync<TableEntity>("p", "1")).Value.GetString("Value"));
    }

    private static async Task<string> ReadAsync(BlobBaseClient blob) => (await blob.DownloadContentAsync()).Value.Content.ToString();
}
