using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>What can go wrong between the server and S3.</summary>
public sealed class S3ContentTests
{
    private const string NeedsS3 = "The content is not in S3.";
    private const int Small = 256 * 1024;
    private const int Part = 8 * 1024 * 1024;

    /// <summary>Around the sizes at which the server changes the way it uploads.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(Small - 1)]
    [InlineData(Small)]
    [InlineData(Small + 1)]
    [InlineData(Part - 1)]
    [InlineData(Part)]
    [InlineData(Part + 1)]
    [InlineData((5 * Part) + 12345)]
    public async Task Content_of_every_size_comes_back(int length)
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server);
        var data = Expect.RandomBytes(length);
        var blob = container.GetBlobClient("x");
        // One request, whatever the SDK would choose.
        await blob.UploadAsync(new BinaryData(data), new BlobUploadOptions { TransferOptions = new() { InitialTransferSize = 100 * Part, MaximumTransferSize = 100 * Part } });
        var download = (await blob.DownloadContentAsync()).Value;
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(download.Content));
        Assert.Equal(MD5.HashData(data), download.Details.ContentHash);
        var (from, count) = (length / 3, Math.Max(1, length / 2));
        var range = await blob.DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(from, count) });
        Assert.Equal(data.AsSpan(from, Math.Min(count, length - from)), range.Value.Content.ToMemory().Span);
        Assert.Single(await server.Content.IdsAsync());
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(6 * Part)]
    public async Task A_failed_upload_leaves_the_old_blob_and_nothing_else(int length)
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = await NewContainerAsync(server);
        var blob = container.GetBlobClient("x");
        await blob.UploadAsync(BinaryData.FromString("old"));
        proxy.IsDown = true;
        proxy.CutAll();
        await Expect.ErrorAsync(503, "ServerBusy", () => blob.UploadAsync(new BinaryData(Expect.RandomBytes(length)), overwrite: true));
        proxy.IsDown = false;
        Assert.Equal("old", (await blob.DownloadContentAsync()).Value.Content.ToString());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    /// <summary>
    /// S3 did what it was asked, but the answer never arrived, so the same request is sent again. A second time it can
    /// have another result, for example the end of a multipart upload that has ended already.
    /// </summary>
    [Theory]
    [InlineData("PUT /", 1000)]
    [InlineData("?uploads", 3 * Part)]
    [InlineData("partNumber=2", 3 * Part)]
    [InlineData("?uploadId=", 3 * Part)]
    public Task An_upload_survives_a_lost_answer_or_is_refused(string request, int length) =>
        UploadWithFaultAsync(length, proxy => proxy.LoseReplyTo(request));

    /// <summary>
    /// Answers that the protocol of S3 allows. The one for the end of a multipart upload can start with status 200 and
    /// still be an error, and it is NoSuchUpload when the same request had already arrived before.
    /// </summary>
    [Theory]
    [InlineData("PUT /", 1000, "403 Forbidden", "AccessDenied")]
    [InlineData("PUT /", 1000, "503 Slow Down", "SlowDown")]
    [InlineData("?uploads", 3 * Part, "404 Not Found", "NoSuchBucket")]
    [InlineData("partNumber=2", 3 * Part, "404 Not Found", "NoSuchUpload")]
    [InlineData("partNumber=2", 3 * Part, "400 Bad Request", "BadDigest")]
    [InlineData("?uploadId=", 3 * Part, "404 Not Found", "NoSuchUpload")]
    [InlineData("?uploadId=", 3 * Part, "200 OK", "InternalError")]
    public Task An_upload_survives_an_error_of_S3_or_is_refused(string request, int length, string status, string code)
    {
        var body = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Error><Code>{code}</Code><Message>Test</Message></Error>";
        return UploadWithFaultAsync(length, proxy => proxy.ReplyTo(request,
            $"HTTP/1.1 {status}\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
    }

    /// <summary>The commit does not need S3, so the blob is gone at once. Its content follows when S3 is back.</summary>
    [Fact]
    public async Task Content_of_a_deleted_blob_is_deleted_after_a_crash()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = await NewContainerAsync(server);
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await container.GetBlobClient("y").UploadAsync(BinaryData.FromString("y"));
        proxy.IsDown = true;
        proxy.CutAll();
        await container.GetBlobClient("x").DeleteAsync();
        await server.KillAsync();
        Assert.Equal(2, (await server.Content.IdsAsync()).Count);
        proxy.IsDown = false;
        await server.StartAgainAsync();
        Assert.Equal("y", (await container.GetBlobClient("y").DownloadContentAsync()).Value.Content.ToString());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Single(await server.Content.IdsAsync());
    }

    /// <summary>A server that is stopping keeps others away from the store, so it must not wait for S3 for long.</summary>
    [Fact]
    public async Task Stopping_does_not_wait_for_an_S3_that_does_not_answer()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = await NewContainerAsync(server);
        var names = Enumerable.Range(0, 40).Select(index => $"blob-{index}").ToList();
        foreach (var name in names)
            await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name));
        proxy.Freeze();
        foreach (var name in names)
            await container.GetBlobClient(name).DeleteAsync();
        var watch = Stopwatch.StartNew();
        await server.StopAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Stopping took {watch.Elapsed.TotalSeconds:F0} seconds.");
        Assert.NotEmpty(server.Database.Column("SELECT chunk_id FROM pending_deletes"));

        proxy.Thaw();
        await server.StartAgainAsync();
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task A_download_continues_when_the_connection_breaks()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = await NewContainerAsync(server);
        var data = Expect.RandomBytes(60 * 1024 * 1024);
        var blob = container.GetBlobClient("x");
        await blob.UploadAsync(new BinaryData(data));
        await using var download = (await blob.DownloadStreamingAsync()).Value.Content;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long total = 0, nextCut = 0;
        while (await download.ReadAsync(buffer) is > 0 and var count)
        {
            hash.AppendData(buffer, 0, count);
            total += count;
            if (total < nextCut)
                continue;
            proxy.CutAll();
            nextCut = total + (8 * 1024 * 1024);
        }

        Assert.Equal(data.Length, total);
        Assert.Equal(SHA256.HashData(data), hash.GetHashAndReset());
        Assert.Contains("continuing there", server.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_reply_is_true_while_the_connection_to_S3_breaks_all_the_time()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = await NewContainerAsync(server);
        var expected = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var refused = 0;
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var writers = Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
        {
            for (var index = 0; !stopping.IsCancellationRequested; index++)
            {
                // Overwritten again and again, so a wrong deletion would hit content that is in use.
                var name = $"{writer}-{index % 5}";
                var data = Expect.RandomBytes(writer == 0 ? 2 * Part : 20_000);
                try
                {
                    await container.GetBlobClient(name).UploadAsync(new BinaryData(data), overwrite: true);
                    expected[name] = SHA256.HashData(data);
                }
                catch (RequestFailedException ex) when (ex.Status == 503)
                {
                    Interlocked.Increment(ref refused);
                }

                // Keeps the big uploads from filling the disk of the test service.
                if (writer == 0)
                    await Task.Delay(500);
            }
        })).ToList();
        while (!stopping.IsCancellationRequested)
        {
            await Task.Delay(Random.Shared.Next(20, 300));
            proxy.IsDown = Random.Shared.Next(3) == 0;
            proxy.CutAll();
            server.EnsureRunning();
        }

        proxy.IsDown = false;
        await Task.WhenAll(writers);
        Assert.True(refused > 5, $"Only {refused} writes failed, too few to prove anything.");
        Assert.True(expected.Count > 20, $"Only {expected.Count} blobs were written, too few to prove anything.");
        foreach (var (name, hash) in expected)
            Assert.Equal(hash, SHA256.HashData((await container.GetBlobClient(name).DownloadContentAsync()).Value.Content));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, refused);
    }

    /// <summary>Whatever happens, the reply is true: 201 with the new content, or 503 with the old one, and nothing left over.</summary>
    private static async Task UploadWithFaultAsync(int length, Action<FaultProxy> breakNext)
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var proxy = S3Content.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var blob = (await NewContainerAsync(server)).GetBlobClient("x");
        await blob.UploadAsync(BinaryData.FromString("old"));
        var expected = Expect.RandomBytes(length);
        breakNext(proxy);
        try
        {
            await blob.UploadAsync(new BinaryData(expected), overwrite: true);
        }
        catch (RequestFailedException ex) when (ex.Status == 503)
        {
            expected = "old"u8.ToArray();
        }

        Assert.Equal(1, proxy.Faults);
        Assert.Equal(expected, (await blob.DownloadContentAsync()).Value.Content.ToArray());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    private static async Task<EmulatorProcess> StartThroughAsync(FaultProxy proxy)
    {
        var server = await EmulatorProcess.CreateAsync();
        server.Content = ((S3Content)server.Content).Through(proxy);
        await server.StartAgainAsync();
        return server;
    }

    private static async Task<BlobContainerClient> NewContainerAsync(EmulatorProcess server)
    {
        var options = StorageFixture.BlobOptions();
        // The server tries again several times before it gives up on S3.
        options.Retry.NetworkTimeout = TimeSpan.FromMinutes(3);
        return (await new BlobServiceClient(server.ConnectionString, options).CreateBlobContainerAsync("box")).Value;
    }
}
