using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.Shares;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>
/// What a signature or public access does not cover stays closed, also when the request takes an unusual way to it. The
/// requests are written by hand, because an SDK would not send them.
/// </summary>
[Collection(StorageCollection.Name)]
public sealed class AccessLimitTests(StorageFixture storage)
{
    private static DateTimeOffset Soon => DateTimeOffset.UtcNow.AddHours(1);

    /// <summary>The address /account/name means a blob in the root container, but it looks like the container "name".</summary>
    [Fact]
    public async Task Access_to_a_container_does_not_open_the_root_blob_with_its_name()
    {
        var root = storage.Blobs.GetBlobContainerClient("$root");
        await root.CreateIfNotExistsAsync();
        var container = await storage.NewContainerAsync();
        var blob = root.GetBlobClient(container.Name);
        await blob.UploadAsync(BinaryData.FromString("root"));
        var address = $"{storage.BlobEndpoint}/{container.Name}";

        var foreign = container.GenerateSasUri(BlobContainerSasPermissions.All, Soon).Query;
        Assert.Equal(403, (await SendAsync("GET", address + foreign)).Status);
        Assert.Equal(403, (await SendAsync("PUT", address + foreign, ("x-ms-blob-type", "BlockBlob"))).Status);
        Assert.Equal(403, (await SendAsync("DELETE", address + foreign)).Status);
        await container.SetAccessPolicyAsync(PublicAccessType.BlobContainer);
        Assert.Equal(403, (await SendAsync("GET", address)).Status);
        var target = container.GetBlobClient("copy").GenerateSasUri(BlobSasPermissions.All, Soon).ToString();
        Assert.Equal(403, (await SendAsync("PUT", target, ("x-ms-copy-source", address))).Status);
        Assert.Equal("root", (await blob.DownloadContentAsync()).Value.Content.ToString());

        // The signature of the root container does open it, as a copy source too.
        var own = root.GenerateSasUri(BlobContainerSasPermissions.All, Soon).Query;
        Assert.Equal((200, "root"), await ReadAsync(address + own));
        Assert.Equal((200, "root"), await ReadAsync(address + blob.GenerateSasUri(BlobSasPermissions.Read, Soon).Query));
        Assert.Equal(202, (await SendAsync("PUT", target, ("x-ms-copy-source", address + own))).Status);
        // The container itself still answers under the same address.
        Assert.Equal(200, (await SendAsync("GET", $"{address}{foreign}&restype=container&comp=list")).Status);
    }

