using System.Collections.Concurrent;
using System.Security.Cryptography;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>What has to survive a crash, a restart, and heavy parallel overwriting and deleting.</summary>
public sealed class DurabilityTests
{
    [Fact]
    public async Task Acknowledged_writes_survive_a_killed_process()
    {
        await using var server = await EmulatorProcess.StartAsync();
        await Client(server).CreateBlobContainerAsync("kill");
        var acknowledged = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        const int rounds = 6, parallelWriters = 12;
        for (var round = 0; round < rounds; round++)
        {
            var container = Client(server).GetBlobContainerClient("kill");
            var writers = Enumerable.Range(0, parallelWriters).Select(writer => Task.Run(() => WriteUntilKilledAsync(container, round, writer, acknowledged))).ToList();
            await Task.Delay(Random.Shared.Next(200, 900));
            await server.KillAsync();
            await Task.WhenAll(writers);
            await server.StartAgainAsync();
        }

        Assert.True(acknowledged.Count > 100, $"Only {acknowledged.Count} writes happened, too few to prove anything.");
        await CheckContentAsync(Client(server).GetBlobContainerClient("kill"), acknowledged);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, TestContent.IsS3 ? rounds * parallelWriters : 0);
    }

    private static async Task WriteUntilKilledAsync(BlobContainerClient container, int round, int writer, ConcurrentDictionary<string, byte[]> acknowledged)
    {
        try
        {
            for (var index = 0; ; index++)
            {
                var name = $"{round}/{writer}/{index}";
                var data = Expect.RandomBytes(Random.Shared.Next(1, 60_000));
                if (index % 3 == 0)
                {
                    var blob = container.GetBlockBlobClient(name);
                    await blob.StageBlockAsync("AAAA", new MemoryStream(data));
                    await blob.CommitBlockListAsync(["AAAA"]);
                }
                else
                {
                    await container.GetBlobClient(name).UploadAsync(new BinaryData(data));
                }

                acknowledged[name] = SHA256.HashData(data);
            }
        }
        catch (RequestFailedException)
        {
            // The server is gone. The write that failed was never acknowledged, so it may or may not exist.
        }
    }

    /// <summary>
    /// The way Azurite loses data: its collector reads the references page by page while they change. Here the same
    /// names exist in many containers, and content is shared through copies and snapshots while it is replaced.
    /// </summary>
    [Fact]
    public async Task Parallel_overwrites_copies_and_deletes_lose_nothing()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var service = Client(server);
        var expected = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            var container = (await service.CreateBlobContainerAsync($"same-names-{worker}")).Value;
            for (var round = 0; round < 60; round++)
            {
                var name = $"blob-{round % 7}";
                var data = Expect.RandomBytes(2000);
                var blob = container.GetBlobClient(name);
                await blob.UploadAsync(new BinaryData(data), overwrite: true);
                var copy = container.GetBlobClient(name + "-copy");
                await copy.StartCopyFromUriAsync(blob.Uri);
                var snapshot = (await blob.CreateSnapshotAsync()).Value.Snapshot;
                switch (round % 3)
                {
                    case 0:
                        await blob.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
                        expected.TryRemove($"{container.Name}/{name}", out _);
                        break;
                    case 1:
                        await blob.WithSnapshot(snapshot).DeleteAsync();
                        goto default;
                    default:
                        expected[$"{container.Name}/{name}"] = SHA256.HashData(data);
                        break;
                }

                expected[$"{container.Name}/{name}-copy"] = SHA256.HashData(data);
            }
        })));

        foreach (var group in expected.GroupBy(pair => pair.Key.Split('/')[0], StringComparer.Ordinal))
        {
            await CheckContentAsync(service.GetBlobContainerClient(group.Key),
                group.ToDictionary(pair => pair.Key.Split('/')[1], pair => pair.Value, StringComparer.Ordinal));
        }

        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    /// <summary>The old content is still being sent when the blob gets new content, or is gone.</summary>
    [Fact]
    public async Task A_download_gets_the_old_content_to_the_end()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        var old = Expect.RandomBytes(100 * 1024 * 1024);
        var blob = container.GetBlobClient("big");
        await blob.UploadAsync(new BinaryData(old));
        var downloads = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ => (await blob.DownloadStreamingAsync()).Value.Content));
        await blob.UploadAsync(new BinaryData(Expect.RandomBytes(1000)), overwrite: true);
        await blob.DeleteAsync();
        foreach (var download in downloads)
            Assert.Equal(SHA256.HashData(old), await SHA256.HashDataAsync(download));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task Leftovers_go_to_quarantine_and_come_back_when_needed()
    {
        Assert.SkipWhen(TestContent.IsS3, "S3 has no unfinished files, and listing a bucket at every start would take too long.");
        await using var server = await EmulatorProcess.StartAsync();
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("keep me"));
        await server.StopAsync();

        var chunk = Directory.GetFiles(Path.Combine(server.DataRoot, "chunks"), "*", SearchOption.AllDirectories).Single();
        var quarantine = Path.Combine(server.DataRoot, "quarantine");
        File.Move(chunk, Path.Combine(quarantine, Path.GetFileName(chunk)));
        var orphan = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(server.DataRoot, "chunks", orphan[..2], orphan), "unknown");
        await File.WriteAllTextAsync(Path.Combine(server.DataRoot, "incoming", "half"), "half");

        await server.StartAgainAsync();
        Assert.Equal("keep me", (await container.GetBlobClient("x").DownloadContentAsync()).Value.Content.ToString());
        await server.StopAsync();
        var left = Directory.GetFiles(quarantine, "*", SearchOption.AllDirectories);
        Assert.Contains(left, path => path.Contains(orphan, StringComparison.Ordinal));
        Assert.Contains(left, path => path.Contains("half", StringComparison.Ordinal));
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task A_lost_file_is_an_error_and_not_an_empty_blob()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("gone"));
        await server.StopAsync();
        await server.Content.LoseAsync((await server.Content.IdsAsync()).Single());
        await server.StartAgainAsync();
        await Expect.ErrorAsync(500, "InternalError", () => container.GetBlobClient("x").DownloadContentAsync());
        Assert.Contains("missing", server.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("the metadata is gone")]
    [InlineData("store.id is gone")]
    [InlineData("the metadata belongs to another store")]
    [InlineData("data of another program or the old version")]
    public async Task Refuses_to_start_when_the_data_does_not_fit_together(string problem)
    {
        await using var server = await EmulatorProcess.StartAsync();
        await (await Client(server).CreateBlobContainerAsync("box")).Value.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await server.StopAsync();
        await using var other = await EmulatorProcess.StartAsync();
        await other.StopAsync();
        switch (problem)
        {
            case "the metadata is gone":
                await server.Database.EraseAsync();
                break;
            case "store.id is gone":
                await server.Content.LoseStoreIdAsync();
                break;
            case "the metadata belongs to another store":
                if (TestDatabase.IsLocal)
                    File.Copy(Path.Combine(other.DataRoot, "metadata.db"), Path.Combine(server.DataRoot, "metadata.db"), overwrite: true);
                else
                    server.Database = other.Database;
                break;
            default:
                await server.Database.EraseAsync();
                await server.Content.ReplaceByOtherDataAsync();
                break;
        }

        var before = await FingerprintAsync(server);
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains("Nothing was changed", server.Output, StringComparison.Ordinal);
        Assert.Subset(await FingerprintAsync(server), before);
    }

    [Fact]
    public async Task Two_servers_cannot_share_a_store()
    {
        await using var server = await EmulatorProcess.StartAsync();
        Assert.Equal(1, await server.StartSecondExpectingExitAsync());
        // Without a directory of their own, the servers meet at the database.
        Assert.Contains(TestContent.IsS3 && !TestDatabase.IsLocal ? "in use by another server" : "in use by another process", server.Output, StringComparison.Ordinal);
    }

    private static BlobServiceClient Client(EmulatorProcess server) => new(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}"),
        new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key), StorageFixture.BlobOptions());

    private static async Task CheckContentAsync(BlobContainerClient container, IReadOnlyDictionary<string, byte[]> expected)
    {
        var listed = (await container.GetBlobsAsync().ToListAsync()).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(expected.Keys, name => !listed.Contains(name));
        // Also reads blobs whose write was not acknowledged: they may exist, but never half-written.
        await Parallel.ForEachAsync(listed, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (name, cancellation) =>
        {
            var content = (await container.GetBlobClient(name).DownloadContentAsync(cancellation)).Value;
            if (expected.TryGetValue(name, out var hash))
                Assert.Equal(hash, SHA256.HashData(content.Content.ToMemory().Span));
        });
    }

    private static async Task<HashSet<string>> FingerprintAsync(EmulatorProcess server) =>
        [.. await server.Content.FingerprintAsync(), .. DiskContent.Fingerprint(server.DataRoot)];
}
