using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>A copy opens like the original only when its headers are right, not just its content.</summary>
public sealed class OpenableCopiesTests : IAsyncLifetime
{
    private static readonly string[] Headers = ["type", "encoding", "language", "disposition", "cache"];

    private EmulatorProcess _source = null!;
    private EmulatorProcess _target = null!;
    private Migrator _migrator = null!;

    public async ValueTask InitializeAsync()
    {
        (_source, _target) = (await EmulatorProcess.StartAsync(), await EmulatorProcess.StartAsync());
        _migrator = new Migrator(_source.ConnectionString, _target.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        _migrator.Dispose();
        await _source.DisposeAsync();
        await _target.DisposeAsync();
    }

    [Fact]
    public async Task A_blob_with_any_other_header_is_not_taken_for_a_copy()
    {
        var (from, to) = (new BlobContainerClient(_source.ConnectionString, "docs"), new BlobContainerClient(_target.ConnectionString, "docs"));
        await from.CreateAsync();
        foreach (var name in Headers.Append("same").Append("bare"))
            await from.GetBlobClient(name).UploadAsync(new BinaryData("x"), new BlobUploadOptions { HttpHeaders = name is "bare" ? null : Blob("") });
        await _migrator.SucceedsAsync();
        Assert.Equal(Describe(Blob("")), await ReadAsync("type"));

        foreach (var name in Headers)
            await to.GetBlobClient(name).SetHttpHeadersAsync(Blob(name));
        // A change that leaves everything as it was, so that these are compared too.
        await to.GetBlobClient("same").SetHttpHeadersAsync(Blob(""));
        await to.GetBlobClient("bare").SetMetadataAsync(new Dictionary<string, string>());
        var (exitCode, output) = await _migrator.RunAsync();
        Assert.True(exitCode == 2 && output.Contains("not copied: 5", StringComparison.Ordinal) && output.Contains("blobs already there: 2", StringComparison.Ordinal), output);
        await _migrator.SucceedsAsync("--overwrite");
        foreach (var name in Headers)
            Assert.Equal(Describe(Blob("")), await ReadAsync(name));

        async Task<string> ReadAsync(string name)
        {
            var blob = (await to.GetBlobClient(name).GetPropertiesAsync()).Value;
            return $"{blob.ContentType}|{blob.ContentEncoding}|{blob.ContentLanguage}|{blob.ContentDisposition}|{blob.CacheControl}";
        }

        static string Describe(BlobHttpHeaders headers) =>
            $"{headers.ContentType}|{headers.ContentEncoding}|{headers.ContentLanguage}|{headers.ContentDisposition}|{headers.CacheControl}";
    }

    [Fact]
    public async Task A_file_with_any_other_header_is_not_taken_for_a_copy()
    {
        var (from, to) = (new ShareClient(_source.ConnectionString, "files"), new ShareClient(_target.ConnectionString, "files"));
        await from.CreateAsync();
        foreach (var name in Headers)
        {
            var file = from.GetRootDirectoryClient().GetFileClient(name);
            await file.CreateAsync(1, new ShareFileCreateOptions { HttpHeaders = File("") });
            await file.UploadRangeAsync(new Azure.HttpRange(0, 1), new BinaryData("x").ToStream());
        }

        await _migrator.SucceedsAsync();
        foreach (var name in Headers)
        {
            var file = to.GetRootDirectoryClient().GetFileClient(name);
            var smb = (await file.GetPropertiesAsync()).Value.SmbProperties;
            await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions
            {
                HttpHeaders = File(name), SmbProperties = new FileSmbProperties { FileAttributes = smb.FileAttributes, FileLastWrittenOn = smb.FileLastWrittenOn }
            });
        }

        var (exitCode, output) = await _migrator.RunAsync();
        Assert.True(exitCode == 2 && output.Contains("not copied: 5", StringComparison.Ordinal), output);
        await _migrator.SucceedsAsync("--overwrite");
        foreach (var name in Headers)
        {
            var file = (await to.GetRootDirectoryClient().GetFileClient(name).GetPropertiesAsync()).Value;
            Assert.Equal(("text/html", "gzip", "vi", "inline", "no-cache"),
                (file.ContentType, Assert.Single(file.ContentEncoding), Assert.Single(file.ContentLanguage), file.ContentDisposition, file.CacheControl));
        }
    }

