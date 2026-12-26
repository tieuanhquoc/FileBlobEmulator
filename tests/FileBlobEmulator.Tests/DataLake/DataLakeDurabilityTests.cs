using System.Globalization;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.DataLake;

/// <summary>Changes of whole directories, with a server that is killed and with everything that keeps old content.</summary>
public sealed class DataLakeDurabilityTests
{
    [Fact]
    public async Task A_directory_is_moved_or_deleted_as_a_whole_when_the_process_is_killed()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var files = await NewAsync(server);
        const int count = 40, rounds = 5;
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var number = 0; number < count; number++)
        {
            var name = $"sub-{number % 4}/file-{number}";
            contents[name] = Expect.RandomBytes(2000);
            await files.GetFileClient("dir-0/" + name).UploadAsync(new MemoryStream(contents[name]));
        }

        var last = 0;
        for (var round = 0; round < rounds; round++)
        {
            var confirmed = last;
            var moving = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await files.GetDirectoryClient(Name(confirmed)).RenameAsync(Name(confirmed + 1));
                        confirmed++;
                    }
                }
                catch (RequestFailedException ex) when (ex.Status == 0)
                {
                    // The server is gone.
                }
            });
            await server.KillDuringWorkAsync(() => Volatile.Read(ref confirmed), 2);
            await moving;
            await server.StartAgainAsync();

            // The last move may have happened without an answer. In any case there is one directory with everything.
            var directory = (await files.GetPathsAsync().ToListAsync()).Single().Name;
            last = int.Parse(directory.AsSpan(4), CultureInfo.InvariantCulture);
            Assert.InRange(last, confirmed, confirmed + 1);
            foreach (var (name, content) in contents)
                Assert.Equal(content, (await files.GetFileClient($"{directory}/{name}").ReadContentAsync()).Value.Content.ToArray());
        }

        Assert.True(last > rounds, $"{last} moves are too few to prove anything.");
        await files.GetDirectoryClient(Name(last)).DeleteAsync();
        Assert.Empty(await files.GetPathsAsync().ToListAsync());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Empty(server.Database.Column("SELECT chunk_id FROM extents"));

        static string Name(int number) => string.Create(CultureInfo.InvariantCulture, $"dir-{number}");
    }

    [Fact]
    public async Task Flushed_data_survives_a_killed_process()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var files = await NewAsync(server);
        var confirmed = new long[4];
        var expected = confirmed.Select(_ => Expect.RandomBytes(4_000_000)).ToList();
        for (var round = 0; round < 3; round++)
        {
            var writers = Enumerable.Range(0, confirmed.Length).Select(number => Task.Run(async () =>
            {
                var file = files.GetFileClient($"log/{number}");
                try
                {
                    await file.CreateIfNotExistsAsync();
                    // A flush without an answer may have worked, so the file itself says where to go on.
                    var position = (await file.GetPropertiesAsync()).Value.ContentLength;
                    Assert.True(position >= confirmed[number]);
                    while (position + 3000 < expected[number].Length)
                    {
                        await file.AppendAsync(new MemoryStream(expected[number], (int)position, 1000), position);
                        await file.AppendAsync(new MemoryStream(expected[number], (int)position + 1000, 2000), position + 1000);
                        await file.FlushAsync(position + 3000);
                        position += 3000;
                        confirmed[number] = position;
                    }
                }
                catch (RequestFailedException ex) when (ex.Status == 0)
                {
                    // The server is gone.
                }
            })).ToList();
            await server.KillDuringWorkAsync(() => confirmed.Min(), 1);
            await Task.WhenAll(writers);
            await server.StartAgainAsync();
            for (var number = 0; number < confirmed.Length; number++)
            {
                var content = (await files.GetFileClient($"log/{number}").ReadContentAsync()).Value.Content.ToArray();
                Assert.True(content.Length >= confirmed[number], $"{content.Length} of {confirmed[number]} confirmed bytes");
                Assert.True(expected[number].AsSpan(0, content.Length).SequenceEqual(content));
            }
        }

        Assert.All(confirmed, position => Assert.True(position > 0));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, TestContent.IsS3 ? 3 * confirmed.Length : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_in_a_deleted_or_replaced_directory_can_be_restored(bool versioning)
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = versioning ? "true" : "false";
        await server.StartAgainAsync();
        var service = new BlobServiceClient(server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));
        BlobServiceProperties properties = await service.GetPropertiesAsync();
        properties.DeleteRetentionPolicy = new BlobRetentionPolicy { Enabled = true, Days = 2 };
        await service.SetPropertiesAsync(properties);
        var files = await NewAsync(server);
        var blobs = service.GetBlobContainerClient(files.Name);

        await files.GetFileClient("dir/one").UploadAsync(new MemoryStream([1]));
        await files.GetDirectoryClient("dir").DeleteAsync();
        await files.GetFileClient("dir/one").UploadAsync(new MemoryStream([2]));
        await files.GetFileClient("new").UploadAsync(new MemoryStream([3]));
        await files.GetFileClient("new").RenameAsync("dir/one");
        Assert.Equal([3], (await files.GetFileClient("dir/one").ReadContentAsync()).Value.Content.ToArray());

        await blobs.GetBlobClient("dir/one").UndeleteAsync();
        var states = versioning ? BlobStates.Version : BlobStates.Snapshots;
        var kept = new List<byte>();
        foreach (var item in await blobs.GetBlobsAsync(new GetBlobsOptions { States = states, Prefix = "dir/one" }).ToListAsync())
        {
            var blob = blobs.GetBlobClient(item.Name);
            blob = versioning ? blob.WithVersion(item.VersionId) : blob.WithSnapshot(item.Snapshot);
            kept.AddRange((await blob.DownloadContentAsync()).Value.Content.ToArray());
        }

        // Creating a file and filling it are two steps, so what replaced an empty file adds nothing here.
        Assert.Subset(new HashSet<byte>(kept), new HashSet<byte>([1, 2, 3]));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    private static async Task<DataLakeFileSystemClient> NewAsync(EmulatorProcess server)
    {
        var service = new DataLakeServiceClient(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}"),
            new Azure.Storage.StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key), ClientDefaults.Apply(new DataLakeClientOptions()));
        return (await service.CreateFileSystemAsync("files")).Value;
    }
}
