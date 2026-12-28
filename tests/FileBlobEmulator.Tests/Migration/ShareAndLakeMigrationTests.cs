using Azure;
using Azure.Storage;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Migration;

public sealed class ShareAndLakeMigrationTests : IAsyncLifetime
{
    private const string Permission =
        "O:S-1-5-21-2127521184-1604012920-1887927527-21560751G:S-1-5-21-2127521184-1604012920-1887927527-513D:AI(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;S-1-5-21-397955417-626881126-188441444-3053964)";
    private static readonly DateTimeOffset Written = new(2020, 2, 3, 4, 5, 6, TimeSpan.Zero);

    private EmulatorProcess _source = null!;
    private EmulatorProcess _target = null!;
    private Migrator _migrator = null!;

    public async ValueTask InitializeAsync()
    {
        _source = await EmulatorProcess.StartAsync();
        _target = await EmulatorProcess.StartAsync();
        _migrator = new Migrator(_source.ConnectionString, _target.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        _migrator.Dispose();
        await _source.DisposeAsync();
        await _target.DisposeAsync();
    }

    [Fact]
    public async Task Files_arrive_with_attributes_times_and_permissions()
    {
        var content = Expect.RandomBytes(9 * 1024 * 1024 + 3);
        var share = Share(_source);
        await share.CreateAsync(new ShareCreateOptions { QuotaInGB = 7, Metadata = new Dictionary<string, string> { ["team"] = "a" } });
        var folder = (await share.CreateDirectoryAsync("Thư mục")).Value;
        var inner = folder.GetSubdirectoryClient("trong");
        await inner.CreateAsync(new ShareDirectoryCreateOptions
        {
            Metadata = new Dictionary<string, string> { ["d"] = "1" }, SmbProperties = new FileSmbProperties { FileLastWrittenOn = Written }
        });
        var large = inner.GetFileClient("Báo cáo #1.bin");
        await large.CreateAsync(content.Length, new ShareFileCreateOptions
        {
            HttpHeaders = new ShareFileHttpHeaders { ContentType = "image/png" }, Metadata = new Dictionary<string, string> { ["k"] = "v" },
            FilePermission = new ShareFilePermission { Permission = Permission }
        });
        await large.UploadAsync(new MemoryStream(content));
        await large.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions
        {
            HttpHeaders = new ShareFileHttpHeaders { ContentType = "image/png" },
            SmbProperties = new FileSmbProperties { FileAttributes = NtfsFileAttributes.ReadOnly | NtfsFileAttributes.Hidden, FileLastWrittenOn = Written }
        });
        await share.GetRootDirectoryClient().GetFileClient("empty").CreateAsync(0);
        var sparse = share.GetRootDirectoryClient().GetFileClient("sparse");
        await sparse.CreateAsync(20 * 1024 * 1024);
        await sparse.UploadRangeAsync(new HttpRange(10 * 1024 * 1024, 5), new MemoryStream("hello"u8.ToArray()));

        Assert.Contains("files: 3", await _migrator.SucceedsAsync("--dry-run"), StringComparison.Ordinal);
        await _migrator.SucceedsAsync();
        var copy = Share(_target);
        var properties = (await copy.GetPropertiesAsync()).Value;
        Assert.Equal((7, "a"), (properties.QuotaInGB, properties.Metadata["team"]));
        var directory = copy.GetDirectoryClient("Thư mục/trong");
        var directoryProperties = (await directory.GetPropertiesAsync()).Value;
        Assert.Equal(("1", Written), (directoryProperties.Metadata["d"], directoryProperties.SmbProperties.FileLastWrittenOn));
        var file = directory.GetFileClient("Báo cáo #1.bin");
        var copied = (await file.GetPropertiesAsync()).Value;
        Assert.Equal(("image/png", "v", NtfsFileAttributes.ReadOnly | NtfsFileAttributes.Hidden, Written),
            (copied.ContentType, copied.Metadata["k"], copied.SmbProperties.FileAttributes, copied.SmbProperties.FileLastWrittenOn));
        Assert.Equal(Permission, (await copy.GetPermissionAsync(copied.SmbProperties.FilePermissionKey)).Value.Permission);
        Assert.Equal(content, await ReadAsync(file));
        Assert.Single((await copy.GetRootDirectoryClient().GetFileClient("sparse").GetRangeListAsync(new ShareFileGetRangeListOptions())).Value.Ranges);

        // The read-only file is replaced, because this tool wrote it.
        await large.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { SmbProperties = new FileSmbProperties { FileAttributes = NtfsFileAttributes.None } });
        await large.UploadRangeAsync(new HttpRange(0, 3), new MemoryStream("new"u8.ToArray()));
        Assert.Contains("files unchanged since the last run: 2", await _migrator.SucceedsAsync(), StringComparison.Ordinal);
        Assert.Equal("new"u8.ToArray(), (await ReadAsync(file))[..3]);
        File.Delete(_migrator.Journal);
        Assert.Contains("files already there: 3", await _migrator.SucceedsAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Directories_arrive_with_their_access_control_lists()
    {
        var lake = Lake(_source);
        await lake.CreateAsync();
        await lake.GetDirectoryClient("/").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList("user::rwx,group::rwx,other::---"));
        var directory = (await lake.CreateDirectoryAsync("năm/2026", new DataLakePathCreateOptions { Metadata = new Dictionary<string, string> { ["k"] = "v" } })).Value;
        await lake.CreateDirectoryAsync("empty");
        var file = directory.GetFileClient("a.txt");
        await file.UploadAsync(new MemoryStream("content"u8.ToArray()));
        const string acl = "user::rwx,user:11111111-2222-3333-4444-555555555555:r-x,group::r-x,mask::r-x,other::---,default:user::rwx,default:group::r-x,default:other::---";
        await directory.SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList(acl), "owner-1", "group-1");
        await file.SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList("user::rw-,group::---,other::r--"));

        await _migrator.SucceedsAsync("--data-lake");
        var copy = Lake(_target);
        var paths = await copy.GetPathsAsync(new DataLakeGetPathsOptions { Recursive = true }).ToListAsync();
        Assert.Equal([("empty", true), ("năm", true), ("năm/2026", true), ("năm/2026/a.txt", false)], paths.Select(path => (path.Name, path.IsDirectory == true)));
        var access = (await copy.GetDirectoryClient("năm/2026").GetAccessControlAsync()).Value;
        Assert.Equal(("owner-1", "group-1", acl), (access.Owner, access.Group, PathAccessControlExtensions.ToAccessControlListString([.. access.AccessControlList])));
        Assert.Equal("v", (await copy.GetDirectoryClient("năm/2026").GetPropertiesAsync()).Value.Metadata["k"]);
        Assert.Equal("user::rwx,group::rwx,other::---",
            PathAccessControlExtensions.ToAccessControlListString([.. (await copy.GetDirectoryClient("/").GetAccessControlAsync()).Value.AccessControlList]));
        Assert.Equal("user::rw-,group::---,other::r--",
            PathAccessControlExtensions.ToAccessControlListString([.. (await copy.GetFileClient("năm/2026/a.txt").GetAccessControlAsync()).Value.AccessControlList]));
        Assert.DoesNotContain("access control lists:", await _migrator.SucceedsAsync("--data-lake"), StringComparison.Ordinal);
    }

    private static ShareClient Share(EmulatorProcess server) => new(server.ConnectionString, "files", ClientDefaults.Apply(new ShareClientOptions()));

    private static DataLakeFileSystemClient Lake(EmulatorProcess server) =>
        new(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}/lake"), new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));

    private static async Task<byte[]> ReadAsync(ShareFileClient file)
    {
        var buffer = new MemoryStream();
        await (await file.DownloadAsync()).Value.Content.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
