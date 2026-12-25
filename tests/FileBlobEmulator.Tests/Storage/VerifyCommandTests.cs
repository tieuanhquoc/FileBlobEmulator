using Azure.Storage.Blobs;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>The command verify reports what does not match, and changes nothing.</summary>
public sealed class VerifyCommandTests
{
    [Fact]
    public async Task A_sound_store_passes_while_the_server_is_writing()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        using var stopping = new CancellationTokenSource();
        var writing = Task.WhenAll(Enumerable.Range(0, 4).Select(writer => Task.Run(async () =>
        {
            for (var index = 0; !stopping.IsCancellationRequested; index++)
                await container.GetBlobClient($"{writer}-{index % 10}").UploadAsync(BinaryData.FromString($"{index}"), overwrite: true);
        })));
        try
        {
            for (var run = 0; run < 3; run++)
            {
                var (exitCode, output) = await server.VerifyAsync();
                Assert.True(exitCode == 0, output);
                Assert.Contains("0 missing, 0 with a wrong length, 0 unused", output, StringComparison.Ordinal);
            }
        }
        finally
        {
            await stopping.CancelAsync();
            await writing;
        }
    }

    [Fact]
    public async Task Lost_and_damaged_content_is_reported_with_the_blobs_that_use_it()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        var content = server.Content;
        await container.GetBlobClient("good").UploadAsync(BinaryData.FromString("good"));
        var others = await content.IdsAsync();
        await container.GetBlobClient("folder/lost ü").UploadAsync(BinaryData.FromString("lost"));
        var lost = (await content.IdsAsync()).Except(others).Single();
        others = await content.IdsAsync();
        await container.GetBlobClient("short").UploadAsync(BinaryData.FromString("short"));
        var damaged = (await content.IdsAsync()).Except(others).Single();
        await content.LoseAsync(lost);
        await content.LoseAsync(damaged);
        await content.AddAsync(damaged, "sho");
        await content.AddAsync(Guid.NewGuid().ToString("N"), "nobody knows this");
        await server.StopAsync();

        var before = await content.FingerprintAsync();
        var (exitCode, output) = await server.VerifyAsync();
        Assert.Equal(1, exitCode);
        Assert.Contains($"{lost} is used by box/folder/lost ü", output, StringComparison.Ordinal);
        Assert.Contains($"{damaged} is used by box/short", output, StringComparison.Ordinal);
        // It could belong to an upload that is still running, so it is not called unused yet.
        Assert.Contains("1 missing, 1 with a wrong length, 0 unused with 0 bytes, 1 without metadata but younger", output, StringComparison.Ordinal);
        Assert.Equal(before, await content.FingerprintAsync());
    }

    [Fact]
    public async Task Old_content_without_metadata_is_reported_as_unused()
    {
        Assert.SkipWhen(TestContent.IsS3, "The age of an object cannot be changed.");
        await using var server = await EmulatorProcess.StartAsync();
        await server.StopAsync();
        var id = Guid.NewGuid().ToString("N");
        await server.Content.AddAsync(id, "old");
        File.SetLastWriteTimeUtc(Path.Combine(server.DataRoot, "chunks", id[..2], id), DateTime.UtcNow.AddDays(-2));
        var (exitCode, output) = await server.VerifyAsync();
        Assert.Equal(0, exitCode);
        Assert.Contains($"Unused: {id}, 3 bytes", output, StringComparison.Ordinal);
        Assert.Contains(id, await server.Content.IdsAsync());
    }

    private static async Task<BlobContainerClient> NewContainerAsync(EmulatorProcess server) =>
        (await new BlobServiceClient(server.ConnectionString, StorageFixture.BlobOptions()).CreateBlobContainerAsync("box")).Value;
}
