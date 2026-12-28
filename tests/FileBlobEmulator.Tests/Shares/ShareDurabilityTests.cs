using Azure;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Shares;

/// <summary>Files change in place, so every kind of change is compared with a model in memory, also after a crash.</summary>
public sealed class ShareDurabilityTests
{
    private const int Workers = 8;

    [Fact]
    public async Task Files_match_a_model_after_random_changes_and_killed_processes()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var share = Client(server).GetShareClient("model");
        await share.CreateAsync();
        var workers = Enumerable.Range(0, Workers).Select(number => new Worker(number)).ToList();
        foreach (var worker in workers)
            await share.GetDirectoryClient(worker.Directory).CreateAsync();

        const int rounds = 5;
        for (var round = 0; round < rounds; round++)
        {
            share = Client(server).GetShareClient("model");
            var running = workers.ConvertAll(worker => Task.Run(() => worker.RunUntilKilledAsync(share)));
            await Task.Delay(Random.Shared.Next(300, 900));
            await share.CreateSnapshotAsync();
            await server.KillDuringWorkAsync(() => workers.Sum(worker => worker.Changes), 45);
            await Task.WhenAll(running);
            await server.StartAgainAsync();
            foreach (var worker in workers)
                await worker.CheckAsync(Client(server).GetShareClient("model"));
        }

        Assert.True(workers.Sum(worker => worker.Changes) > 200, "Too few changes to prove anything.");
        var service = Client(server);
        await service.GetShareClient("model").DeleteAsync(includeSnapshots: true);
        // Whatever a snapshot or a copy shared is gone with the last file that used it.
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, TestContent.IsS3 ? rounds * Workers : 0);
        Assert.Empty(server.Database.Column("SELECT chunk_id FROM share_extents"));
    }

    [Fact]
    public async Task Lost_content_is_reported_with_the_files_that_use_it()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var share = Client(server).GetShareClient("lost");
        await share.CreateAsync();
        await share.GetDirectoryClient("Folder").CreateAsync();
        var file = share.GetDirectoryClient("Folder").GetFileClient("a file ü");
        await file.CreateAsync(4);
        await file.UploadAsync(new MemoryStream([1, 2, 3, 4]));
        await server.Content.LoseAsync((await server.Content.IdsAsync()).Single());
        await server.StopAsync();
        var (exitCode, output) = await server.VerifyAsync();
        Assert.Equal(1, exitCode);
        Assert.Contains("a file ü", output, StringComparison.Ordinal);
    }

    private static ShareServiceClient Client(EmulatorProcess server) =>
        new(server.ConnectionString, ClientDefaults.Apply(new ShareClientOptions()));

    /// <summary>Changes the files of one directory at random and remembers what they have to contain.</summary>
    private sealed class Worker(int number)
    {
        private readonly Random _random = new(number);
        private Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        // The change that was running when the server was killed may have happened or not.
        private Dictionary<string, byte[]>? _uncertain;

        public string Directory { get; } = $"worker-{number}";
        public int Changes { get; private set; }

        public async Task RunUntilKilledAsync(ShareClient share)
        {
            try
            {
                while (true)
                {
                    var (next, change) = NextChange(share.GetDirectoryClient(Directory));
                    _uncertain = next;
                    await change();
                    (_files, _uncertain) = (next, null);
                    Changes++;
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 0)
            {
                // The server is gone. An error it reports itself would fail the test.
            }
        }

        public async Task CheckAsync(ShareClient share)
        {
            var actual = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var directory = share.GetDirectoryClient(Directory);
            await foreach (var item in directory.GetFilesAndDirectoriesAsync())
            {
                ShareFileDownloadInfo download = await directory.GetFileClient(item.Name).DownloadAsync();
                var buffer = new MemoryStream();
                await download.Content.CopyToAsync(buffer);
                actual[item.Name] = buffer.ToArray();
            }

            if (_uncertain is not null && !Same(actual, _files))
                _files = _uncertain;
            _uncertain = null;
            Assert.True(Same(actual, _files), $"{Directory} is not what was written.");
        }

        private (Dictionary<string, byte[]> Next, Func<Task> Change) NextChange(ShareDirectoryClient directory)
        {
            var next = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal);
            var name = $"file-{_random.Next(4)}";
            var file = directory.GetFileClient(name);
            var other = $"file-{_random.Next(4)}";
            if (!_files.TryGetValue(name, out var content))
            {
                next[name] = new byte[_random.Next(1, 50_000)];
                return (next, () => file.CreateAsync(next[name].Length));
            }

            var changed = (byte[])content.Clone();
            var start = _random.Next(content.Length);
            var length = _random.Next(1, content.Length - start + 1);
            switch (_random.Next(10))
            {
                case 0:
                    next.Remove(name);
                    return (next, () => file.DeleteAsync());
                case 1:
                    Array.Resize(ref changed, _random.Next(1, 50_000));
                    next[name] = changed;
                    return (next, () => file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { NewSize = changed.Length }));
                case 2:
                    next[other] = content;
                    return (next, () => directory.GetFileClient(other).StartCopyAsync(file.Uri));
                case 3 when !name.Equals(other, StringComparison.Ordinal):
                    next.Remove(name);
                    next[other] = content;
                    return (next, () => file.RenameAsync($"{Directory}/{other}", new ShareFileRenameOptions { ReplaceIfExists = true }));
                case 4 or 5:
                    changed.AsSpan(start, length).Clear();
                    next[name] = changed;
                    return (next, () => file.ClearRangeAsync(new HttpRange(start, length)));
                default:
                    _random.NextBytes(changed.AsSpan(start, length));
                    next[name] = changed;
                    return (next, () => file.UploadRangeAsync(new HttpRange(start, length), new MemoryStream(changed, start, length)));
            }
        }

        private static bool Same(Dictionary<string, byte[]> left, Dictionary<string, byte[]> right) =>
            left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var other) && pair.Value.AsSpan().SequenceEqual(other));
    }
}