    /// <summary>Other tools keep a folder as an empty blob with a slash at the end of its name.</summary>
    [Fact]
    public async Task Empty_folders_of_other_tools_arrive_as_folders()
    {
        var from = new BlobContainerClient(_source.ConnectionString, "docs");
        await from.CreateAsync();
        foreach (var name in new[] { "used/file", "clash" })
            await from.GetBlobClient(name).UploadAsync(new BinaryData("x"));
        using var http = new HttpClient();
        foreach (var name in new[] { "used/", "hollow/", "deep/", "deep/er/", "clash/" })
        {
            var address = new UriBuilder(from.GenerateSasUri(BlobContainerSasPermissions.Create | BlobContainerSasPermissions.Write, DateTimeOffset.UtcNow.AddHours(1)));
            address.Path += "/" + name;
            using var request = new HttpRequestMessage(HttpMethod.Put, address.Uri) { Content = new ByteArrayContent([]) };
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            using var response = await http.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        // One that somebody has created in the target with the web page.
        var to = new BlobContainerClient(_target.ConnectionString, "docs");
        await to.CreateAsync();
        await new DataLakeServiceClient(_target.ConnectionString).GetFileSystemClient("docs").GetDirectoryClient("hollow").CreateAsync();
        Assert.Contains("used/", (await from.GetBlobsAsync().ToListAsync()).Select(blob => blob.Name));
        foreach (var (arguments, expected) in new[] { (new[] { "--dry-run" }, "blobs: 4"), ([], "blobs already there: 1"), ([], "since the last run: 4") })
            await RunAsync(arguments, expected);
        // A folder that is not empty any more was not deleted in the source.
        await from.GetBlobClient("hollow/new").UploadAsync(new BinaryData("x"));
        Assert.DoesNotContain("no longer in the source", await RunAsync([], "blobs: 1"), StringComparison.Ordinal);

        var copies = await to.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }).ToListAsync();
        Assert.Equal(["clash", "deep/er", "hollow", "hollow/new", "used/file"], copies.Select(blob => blob.Name));
        Assert.Equal(["deep/er", "hollow"], copies.Where(blob => blob.Metadata.ContainsKey("hdi_isfolder")).Select(blob => blob.Name));

        async Task<string> RunAsync(string[] arguments, string expected)
        {
            var (exitCode, output) = await _migrator.RunAsync(arguments);
            Assert.True(exitCode == 2 && output.Contains("not copied: 1", StringComparison.Ordinal) && output.Contains(expected, StringComparison.Ordinal), output);
            Assert.Contains("NOT COPIED  docs/clash/: it is an empty folder", output, StringComparison.Ordinal);
            return output;
        }
    }

    private static BlobHttpHeaders Blob(string changed) => new()
    {
        ContentType = changed is "type" ? "text/plain" : "text/html", ContentEncoding = changed is "encoding" ? null : "gzip",
        ContentLanguage = changed is "language" ? "en" : "vi", ContentDisposition = changed is "disposition" ? "attachment" : "inline",
        CacheControl = changed is "cache" ? null : "no-cache"
    };

    private static ShareFileHttpHeaders File(string changed) => new()
    {
        ContentType = changed is "type" ? "text/plain" : "text/html", ContentEncoding = changed is "encoding" ? [] : ["gzip"],
        ContentLanguage = changed is "language" ? ["en"] : ["vi"], ContentDisposition = changed is "disposition" ? "attachment" : "inline",
        CacheControl = changed is "cache" ? null : "no-cache"
    };
}
