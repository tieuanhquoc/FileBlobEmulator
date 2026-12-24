using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>The only job that deletes anything on its own. It may touch blocks that were never committed, nothing else.</summary>
public sealed class UncommittedBlockTests
{
    [Fact]
    public async Task Only_abandoned_blocks_expire()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = new BlobContainerClient(server.ConnectionString, "blocks", ClientDefaults.Apply(new BlobClientOptions()));
        await container.CreateAsync();
        var content = Expect.RandomBytes(300_000);
        var committed = container.GetBlockBlobClient("committed");
        await StageAsync(committed, "a", content);
        await committed.CommitBlockListAsync([Id("a")]);
        await committed.CreateSnapshotAsync();
        await StageAsync(committed, "abandoned", content);
        var active = container.GetBlockBlobClient("active");
        await StageAsync(active, "old", content);
        await StageAsync(active, "recent", content);
        var abandoned = container.GetBlockBlobClient("abandoned");
        await StageAsync(abandoned, "x", content);
        await StageAsync(abandoned, "y", content);

        await server.StopAsync();
        AgeAllBlocksExcept(server, Id("recent"));
        await server.StartAgainAsync();

        // The job runs when the server starts, but not before it answers.
        for (var attempt = 0; attempt < 100 && await CountAsync(container) > 1; attempt++)
            await Task.Delay(50);
        Assert.Equal(1, await CountAsync(container));
        Assert.Empty((await committed.GetBlockListAsync(BlockListTypes.Uncommitted)).Value.UncommittedBlocks);
        Assert.Equal(content, (await committed.DownloadContentAsync()).Value.Content.ToArray());
        // An upload that is still running keeps its early blocks.
        await active.CommitBlockListAsync([Id("old"), Id("recent")]);
        Assert.Equal(content.Concat(content), (await active.DownloadContentAsync()).Value.Content.ToArray());
    }

    /// <summary>Blobs that consist of uncommitted blocks only.</summary>
    private static async Task<int> CountAsync(BlobContainerClient container) =>
        (await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Uncommitted }).ToListAsync()).Count(blob => blob.Name is not "committed");

    private static void AgeAllBlocksExcept(EmulatorProcess server, string blockId)
    {
        using var connection = server.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE blocks SET created = created - @age WHERE block_id <> @id";
        foreach (var (name, value) in new[] { ("@age", TimeSpan.FromDays(8).Ticks), ("@id", TestDatabase.Key(blockId)) })
        {
            var parameter = command.CreateParameter();
            (parameter.ParameterName, parameter.Value) = (name, value);
            command.Parameters.Add(parameter);
        }

        Assert.Equal(4, command.ExecuteNonQuery());
    }

    private static async Task StageAsync(BlockBlobClient blob, string id, byte[] content) => await blob.StageBlockAsync(Id(id), new MemoryStream(content));

    private static string Id(string name) => Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(name.PadRight(12)));
}
