using System.Security.Cryptography;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Files.Shares.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Shares;

/// <summary>File shares with the current Azure SDK.</summary>
[Collection(StorageCollection.Name)]
public sealed class ShareTests(StorageFixture storage)
{
    private const int Mebibyte = 1024 * 1024;

    private ShareServiceClient Shares => new(storage.FileEndpoint, storage.Credential, Options());

    private static ShareClientOptions Options(bool keepDots = false) => ClientDefaults.Apply(
        new ShareClientOptions { AllowTrailingDot = keepDots, AllowSourceTrailingDot = keepDots });

    private async Task<ShareClient> NewShareAsync()
    {
        var share = Shares.GetShareClient("test-" + Guid.NewGuid().ToString("N"));
        await share.CreateAsync();
        return share;
    }

    private static async Task<ShareFileClient> NewFileAsync(ShareClient share, string path, byte[] content)
    {
        var file = share.GetRootDirectoryClient().GetFileClient(path);
        await file.CreateAsync(content.Length);
        if (content.Length > 0)
            await file.UploadAsync(new MemoryStream(content));
        return file;
    }

    private static async Task<byte[]> ReadAsync(ShareFileClient file)
    {
        ShareFileDownloadInfo download = await file.DownloadAsync();
        var buffer = new MemoryStream();
        await download.Content.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static async Task<string?> ErrorAsync(Func<Task> action) => (await Assert.ThrowsAsync<RequestFailedException>(action)).ErrorCode;

    [Fact]
    public async Task A_share_keeps_its_properties_and_is_listed()
    {
        var name = "test-" + Guid.NewGuid().ToString("N");
        var share = Shares.GetShareClient(name);
        Assert.False(await share.ExistsAsync());
        await share.CreateAsync(new ShareCreateOptions
        {
            QuotaInGB = 7, AccessTier = ShareAccessTier.Hot, Metadata = new Dictionary<string, string> { ["Owner"] = "me" }
        });
        Assert.Equal("ShareAlreadyExists", await ErrorAsync(() => share.CreateAsync()));

        ShareProperties properties = await share.GetPropertiesAsync();
        Assert.Equal((7, "Hot", "me"), (properties.QuotaInGB, properties.AccessTier, properties.Metadata["owner"]));
        await share.SetPropertiesAsync(new ShareSetPropertiesOptions { QuotaInGB = 9, AccessTier = ShareAccessTier.Cool });
        await share.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" });

        ShareSnapshotInfo snapshot = await share.CreateSnapshotAsync();
        var listed = await Shares.GetSharesAsync(ShareTraits.Metadata, ShareStates.Snapshots, name).ToListAsync();
        Assert.Equal([snapshot.Snapshot, null], listed.Select(item => item.Snapshot));
        Assert.All(listed, item => Assert.Equal((9, "b"), (item.Properties.QuotaInGB, item.Properties.Metadata["a"])));
        Assert.Single(await Shares.GetSharesAsync(prefix: name).ToListAsync());

        Assert.Equal("ShareHasSnapshots", await ErrorAsync(() => share.DeleteAsync(includeSnapshots: false)));
        await share.DeleteAsync(includeSnapshots: true);
        Assert.False(await share.ExistsAsync());
        Assert.False(await share.WithSnapshot(snapshot.Snapshot).ExistsAsync());
    }

    [Fact]
    public async Task Listing_shares_in_pages_returns_each_one_once()
    {
        var prefix = "page-" + Guid.NewGuid().ToString("N")[..8];
        for (var index = 0; index < 4; index++)
        {
            var share = Shares.GetShareClient($"{prefix}-{index}");
            await share.CreateAsync();
            await share.CreateSnapshotAsync();
        }

        var names = new List<string>();
        await foreach (var page in Shares.GetSharesAsync(states: ShareStates.Snapshots, prefix: prefix).AsPages(pageSizeHint: 3))
        {
            Assert.InRange(page.Values.Count, 1, 3);
            names.AddRange(page.Values.Select(item => item.Name + "|" + item.Snapshot));
        }

        Assert.Equal((8, 8), (names.Count, names.Distinct(StringComparer.Ordinal).Count()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9 * Mebibyte + 13)]
    public async Task A_file_comes_back_as_it_was_written(int size)
    {
        var share = await NewShareAsync();
        var content = RandomNumberGenerator.GetBytes(size);
        var file = await NewFileAsync(share, "Tệp số 1 & more.bin", content);
        Assert.Equal(content, await ReadAsync(file));
        ShareFileProperties properties = await file.GetPropertiesAsync();
        Assert.Equal(size, properties.ContentLength);
        ShareStatistics usage = await share.GetStatisticsAsync();
        Assert.Equal(size, usage.ShareUsageInBytes);
    }

    [Fact]
    public async Task A_new_file_is_empty_until_it_is_written_and_ranges_can_be_replaced()
    {
        var share = await NewShareAsync();
        var file = share.GetRootDirectoryClient().GetFileClient("sparse");
        await file.CreateAsync(10_000);
        Assert.Equal(new byte[10_000], await ReadAsync(file));

        var expected = new byte[10_000];
        await PutAsync(100, 1000, 1);
        await PutAsync(500, 100, 2);
        await PutAsync(50, 100, 3);
        await PutAsync(9999, 1, 4);
        await file.ClearRangeAsync(new HttpRange(550, 200));
        expected.AsSpan(550, 200).Clear();
        Assert.Equal(expected, await ReadAsync(file));

        ShareFileRangeInfo ranges = await file.GetRangeListAsync(new ShareFileGetRangeListOptions());
        Assert.Equal([(50L, 500L), (750L, 350L), (9999L, 1L)], ranges.Ranges.Select(range => (range.Offset, range.Length!.Value)));
        ShareFileDownloadInfo part = await file.DownloadAsync(new ShareFileDownloadOptions
        {
            Range = new HttpRange(540, 20), TransferValidation = new DownloadTransferValidationOptions { ChecksumAlgorithm = StorageChecksumAlgorithm.MD5 }
        });
        var buffer = new MemoryStream();
        await part.Content.CopyToAsync(buffer);
        Assert.Equal(expected[540..560], buffer.ToArray());

        Assert.Equal("InvalidRange", await ErrorAsync(() => file.UploadRangeAsync(new HttpRange(9999, 2), new MemoryStream(new byte[2]))));

        async Task PutAsync(int offset, int length, byte value)
        {
            var bytes = Enumerable.Repeat(value, length).ToArray();
            bytes.CopyTo(expected, offset);
            await file.UploadRangeAsync(new HttpRange(offset, length), new MemoryStream(bytes));
        }
    }

    [Fact]
    public async Task Making_a_file_shorter_removes_the_end_for_good()
    {
        var share = await NewShareAsync();
        var file = await NewFileAsync(share, "file", Enumerable.Repeat((byte)7, 1000).ToArray());
        await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { HttpHeaders = new ShareFileHttpHeaders { ContentType = "text/x-test" } });
        await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { NewSize = 400 });
        await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { NewSize = 1000 });
        byte[] expected = [.. Enumerable.Repeat((byte)7, 400), .. new byte[600]];
        Assert.Equal(expected, await ReadAsync(file));
        ShareFileProperties properties = await file.GetPropertiesAsync();
        Assert.Equal("text/x-test", properties.ContentType);
    }

    [Fact]
    public async Task Directories_are_listed_in_pages_with_everything_that_was_asked_for()
    {
        var share = await NewShareAsync();
        var directory = share.GetDirectoryClient("Dir");
        await directory.CreateAsync();
        foreach (var name in (string[])["b", "A", "ä", "c.txt", "Zz"])
            await directory.GetFileClient(name).CreateAsync(5);
        await directory.CreateSubdirectoryAsync("sub");

        var items = new List<ShareFileItem>();
        var options = new ShareDirectoryGetFilesAndDirectoriesOptions { Traits = ShareFileTraits.All, IncludeExtendedInfo = true };
        await foreach (var page in directory.GetFilesAndDirectoriesAsync(options).AsPages(pageSizeHint: 4))
            items.AddRange(page.Values);
        // The SDK moves the directories of a page to its start, so only the files show the order of the server.
        Assert.Equal(["A", "b", "c.txt", "Zz", "ä"], items.Where(item => !item.IsDirectory).Select(item => item.Name));
        Assert.Equal(["sub"], items.Where(item => item.IsDirectory).Select(item => item.Name));
        Assert.All(items, item => Assert.True(item.Properties.CreatedOn is not null && item.Properties.ETag is not null && item.PermissionKey is not null && item.Id is not null));
        Assert.Equal(5, items.First(item => !item.IsDirectory).FileSize);
        options = new ShareDirectoryGetFilesAndDirectoriesOptions { Prefix = "C" };
        Assert.Equal(["c.txt"], await directory.GetFilesAndDirectoriesAsync(options).Select(item => item.Name).ToListAsync());

        Assert.Equal("DirectoryNotEmpty", await ErrorAsync(() => directory.DeleteAsync()));
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_are_the_same_file()
    {
        var share = await NewShareAsync();
        var directory = share.GetDirectoryClient("Folder");
        await directory.CreateAsync();
        Assert.Equal("ResourceAlreadyExists", await ErrorAsync(() => share.GetDirectoryClient("FOLDER").CreateAsync()));
        await directory.GetFileClient("Straße.TXT").CreateAsync(3);
        Assert.True(await share.GetDirectoryClient("folder").GetFileClient("straße.txt").ExistsAsync());
        Assert.Equal("ResourceTypeMismatch", await ErrorAsync(() => share.GetRootDirectoryClient().GetFileClient("folder").CreateAsync(1)));
        Assert.Equal("ParentNotFound", await ErrorAsync(() => share.GetDirectoryClient("none").GetFileClient("x").CreateAsync(1)));
    }

    [Fact]
    public async Task Dots_at_the_end_of_a_name_count_only_when_the_client_says_so()
    {
        var share = await NewShareAsync();
        await share.GetRootDirectoryClient().GetFileClient("name.").CreateAsync(1);
        Assert.Equal(["name"], await NamesAsync());
        var keeping = new ShareServiceClient(storage.FileEndpoint, storage.Credential, Options(keepDots: true)).GetShareClient(share.Name);
        await keeping.GetRootDirectoryClient().GetFileClient("name.").CreateAsync(2);
        Assert.Equal(["name", "name."], await NamesAsync());

        Task<List<string>> NamesAsync() => share.GetRootDirectoryClient().GetFilesAndDirectoriesAsync().Select(item => item.Name).ToListAsync().AsTask();
    }

    [Fact]
    public async Task Windows_properties_are_kept_and_changed_one_by_one()
    {
        var share = await NewShareAsync();
        var time = new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(1234567);
        PermissionInfo permission = await share.CreatePermissionAsync(new ShareFilePermission { Permission = "O:SYG:SYD:(A;;FA;;;SY)" });
        var file = share.GetRootDirectoryClient().GetFileClient("file");
        await file.CreateAsync(1, new ShareFileCreateOptions
        {
            SmbProperties = new FileSmbProperties
            {
                FileAttributes = NtfsFileAttributes.Hidden | NtfsFileAttributes.System, FileCreatedOn = time, FileLastWrittenOn = time,
                FilePermissionKey = permission.FilePermissionKey
            }
        });
        await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions
        {
            SmbProperties = new FileSmbProperties { FileAttributes = NtfsFileAttributes.ReadOnly }
        });
        ShareFileProperties properties = await file.GetPropertiesAsync();
        Assert.Equal((NtfsFileAttributes.ReadOnly, time, time, permission.FilePermissionKey),
            (properties.SmbProperties.FileAttributes, properties.SmbProperties.FileCreatedOn, properties.SmbProperties.FileLastWrittenOn,
                properties.SmbProperties.FilePermissionKey));
        ShareFilePermission stored = await share.GetPermissionAsync(permission.FilePermissionKey);
        Assert.Equal("O:SYG:SYD:(A;;FA;;;SY)", stored.Permission);

        // The attribute protects the content and the file.
        Assert.Equal("ReadOnlyAttribute", await ErrorAsync(() => file.UploadRangeAsync(new HttpRange(0, 1), new MemoryStream(new byte[1]))));
        Assert.Equal("ReadOnlyAttribute", await ErrorAsync(() => file.DeleteAsync()));
        Assert.Equal("ReadOnlyAttribute", await ErrorAsync(() => file.CreateAsync(1)));
    }

    [Fact]
    public async Task A_renamed_directory_takes_its_files_along()
    {
        var share = await NewShareAsync();
        var source = share.GetDirectoryClient("source");
        await source.CreateAsync();
        var inner = source.GetSubdirectoryClient("inner");
        await inner.CreateAsync();
        await inner.GetFileClient("file").CreateAsync(3);
        await inner.GetFileClient("file").UploadAsync(new MemoryStream([1, 2, 3]));

        ShareDirectoryClient moved = await source.RenameAsync("Moved");
        Assert.Equal([1, 2, 3], await ReadAsync(moved.GetSubdirectoryClient("inner").GetFileClient("file")));
        Assert.False(await source.ExistsAsync());

        // Only the case changes.
        await moved.RenameAsync("MOVED");
        Assert.Equal(["MOVED"], await share.GetRootDirectoryClient().GetFilesAndDirectoriesAsync().Select(item => item.Name).ToListAsync());
        Assert.Equal("DestinationInsideSource", await ErrorAsync(() => moved.RenameAsync("moved/inner/deeper")));
        Assert.True(await moved.GetSubdirectoryClient("inner").ExistsAsync());
    }

    [Fact]
    public async Task A_renamed_file_replaces_another_one_only_when_asked()
    {
        var share = await NewShareAsync();
        var source = await NewFileAsync(share, "source", [1]);
        var target = await NewFileAsync(share, "target", [2]);
        Assert.Equal("ResourceAlreadyExists", await ErrorAsync(() => source.RenameAsync("target")));
        Assert.Equal([2], await ReadAsync(target));
        await source.RenameAsync("target", new ShareFileRenameOptions { ReplaceIfExists = true });
        Assert.Equal([1], await ReadAsync(target));
        Assert.False(await source.ExistsAsync());
    }

    [Fact]
    public async Task Copies_keep_their_content_when_the_source_changes()
    {
        var share = await NewShareAsync();
        var content = RandomNumberGenerator.GetBytes(5000);
        var source = await NewFileAsync(share, "source", content);
        await source.SetMetadataAsync(new Dictionary<string, string> { ["k"] = "v" });
        var copy = share.GetRootDirectoryClient().GetFileClient("copy");
        ShareFileCopyInfo info = await copy.StartCopyAsync(source.Uri);
        Assert.Equal(CopyStatus.Success, info.CopyStatus);
        await source.ClearRangeAsync(new HttpRange(0, 2500));
        await source.DeleteAsync();
        Assert.Equal(content, await ReadAsync(copy));
        ShareFileProperties properties = await copy.GetPropertiesAsync();
        Assert.Equal(("v", info.CopyId, source.Uri.ToString()), (properties.Metadata["k"], properties.CopyId, properties.CopySource));

        // Onto itself, where dropping the old content first would lose it.
        await copy.StartCopyAsync(copy.Uri);
        Assert.Equal(content, await ReadAsync(copy));

        var part = share.GetRootDirectoryClient().GetFileClient("part");
        await part.CreateAsync(100);
        await part.UploadRangeFromUriAsync(copy.Uri, new HttpRange(50, 50), new HttpRange(1000, 50));
        byte[] expected = [.. new byte[50], .. content[1000..1050]];
        Assert.Equal(expected, await ReadAsync(part));
    }

    [Fact]
    public async Task A_file_can_be_copied_from_a_blob()
    {
        var container = await storage.NewContainerAsync();
        var content = RandomNumberGenerator.GetBytes(3000);
        var blob = container.GetBlobClient("dir/a blob");
        await blob.UploadAsync(new BinaryData(content));
        var share = await NewShareAsync();
        var file = share.GetRootDirectoryClient().GetFileClient("file");
        await file.StartCopyAsync(blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)));
        await blob.DeleteAsync();
        Assert.Equal(content, await ReadAsync(file));
        ShareFileProperties properties = await file.GetPropertiesAsync();
        Assert.DoesNotContain("sig=", properties.CopySource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_snapshot_does_not_change_and_shows_what_is_different()
    {
        var share = await NewShareAsync();
        var content = RandomNumberGenerator.GetBytes(4096);
        var file = await NewFileAsync(share, "file", content);
        ShareSnapshotInfo snapshot = await share.CreateSnapshotAsync();
        await file.UploadRangeAsync(new HttpRange(0, 10), new MemoryStream(new byte[10]));
        await file.ClearRangeAsync(new HttpRange(100, 50));
        var old = share.WithSnapshot(snapshot.Snapshot).GetRootDirectoryClient().GetFileClient("file");
        Assert.Equal(content, await ReadAsync(old));

        ShareFileRangeInfo changes = await file.GetRangeListDiffAsync(new ShareFileGetRangeListDiffOptions { PreviousSnapshot = snapshot.Snapshot });
        Assert.Equal([(0L, 10L)], changes.Ranges.Select(range => (range.Offset, range.Length!.Value)));
        Assert.Equal([(100L, 50L)], changes.ClearRanges.Select(range => (range.Offset, range.Length!.Value)));

        Assert.Equal("InvalidQueryParameterValue", await ErrorAsync(() => old.DeleteAsync()));
        await file.DeleteAsync();
        await file.StartCopyAsync(old.Uri);
        Assert.Equal(content, await ReadAsync(file));
        await share.WithSnapshot(snapshot.Snapshot).DeleteAsync();
        Assert.Equal(content, await ReadAsync(file));
    }

    [Fact]
    public async Task A_leased_file_can_only_be_changed_with_its_lease()
    {
        var share = await NewShareAsync();
        var file = await NewFileAsync(share, "file", [1, 2, 3]);
        ShareFileLease lease = await file.GetShareLeaseClient().AcquireAsync();
        Assert.Equal("LeaseIdMissing", await ErrorAsync(() => file.ClearRangeAsync(new HttpRange(0, 1))));
        Assert.Equal("LeaseIdMissing", await ErrorAsync(() => file.DeleteAsync()));
        Assert.Equal("LeaseIdMissing", await ErrorAsync(() => file.RenameAsync("other")));
        var other = await NewFileAsync(share, "source", [9]);
        Assert.Equal("LeaseIdMissing", await ErrorAsync(() => other.RenameAsync("file", new ShareFileRenameOptions { ReplaceIfExists = true })));
        await file.ClearRangeAsync(new HttpRange(0, 1), new ShareFileRequestConditions { LeaseId = lease.LeaseId });
        await file.GetShareLeaseClient(lease.LeaseId).ReleaseAsync();
        await file.DeleteAsync();

        ShareFileLease held = await share.GetShareLeaseClient().AcquireAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("LeaseIdMissing", await ErrorAsync(() => share.DeleteAsync()));
        await share.DeleteAsync(new ShareDeleteOptions { Conditions = new ShareFileRequestConditions { LeaseId = held.LeaseId } });
    }

    [Fact]
    public async Task A_share_holds_no_more_than_its_quota()
    {
        var share = await NewShareAsync();
        await share.SetPropertiesAsync(new ShareSetPropertiesOptions { QuotaInGB = 1 });
        var file = share.GetRootDirectoryClient().GetFileClient("file");
        await file.CreateAsync(1024L * Mebibyte);
        Assert.Equal("ShareSizeLimitReached", await ErrorAsync(() => share.GetRootDirectoryClient().GetFileClient("more").CreateAsync(1)));
        Assert.Equal("ShareSizeLimitReached", await ErrorAsync(() => file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { NewSize = 1024L * Mebibyte + 1 })));
        await file.CreateAsync(1024L * Mebibyte);
    }

    /// <summary>A client that does not know about renames would apply the changes to the wrong file.</summary>
    [Fact]
    public async Task Changes_of_a_renamed_file_are_shown_only_to_who_asks_for_it()
    {
        var share = await NewShareAsync();
        await share.CreateDirectoryAsync("dir");
        await (await NewFileAsync(share, "file", new byte[1000])).UploadRangeAsync(new HttpRange(0, 1000), new MemoryStream(RandomNumberGenerator.GetBytes(1000)));
        ShareSnapshotInfo snapshot = await share.CreateSnapshotAsync();
        ShareFileClient moved = await share.GetRootDirectoryClient().GetFileClient("file").RenameAsync("dir/moved");
        await moved.UploadRangeAsync(new HttpRange(5, 10), new MemoryStream(new byte[10]));

        var options = new ShareFileGetRangeListDiffOptions { PreviousSnapshot = snapshot.Snapshot };
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() => moved.GetRangeListDiffAsync(options));
        Assert.Equal(409, refused.Status);
        options.IncludeRenames = true;
        Assert.Equal([(5L, 10L)], (await moved.GetRangeListDiffAsync(options)).Value.Ranges.Select(range => (range.Offset, range.Length!.Value)));

        // A new file has nothing to do with the one that had its name.
        var other = await NewFileAsync(share, "file", [1, 2, 3]);
        options.IncludeRenames = false;
        Assert.Equal([(0L, 3L)], (await other.GetRangeListDiffAsync(options)).Value.Ranges.Select(range => (range.Offset, range.Length!.Value)));
    }

    [Fact]
    public async Task A_link_gives_the_access_it_was_made_for()
    {
        var share = await NewShareAsync();
        var file = await NewFileAsync(share, "a file.txt", [1, 2, 3]);
        await NewFileAsync(share, "other", [4]);
        var expires = DateTimeOffset.UtcNow.AddHours(1);

        var reading = new ShareFileClient(file.GenerateSasUri(ShareFileSasPermissions.Read, expires), Options());
        Assert.Equal([1, 2, 3], await ReadAsync(reading));
        Assert.Equal("AuthorizationPermissionMismatch", await ErrorAsync(() => reading.DeleteAsync()));
        var moved = new UriBuilder(reading.Uri) { Path = reading.Uri.AbsolutePath.Replace("a%20file.txt", "other", StringComparison.Ordinal) };
        Assert.Equal("AuthenticationFailed", await ErrorAsync(() => new ShareFileClient(moved.Uri, Options()).DownloadAsync()));

        var creating = new ShareClient(share.GenerateSasUri(ShareSasPermissions.Create, expires), Options()).GetRootDirectoryClient();
        await creating.GetFileClient("new").CreateAsync(1);
        Assert.Equal("AuthorizationPermissionMismatch", await ErrorAsync(() => creating.GetFileClient("other").CreateAsync(1)));
        Assert.Equal("AuthorizationPermissionMismatch", await ErrorAsync(() => creating.GetFilesAndDirectoriesAsync().ToListAsync().AsTask()));

        var writing = new ShareClient(share.GenerateSasUri(ShareSasPermissions.All, expires), Options()).GetRootDirectoryClient();
        await writing.GetFileClient("new").RenameAsync("renamed");
        Assert.True(await writing.GetFileClient("renamed").ExistsAsync());
        Assert.Contains("renamed", await writing.GetFilesAndDirectoriesAsync().Select(item => item.Name).ToListAsync());

        await share.SetAccessPolicyAsync([new ShareSignedIdentifier { Id = "reader", AccessPolicy = new ShareAccessPolicy { PolicyExpiresOn = expires, Permissions = "r" } }]);
        var builder = new ShareSasBuilder { ShareName = share.Name, FilePath = "other", Resource = "f", Identifier = "reader" };
        Assert.Equal([4], await ReadAsync(new ShareFileClient(share.GetRootDirectoryClient().GetFileClient("other").GenerateSasUri(builder), Options())));
        await share.SetAccessPolicyAsync([]);
        Assert.Equal("AuthorizationFailure", await ErrorAsync(() =>
            new ShareFileClient(share.GetRootDirectoryClient().GetFileClient("other").GenerateSasUri(builder), Options()).DownloadAsync()));

        var account = Shares.GenerateAccountSasUri(AccountSasPermissions.All, expires, AccountSasResourceTypes.All);
        Assert.Equal([4], await ReadAsync(new ShareServiceClient(account, Options()).GetShareClient(share.Name).GetRootDirectoryClient().GetFileClient("other")));
    }

    [Fact]
    public async Task Handles_and_service_properties_answer_like_a_share_nobody_has_mounted()
    {
        var share = await NewShareAsync();
        var file = await NewFileAsync(share, "file", [1]);
        Assert.Empty(await file.GetHandlesAsync().ToListAsync());
        Assert.Empty(await share.GetRootDirectoryClient().GetHandlesAsync(recursive: true).ToListAsync());
        Assert.Equal(0, (await file.ForceCloseAllHandlesAsync()).ClosedHandlesCount);
        ShareServiceProperties properties = await Shares.GetPropertiesAsync();
        Assert.False(properties.HourMetrics.Enabled);
    }

    [Theory]
    [InlineData("a:b")]
    [InlineData("a|b")]
    [InlineData("a*")]
    public async Task Names_that_windows_does_not_allow_are_refused(string name)
    {
        var share = await NewShareAsync();
        Assert.Equal("InvalidResourceName", await ErrorAsync(() => share.GetRootDirectoryClient().GetFileClient(name).CreateAsync(1)));
    }
}
