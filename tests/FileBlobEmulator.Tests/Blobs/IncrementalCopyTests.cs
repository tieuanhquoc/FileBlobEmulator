using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

[Collection(StorageCollection.Name)]
public sealed class IncrementalCopyTests(StorageFixture storage)
{
    private const int Page = 512;

    [Fact]
    public async Task Each_copy_adds_a_snapshot_with_the_changes_of_the_source()
    {
        var container = await storage.NewContainerAsync();
        var source = await SourceAsync(container, "source");
        var backup = container.GetPageBlobClient("backup");
        var first = await SnapshotAsync(source, 0, 1);
        var second = await SnapshotAsync(source, 2, 2);

        await backup.StartCopyIncrementalAsync(source.Uri, first);
        var afterFirst = (await backup.GetPropertiesAsync()).Value;
        await backup.StartCopyIncrementalAsync(source.Uri, second);
        var afterSecond = (await backup.GetPropertiesAsync()).Value;
        Assert.True(afterFirst.IsIncrementalCopy);
        Assert.Equal((CopyStatus.Success, BlobType.Page, 4 * Page), (afterSecond.CopyStatus, afterSecond.BlobType, afterSecond.ContentLength));
        Assert.NotEqual(afterFirst.DestinationSnapshot, afterSecond.DestinationSnapshot);

        // The snapshots stay readable and differ in what was written between those of the source.
        Assert.Equal(await BytesAsync(source.WithSnapshot(first)), await BytesAsync(backup.WithSnapshot(afterFirst.DestinationSnapshot)));
        Assert.Equal(await BytesAsync(source.WithSnapshot(second)), await BytesAsync(backup.WithSnapshot(afterSecond.DestinationSnapshot)));
        var changes = await backup.WithSnapshot(afterSecond.DestinationSnapshot)
            .GetAllPageRangesDiffAsync(new GetPageRangesDiffOptions { PreviousSnapshot = afterFirst.DestinationSnapshot }).ToListAsync();
        Assert.Equal([(2L * Page, (long?)Page)], changes.Select(change => (change.Range.Offset, change.Range.Length)));

        var listed = await container.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.CopyStatus, States = BlobStates.Snapshots, Prefix = "backup" }).ToListAsync();
        Assert.Equal([afterFirst.DestinationSnapshot, afterSecond.DestinationSnapshot, null], listed.Select(item => item.Snapshot));
        // The SDK reads this element and leaves its own property empty.
        var list = container.GenerateSasUri(BlobContainerSasPermissions.List, DateTimeOffset.UtcNow.AddHours(1));
        var xml = await storage.Http.GetStringAsync(new Uri($"{list}&restype=container&comp=list&include=snapshots&prefix=backup"));
        Assert.Equal(3, xml.Split("<IncrementalCopy>true</IncrementalCopy>").Length - 1);
        Assert.Equal(afterSecond.DestinationSnapshot, listed[^1].Properties.DestinationSnapshot);
    }

    [Fact]
    public async Task Only_newer_snapshots_of_the_same_source_are_copied()
    {
        var container = await storage.NewContainerAsync();
        var source = await SourceAsync(container, "source");
        var other = await SourceAsync(container, "other");
        var backup = container.GetPageBlobClient("backup");
        var first = await SnapshotAsync(source, 0, 1);
        var second = await SnapshotAsync(source, 1, 2);
        await backup.StartCopyIncrementalAsync(source.Uri, second);

        const string earlier = "IncrementalCopyOfEarlierSnapshotNotAllowed", mismatch = "IncrementalCopyBlobMismatch";
        await Expect.ErrorAsync(409, earlier, () => backup.StartCopyIncrementalAsync(source.Uri, first));
        await Expect.ErrorAsync(409, earlier, () => backup.StartCopyIncrementalAsync(source.Uri, second));
        var foreign = await SnapshotAsync(other, 0, 1);
        await Expect.ErrorAsync(409, mismatch, () => backup.StartCopyIncrementalAsync(other.Uri, foreign));
        await Expect.ErrorAsync(409, mismatch, () => source.StartCopyIncrementalAsync(other.Uri, foreign));

        // A block blob has no pages, and the source has to be a snapshot.
        var block = container.GetBlockBlobClient("block");
        await block.UploadAsync(new MemoryStream([1]));
        var blockSnapshot = (await block.CreateSnapshotAsync()).Value.Snapshot;
        await Expect.ErrorAsync(409, "InvalidBlobType", () => container.GetPageBlobClient("b2").StartCopyIncrementalAsync(block.Uri, blockSnapshot));
        var sas = container.GetPageBlobClient("b3").GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"{sas}&comp=incrementalcopy"));
        request.Headers.Add("x-ms-copy-source", source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)).ToString());
        request.Content = new ByteArrayContent([]);
        using var response = await storage.Http.SendAsync(request);
        Assert.Equal((409, "IncrementalCopySourceMustBeSnapshot"), ((int)response.StatusCode, response.Headers.GetValues("x-ms-error-code").Single()));
    }

    [Fact]
    public async Task The_destination_can_only_be_inspected_and_deleted()
    {
        var container = await storage.NewContainerAsync();
        var source = await SourceAsync(container, "source");
        var backup = container.GetPageBlobClient("backup");
        await backup.StartCopyIncrementalAsync(source.Uri, await SnapshotAsync(source, 0, 1));

        await RefusedAsync(() => backup.DownloadContentAsync());
        await RefusedAsync(() => backup.UploadPagesAsync(new MemoryStream(new byte[Page]), 0));
        await RefusedAsync(() => backup.ResizeAsync(Page));
        await RefusedAsync(() => backup.CreateAsync(Page));
        await RefusedAsync(() => backup.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "1" }));
        await RefusedAsync(() => backup.SetHttpHeadersAsync(new BlobHttpHeaders { ContentType = "a/b" }));
        await RefusedAsync(() => backup.CreateSnapshotAsync());
        await RefusedAsync(() => backup.GetBlobLeaseClient().AcquireAsync(BlobLeaseClient.InfiniteLeaseDuration));
        await RefusedAsync(() => container.GetPageBlobClient("copy").StartCopyFromUriAsync(backup.Uri));
        await RefusedAsync(async () => await backup.GetAllPageRangesAsync().ToListAsync());

        await Expect.ErrorAsync(409, "SnapshotsPresent", () => backup.DeleteAsync());
        await backup.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
        Assert.Single(await container.GetBlobsAsync().ToListAsync());

        static Task RefusedAsync(Func<Task> action) => Expect.ErrorAsync(409, "OperationNotAllowedOnIncrementalCopyBlob", action);
    }

    [Fact]
    public async Task A_signature_for_the_source_blob_covers_its_snapshots_here_and_nowhere_else()
    {
        var container = await storage.NewContainerAsync();
        var source = await SourceAsync(container, "source");
        var snapshot = await SnapshotAsync(source, 0, 1);
        var forSource = source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1));
        var forBackup = container.GetPageBlobClient("backup").GenerateSasUri(BlobSasPermissions.Create, DateTimeOffset.UtcNow.AddHours(1));
        var backup = new PageBlobClient(forBackup, StorageFixture.BlobOptions());

        await backup.StartCopyIncrementalAsync(forSource, snapshot);
        // Creating is not enough to change what is there.
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => backup.StartCopyIncrementalAsync(forSource, snapshot));
        using var response = await storage.Http.GetAsync(new Uri($"{forSource}&snapshot={Uri.EscapeDataString(snapshot)}"));
        Assert.Equal(403, (int)response.StatusCode);
    }

    private static async Task<PageBlobClient> SourceAsync(BlobContainerClient container, string name)
    {
        var blob = container.GetPageBlobClient(name);
        await blob.CreateAsync(4 * Page);
        return blob;
    }

    private static async Task<string> SnapshotAsync(PageBlobClient blob, int page, byte value)
    {
        await blob.UploadPagesAsync(new MemoryStream(Enumerable.Repeat(value, Page).ToArray()), page * Page);
        return (await blob.CreateSnapshotAsync()).Value.Snapshot;
    }

    private static async Task<byte[]> BytesAsync(PageBlobClient blob) => (await blob.DownloadContentAsync()).Value.Content.ToArray();
}