    [Fact]
    public async Task Tags_take_the_permission_for_tags_on_every_way()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions { Tags = new Dictionary<string, string> { ["k"] = "v" } });
        (string, string)[] upload = [("x-ms-blob-type", "BlockBlob"), ("x-ms-tags", "k=v")];

        Assert.Equal(403, (await SendAsync("PUT", Url("new", "cw"), upload)).Status);
        Assert.Equal(201, (await SendAsync("PUT", Url("new", "cwt"), upload)).Status);
        Assert.Equal(201, (await SendAsync("PUT", Url("new", "cw"), ("x-ms-blob-type", "BlockBlob"))).Status);
        // Every other operation that creates a blob, and the other kind of signature.
        Assert.Equal(403, (await SendAsync("PUT", Url("append", "cw"), ("x-ms-blob-type", "AppendBlob"), upload[1])).Status);
        Assert.Equal(201, (await SendAsync("PUT", Url("append", "cwt"), ("x-ms-blob-type", "AppendBlob"), upload[1])).Status);
        Assert.Equal(403, (await SendAsync("PUT", Url("page", "cw"), ("x-ms-blob-type", "PageBlob"), ("x-ms-blob-content-length", "512"), upload[1])).Status);
        Assert.Equal(403, (await SendAsync("PUT", Url("blocks", "cw") + "&comp=blocklist", upload[1])).Status);
        var account = new AccountSasBuilder(AccountSasPermissions.Write | AccountSasPermissions.Create, Soon, AccountSasServices.Blobs, AccountSasResourceTypes.Object);
        Assert.Equal(403, (await SendAsync("PUT", $"{container.Uri}/account?{account.ToSasQueryParameters(storage.Credential)}", upload)).Status);
        account.SetPermissions(AccountSasPermissions.Write | AccountSasPermissions.Tag);
        Assert.Equal(201, (await SendAsync("PUT", $"{container.Uri}/account?{account.ToSasQueryParameters(storage.Credential)}", upload)).Status);

        const string list = "&restype=container&comp=list&include=metadata,tags";
        Assert.Equal(403, (await SendAsync("GET", Url(null, "l") + list)).Status);
        Assert.Equal(200, (await SendAsync("GET", Url(null, "lt") + list)).Status);
        Assert.Equal(200, (await SendAsync("GET", Url(null, "l") + "&restype=container&comp=list&include=metadata")).Status);

        (string, string) copyTags = ("x-ms-copy-source-tag-option", "COPY");
        Assert.Equal(403, (await SendAsync("PUT", Url("copy", "cwt"), ("x-ms-copy-source", Url("blob", "r")), copyTags)).Status);
        Assert.Equal(403, (await SendAsync("PUT", Url("copy", "cw"), ("x-ms-copy-source", Url("blob", "rt")), copyTags)).Status);
        Assert.Equal(202, (await SendAsync("PUT", Url("copy", "cwt"), ("x-ms-copy-source", Url("blob", "rt")), copyTags)).Status);
        Assert.Equal("v", (await container.GetBlobClient("copy").GetTagsAsync()).Value.Tags["k"]);

        // Public access never shows tags.
        await container.SetAccessPolicyAsync(PublicAccessType.BlobContainer);
        Assert.Equal(200, (await SendAsync("GET", $"{container.Uri}?restype=container&comp=list")).Status);
        Assert.Equal(403, (await SendAsync("GET", $"{container.Uri}?restype=container&comp=list&include=tags")).Status);
        Assert.Equal(403, (await SendAsync("PUT", Url("copy", "cwt"), ("x-ms-copy-source", blob.Uri.ToString()), copyTags)).Status);

        string Url(string? name, string permissions) =>
            $"{container.Uri}{(name is null ? "" : "/" + name)}?{Sas(new BlobSasBuilder { BlobContainerName = container.Name, Resource = "c", ExpiresOn = Soon }, permissions)}";
    }

    [Theory]
    [InlineData("ses", "scope")]
    [InlineData("srh", "x-ms-foo:bar")]
    [InlineData("srq", "foo:bar")]
    [InlineData("sduoid", "4d1c1f3e-0000-0000-0000-000000000000")]
    [InlineData("skdutid", "4d1c1f3e-0000-0000-0000-000000000000")]
    public async Task A_limit_in_a_signature_that_the_server_can_not_enforce_is_refused(string name, string value)
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("x"));
        var link = blob.GenerateSasUri(BlobSasPermissions.All, Soon);
        Assert.Equal(501, (await SendAsync("GET", $"{link}&{name}={Uri.EscapeDataString(value)}")).Status);
        // Without a value there is no limit.
        Assert.Equal(200, (await SendAsync("GET", $"{link}&{name}=")).Status);
    }

    [Fact]
    public async Task An_encryption_scope_that_was_signed_is_refused()
    {
        var container = await storage.NewContainerAsync();
        var sas = Sas(new BlobSasBuilder { BlobContainerName = container.Name, Resource = "c", ExpiresOn = Soon, EncryptionScope = "scope" }, "cw");
        Assert.Equal(501, (await SendAsync("PUT", $"{container.Uri}/blob?{sas}", ("x-ms-blob-type", "BlockBlob"))).Status);
        Assert.False(await container.GetBlobClient("blob").ExistsAsync());
    }

    [Fact]
    public async Task Only_what_was_signed_changes_the_headers_of_a_download()
    {
        var container = await storage.NewContainerAsync();
        await container.GetBlobClient("blob").UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "text/plain" } });
        var account = new AccountSasBuilder(AccountSasPermissions.Read, Soon, AccountSasServices.Blobs, AccountSasResourceTypes.Object)
            .ToSasQueryParameters(storage.Credential);
        Assert.Equal("text/plain", await TypeAsync($"{container.Uri}/blob?{account}&rsct=text/html"));

        var sas = Sas(new BlobSasBuilder { BlobContainerName = container.Name, Resource = "c", ExpiresOn = Soon, ContentType = "text/html" }, "r");
        Assert.Equal("text/html", await TypeAsync($"{container.Uri}/blob?{sas}"));
    }

    [Fact]
    public async Task A_copy_checks_and_does_everything_it_is_asked_for()
    {
        var container = await storage.NewContainerAsync();
        var source = container.GetBlockBlobClient("source");
        await source.UploadAsync(new MemoryStream([1, 2, 3]), new BlobUploadOptions { Tags = new Dictionary<string, string> { ["k"] = "v" } });
        var url = container.GenerateSasUri(BlobContainerSasPermissions.All, Soon);
        var from = ("x-ms-copy-source", $"{source.Uri}{url.Query}");

        // Both kinds of a copy that is finished with the reply.
        foreach (var (name, status, kind) in new[] { ("sync", 202, ("x-ms-requires-sync", "true")), ("put", 201, ("x-ms-blob-type", "BlockBlob")) })
        {
            var target = $"{container.Uri}/{name}{url.Query}";
            var wrong = ("x-ms-source-content-md5", Convert.ToBase64String(MD5.HashData([9])));
            Assert.Equal((400, "Md5Mismatch"), await SendAsync("PUT", target, from, kind, wrong));
            Assert.False(await container.GetBlobClient(name).ExistsAsync());

            var right = ("x-ms-source-content-md5", Convert.ToBase64String(MD5.HashData([1, 2, 3])));
            Assert.Equal(status, (await SendAsync("PUT", target, from, kind, right, ("x-ms-copy-source-tag-option", "COPY"))).Status);
            Assert.Equal("v", (await container.GetBlobClient(name).GetTagsAsync()).Value.Tags["k"]);
            // Two origins of the tags contradict each other.
            Assert.Equal(400, (await SendAsync("PUT", target, from, kind, ("x-ms-tags", "a=b"), ("x-ms-copy-source-tag-option", "COPY"))).Status);
        }

        // The address of a source names a blob, not an operation on it.
        Assert.Equal(400, (await SendAsync("PUT", $"{container.Uri}/other{url.Query}", ("x-ms-copy-source", $"{source.Uri}{url.Query}&comp=metadata"))).Status);
    }

    /// <summary>In a URL, "a#b" is "a" with a fragment and "a\\b" is "a/b", so the request would take another blob than it names.</summary>
    [Theory]
    [InlineData("a#b")]
    [InlineData("a\\b")]
    public async Task A_source_that_is_not_encoded_is_refused_instead_of_taking_another_blob(string name)
    {
        var container = await storage.NewContainerAsync();
        foreach (var existing in new[] { "a", "a/b" })
            await container.GetBlobClient(existing).UploadAsync(BinaryData.FromString("other"));
        // The token at the end of the source is lost in the fragment, so reading has to work without it.
        await container.SetAccessPolicyAsync(PublicAccessType.Blob);
        var sas = new Azure.Storage.Files.DataLake.DataLakeFileSystemClient(container.Uri, storage.Credential)
            .GenerateSasUri(DataLakeFileSystemSasPermissions.All, Soon).Query;

        Assert.Equal(400, (await SendAsync("PUT", $"{container.Uri}/copy{sas}", ("x-ms-copy-source", $"{container.Uri}/{name}"))).Status);
        Assert.Equal(400, (await SendAsync("PUT", $"{container.Uri}/moved{sas}", ("x-ms-rename-source", $"/{container.Name}/{name}{sas}"))).Status);
        Assert.Equal(["a", "a/b"], (await container.GetBlobsAsync().ToListAsync()).Select(blob => blob.Name));

        await container.GetBlobClient(name).UploadAsync(BinaryData.FromString("named"));
        var source = $"/{container.Name}/{Uri.EscapeDataString(name)}{sas}";
        Assert.Equal(201, (await SendAsync("PUT", $"{container.Uri}/moved{sas}", ("x-ms-rename-source", source))).Status);
        Assert.Equal("named", (await container.GetBlobClient("moved").DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task A_signature_for_a_file_does_not_move_a_directory()
    {
        var share = new ShareServiceClient(storage.FileEndpoint, storage.Credential, ClientDefaults.Apply(new ShareClientOptions()))
            .GetShareClient("test-" + Guid.NewGuid().ToString("N"));
        await share.CreateAsync();
        await share.CreateDirectoryAsync("dir");
        await share.GetDirectoryClient("dir").GetFileClient("file").CreateAsync(1);
        var target = share.GenerateSasUri(ShareSasPermissions.All, Soon).Query;
        var one = new ShareSasBuilder(ShareFileSasPermissions.All, Soon) { ShareName = share.Name, FilePath = "dir" }.ToSasQueryParameters(storage.Credential);

        Assert.Equal(403, (await MoveAsync($"?{one}")).Status);
        Assert.Equal(200, (await MoveAsync(target)).Status);
        Assert.True(await share.GetDirectoryClient("moved").GetFileClient("file").ExistsAsync());

        Task<(int Status, string? Code)> MoveAsync(string sas) =>
            SendAsync("PUT", $"{share.Uri}/moved{target}&restype=directory&comp=rename", ("x-ms-file-rename-source", $"{share.Uri}/dir{sas}"));
    }

    private string Sas(BlobSasBuilder builder, string permissions)
    {
        builder.SetPermissions(permissions, normalize: true);
        return builder.ToSasQueryParameters(storage.Credential).ToString();
    }

    private async Task<(int Status, string Content)> ReadAsync(string url)
    {
        using var response = await storage.Http.GetAsync(url);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<string?> TypeAsync(string url)
    {
        using var response = await storage.Http.GetAsync(url);
        return response.Content.Headers.ContentType?.MediaType;
    }

    private async Task<(int Status, string? Code)> SendAsync(string method, string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method is "PUT")
            request.Content = new ByteArrayContent([]);
        foreach (var (name, value) in headers)
            Assert.True(request.Headers.TryAddWithoutValidation(name, value));
        using var response = await storage.Http.SendAsync(request);
        return ((int)response.StatusCode, response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.Single() : null);
    }
}
