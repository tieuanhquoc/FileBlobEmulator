using System.Net;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Azure.Storage.Files.DataLake.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.DataLake;

/// <summary>Data Lake through its SDK, and next to the Blob SDK on the same data.</summary>
[Collection(StorageCollection.Name)]
public sealed class DataLakeTests(StorageFixture storage)
{
    [Fact]
    public async Task Files_are_written_in_parts_and_read_by_both_services()
    {
        var (files, blobs) = await NewAsync();
        var file = files.GetFileClient("a/b/file.txt");
        await file.CreateAsync(new DataLakePathCreateOptions
        {
            HttpHeaders = new PathHttpHeaders { ContentType = "text/plain" }, Metadata = new Dictionary<string, string> { ["k"] = "v" }
        });
        // Parts can arrive in any order, and count only once they are flushed.
        await file.AppendAsync(new MemoryStream([4, 5]), 3);
        await file.AppendAsync(new MemoryStream([1, 2, 3]), 0);
        Assert.Equal(0, (await file.GetPropertiesAsync()).Value.ContentLength);
        await Expect.ErrorAsync(400, "InvalidFlushPosition", () => file.FlushAsync(4));
        await Expect.ErrorAsync(400, "InvalidFlushPosition", () => file.FlushAsync(6));
        await file.FlushAsync(3, new DataLakeFileFlushOptions { RetainUncommittedData = true });
        await file.FlushAsync(5);
        await file.AppendAsync(new MemoryStream([6]), 5, new DataLakeFileAppendOptions { Flush = true });
        await Expect.ErrorAsync(400, "InvalidQueryParameterValue", () => file.AppendAsync(new MemoryStream([9]), 2));

        Assert.Equal([1, 2, 3, 4, 5, 6], (await file.ReadContentAsync()).Value.Content.ToArray());
        var blob = blobs.GetBlobClient("a/b/file.txt");
        Assert.Equal([1, 2, 3, 4, 5, 6], (await blob.DownloadContentAsync()).Value.Content.ToArray());
        BlobProperties properties = await blob.GetPropertiesAsync();
        Assert.Equal(("text/plain", "v"), (properties.ContentType, properties.Metadata["k"]));

        var large = Expect.RandomBytes(5_000_000);
        await file.UploadAsync(new MemoryStream(large), new DataLakeFileUploadOptions
        {
            TransferOptions = new Azure.Storage.StorageTransferOptions { MaximumTransferSize = 1_000_000, InitialTransferSize = 1_000_000 }
        });
        Assert.Equal(large, (await blob.DownloadContentAsync()).Value.Content.ToArray());

        await Expect.ErrorAsync(404, "PathNotFound", () => files.GetFileClient("none").AppendAsync(new MemoryStream([1]), 0));
        await Expect.ErrorAsync(404, "FilesystemNotFound", () => Service().GetFileSystemClient("no-such-one").GetFileClient("x").CreateAsync());
    }

