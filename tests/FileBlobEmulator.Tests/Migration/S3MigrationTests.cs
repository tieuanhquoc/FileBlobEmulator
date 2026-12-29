using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Azure.Storage.Blobs;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>Needs an S3 service, see <see cref="TestContent"/>. Creates and removes a bucket of its own.</summary>
public sealed class S3MigrationTests
{
    private readonly string _bucket = "fbe-test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Objects_arrive_with_their_names_headers_metadata_and_tags()
    {
        Assert.SkipUnless(TestContent.IsS3, "Needs an S3 service.");
        var endpoint = Environment.GetEnvironmentVariable("TEST_S3_ENDPOINT")!;
        using var s3 = new AmazonS3Client(new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1", RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED });
        await using var server = await EmulatorProcess.StartAsync();
        using var migrator = new Migrator("s3://" + _bucket, server.ConnectionString);
        migrator.Variables["AWS_ENDPOINT_URL_S3"] = endpoint;
        await s3.PutBucketAsync(_bucket);
        try
        {
            var large = Expect.RandomBytes(11 * 1024 * 1024 + 1);
            await FillAsync(s3, large);
            var (exitCode, output) = await migrator.RunAsync("--dry-run");
            Assert.Equal(2, exitCode);
            Assert.Contains("two names of its metadata both become 'a_b'", output, StringComparison.Ordinal);
            (exitCode, output) = await migrator.RunAsync();
            Assert.Equal(2, exitCode);
            Assert.Contains("two names of its metadata both become 'a_b'", output, StringComparison.Ordinal);
            Assert.True(output.Contains("not copied: 1", StringComparison.Ordinal), output);
            var copy = new BlobContainerClient(server.ConnectionString, _bucket);
            Assert.Equal(["Thư mục/ảnh #1 100%.png", "empty", "hollow", "parts", "with/slash"], (await copy.GetBlobsAsync().ToListAsync()).Select(blob => blob.Name));
            var picture = copy.GetBlobClient("Thư mục/ảnh #1 100%.png");
            var details = (await picture.DownloadContentAsync()).Value;
            Assert.Equal(("picture", "image/png", "no-store", "v"),
                (details.Content.ToString(), details.Details.ContentType, details.Details.CacheControl, details.Details.Metadata["my_key"]));
            Assert.Equal("x y", (await picture.GetTagsAsync()).Value.Tags["project"]);
            Assert.Equal(large, (await copy.GetBlobClient("parts").DownloadContentAsync()).Value.Content.ToArray());

            await s3.PutObjectAsync(new PutObjectRequest { UseChunkEncoding = false, BucketName = _bucket, Key = "empty", ContentBody = "not any more" });
            await s3.DeleteObjectAsync(_bucket, "clash");
            Assert.Contains("blobs unchanged since the last run: 4", await migrator.SucceedsAsync(), StringComparison.Ordinal);
            Assert.Equal("not any more", (await copy.GetBlobClient("empty").DownloadContentAsync()).Value.Content.ToString());

            // A file that only has the same name is copied like any other.
            await s3.PutObjectAsync(new PutObjectRequest { UseChunkEncoding = false, BucketName = _bucket, Key = "data/store.id", ContentBody = "x" });
            await migrator.SucceedsAsync();
            Assert.Equal("x", (await copy.GetBlobClient("data/store.id").DownloadContentAsync()).Value.Content.ToString());
            await s3.PutObjectAsync(new PutObjectRequest
            {
                UseChunkEncoding = false, BucketName = _bucket, Key = "data/store.id", ContentBody = Guid.NewGuid().ToString("N")
            });
            (exitCode, output) = await migrator.RunAsync();
            Assert.Equal(2, exitCode);
            Assert.Contains("holds the content of a FileBlobEmulator", output, StringComparison.Ordinal);
        }
        finally
        {
            // Backwards, because SeaweedFS does not delete a folder that still has something in it.
            foreach (var item in Enumerable.Reverse((await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket })).S3Objects ?? []))
                await s3.DeleteObjectAsync(_bucket, item.Key);
            await s3.DeleteBucketAsync(_bucket);
        }
    }

    private async Task FillAsync(AmazonS3Client s3, byte[] large)
    {
        var picture = new PutObjectRequest
        {
            UseChunkEncoding = false, BucketName = _bucket, Key = "Thư mục/ảnh #1 100%.png", ContentBody = "picture", ContentType = "image/png"
        };
        picture.Headers.CacheControl = "no-store";
        picture.Metadata["my-key"] = "v";
        await s3.PutObjectAsync(picture);
        // Not together with the object, because SeaweedFS does not decode the header for that.
        await s3.PutObjectTaggingAsync(new PutObjectTaggingRequest
        {
            BucketName = _bucket, Key = picture.Key, Tagging = new Tagging { TagSet = [new Tag { Key = "project", Value = "x y" }] }
        });
        foreach (var key in new[] { "empty", "with/slash", "with/", "hollow/" })
            await s3.PutObjectAsync(new PutObjectRequest { UseChunkEncoding = false, BucketName = _bucket, Key = key, ContentBody = "" });
        var clash = new PutObjectRequest { UseChunkEncoding = false, BucketName = _bucket, Key = "clash", ContentBody = "x" };
        clash.Metadata["a-b"] = "1";
        clash.Metadata["a_b"] = "2";
        await s3.PutObjectAsync(clash);

        // An object that was uploaded in parts has no MD5 as its ETag.
        var upload = (await s3.InitiateMultipartUploadAsync(_bucket, "parts")).UploadId;
        const int size = 6 * 1024 * 1024;
        var parts = new List<PartETag>();
        for (var part = 0; part * size < large.Length; part++)
        {
            var content = new MemoryStream(large, part * size, Math.Min(size, large.Length - part * size));
            var response = await s3.UploadPartAsync(new UploadPartRequest { UseChunkEncoding = false, BucketName = _bucket, Key = "parts", UploadId = upload, PartNumber = part + 1, InputStream = content });
            parts.Add(new PartETag(part + 1, response.ETag));
        }

        await s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest { BucketName = _bucket, Key = "parts", UploadId = upload, PartETags = parts });
    }
}
