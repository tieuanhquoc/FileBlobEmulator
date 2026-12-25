using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;
using static FileBlobEmulator.Tests.Blobs.BlobContentTests;

namespace FileBlobEmulator.Tests.Blobs;

[Collection(StorageCollection.Name)]
public sealed class BlobFeatureTests(StorageFixture storage)
{
    [Fact]
    public async Task Listing_flat_by_hierarchy_and_in_pages()
    {
        var container = await storage.NewContainerAsync();
        string[] names = ["a/1", "a/2", "a/b/3", "b", "c/1", "c/2", "d"];
        foreach (var name in names)
            await container.GetBlobClient(name).UploadAsync(BinaryData.FromString("x"));
        // More blobs in one group than one internal page holds.
        await Task.WhenAll(Enumerable.Range(0, 230).Select(index => container.GetBlobClient($"big/{index:000}").UploadAsync(BinaryData.FromString("x"))));
        await Task.WhenAll(Enumerable.Range(0, 130).Select(index => container.GetBlobClient($"flat-{index:000}").UploadAsync(BinaryData.FromString("x"))));

        Assert.Equal(367, (await container.GetBlobsAsync().ToListAsync()).Count);
        Assert.Equal(["a/1", "a/2", "a/b/3"], (await container.GetBlobsAsync(BlobTraits.None, BlobStates.None, "a/", default).ToListAsync()).Select(item => item.Name));

        foreach (var pageSize in new[] { 1, 3, 1000 })
        {
            var top = new List<string>();
            await foreach (var page in container.GetBlobsByHierarchyAsync(BlobTraits.None, BlobStates.None, "/", null, default).AsPages(pageSizeHint: pageSize))
            {
                Assert.True(page.Values.Count <= pageSize);
                // The SDK puts the prefixes of a page before its blobs.
                top.AddRange(page.Values.Select(item => item.IsPrefix ? item.Prefix : item.Blob.Name).Order(StringComparer.Ordinal));
            }

            Assert.Equal(["a/", "b", "big/", "c/", "d", .. Enumerable.Range(0, 130).Select(index => $"flat-{index:000}")], top);
        }

        var inside = await container.GetBlobsByHierarchyAsync(BlobTraits.None, BlobStates.None, "/", "a/", default).ToListAsync();
        Assert.Equal(["a/1", "a/2", "a/b/"], inside.Select(item => item.IsPrefix ? item.Prefix : item.Blob.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Append_blob()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetAppendBlobClient("log");
        await blob.CreateAsync();
        await blob.AppendBlockAsync(new MemoryStream("one "u8.ToArray()));
        var result = (await blob.AppendBlockAsync(new MemoryStream("two"u8.ToArray()), new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { IfAppendPositionEqual = 4 } })).Value;
        Assert.Equal(("4", 2), (result.BlobAppendOffset, result.BlobCommittedBlockCount));
        await Expect.ErrorAsync(412, "AppendPositionConditionNotMet", () => blob.AppendBlockAsync(new MemoryStream([1]),
            new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { IfAppendPositionEqual = 1 } }));
        await Expect.ErrorAsync(412, "MaxBlobSizeConditionNotMet", () => blob.AppendBlockAsync(new MemoryStream([1]),
            new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { IfMaxSizeLessThanOrEqual = 7 } }));
        Assert.Equal("one two", await TextAsync(blob));
        await blob.SealAsync();
        await Expect.ErrorAsync(409, "BlobIsSealed", () => blob.AppendBlockAsync(new MemoryStream([1])));
        Assert.True((await blob.GetPropertiesAsync()).Value.IsSealed);
    }

    [Fact]
    public async Task Page_blob()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetPageBlobClient("disk");
        await blob.CreateAsync(4096);
        var page = Expect.RandomBytes(1024);
        await blob.UploadPagesAsync(new MemoryStream(page), 512);
        var expected = new byte[4096];
        page.CopyTo(expected, 512);
        Assert.Equal(expected, (await blob.DownloadContentAsync()).Value.Content.ToArray());

        var snapshot = (await blob.CreateSnapshotAsync()).Value.Snapshot;
        await blob.ClearPagesAsync(new HttpRange(1024, 512));
        await blob.UploadPagesAsync(new MemoryStream(new byte[512]), 3072);
        Assert.Equal([(512L, 512L), (3072L, 512L)], await RangesAsync(blob.GetAllPageRangesAsync()));
        var changes = await blob.GetAllPageRangesDiffAsync(new GetPageRangesDiffOptions { PreviousSnapshot = snapshot }).ToListAsync();
        Assert.Equal([(1024L, true), (3072L, false)], changes.Select(item => (item.Range.Offset, item.IsClear)).Order());

        await blob.ResizeAsync(1024);
        Array.Resize(ref expected, 1024);
        Assert.Equal(expected, (await blob.DownloadContentAsync()).Value.Content.ToArray());
        await blob.ResizeAsync(8192);
        Assert.Equal(expected.Concat(new byte[7168]), (await blob.DownloadContentAsync()).Value.Content.ToArray());
        Assert.Equal(4096, (await blob.WithSnapshot(snapshot).GetPropertiesAsync()).Value.ContentLength);

        await Expect.ErrorAsync(416, "InvalidPageRange", () => blob.UploadPagesAsync(new MemoryStream(new byte[512]), 8192));
        var sequence = (await blob.UpdateSequenceNumberAsync(SequenceNumberAction.Update, 7)).Value;
        Assert.Equal(7, sequence.BlobSequenceNumber);
        await Expect.ErrorAsync(412, "SequenceNumberConditionNotMet", () => blob.UploadPagesAsync(new MemoryStream(new byte[512]), 0,
            new PageBlobUploadPagesOptions { Conditions = new PageBlobRequestConditions { IfSequenceNumberLessThan = 7 } }));

        static async Task<List<(long, long)>> RangesAsync(AsyncPageable<PageRangeItem> pages) =>
            (await pages.ToListAsync()).ConvertAll(item => (item.Range.Offset, item.Range.Length!.Value));
    }

    [Fact]
    public async Task Copies_are_independent_of_their_source()
    {
        var container = await storage.NewContainerAsync();
        var source = container.GetBlockBlobClient("source");
        await source.UploadAsync(new MemoryStream("content"u8.ToArray()), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "text/x" }, Metadata = new Dictionary<string, string> { ["k"] = "v" }
        });
        var target = container.GetBlockBlobClient("target");
        var operation = await target.StartCopyFromUriAsync(source.Uri);
        await operation.WaitForCompletionAsync();
        var synced = container.GetBlockBlobClient("synced");
        var sasUri = source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1));
        await synced.SyncCopyFromUriAsync(sasUri);
        var staged = container.GetBlockBlobClient("staged");
        await staged.StageBlockFromUriAsync(sasUri, Id("1"), new StageBlockFromUriOptions { SourceRange = new HttpRange(1, 3) });
        await staged.CommitBlockListAsync([Id("1")]);

        await source.UploadAsync(new MemoryStream("changed"u8.ToArray()));
        await source.DeleteAsync();
        Assert.Equal("content", await TextAsync(target));
        Assert.Equal("content", await TextAsync(synced));
        Assert.Equal("ont", await TextAsync(staged));
        var properties = (await target.GetPropertiesAsync()).Value;
        Assert.Equal(("text/x", "v", CopyStatus.Success, "7/7"), (properties.ContentType, properties.Metadata["k"], properties.CopyStatus, properties.CopyProgress));
        Assert.DoesNotContain("sig=", (await synced.GetPropertiesAsync()).Value.CopySource?.Query ?? "", StringComparison.Ordinal);

        await target.StartCopyFromUriAsync(target.Uri, new BlobCopyFromUriOptions { Metadata = new Dictionary<string, string> { ["k"] = "2" } });
        Assert.Equal("content", await TextAsync(target));
        await Expect.ErrorAsync(404, "CannotVerifyCopySource", () => target.StartCopyFromUriAsync(source.Uri));
    }

    [Fact]
    public async Task A_SAS_for_the_target_does_not_open_a_private_source()
    {
        var source = (await storage.NewContainerAsync()).GetBlockBlobClient("source");
        await source.UploadAsync(new MemoryStream("private"u8.ToArray()));
        var container = await storage.NewContainerAsync();
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var target = new BlobContainerClient(container.GenerateSasUri(BlobContainerSasPermissions.All, expires)).GetBlobClient("target");

        await Expect.ErrorAsync(403, "CannotVerifyCopySource", () => target.StartCopyFromUriAsync(source.Uri));
        await Expect.ErrorAsync(403, "CannotVerifyCopySource", () => target.SyncCopyFromUriAsync(source.Uri));

        await target.SyncCopyFromUriAsync(source.GenerateSasUri(BlobSasPermissions.Read, expires));

        // Credentials of the source itself are always checked, also when the caller holds the account key.
        var expired = source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddMinutes(-1));
        await Expect.ErrorAsync(403, "CannotVerifyCopySource", () => container.GetBlobClient("target").SyncCopyFromUriAsync(expired));
        var otherAccount = new Uri(source.Uri.AbsoluteUri.Replace(TestAccount.Name, "otheraccount", StringComparison.Ordinal));
        await Expect.ErrorAsync(404, "CannotVerifyCopySource", () => container.GetBlobClient("target").SyncCopyFromUriAsync(otherAccount));
    }

    [Fact]
    public async Task Other_blob_types_copy_from_a_url()
    {
        var container = await storage.NewContainerAsync();
        var data = Expect.RandomBytes(1024);
        var source = container.GetBlockBlobClient("source");
        await source.UploadAsync(new MemoryStream(data));
        var url = source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1));
        var append = container.GetAppendBlobClient("append");
        await append.CreateAsync();
        await append.AppendBlockFromUriAsync(url);
        Assert.Equal(data, (await append.DownloadContentAsync()).Value.Content.ToArray());
        var page = container.GetPageBlobClient("page");
        await page.CreateAsync(1024);
        await page.UploadPagesFromUriAsync(url, new HttpRange(512, 512), new HttpRange(0, 512));
        Assert.Equal(data[512..].Concat(new byte[512]), (await page.DownloadContentAsync()).Value.Content.ToArray());
    }

    [Fact]
    public async Task Put_blob_from_url()
    {
        var container = await storage.NewContainerAsync();
        var source = container.GetBlockBlobClient("source");
        await source.UploadAsync(new MemoryStream("abc"u8.ToArray()), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "text/x" } });
        var target = container.GetBlockBlobClient("target");
        await target.SyncUploadFromUriAsync(source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)), overwrite: true);
        Assert.Equal("abc", await TextAsync(target));
        Assert.Equal("text/x", (await target.GetPropertiesAsync()).Value.ContentType);
    }

    [Fact]
    public async Task Snapshots_keep_old_content()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("s");
        await blob.UploadAsync(new MemoryStream("old"u8.ToArray()));
        var snapshot = (await blob.CreateSnapshotAsync()).Value.Snapshot;
        await blob.UploadAsync(new MemoryStream("new"u8.ToArray()));
        Assert.Equal("old", await TextAsync(blob.WithSnapshot(snapshot)));
        Assert.Equal([snapshot, null], (await container.GetBlobsAsync(BlobTraits.None, BlobStates.Snapshots, null, default).ToListAsync()).Select(item => item.Snapshot));
        await Expect.ErrorAsync(409, "SnapshotsPresent", () => blob.DeleteAsync());
        await blob.DeleteAsync(DeleteSnapshotsOption.OnlySnapshots);
        Assert.Equal("new", await TextAsync(blob));
        await Expect.ErrorAsync(404, "BlobNotFound", () => blob.WithSnapshot(snapshot).DownloadContentAsync());
        await blob.CreateSnapshotAsync();
        await blob.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
        Assert.Empty(await container.GetBlobsAsync(BlobTraits.None, BlobStates.Snapshots, null, default).ToListAsync());
    }

    [Fact]
    public async Task Leases()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("leased");
        await blob.UploadAsync(BinaryData.FromString("1"));
        var lease = blob.GetBlobLeaseClient();
        await lease.AcquireAsync(TimeSpan.FromSeconds(15));
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => blob.UploadAsync(BinaryData.FromString("2"), overwrite: true));
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => blob.DeleteAsync());
        await Expect.ErrorAsync(409, "LeaseAlreadyPresent", () => blob.GetBlobLeaseClient().AcquireAsync(TimeSpan.FromSeconds(15)));
        await blob.UploadAsync(BinaryData.FromString("2"), new BlobUploadOptions { Conditions = new BlobRequestConditions { LeaseId = lease.LeaseId } });
        await lease.RenewAsync();
        var changed = Guid.NewGuid().ToString();
        await lease.ChangeAsync(changed);
        await Expect.ErrorAsync(412, "LeaseIdMismatchWithBlobOperation", () => blob.DeleteAsync(conditions: new BlobRequestConditions { LeaseId = Guid.NewGuid().ToString() }));
        await blob.GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);
        Assert.Equal(LeaseState.Broken, (await blob.GetPropertiesAsync()).Value.LeaseState);
        await blob.GetBlobLeaseClient(changed).ReleaseAsync();
        Assert.Equal(LeaseState.Available, (await blob.GetPropertiesAsync()).Value.LeaseState);
        await blob.DeleteAsync();
    }

    [Fact]
    public async Task Tags_properties_and_tier()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("t");
        await blob.UploadAsync(new MemoryStream([1]), new BlobUploadOptions { Tags = new Dictionary<string, string> { ["project"] = "a b", ["stage"] = "1" } });
        Assert.Equal(2, (await blob.GetPropertiesAsync()).Value.TagCount);
        await blob.SetTagsAsync(new Dictionary<string, string> { ["project"] = "x" });
        Assert.Equal("x", (await blob.GetTagsAsync()).Value.Tags["project"]);
        await Expect.ErrorAsync(412, "ConditionNotMet", () => blob.DownloadContentAsync(new BlobDownloadOptions { Conditions = new BlobRequestConditions { TagConditions = "\"project\" = 'y'" } }));
        await blob.DownloadContentAsync(new BlobDownloadOptions { Conditions = new BlobRequestConditions { TagConditions = "\"project\" >= 'x'" } });
        Assert.Equal("x", (await container.GetBlobsAsync(BlobTraits.All, BlobStates.None, null, default).ToListAsync()).Single().Tags["project"]);

        await blob.SetHttpHeadersAsync(new BlobHttpHeaders { ContentType = "text/y" });
        await blob.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" });
        await blob.SetAccessTierAsync(AccessTier.Cool);
        var properties = (await blob.GetPropertiesAsync()).Value;
        Assert.Equal(("text/y", "b", "Cool"), (properties.ContentType, properties.Metadata["a"], properties.AccessTier));
        await blob.SetAccessTierAsync(AccessTier.Archive);
        await Expect.ErrorAsync(409, "BlobArchived", () => blob.DownloadContentAsync());
        await blob.SetAccessTierAsync(AccessTier.Hot);
    }

    [Fact]
    public async Task Find_blobs_by_tags()
    {
        var container = await storage.NewContainerAsync();
        for (var index = 0; index < 3; index++)
            await container.GetBlobClient($"b{index}").UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions { Tags = new Dictionary<string, string> { ["n"] = $"{index}" } });
        var found = await storage.Blobs.FindBlobsByTagsAsync($"@container = '{container.Name}' AND \"n\" > '0'").ToListAsync();
        Assert.Equal(["b1", "b2"], found.Select(item => item.BlobName).Order(StringComparer.Ordinal));
        Assert.Single(await container.FindBlobsByTagsAsync("\"n\" = '2'").ToListAsync());
    }

    [Fact]
    public async Task Batches()
    {
        var container = await storage.NewContainerAsync();
        for (var index = 0; index < 4; index++)
            await container.GetBlobClient($"b {index}").UploadAsync(BinaryData.FromString("x"));
        var batch = storage.Blobs.GetBlobBatchClient();
        await batch.SetBlobsAccessTierAsync([container.GetBlobClient("b 0").Uri, container.GetBlobClient("b 1").Uri], AccessTier.Cool);
        Assert.Equal("Cool", (await container.GetBlobClient("b 1").GetPropertiesAsync()).Value.AccessTier);
        await batch.DeleteBlobsAsync([container.GetBlobClient("b 0").Uri, container.GetBlobClient("b 1").Uri]);
        Assert.Equal(2, (await container.GetBlobsAsync().ToListAsync()).Count);

        using var mixed = batch.CreateBatch();
        var missing = mixed.DeleteBlob(container.Name, "missing");
        var present = mixed.DeleteBlob(container.Name, "b 2");
        await batch.SubmitBatchAsync(mixed, throwOnAnyFailure: false);
        Assert.Equal((404, 202), (missing.Status, present.Status));
    }
}
