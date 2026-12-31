using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>
/// A client can send the body of a request as slowly as it likes. Whoever loses their access in that time must not be able
/// to finish what they had begun.
/// </summary>
public sealed class AccessLostMeanwhileTests(LimitedAccessTests.Server fixture) : IClassFixture<LimitedAccessTests.Server>
{
    private const string Acl = "<SignedIdentifiers></SignedIdentifiers>";

    private readonly EmulatorProcess _server = fixture.Process;
    private readonly Browser _admin = fixture.Admin;

    [Fact]
    public async Task Nothing_is_saved_with_a_role_that_was_removed()
    {
        var name = NewName();
        var app = await _admin.AddAppAsync(_server, name, "Manager", name);
        var container = Blobs(app).GetBlobContainerClient(name);
        await container.CreateAsync();
        var table = Tables(app).GetTableClient(name);
        await table.CreateAsync();

        var upload = new SlowBody("content");
        var acl = new SlowBody(Acl);
        var entity = new SlowBody("""{"PartitionKey":"p","RowKey":"slow"}""");
        var batch = new SlowBody(string.Join("\r\n", "--batch_1", "Content-Type: multipart/mixed; boundary=changeset_1", "", "--changeset_1",
            "Content-Type: application/http", "Content-Transfer-Encoding: binary", "", $"POST http://127.0.0.1:{_server.TablePort}/{TestAccount.Name}/{name} HTTP/1.1",
            "Accept: application/json;odata=nometadata", "Content-Type: application/json", "", """{"PartitionKey":"p","RowKey":"batch"}""", "--changeset_1--", "--batch_1--", ""));
        var sent = new[]
        {
            SendAsync(container.GenerateSasUri(Azure.Storage.Sas.BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)), "/item", HttpMethod.Put, upload, ("x-ms-blob-type", "BlockBlob")),
            SendSignedAsync(app, $"/{name}?restype=container&comp=acl", acl, ("x-ms-blob-public-access", "container")),
            SendAsync(table.GenerateSasUri(Azure.Data.Tables.Sas.TableSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)), "", HttpMethod.Post, entity),
            SendAsync(Tables(app).GenerateSasUri(Azure.Data.Tables.Sas.TableAccountSasPermissions.All, Azure.Data.Tables.Sas.TableAccountSasResourceTypes.All, DateTimeOffset.UtcNow.AddHours(1)),
                "/$batch", HttpMethod.Post, batch, ("Content-Type", "multipart/mixed; boundary=batch_1"))
        };
        await Task.WhenAll(upload.HasBegun, acl.HasBegun, entity.HasBegun, batch.HasBegun);
        await RemoveRoleAsync(name);
        foreach (var body in new[] { upload, acl, entity, batch })
            body.Finish();
        foreach (var response in await Task.WhenAll(sent))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.RequestMessage!.RequestUri!.AbsolutePath}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            response.Dispose();
        }

        var main = Blobs(_server.ConnectionString).GetBlobContainerClient(name);
        Assert.Empty(await main.GetBlobsAsync().ToListAsync());
        Assert.Equal(Azure.Storage.Blobs.Models.PublicAccessType.None, (await main.GetAccessPolicyAsync()).Value.BlobPublicAccess);
        Assert.Empty(await Tables(_server.ConnectionString).GetTableClient(name).QueryAsync<TableEntity>().ToListAsync());
    }

    [Fact]
    public async Task A_new_store_does_not_get_what_was_sent_to_a_deleted_one_of_the_same_name()
    {
        var store = NewName();
        await _admin.DoAsync(HttpMethod.Post, "stores", new { name = store });
        var connection = _server.ConnectionStringFor(store, store, TestAccount.Key);
        var body = new SlowBody("<StorageServiceProperties><DefaultServiceVersion>2020-10-02</DefaultServiceVersion></StorageServiceProperties>");
        var sent = SendSignedAsync(connection, "/?restype=service&comp=properties", body);
        await body.HasBegun;
        await _admin.DoAsync(HttpMethod.Delete, "stores/" + store);
        await _admin.DoAsync(HttpMethod.Post, "stores", new { name = store });
        body.Finish();
        using var response = await sent;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null((await Blobs(connection).GetPropertiesAsync()).Value.DefaultServiceVersion);
    }

    [Fact]
    public async Task An_admin_who_was_turned_off_adds_nobody()
    {
        var (name, added) = (NewName(), NewName());
        await _admin.AddUserAsync(_server, name, isAdmin: true);
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        var body = new SlowBody(JsonSerializer.Serialize(new { name = added, password = People.Password, isAdmin = true }));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var sent = browser.SendAsync(HttpMethod.Post, "/api/users", body);
        await body.HasBegun;
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = true });
        body.Finish();
        using var response = await sent;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain((await _admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray(), user => user.GetProperty("name").GetString() == added);
    }

    private async Task RemoveRoleAsync(string name)
    {
        var user = (await _admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() == name);
        var id = Assert.Single(user.GetProperty("permissions").EnumerateArray()).GetProperty("id").GetInt64();
        await _admin.DoAsync(HttpMethod.Delete, string.Create(CultureInfo.InvariantCulture, $"users/{name}/permissions/{id}"));
    }

    private static BlobServiceClient Blobs(string connection) => new(connection, ClientDefaults.Apply(new BlobClientOptions()));
    private static TableServiceClient Tables(string connection) => new(connection, ClientDefaults.Apply(new TableClientOptions()));

    private async Task<HttpResponseMessage> SendAsync(Uri link, string path, HttpMethod method, SlowBody body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, new UriBuilder(link) { Path = link.AbsolutePath + path }.Uri) { Content = body };
        request.Headers.Add("Accept", "application/json;odata=nometadata");
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        foreach (var (name, value) in headers)
        {
            if (name is "Content-Type")
                body.Headers.ContentType = MediaTypeHeaderValue.Parse(value);
            else
                request.Headers.Add(name, value);
        }

        return await _admin.Http.SendAsync(request);
    }

    /// <summary>Signs with the key of a connection string, for operations that no link can do.</summary>
    private async Task<HttpResponseMessage> SendSignedAsync(string connection, string target, SlowBody body, params (string Name, string Value)[] headers)
    {
        var parts = connection.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal);
        var uri = new Uri(parts["BlobEndpoint"].TrimEnd('/') + target);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri) { Content = body };
        var all = headers.Append(("x-ms-date", DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture))).Append(("x-ms-version", "2025-11-05"));
        foreach (var (name, value) in all)
            request.Headers.Add(name, value);
        var canonicalHeaders = string.Concat(request.Headers.Where(header => header.Key.StartsWith("x-ms-", StringComparison.Ordinal))
            .OrderBy(header => header.Key, StringComparer.Ordinal).Select(header => $"{header.Key}:{header.Value.Single()}\n"));
        var query = string.Concat(uri.Query.TrimStart('?').Split('&').Order(StringComparer.Ordinal).Select(pair => "\n" + pair.Replace('=', ':')));
        var text = $"PUT\n\n\n{body.Length}\n\n\n\n\n\n\n\n\n{canonicalHeaders}/{parts["AccountName"]}{uri.AbsolutePath}{query}";
        var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Convert.FromBase64String(parts["AccountKey"]), Encoding.UTF8.GetBytes(text)));
        request.Headers.TryAddWithoutValidation("Authorization", $"SharedKey {parts["AccountName"]}:{signature}");
        return await _admin.Http.SendAsync(request);
    }

    private static string NewName() => "u" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>Sends its first byte, and everything else only when it is told to.</summary>
    private sealed class SlowBody(string text) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
        private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Length => _bytes.Length;
        public Task HasBegun => BeginAsync();

        public void Finish() => _finish.SetResult();

        private async Task BeginAsync()
        {
            await _begun.Task.WaitAsync(TimeSpan.FromSeconds(20));
            // The server has the head of the request already. It needs a moment to check the access and to ask for the body.
            await Task.Delay(500);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_bytes.AsMemory(0, 1));
            await stream.FlushAsync();
            _begun.SetResult();
            await _finish.Task;
            await stream.WriteAsync(_bytes.AsMemory(1));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }
}
