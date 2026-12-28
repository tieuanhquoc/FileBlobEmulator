using FileBlobEmulator.Tests.Support;
using Microsoft.Azure.Storage;
using Microsoft.Azure.Storage.Auth;
using Microsoft.Azure.Storage.File;
using Microsoft.Azure.Storage.RetryPolicies;

namespace FileBlobEmulator.Tests.Shares;

/// <summary>
/// File shares with Microsoft.Azure.Storage.File. It is out of support, but many applications still use it. It speaks an
/// older version of the protocol than the current SDK.
/// </summary>
[Collection(StorageCollection.Name)]
public sealed class OldShareSdkTests(StorageFixture storage)
{
    private CloudFileClient Client()
    {
        var client = new CloudFileClient(storage.FileEndpoint, new StorageCredentials(TestAccount.Name, TestAccount.Key));
        client.DefaultRequestOptions.RetryPolicy = new NoRetry();
        return client;
    }

    [Fact]
    public async Task A_connection_string_with_a_file_endpoint_works()
    {
        var text = $"AccountName={TestAccount.Name};AccountKey={TestAccount.Key};FileEndpoint={storage.FileEndpoint}";
        var share = CloudStorageAccount.Parse(text).CreateCloudFileClient().GetShareReference("old-" + Guid.NewGuid().ToString("N"));
        Assert.True(await share.CreateIfNotExistsAsync());
        Assert.False(await share.CreateIfNotExistsAsync());
        Assert.True(await share.DeleteIfExistsAsync());
        Assert.False(await share.ExistsAsync());
    }

    [Fact]
    public async Task Files_and_directories_work_from_creation_to_deletion()
    {
        var share = Client().GetShareReference("old-" + Guid.NewGuid().ToString("N"));
        await share.CreateAsync();
        var root = share.GetRootDirectoryReference();
        var directory = root.GetDirectoryReference("Thư mục");
        Assert.True(await directory.CreateIfNotExistsAsync());
        Assert.False(await directory.CreateIfNotExistsAsync());
        var file = directory.GetFileReference("a file.txt");
        var content = new byte[5 * 1024 * 1024 + 3];
        Random.Shared.NextBytes(content);
        file.Properties.ContentType = "text/x-old";
        file.Metadata["key"] = "value";
        await file.UploadFromByteArrayAsync(content, 0, content.Length);

        var same = directory.GetFileReference("a file.txt");
        using var read = new MemoryStream();
        await same.DownloadToStreamAsync(read);
        Assert.Equal(content, read.ToArray());
        Assert.Equal(("text/x-old", "value", content.Length), (same.Properties.ContentType, same.Metadata["key"], (int)same.Properties.Length));

        await file.ClearRangeAsync(0, 1024);
        await file.ResizeAsync(2048);
        Assert.Equal([(1024L, 2047L)], (await file.ListRangesAsync()).Select(range => (range.StartOffset, range.EndOffset)));

        var copy = root.GetFileReference("copy");
        await copy.StartCopyAsync(file);
        await copy.FetchAttributesAsync();
        Assert.Equal((CopyStatus.Success, 2048L), (copy.CopyState.Status, copy.Properties.Length));

        var listed = (await root.ListFilesAndDirectoriesSegmentedAsync(null)).Results.ToList();
        Assert.Equal(["copy", "Thư mục"], listed.Select(item => item is CloudFile listedFile ? listedFile.Name : ((CloudFileDirectory)item).Name));

        var snapshot = await share.SnapshotAsync();
        await file.DeleteAsync();
        Assert.True(await snapshot.GetRootDirectoryReference().GetDirectoryReference("Thư mục").GetFileReference("a file.txt").ExistsAsync());
        await directory.DeleteAsync();
        Assert.Equal(2048, (await share.GetStatsAsync()).UsageInBytes);
        var error = await Assert.ThrowsAsync<StorageException>(() => share.DeleteAsync());
        Assert.Equal("ShareHasSnapshots", error.RequestInformation.ErrorCode);
        await share.DeleteAsync(DeleteShareSnapshotsOption.IncludeSnapshots, null, null, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Permissions_properties_and_links_work()
    {
        var share = Client().GetShareReference("old-" + Guid.NewGuid().ToString("N"));
        await share.CreateAsync();
        const string sddl = "O:SYG:SYD:(A;;FA;;;SY)";
        var key = await share.CreateFilePermissionAsync(sddl);
        Assert.Equal(sddl, await share.GetFilePermissionAsync(key));
        await share.SetPermissionsAsync(new FileSharePermissions
        {
            SharedAccessPolicies = { ["p"] = new SharedAccessFilePolicy { Permissions = SharedAccessFilePermissions.Read, SharedAccessExpiryTime = DateTimeOffset.UtcNow.AddHours(1) } }
        });
        Assert.Single((await share.GetPermissionsAsync()).SharedAccessPolicies);

        var file = share.GetRootDirectoryReference().GetFileReference("file");
        await file.UploadTextAsync("hello");
        await file.FetchAttributesAsync();
        file.Properties.NtfsAttributes = CloudFileNtfsAttributes.Hidden;
        await file.SetPropertiesAsync();
        await file.FetchAttributesAsync();
        Assert.Equal(CloudFileNtfsAttributes.Hidden, file.Properties.NtfsAttributes);

        foreach (var token in (string[])[file.GetSharedAccessSignature(null, "p"), share.GetSharedAccessSignature(null, "p")])
            Assert.Equal("hello", await new CloudFile(file.Uri, new StorageCredentials(token)).DownloadTextAsync());
        Assert.Empty((await file.ListHandlesSegmentedAsync()).Results);
        var properties = await Client().GetServicePropertiesAsync();
        await Client().SetServicePropertiesAsync(properties);
    }
}
