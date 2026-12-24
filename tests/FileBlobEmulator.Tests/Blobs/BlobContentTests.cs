using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

[Collection(StorageCollection.Name)]
public sealed class BlobContentTests(StorageFixture storage)
{
    // A server framework may interpret some of these. The stored bytes must be the sent bytes for every type.
    [Theory]
    [InlineData(null)]
    [InlineData("application/octet-stream")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("application/json")]
    [InlineData("application/xml")]
    [InlineData("text/plain; charset=utf-16")]
    public async Task Body_is_stored_unchanged_for_any_content_type(string? contentType)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("body");
        var data = Encoding.UTF8.GetBytes("a=1&b=2\r\n--x\r\n{}<x/>");
        using var request = new HttpRequestMessage(HttpMethod.Put, blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)));
        request.Content = new ByteArrayContent(data);
        request.Content.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var response = await storage.Http.SendAsync(request);
        Assert.Equal(201, (int)response.StatusCode);

        var download = (await blob.DownloadContentAsync()).Value;
        Assert.Equal(data, download.Content.ToArray());
        Assert.Equal(contentType ?? "application/octet-stream", download.Details.ContentType);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100_000)]
    [InlineData(9_000_001)]
    public async Task Upload_and_download_round_trip(int size)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("data");
        var data = Expect.RandomBytes(size);
        // Small limits force the parallel block path for the larger sizes.
        await blob.UploadAsync(new MemoryStream(data), new BlobUploadOptions
        {
            TransferOptions = new StorageTransferOptions { InitialTransferSize = 1_000_000, MaximumTransferSize = 1_000_000, MaximumConcurrency = 4 },
            HttpHeaders = new BlobHttpHeaders { ContentType = "image/png", CacheControl = "no-cache", ContentLanguage = "vi", ContentDisposition = "attachment", ContentEncoding = "gzip" },
            Metadata = new Dictionary<string, string> { ["Name"] = "v" }
        });

        using var target = new MemoryStream();
        await blob.DownloadToAsync(target, new BlobDownloadToOptions { TransferOptions = new StorageTransferOptions { InitialTransferSize = 1_000_000, MaximumTransferSize = 700_000, MaximumConcurrency = 4 } });
        Assert.True(data.AsSpan().SequenceEqual(target.ToArray()));
        var properties = (await blob.GetPropertiesAsync()).Value;
        Assert.Equal((size, "image/png", "no-cache", "vi", "attachment", "gzip"), (properties.ContentLength, properties.ContentType,
            properties.CacheControl, properties.ContentLanguage, properties.ContentDisposition, properties.ContentEncoding));
        Assert.Equal("v", properties.Metadata["name"]);
        Assert.Equal(BlobType.Block, properties.BlobType);
        Assert.Equal("Hot", properties.AccessTier);
    }

    [Fact]
    public async Task Ranges_return_the_requested_bytes()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("ranges");
        var data = Expect.RandomBytes(3000);
        // Three blocks, so ranges cross file borders.
        await StageAsync(blob, "a", data[..1000]);
        await StageAsync(blob, "b", data[1000..2000]);
        await StageAsync(blob, "c", data[2000..]);
        await blob.CommitBlockListAsync([Id("a"), Id("b"), Id("c")]);

        foreach (var (offset, length) in new[] { (0, 1), (999, 2), (500, 2000), (1000, 1000), (2999, 1), (2500, 9999) })
        {
            var part = (await blob.DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(offset, length) })).Value;
            Assert.Equal(data.Skip(offset).Take(length), part.Content.ToArray());
            Assert.Equal($"bytes {offset}-{Math.Min(offset + length, 3000) - 1}/3000", part.Details.ContentRange);
        }

        await Expect.ErrorAsync(416, "InvalidRange", () => blob.DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(3000, 1) }));
    }

    [Theory]
    [InlineData(StorageChecksumAlgorithm.MD5)]
    [InlineData(StorageChecksumAlgorithm.None)]
    public async Task Checksums_are_verified_by_the_client(StorageChecksumAlgorithm algorithm)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("sum");
        var data = Expect.RandomBytes(5000);
        await blob.UploadAsync(new MemoryStream(data), new BlobUploadOptions { TransferValidation = new UploadTransferValidationOptions { ChecksumAlgorithm = algorithm } });
        var download = await blob.DownloadContentAsync(new BlobDownloadOptions
        {
            Range = new HttpRange(10, 3000), TransferValidation = new DownloadTransferValidationOptions { ChecksumAlgorithm = algorithm }
        });
        Assert.Equal(data[10..3010], download.Value.Content.ToArray());
        Assert.Equal(MD5.HashData(data), (await blob.GetPropertiesAsync()).Value.ContentHash);
    }

    [Fact]
    public async Task Wrong_checksum_is_refused_and_nothing_is_stored()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("bad");
        using var request = new HttpRequestMessage(HttpMethod.Put, blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)));
        request.Content = new ByteArrayContent([1, 2, 3]);
        request.Content.Headers.ContentMD5 = MD5.HashData([9]);
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        using var response = await storage.Http.SendAsync(request);
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Contains("Md5Mismatch", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(await blob.ExistsAsync());
    }

    [Fact]
    public async Task Preconditions()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("cond");
        var first = (await blob.UploadAsync(BinaryData.FromString("1"))).Value;
        await Expect.ErrorAsync(409, "BlobAlreadyExists", () => blob.UploadAsync(BinaryData.FromString("2")));
        var second = (await blob.UploadAsync(BinaryData.FromString("2"), overwrite: true)).Value;
        Assert.NotEqual(first.ETag, second.ETag);

        await Expect.ErrorAsync(412, "ConditionNotMet", () => blob.UploadAsync(BinaryData.FromString("3"),
            new BlobUploadOptions { Conditions = new BlobRequestConditions { IfMatch = first.ETag } }));
        await Expect.ErrorAsync(412, "ConditionNotMet", () => blob.DownloadContentAsync(new BlobDownloadOptions { Conditions = new BlobRequestConditions { IfMatch = first.ETag } }));
        var unchanged = await blob.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = second.ETag } });
        Assert.Equal(304, unchanged.GetRawResponse().Status);
        await Expect.ErrorAsync(412, "ConditionNotMet", () => blob.DeleteAsync(conditions: new BlobRequestConditions { IfUnmodifiedSince = DateTimeOffset.UtcNow.AddDays(-1) }));
        await blob.DeleteAsync(conditions: new BlobRequestConditions { IfMatch = second.ETag });
        Assert.False(await blob.ExistsAsync());
        await Expect.ErrorAsync(404, "BlobNotFound", () => blob.DownloadContentAsync());
    }

    [Fact]
    public async Task Block_lists_reuse_reorder_and_replace_blocks()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("blocks");
        await StageAsync(blob, "1", "one"u8.ToArray());
        await StageAsync(blob, "2", "two"u8.ToArray());
        var list = (await blob.GetBlockListAsync(BlockListTypes.All)).Value;
        Assert.Equal((0, 2), (list.CommittedBlocks.Count(), list.UncommittedBlocks.Count()));
        Assert.False(await blob.ExistsAsync());

        await blob.CommitBlockListAsync([Id("2"), Id("1"), Id("2")]);
        Assert.Equal("twoonetwo", await TextAsync(blob));
        await StageAsync(blob, "2", "TWO"u8.ToArray());
        await StageAsync(blob, "3", "three"u8.ToArray());
        Assert.Equal("twoonetwo", await TextAsync(blob));
        await blob.CommitBlockListAsync([Id("1"), Id("2")]);
        Assert.Equal("oneTWO", await TextAsync(blob));
        list = (await blob.GetBlockListAsync(BlockListTypes.All)).Value;
        Assert.Equal([Id("1"), Id("2")], list.CommittedBlocks.Select(block => block.Name));
        Assert.Empty(list.UncommittedBlocks);

        await Expect.ErrorAsync(400, "InvalidBlockList", () => blob.CommitBlockListAsync([Id("3")]));
        await StageAsync(blob, "4", "four"u8.ToArray());
        await Expect.ErrorAsync(400, "InvalidBlobOrBlock", () => blob.StageBlockAsync(Convert.ToBase64String("longer-id"u8), new MemoryStream([1])));
        // A plain upload discards staged blocks.
        await blob.UploadAsync(new MemoryStream([1]));
        Assert.Empty((await blob.GetBlockListAsync(BlockListTypes.All)).Value.UncommittedBlocks);
    }

    [Fact]
    public async Task Names_with_special_characters()
    {
        var container = await storage.NewContainerAsync();
        string[] names =
        [
            "a b.txt", "thư mục/tệp số 1.txt", "100%.txt", "a+b&c=d?e#f", "emoji-😀/x", "dots..up", ".dot", "end.", "a//b", "quote'\"<>", "back\\slash",
            "%2F-encoded", "tab\tname"
        ];
        foreach (var name in names)
            await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name));
        foreach (var name in names)
            Assert.Equal(name, (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(names.Order(StringComparer.Ordinal), (await container.GetBlobsAsync().ToListAsync()).Select(item => item.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Overwriting_while_reading_returns_one_version()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("busy");
        var versions = Enumerable.Range(0, 4).Select(index => Enumerable.Repeat((byte)index, 2_000_000).ToArray()).ToList();
        await blob.UploadAsync(new BinaryData(versions[0]));
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            for (var round = 0; !stop.IsCancellationRequested; round++)
                await blob.UploadAsync(new BinaryData(versions[round % 4]), overwrite: true);
        });
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (var round = 0; round < 25; round++)
            {
                var content = (await blob.DownloadContentAsync()).Value.Content.ToMemory();
                Assert.Equal(2_000_000, content.Length);
                Assert.Equal(-1, content.Span.IndexOfAnyExcept(content.Span[0]));
            }
        }));
        await Task.WhenAll(readers);
        await stop.CancelAsync();
        await writer;
    }

    internal static string Id(string name) => Convert.ToBase64String(Encoding.UTF8.GetBytes(name));
    internal static Task StageAsync(BlockBlobClient blob, string id, byte[] data) => blob.StageBlockAsync(Id(id), new MemoryStream(data));
    internal static async Task<string> TextAsync(BlobBaseClient blob) => (await blob.DownloadContentAsync()).Value.Content.ToString();
}