    [Fact]
    public async Task Directories_and_files_do_not_take_each_others_place()
    {
        var (files, blobs) = await NewAsync();
        await files.GetFileClient("dir/file").CreateAsync();
        Assert.True((await files.GetDirectoryClient("dir").GetPropertiesAsync()).Value.IsDirectory);
        Assert.False((await files.GetFileClient("dir/file").GetPropertiesAsync()).Value.IsDirectory);
        await Expect.ErrorAsync(409, "PathConflict", () => files.GetFileClient("dir").CreateAsync());
        await Expect.ErrorAsync(409, "PathConflict", () => files.GetDirectoryClient("dir/file").CreateAsync());
        await Expect.ErrorAsync(409, "PathConflict", () => files.GetFileClient("dir/file/below").CreateAsync());
        await Expect.ErrorAsync(409, "PathConflict", () => blobs.GetBlobClient("dir").UploadAsync(BinaryData.FromString("x"), overwrite: true));
        await Expect.ErrorAsync(409, "DirectoryNotEmpty", () => blobs.GetBlobClient("dir").DeleteAsync());
        Assert.Null(await files.GetDirectoryClient("dir").CreateIfNotExistsAsync());
        await Expect.ErrorAsync(409, "PathAlreadyExists", () => files.GetDirectoryClient("dir").CreateAsync(
            new DataLakePathCreateOptions { Conditions = new DataLakeRequestConditions { IfNoneMatch = ETag.All } }));

        // Changing metadata, also through the Blob service, leaves it a directory with everything in it.
        await blobs.GetBlobClient("dir").SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" });
        PathProperties properties = await files.GetDirectoryClient("dir").GetPropertiesAsync();
        Assert.True(properties.IsDirectory);
        Assert.Equal("b", properties.Metadata["a"]);
        await files.GetDirectoryClient("dir").CreateAsync();
        Assert.Equal(["dir/file"], await NamesAsync(files, "dir", false));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1000)]
    public async Task Blobs_uploaded_without_directories_are_listed_in_them(int pageSize)
    {
        var (files, blobs) = await NewAsync();
        foreach (var name in new[] { "a-b", "a/1/x", "a/1/y", "a/2", "a.txt", "é/ü", "z/z/z/z" })
            await blobs.UploadBlobAsync(name, BinaryData.FromString(name));
        // A directory that is not stored itself comes where its content is, and "/" sorts behind "-" and ".".
        Assert.Equal(["a-b", "a.txt", "a", "z", "é"], await NamesAsync(files, null, false, pageSize));
        // This also stores the directory it is in.
        await files.GetDirectoryClient("a/empty").CreateAsync();
        Assert.Equal(["a", "a-b", "a.txt", "z", "é"], await NamesAsync(files, null, false, pageSize));
        Assert.Equal(["a/1", "a/2", "a/empty"], await NamesAsync(files, "a", false, pageSize));
        Assert.Equal(["a", "a-b", "a.txt", "a/1", "a/1/x", "a/1/y", "a/2", "a/empty", "z", "z/z", "z/z/z", "z/z/z/z", "é", "é/ü"],
            await NamesAsync(files, null, true, pageSize));
        Assert.Equal(["z/z/z", "z/z/z/z"], await NamesAsync(files, "z/z", true, pageSize));
        var listed = await ListAsync(files, "a", false, pageSize);
        Assert.Equal([true, false, true], listed.ConvertAll(item => item.IsDirectory == true));
        Assert.Equal(3, listed[1].ContentLength);
        await Expect.ErrorAsync(404, "PathNotFound", () => NamesAsync(files, "none", false));
        await Expect.ErrorAsync(404, "PathNotFound", () => NamesAsync(files, "a/1/x/none", false));
    }

    [Fact]
    public async Task A_directory_moves_with_everything_in_it()
    {
        var (files, blobs) = await NewAsync();
        await files.GetFileClient("from/sub/one").UploadAsync(new MemoryStream([1]));
        await blobs.UploadBlobAsync("from/implied/two", BinaryData.FromBytes([2]));
        await blobs.UploadBlobAsync("from-beside", BinaryData.FromBytes([3]));
        await files.GetFileClient("from/three").CreateAsync();
        await files.GetFileClient("from/three").AppendAsync(new MemoryStream([3]), 0);
        var etag = (await files.GetFileClient("from/sub/one").GetPropertiesAsync()).Value.ETag;
        var snapshot = (await blobs.GetBlobClient("from/implied/two").CreateSnapshotAsync()).Value.Snapshot;

        await Expect.ErrorAsync(404, "RenameDestinationParentPathNotFound", () => files.GetDirectoryClient("from").RenameAsync("no/to"));
        await Expect.ErrorAsync(409, "InvalidRenameSourcePath", () => files.GetDirectoryClient("from").RenameAsync("from/sub/deeper"));
        await Expect.ErrorAsync(404, "SourcePathNotFound", () => files.GetDirectoryClient("none").RenameAsync("to"));
        await files.GetFileClient("full/file").CreateAsync();
        await Expect.ErrorAsync(409, "DirectoryNotEmpty", () => files.GetDirectoryClient("from").RenameAsync("full"));
        await Expect.ErrorAsync(409, "InvalidSourceOrDestinationResourceType", () => files.GetDirectoryClient("from").RenameAsync("from-beside"));

        await files.GetDirectoryClient("to").CreateAsync();
        DataLakeDirectoryClient moved = await files.GetDirectoryClient("from").RenameAsync("to");
        Assert.Equal("to", moved.Path);
        Assert.Equal(["from-beside", "full", "full/file", "to", "to/implied", "to/implied/two", "to/sub", "to/sub/one", "to/three"],
            await NamesAsync(files, null, true));
        Assert.Equal(etag, (await files.GetFileClient("to/sub/one").GetPropertiesAsync()).Value.ETag);
        Assert.Equal([2], (await blobs.GetBlobClient("to/implied/two").WithSnapshot(snapshot).DownloadContentAsync()).Value.Content.ToArray());
        // Data that was not flushed yet goes along.
        await files.GetFileClient("to/three").FlushAsync(1);
        Assert.Equal([3], (await files.GetFileClient("to/three").ReadContentAsync()).Value.Content.ToArray());

        // A file replaces another one, also in another filesystem.
        var (other, _) = await NewAsync();
        await other.GetFileClient("target").UploadAsync(new MemoryStream([9]));
        await files.GetFileClient("to/sub/one").RenameAsync("target", other.Name);
        Assert.Equal([1], (await other.GetFileClient("target").ReadContentAsync()).Value.Content.ToArray());
        Assert.False(await files.GetFileClient("to/sub/one").ExistsAsync());
        await Expect.ErrorAsync(409, "PathAlreadyExists", () => files.GetFileClient("to/three").RenameAsync("target", other.Name,
            destinationConditions: new DataLakeRequestConditions { IfNoneMatch = ETag.All }));
    }

    [Fact]
    public async Task Names_that_need_encoding_can_be_moved()
    {
        var (files, _) = await NewAsync();
        foreach (var name in new[] { "a b", "a%20b", "ü+&=#?", "日本" })
        {
            await files.GetFileClient(name).UploadAsync(new MemoryStream([1]));
            await files.GetDirectoryClient("to").CreateAsync();
            // Not through the SDK, which takes a question mark in the destination for the start of a query.
            var signature = files.GenerateSasUri(DataLakeFileSystemSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
            var encoded = Uri.EscapeDataString(name);
            Assert.Equal((201, null), await SendAsync(HttpMethod.Put, $"{files.Uri}/to/{encoded}{signature}",
                ("x-ms-rename-source", $"/{files.Name}/{encoded}{signature}")));
            Assert.Equal(["to/" + name], await NamesAsync(files, "to", true));
            await files.GetFileClient("to/" + name).RenameAsync("back");
            await files.GetFileClient("back").DeleteAsync();
            await files.GetDirectoryClient("to").DeleteAsync();
        }
    }

    [Fact]
    public async Task The_source_of_a_rename_can_start_with_the_account_like_the_path_of_its_address()
    {
        var (files, _) = await NewAsync();
        await files.GetFileClient("dir/a b").UploadAsync(new MemoryStream([1]));
        Assert.Equal(201, await RenameAsync(files, $"/{TestAccount.Name}/{files.Name}/dir/a%20b", "one"));

        // The first part is the file system, when there is one with the name of the account.
        var same = Service().GetFileSystemClient(TestAccount.Name);
        await same.CreateAsync();
        try
        {
            await same.GetFileClient($"{files.Name}/one").UploadAsync(new MemoryStream([2, 2]));
            Assert.Equal(201, await RenameAsync(same, $"/{TestAccount.Name}/{files.Name}/one", "two"));
            Assert.Equal(2, (await same.GetFileClient("two").GetPropertiesAsync()).Value.ContentLength);
            Assert.True(await files.GetFileClient("one").ExistsAsync());
        }
        finally
        {
            await same.DeleteAsync();
        }

        async Task<int> RenameAsync(DataLakeFileSystemClient target, string source, string name)
        {
            var signature = target.GenerateSasUri(DataLakeFileSystemSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
            return (await SendAsync(HttpMethod.Put, $"{target.Uri}/{name}{signature}", ("x-ms-rename-source", source + signature))).Status;
        }
    }

    [Fact]
    public async Task Leases_and_legal_holds_below_a_directory_stop_deleting_and_moving_it()
    {
        var (files, blobs) = await NewAsync();
        var file = files.GetFileClient("dir/sub/file");
        await file.UploadAsync(new MemoryStream([1]));
        await files.GetFileClient("dir/other").CreateAsync();
        var directory = files.GetDirectoryClient("dir");
        var lease = file.GetDataLakeLeaseClient();
        await lease.AcquireAsync(DataLakeLeaseClient.InfiniteLeaseDuration);
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => directory.DeleteAsync());
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => directory.RenameAsync("to"));
        await lease.ReleaseAsync();

        var blob = blobs.GetBlobClient("dir/sub/file");
        await blob.SetLegalHoldAsync(true);
        await Expect.ErrorAsync(409, "BlobImmutableDueToLegalHold", () => directory.DeleteAsync());
        await Expect.ErrorAsync(409, "BlobImmutableDueToLegalHold", () => directory.RenameAsync("to"));
        // Nothing of it was done.
        Assert.Equal(["dir", "dir/other", "dir/sub", "dir/sub/file"], await NamesAsync(files, null, true));
        await blob.SetLegalHoldAsync(false);

        var own = directory.GetDataLakeLeaseClient();
        await own.AcquireAsync(DataLakeLeaseClient.InfiniteLeaseDuration);
        await Expect.ErrorAsync(412, "LeaseIdMissing", () => directory.DeleteAsync());
        await directory.DeleteAsync(new DataLakeRequestConditions { LeaseId = own.LeaseId });
        Assert.Empty(await NamesAsync(files, null, true));
    }

    [Fact]
    public async Task A_directory_is_deleted_only_when_that_is_asked_for()
    {
        var (files, blobs) = await NewAsync();
        await blobs.UploadBlobAsync("implied/file", BinaryData.FromString("x"));
        await blobs.UploadBlobAsync("implied-beside", BinaryData.FromString("x"));
        await blobs.GetBlockBlobClient("implied/staged").StageBlockAsync("AAAA", new MemoryStream([1]));
        await blobs.GetBlobClient("implied/file").CreateSnapshotAsync();
        await Expect.ErrorAsync(409, "DirectoryNotEmpty", () => files.GetDirectoryClient("implied").DeleteAsync(recursive: false));
        await files.GetDirectoryClient("implied").DeleteAsync();
        Assert.Equal(["implied-beside"], (await blobs.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.All }).ToListAsync()).ConvertAll(item => item.Name));
        await Expect.ErrorAsync(404, "PathNotFound", () => files.GetDirectoryClient("implied").DeleteAsync());
        await files.GetFileClient("implied-beside").DeleteAsync();
        Assert.False(await files.GetFileClient("implied-beside").DeleteIfExistsAsync());
        await Expect.ErrorAsync(404, "PathNotFound", () => files.GetFileClient("implied-beside").DeleteAsync());
    }

    [Fact]
    public async Task Access_control_lists_are_stored_and_handed_down()
    {
        var (files, _) = await NewAsync();
        var directory = files.GetDirectoryClient("dir");
        await directory.CreateAsync();
        PathAccessControl access = await directory.GetAccessControlAsync();
        Assert.Equal(("$superuser", "$superuser", "rwxr-x---"), (access.Owner, access.Group, access.Permissions.ToSymbolicPermissions()));

        await directory.SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList(
            "user::rwx,user:u1:r--,group::r-x,mask::r-x,other::---,default:user::rwx,default:user:u2:rwx,default:group::r-x,default:mask::rwx,default:other::---"));
        await directory.GetFileClient("file").CreateAsync();
        await directory.GetSubDirectoryClient("sub").CreateAsync();
        Assert.Equal("user::rw-,user:u2:rwx,group::r-x,mask::rw-,other::---", await AclAsync(directory.GetFileClient("file")));
        Assert.Contains("default:user:u2:rwx", await AclAsync(directory.GetSubDirectoryClient("sub")), StringComparison.Ordinal);

        await files.GetFileClient("own").CreateAsync(new DataLakePathCreateOptions
        {
            AccessOptions = new DataLakeAccessOptions { Permissions = "0640", Umask = "0022", Owner = "me", Group = "us" }
        });
        access = await files.GetFileClient("own").GetAccessControlAsync();
        Assert.Equal(("me", "us", "rw-r-----"), (access.Owner, access.Group, access.Permissions.ToSymbolicPermissions()));
        await files.GetFileClient("own").SetPermissionsAsync(PathPermissions.ParseSymbolicPermissions("rwxrwx--T"), owner: "you");
        access = await files.GetFileClient("own").GetAccessControlAsync();
        Assert.Equal(("you", "us", "rwxrwx--T"), (access.Owner, access.Group, access.Permissions.ToSymbolicPermissions()));

        // The root is no blob, and keeps its list all the same.
        var root = files.GetDirectoryClient("");
        await root.SetPermissionsAsync(PathPermissions.ParseOctalPermissions("0700"));
        Assert.Equal("user::rwx,group::---,other::---", await AclAsync(root));
    }

    [Fact]
    public async Task Access_can_be_changed_for_a_whole_tree_in_batches()
    {
        var (files, blobs) = await NewAsync();
        foreach (var name in new[] { "dir/a/1", "dir/a/2", "dir/b", "dir/c/d/e", "beside" })
            await blobs.UploadBlobAsync(name, BinaryData.FromString("x"));
        var directory = files.GetDirectoryClient("dir");
        AccessControlChangeResult result = await directory.UpdateAccessControlRecursiveAsync(
            PathAccessControlExtensions.ParseAccessControlList("user:u1:rwx,default:user:u1:rwx"), options: new AccessControlChangeOptions { BatchSize = 2 });
        Assert.Equal((4, 4, 0), (result.Counters.ChangedDirectoriesCount, result.Counters.ChangedFilesCount, result.Counters.FailedChangesCount));
        Assert.Equal("user::rw-,user:u1:rwx,group::r--,mask::rwx,other::---", await AclAsync(files.GetFileClient("dir/a/1")));
        Assert.Contains("default:user:u1:rwx", await AclAsync(files.GetDirectoryClient("dir/c/d")), StringComparison.Ordinal);
        Assert.DoesNotContain("u1", await AclAsync(files.GetFileClient("beside")), StringComparison.Ordinal);

        await directory.RemoveAccessControlRecursiveAsync(RemovePathAccessControlItem.ParseAccessControlList("user:u1,mask,default:user:u1"));
        Assert.Equal("user::rw-,group::r--,other::---", await AclAsync(files.GetFileClient("dir/a/1")));
        await directory.SetAccessControlRecursiveAsync(PathAccessControlExtensions.ParseAccessControlList("user::r--,group::r--,other::r--"));
        Assert.Equal("user::r--,group::r--,other::r--", await AclAsync(files.GetFileClient("dir/c/d/e")));
        Assert.Equal([1], (await blobs.GetBlobClient("dir/b").DownloadContentAsync()).Value.Content.ToArray().Select(_ => 1));
    }

    /// <summary>An empty blob whose name ends in a slash only marks a directory. One with content is data.</summary>
    [Fact]
    public async Task A_blob_with_content_that_is_named_like_a_directory_is_not_dropped_with_it()
    {
        var (files, blobs) = await NewAsync();
        await files.GetDirectoryClient("source").CreateAsync();
        var signature = files.GenerateSasUri(DataLakeFileSystemSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
        // By hand, because the SDK removes the slash at the end of a name.
        foreach (var (name, content) in new[] { ("data/", "x"), ("mark/", "") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{files.Uri}/{name}{signature}") { Content = new StringContent(content) };
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            using var response = await storage.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        Assert.Equal((409, "DirectoryNotEmpty"), await SendAsync(HttpMethod.Delete, $"{files.Uri}/data{signature}&recursive=false"));
        Assert.Equal((409, "DirectoryNotEmpty"),
            await SendAsync(HttpMethod.Put, $"{files.Uri}/data{signature}", ("x-ms-rename-source", $"/{files.Name}/source{signature}")));
        Assert.Equal(["data/", "mark/", "source"], (await blobs.GetBlobsAsync().ToListAsync()).Select(blob => blob.Name));
        Assert.Equal(200, (await SendAsync(HttpMethod.Delete, $"{files.Uri}/mark{signature}&recursive=false")).Status);
        Assert.Equal(200, (await SendAsync(HttpMethod.Delete, $"{files.Uri}/data{signature}&recursive=true")).Status);
        Assert.Equal(["source"], (await blobs.GetBlobsAsync().ToListAsync()).Select(blob => blob.Name));
    }

    [Fact]
    public async Task The_status_of_a_path_does_not_show_what_the_user_stored_with_it()
    {
        var (files, blobs) = await NewAsync();
        // Other tools make a directory through the Blob service, by nothing but its metadata.
        foreach (var (name, mark) in new[] { ("file", "false"), ("marked", "true") })
        {
            await blobs.GetBlobClient(name).UploadAsync(BinaryData.FromString(""),
                new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["secret"] = "1", ["hdi_isfolder"] = mark } });
        }

        await files.GetDirectoryClient("made").CreateAsync();
        var signature = files.GenerateSasUri(DataLakeFileSystemSasPermissions.Execute, DateTimeOffset.UtcNow.AddHours(1)).Query;
        foreach (var (name, type, permissions) in new[] { ("file", "file", "rw-r-----"), ("marked", "directory", "rwxr-x---"), ("made", "directory", "rwxr-x---") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"{files.Uri}/{name}{signature}&action=getStatus");
            using var response = await storage.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal((type, permissions), (response.Headers.GetValues("x-ms-resource-type").Single(), response.Headers.GetValues("x-ms-permissions").Single()));
            Assert.DoesNotContain(response.Headers, header => header.Key.StartsWith("x-ms-meta-", StringComparison.OrdinalIgnoreCase) || header.Key is "x-ms-properties");
        }
    }

    [Fact]
    public async Task A_signature_for_a_directory_opens_what_is_in_it_and_nothing_else()
    {
        var (files, blobs) = await NewAsync();
        foreach (var name in new[] { "dir/sub/file", "dir/sub/to/x", "dir/other", "dir/sub-beside" })
            await blobs.UploadBlobAsync(name, BinaryData.FromString("x"));
        var uri = files.GetDirectoryClient("dir/sub").GenerateSasUri(DataLakeSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        var signed = new DataLakeFileSystemClient(new Uri(files.Uri + uri.Query), ClientDefaults.Apply(new DataLakeClientOptions()));
        Assert.Equal(["dir/sub/file", "dir/sub/to", "dir/sub/to/x"], await NamesAsync(signed, "dir/sub", true));
        await signed.GetFileClient("dir/sub/new").UploadAsync(new MemoryStream([1]));
        await signed.GetFileClient("dir/sub/new").RenameAsync("dir/sub/to/new");
        await signed.GetFileClient("dir/sub/to/new").SetPermissionsAsync(PathPermissions.ParseOctalPermissions("0600"));
        await signed.GetDirectoryClient("dir/sub/to").DeleteAsync();
        foreach (var refused in new Func<Task>[]
                 {
                     () => NamesAsync(signed, "dir", true), () => NamesAsync(signed, null, true), () => NamesAsync(signed, "dir/sub-beside", true),
                     () => signed.GetFileClient("dir/other").ReadContentAsync(), () => signed.GetFileClient("dir/sub-beside").ReadContentAsync(),
                     () => signed.GetDirectoryClient("dir").DeleteAsync(), () => signed.GetFileClient("dir/sub/file").RenameAsync("dir/moved")
                 })
        {
            Assert.Equal(403, (await Assert.ThrowsAnyAsync<RequestFailedException>(refused)).Status);
        }

        // Not even with another depth or as a signature for something else.
        foreach (var query in new[] { uri.Query.Replace("sdd=2", "sdd=1", StringComparison.Ordinal), uri.Query.Replace("sr=d", "sr=c", StringComparison.Ordinal) })
        {
            using var response = await storage.Http.GetAsync($"{files.Uri}/dir/other{query}");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_signature_for_one_blob_does_not_reach_what_is_below_its_name()
    {
        var (files, blobs) = await NewAsync();
        await files.GetFileClient("dir/file").CreateAsync();
        var uri = blobs.GetBlobClient("dir").GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal((403, "AuthorizationPermissionMismatch"), await SendAsync(HttpMethod.Delete, $"{uri}&recursive=true"));
        Assert.Equal((403, "AuthorizationPermissionMismatch"), await SendAsync(HttpMethod.Patch, $"{uri}&action=setAccessControlRecursive&mode=modify",
            ("x-ms-acl", "user:u:rwx")));
        var to = blobs.GetBlobClient("to").GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal((403, "AuthorizationPermissionMismatch"), await SendAsync(HttpMethod.Put, $"{to}", ("x-ms-rename-source", $"/{files.Name}/dir{uri.Query}")));
        // Without a signature of its own, the source is not covered by the one of the destination.
        Assert.Equal(403, (await SendAsync(HttpMethod.Put, $"{to}", ("x-ms-rename-source", $"/{files.Name}/dir"))).Status);
        Assert.Equal(["dir", "dir/file"], await NamesAsync(files, null, true));
    }

    [Fact]
    public async Task What_a_request_of_data_lake_does_not_apply_is_refused()
    {
        var (files, _) = await NewAsync();
        var signature = files.GenerateSasUri(DataLakeFileSystemSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query;
        var file = $"{files.Uri}/file{signature}";
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Put, $"{file}&resource=file", ("x-ms-tags", "a=b")));
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Put, $"{file}&resource=file", ("x-ms-legal-hold", "true")));
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Put, $"{file}&resource=directory", ("x-ms-expiry-option", "NeverExpire")));
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Put, file, ("x-ms-blob-type", "BlockBlob"), ("x-ms-acl", "user::rwx")));
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Put, file, ("x-ms-blob-type", "BlockBlob"), ("x-ms-lease-duration", "15")));
        Assert.Equal((201, null), await SendAsync(HttpMethod.Put, $"{file}&resource=file"));
        Assert.Equal((400, "UnsupportedHeader"), await SendAsync(HttpMethod.Patch, $"{file}&action=flush&position=0", ("x-ms-lease-action", "acquire")));
        Assert.Equal((400, "InvalidQueryParameterValue"), await SendAsync(HttpMethod.Delete, $"{file}&recursive=true&snapshot=2026-01-01T00:00:00.0000000Z"));
        Assert.Equal((400, "UnsupportedQueryParameter"), await SendAsync(HttpMethod.Patch, $"{file}&action=other"));
        Assert.Equal((400, "InvalidHeaderValue"), await SendAsync(HttpMethod.Patch, $"{file}&action=setAccessControl", ("x-ms-acl", "user::rwx")));
        Assert.Equal((400, "InvalidInput"),
            await SendAsync(HttpMethod.Patch, $"{file}&action=setAccessControl", ("x-ms-acl", "user::rwx,group::r-x,other::---"), ("x-ms-permissions", "0700")));

        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{files.Uri}/none{signature}");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await storage.Http.SendAsync(request);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("PathNotFound", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Filesystems_work_without_the_blob_service()
    {
        var account = new Azure.Storage.Sas.AccountSasBuilder(AccountSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1), AccountSasServices.Blobs,
            AccountSasResourceTypes.All).ToSasQueryParameters(storage.Credential);
        var name = "test-" + Guid.NewGuid().ToString("N");
        var url = $"{storage.BlobEndpoint}/{name}?resource=filesystem&{account}";
        Assert.Equal((201, null), await SendAsync(HttpMethod.Put, url, ("x-ms-properties", "a=Yg==")));
        Assert.Equal((409, "FilesystemAlreadyExists"), await SendAsync(HttpMethod.Put, url));
        Assert.Equal((200, null), await SendAsync(HttpMethod.Patch, url, ("x-ms-properties", "c=ZA==")));
        using (var request = new HttpRequestMessage(HttpMethod.Head, url))
        using (var response = await storage.Http.SendAsync(request))
            Assert.Equal("c=ZA==", response.Headers.GetValues("x-ms-properties").Single());
        using (var listed = JsonDocument.Parse(await storage.Http.GetStringAsync($"{storage.BlobEndpoint}/?resource=account&prefix={name}&{account}")))
            Assert.Equal(name, listed.RootElement.GetProperty("filesystems").EnumerateArray().Single().GetProperty("name").GetString());

        var file = $"{storage.BlobEndpoint}/{name}/dir/file?{account}";
        Assert.Equal((201, null), await SendAsync(HttpMethod.Put, $"{file}&resource=file"));
        using (var request = new HttpRequestMessage(HttpMethod.Head, $"{storage.BlobEndpoint}/{name}/dir?action=getStatus&{account}"))
        using (var response = await storage.Http.SendAsync(request))
            Assert.Equal("directory", response.Headers.GetValues("x-ms-resource-type").Single());
        Assert.Equal((200, null), await SendAsync(HttpMethod.Patch, $"{file}&action=setProperties", ("x-ms-properties", "k=dg=="), ("x-ms-content-type", "a/b")));
        Assert.Equal((201, null), await SendAsync(HttpMethod.Post, file, ("x-ms-lease-action", "acquire"), ("x-ms-lease-duration", "15")));
        Assert.Equal((202, null), await SendAsync(HttpMethod.Delete, url));
        Assert.Equal((404, "FilesystemNotFound"), await SendAsync(HttpMethod.Patch, url, ("x-ms-properties", "c=ZA==")));
    }

    private DataLakeServiceClient Service() => new(storage.BlobEndpoint, storage.Credential, ClientDefaults.Apply(new DataLakeClientOptions()));

    private async Task<(DataLakeFileSystemClient Files, BlobContainerClient Blobs)> NewAsync()
    {
        var blobs = await storage.NewContainerAsync();
        return (Service().GetFileSystemClient(blobs.Name), blobs);
    }

    private static async Task<List<PathItem>> ListAsync(DataLakeFileSystemClient files, string? directory, bool recursive, int pageSize = 1000)
    {
        var items = new List<PathItem>();
        await foreach (var page in files.GetPathsAsync(new DataLakeGetPathsOptions { Path = directory, Recursive = recursive }).AsPages(pageSizeHint: pageSize))
        {
            Assert.True(page.Values.Count <= pageSize);
            items.AddRange(page.Values);
        }

        return items;
    }

    private static async Task<List<string>> NamesAsync(DataLakeFileSystemClient files, string? directory, bool recursive, int pageSize = 1000) =>
        (await ListAsync(files, directory, recursive, pageSize)).ConvertAll(item => item.Name);

    private static async Task<string> AclAsync(DataLakePathClient path) =>
        PathAccessControlExtensions.ToAccessControlListString((await path.GetAccessControlAsync()).Value.AccessControlList.ToList());

    private async Task<(int Status, string? Code)> SendAsync(HttpMethod method, string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, url) { Content = new ByteArrayContent([]) };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await storage.Http.SendAsync(request);
        return ((int)response.StatusCode, response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.Single() : null);
    }
}
