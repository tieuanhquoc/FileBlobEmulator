using System.Diagnostics;
using System.Text.Json.Nodes;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using PathAccessControlExtensions = Azure.Storage.Files.DataLake.Models.PathAccessControlExtensions;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>The migration tool the way the server runs it: every item has a destination, and both sides talk in lines of JSON.</summary>
public sealed class HostedMigrationTests : IAsyncLifetime
{
    private readonly string _journals = Path.Combine(Path.GetTempPath(), "fbe-test-journals-" + Guid.NewGuid().ToString("N"));
    private EmulatorProcess _sourceServer = null!;
    private EmulatorProcess _targetServer = null!;

    private BlobServiceClient Source => new(_sourceServer.ConnectionString);
    private BlobServiceClient Target => new(_targetServer.ConnectionString);

    public async ValueTask InitializeAsync() =>
        (_sourceServer, _targetServer) = (await EmulatorProcess.StartAsync(), await EmulatorProcess.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await _sourceServer.DisposeAsync();
        await _targetServer.DisposeAsync();
        if (Directory.Exists(_journals))
            Directory.Delete(_journals, recursive: true);
    }

    [Fact]
    public async Task Every_kind_of_item_goes_where_it_was_told_and_a_second_run_changes_nothing()
    {
        await FillAsync();
        var found = await RunAsync(null);
        Assert.Equal(["container both 1", "container skipped 1", "queue both 0", "share files 1", "table Rows 1"],
            found.Of("item").Select(item => $"{item["kind"]} {item["name"]} {item["units"]}").Order(StringComparer.Ordinal));
        Assert.Empty(await Target.GetBlobContainersAsync().ToListAsync());

        JsonArray items = [Item("container", "both", "new-name/some folder/ü"), Item("queue", "both", "other-queue"), Item("table", "Rows", "Lines"), Item("share", "files", "papers")];
        var output = await RunAsync(items);
        Assert.Empty(output.Of("problem"));
        Assert.Equal("new-name", (string?)Assert.Single(output.Of("created"))["container"]);
        Assert.Equal(["new-name"], await Target.GetBlobContainersAsync().Select(container => container.Name).ToListAsync());
        Assert.Equal(["some folder/ü/a/b.txt"], await Target.GetBlobContainerClient("new-name").GetBlobsAsync().Select(blob => blob.Name).ToListAsync());
        Assert.Equal(["other-queue"], await new QueueServiceClient(_targetServer.ConnectionString).GetQueuesAsync().Select(queue => queue.Name).ToListAsync());
        Assert.Equal("v", (string?)(await new TableClient(_targetServer.ConnectionString, "Lines").GetEntityAsync<TableEntity>("p", "r")).Value["Value"]);
        Assert.True(await new ShareClient(_targetServer.ConnectionString, "papers").GetRootDirectoryClient().GetFileClient("f.txt").ExistsAsync());

        var before = (await Target.GetBlobContainerClient("new-name").GetBlobClient("some folder/ü/a/b.txt").GetPropertiesAsync()).Value.ETag;
        output = await RunAsync(items);
        Assert.Empty(output.Of("problem"));
        Assert.Equal(before, (await Target.GetBlobContainerClient("new-name").GetBlobClient("some folder/ü/a/b.txt").GetPropertiesAsync()).Value.ETag);

        // The same table under another name is another copy, which the journal must not take for the first one.
        output = await RunAsync([Item("table", "Rows", "More")]);
        Assert.Empty(output.Of("problem"));
        Assert.True((await new TableClient(_targetServer.ConnectionString, "More").GetEntityIfExistsAsync<TableEntity>("p", "r")).HasValue);
    }

