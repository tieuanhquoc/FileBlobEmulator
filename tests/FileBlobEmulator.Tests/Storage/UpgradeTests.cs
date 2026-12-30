using System.IO.Compression;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;
using DataLakeGetPathsOptions = Azure.Storage.Files.DataLake.Models.DataLakeGetPathsOptions;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>
/// Fixtures/store-version-1.zip was written on 2026-12-24 by the server of commit 56535fe, the only release with
/// schema version 1, store-version-2.zip on 2026-12-25 by the server of commit e49753c, and store-version-3.zip on
/// 2026-12-28 by the server of commit 4ebb27e, all with the same content. store-version-3-s3.zip is from that server too,
/// with the objects of the bucket in the folder objects. store-version-4.zip was written on 2026-12-30 by the server of
/// commit ae0897a, with a file share and a file system on top. They are not generated here, because then they would show what the current code believes those versions looked like.
/// </summary>
public sealed class UpgradeTests
{
    [Theory]
    [InlineData("store-version-1.zip")]
    [InlineData("store-version-2.zip")]
    [InlineData("store-version-3.zip")]
    [InlineData("store-version-4.zip")]
    public async Task A_store_of_an_older_version_opens_with_everything_in_it(string fixture)
    {
        Assert.SkipUnless(TestDatabase.IsLocal && !TestContent.IsS3, "The stores were written with files and SQLite.");
        await using var server = await EmulatorProcess.CreateAsync();
        await ZipFile.ExtractToDirectoryAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), server.DataRoot);
        await server.StartAgainAsync();
        await CheckBlobsAsync(server);
        await CheckQueueAndTableAsync(server);
        if (fixture is "store-version-4.zip")
            await CheckShareAndLakeAsync(server);
        await CheckStoresAsync(server);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);

        // The second start finds the new version.
        await server.StartAgainAsync();
        await ChangeAsync(server);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    /// <summary>Version 4 stores where each object is. Older objects stay where they are, and are deleted there.</summary>
    [Fact]
    public async Task A_store_of_an_older_version_in_S3_opens_with_everything_in_it()
    {
        Assert.SkipUnless(TestDatabase.IsLocal && TestContent.IsS3, "The store was written with S3 and SQLite.");
        await using var server = await EmulatorProcess.CreateAsync();
        var content = (S3Content)server.Content;
        await ZipFile.ExtractToDirectoryAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "store-version-3-s3.zip"), server.DataRoot);
        var objects = Path.Combine(server.DataRoot, "objects");
        foreach (var path in Directory.GetFiles(objects, "*", SearchOption.AllDirectories))
            await content.PutFileAsync(Path.GetRelativePath(objects, path), path);
        // The old server ended before it could delete this.
        const string released = "0123456789abcdef0123456789abcdef";
        await content.PutAsync("chunks/" + released, "released");
        server.Database.Run($"INSERT INTO pending_deletes(chunk_id) VALUES('{released}')");

        await server.StartAgainAsync();
        await CheckBlobsAsync(server);
        await CheckQueueAndTableAsync(server);
        await CheckStoresAsync(server);
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.All(await content.KeysAsync(), key => Assert.StartsWith("chunks/", key, StringComparison.Ordinal));

        await server.StartAgainAsync();
        await ChangeAsync(server);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Single(await content.KeysAsync(), key => key.StartsWith("old/dir/tiếng Việt.txt~", StringComparison.Ordinal));
        (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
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

    /// <summary>The first versions had neither.</summary>
    private static async Task CheckShareAndLakeAsync(EmulatorProcess server)
    {
        var share = new ShareClient(server.ConnectionString, "old-share", ClientDefaults.Apply(new ShareClientOptions()));
        using var file = new StreamReader((await share.GetDirectoryClient("docs").GetFileClient("NOTE.txt").DownloadAsync()).Value.Content);
        Assert.Equal("from file", await file.ReadToEndAsync());
        var lake = new DataLakeServiceClient(server.ConnectionString, ClientDefaults.Apply(new DataLakeClientOptions())).GetFileSystemClient("old-lake");
        Assert.Equal(["data", "data/part.csv", "empty"], (await lake.GetPathsAsync(new DataLakeGetPathsOptions { Recursive = true }).ToListAsync()).Select(path => path.Name));
    }

    /// <summary>What there was belongs to the main store, and others can be added.</summary>
    private static async Task CheckStoresAsync(EmulatorProcess server)
    {
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = "secondstore" });
        var second = new BlobServiceClient(server.ConnectionStringFor("secondstore", "secondstore", TestAccount.Key), ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Empty(await second.GetBlobContainersAsync().ToListAsync());
        Assert.Empty((await second.GetPropertiesAsync()).Value.Cors);
        await second.CreateBlobContainerAsync("old");
        await second.GetBlobContainerClient("old").GetBlobClient("blocks").UploadAsync(new BinaryData("of the second"));
        var app = new BlobServiceClient(await admin.AddAppAsync(server, "app", "Reader", "old"), ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Equal("block a,block b", await ReadAsync(app.GetBlobContainerClient("old").GetBlobClient("blocks")));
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