    [Fact]
    public async Task Folders_that_lie_in_each_other_do_not_replace_each_other()
    {
        foreach (var (container, blob) in new[] { ("outer", "in/same"), ("outer", "in/first"), ("inner", "same"), ("inner", "second") })
        {
            await Source.GetBlobContainerClient(container).CreateIfNotExistsAsync();
            await Source.GetBlobContainerClient(container).GetBlobClient(blob).UploadAsync(new BinaryData(container));
        }

        JsonArray items = [Item("container", "outer", "all"), Item("container", "inner", "all/in")];
        for (var run = 0; run < 2; run++)
        {
            var output = await RunAsync(items, overwrite: true);
            Assert.Contains("a blob for the same place", (string?)Assert.Single(output.Of("problem"))["reason"], StringComparison.Ordinal);
        }

        var all = Target.GetBlobContainerClient("all");
        Assert.Equal(["in/first", "in/same", "in/second"], await all.GetBlobsAsync().Select(blob => blob.Name).ToListAsync());
        // Containers are copied in the order of their names, and the first one keeps its place in every run.
        Assert.Equal("inner", (await all.GetBlobClient("in/same").DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task A_folder_gets_snapshots_and_permissions_but_does_not_change_its_container()
    {
        var from = Source.GetBlobContainerClient("public");
        await from.CreateAsync(PublicAccessType.BlobContainer, new Dictionary<string, string> { ["from"] = "source" });
        await from.GetBlobClient("dir/doc").UploadAsync(new BinaryData("1"));
        await from.GetBlobClient("dir/doc").CreateSnapshotAsync();
        await from.GetBlobClient("dir/doc").UploadAsync(new BinaryData("2"), overwrite: true);
        var lake = new DataLakeFileSystemClient(new Uri(from.Uri.AbsoluteUri), new Azure.Storage.StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));
        await lake.GetDirectoryClient("empty").CreateAsync();
        await lake.GetDirectoryClient("/").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList("user::rwx,group::rwx,other::rwx"));
        await lake.GetDirectoryClient("empty").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList("user::rwx,group::r-x,other::r--"));

        var to = Target.GetBlobContainerClient("private");
        await to.CreateAsync(PublicAccessType.None, new Dictionary<string, string> { ["mine"] = "yes" });
        await to.GetBlobClient("secret").UploadAsync(new BinaryData("s"));
        var output = await RunAsync([Item("container", "public", "private/in/here")], dataLake: true);
        Assert.Empty(output.Of("problem"));
        Assert.Contains(output.Of("note"), note => ((string?)note["text"])!.Contains("are not copied, because its blobs go into a folder", StringComparison.Ordinal));

        var properties = (await to.GetPropertiesAsync()).Value;
        Assert.Equal((PublicAccessType.None, "yes"), (properties.PublicAccess ?? PublicAccessType.None, Assert.Single(properties.Metadata).Value));
        Assert.Equal(2, await to.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Prefix = "in/here/dir/doc" }).CountAsync());
        var target = new DataLakeFileSystemClient(new Uri(to.Uri.AbsoluteUri), new Azure.Storage.StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));
        async Task<string> AccessAsync(string path) => PathAccessControlExtensions.ToAccessControlListString([.. (await target.GetDirectoryClient(path).GetAccessControlAsync()).Value.AccessControlList]);
        Assert.Equal("user::rwx,group::rwx,other::rwx", await AccessAsync("in/here"));
        Assert.Equal("user::rwx,group::r-x,other::r--", await AccessAsync("in/here/empty"));
        Assert.NotEqual("user::rwx,group::rwx,other::rwx", await AccessAsync("/"));
    }

    [Fact]
    public async Task A_container_is_not_copied_into_itself()
    {
        var container = Target.GetBlobContainerClient("loop");
        await container.CreateAsync();
        await container.GetBlobClient("a").UploadAsync(new BinaryData("a"));
        var source = _targetServer.ConnectionString;
        List<JsonNode> output;
        foreach (var dataLake in new[] { false, true })
        {
            output = await RunAsync([Item("container", "loop", "loop/copy")], dataLake: dataLake, source: source);
            Assert.Contains("into itself", (string?)Assert.Single(output.Of("problem"))["reason"], StringComparison.Ordinal);
            Assert.Equal(1, await container.GetBlobsAsync().CountAsync());
        }

        output = await RunAsync([Item("container", "loop", "elsewhere/copy")], source: source);
        Assert.Empty(output.Of("problem"));
    }

    [Fact]
    public async Task The_end_of_the_input_stops_the_copy_and_the_next_run_goes_on()
    {
        var from = Source.GetBlobContainerClient("many");
        await from.CreateAsync();
        await Parallel.ForAsync(0, 600, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (index, token) =>
            await from.GetBlobClient($"{index:000}").UploadAsync(new BinaryData(Expect.RandomBytes(20_000)), token));

        using (var process = Start())
        {
            await process.StandardInput.WriteLineAsync(TaskLine([Item("container", "many", "many")]));
            var isStopped = false;
            var states = new List<string?>();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var message = JsonNode.Parse(line)!;
                if ((string?)message["type"] is "created")
                    await process.StandardInput.WriteLineAsync("{}");
                Assert.NotEqual("problem", (string?)message["type"]);
                if (!isStopped && (long?)message["units"] > 0)
                {
                    isStopped = true;
                    process.StandardInput.Close();
                }

                states.Add((string?)message["state"]);
            }

            await process.WaitForExitAsync();
            Assert.Equal("stopped", states[^1]);
        }

        var copied = await Target.GetBlobContainerClient("many").GetBlobsAsync().CountAsync();
        Assert.InRange(copied, 1, 599);
        var output = await RunAsync([Item("container", "many", "many")]);
        Assert.Empty(output.Of("problem"));
        Assert.Equal(600, await Target.GetBlobContainerClient("many").GetBlobsAsync().CountAsync());
    }

    [Theory]
    [InlineData("DefaultEndpointsProtocol=http;AccountName=account;AccountKey=a2V5;BlobEndpoint=http://169.254.169.254/account", null)]
    [InlineData("DefaultEndpointsProtocol=http;AccountName=account;AccountKey=a2V5;TableEndpoint=http://168.63.129.16/account", null)]
    [InlineData("s3://", "http://169.254.169.254")]
    [InlineData("s3://", "http://[::ffff:169.254.169.254]")]
    public async Task Addresses_with_the_identity_of_the_machine_are_refused(string source, string? endpoint)
    {
        var output = await RunAsync(null, source: source, endpoint: endpoint);
        var messages = output.Of("problem").Select(problem => (string?)problem["reason"]).Append((string?)output[^1]["message"]);
        Assert.Contains(messages, message => message!.Contains("not a storage service", StringComparison.Ordinal));
        Assert.Equal("failed", (string?)output[^1]["state"]);
    }

    [Fact]
    public async Task An_address_that_the_SDK_reads_wrongly_is_refused()
    {
        var output = await RunAsync(null, source: _sourceServer.ConnectionString.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));
        Assert.Contains("only works with an IP address", (string?)output[^1]["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_goes_into_a_container_that_the_server_could_not_set_up()
    {
        await FillAsync();
        var output = await RunAsync([Item("container", "both", "both"), Item("container", "skipped", "skipped")], answer: """{"error":"The bucket is gone"}""");
        Assert.Equal(["The bucket is gone", "The bucket is gone"], output.Of("problem").Select(problem => (string?)problem["reason"]));
        // Left behind, they would look like containers that were ready before, and the next run would fill them.
        Assert.Empty(await Target.GetBlobContainersAsync().ToListAsync());
    }

    private async Task FillAsync()
    {
        foreach (var name in new[] { "both", "skipped" })
        {
            await Source.CreateBlobContainerAsync(name);
            await Source.GetBlobContainerClient(name).GetBlobClient("a/b.txt").UploadAsync(new BinaryData(name));
        }

        await new QueueServiceClient(_sourceServer.ConnectionString).CreateQueueAsync("both");
        var table = new TableClient(_sourceServer.ConnectionString, "Rows");
        await table.CreateAsync();
        await table.AddEntityAsync(new TableEntity("p", "r") { ["Value"] = "v" });
        var share = new ShareClient(_sourceServer.ConnectionString, "files");
        await share.CreateAsync();
        await share.GetRootDirectoryClient().GetFileClient("f.txt").CreateAsync(3);
    }

    private static JsonObject Item(string kind, string name, string to) => new() { ["kind"] = kind, ["name"] = name, ["to"] = to };

    private string TaskLine(JsonArray? items, bool overwrite = false, bool dataLake = false, string? source = null, string? endpoint = null) => new JsonObject
    {
        ["source"] = source ?? _sourceServer.ConnectionString, ["target"] = _targetServer.ConnectionString, ["journals"] = _journals,
        ["overwrite"] = overwrite, ["queueMessages"] = false, ["dataLake"] = dataLake, ["items"] = items?.DeepClone(),
        ["s3"] = endpoint is null ? null : new JsonObject { ["endpoint"] = endpoint, ["accessKey"] = "a", ["secretKey"] = "b" }
    }.ToJsonString();

    private static Process Start() => Process.Start(new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "StorageMigrator.dll"), "--hosted"])
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
    })!;

    private async Task<List<JsonNode>> RunAsync(JsonArray? items, bool overwrite = false, bool dataLake = false, string? source = null, string? endpoint = null, string answer = "{}")
    {
        using var process = Start();
        await process.StandardInput.WriteLineAsync(TaskLine(items, overwrite, dataLake, source, endpoint));
        var output = new List<JsonNode>();
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            output.Add(JsonNode.Parse(line)!);
            if ((string?)output[^1]["type"] is "created")
                await process.StandardInput.WriteLineAsync(answer);
        }

        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Equal("end", (string?)output[^1]["type"]);
        return output;
    }
}

internal static class HostedOutput
{
    public static IEnumerable<JsonNode> Of(this IEnumerable<JsonNode> lines, string type) => lines.Where(line => (string?)line["type"] == type);
}
