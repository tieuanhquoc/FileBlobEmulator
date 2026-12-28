using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Ui;

/// <summary>Copying another storage service with the web page. The server runs the migration tool for it.</summary>
public sealed class MigrationApiTests
{
    private const string Path = "/api/migration";
    private static readonly string[] Ended = ["finished", "failed", "stopped"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_is_looked_at_first_and_then_copied_to_where_it_was_told(bool https)
    {
        await using var source = await EmulatorProcess.StartAsync();
        await using var server = await EmulatorProcess.StartAsync(https);
        var from = new BlobServiceClient(source.ConnectionString);
        foreach (var name in new[] { "docs", "other" })
        {
            await from.CreateBlobContainerAsync(name, PublicAccessType.None, new Dictionary<string, string> { ["owner"] = name });
            await from.GetBlobContainerClient(name).GetBlobClient("a/b.txt").UploadAsync(new BinaryData("12345"));
        }

        await new QueueServiceClient(source.ConnectionString).CreateQueueAsync("docs");
        using var browser = await Browser.SignedInAsync(server);
        Assert.True((bool)(await browser.Http.GetFromJsonAsync<JsonNode>("/api/session"))!["migration"]!);
        Assert.Equal("none", (string?)(await StateAsync(browser))["state"]);

        await StartAsync(browser, source.ConnectionString, null);
        var state = await EndAsync(browser);
        Assert.Equal(("finished", true, 2, 10), ((string?)state["state"], (bool)state["isCheck"]!, (int)state["units"]!, (int)state["bytes"]!));
        Assert.Equal(["container docs 1 5", "container other 1 5", "queue docs 0 0"], state["items"]!.AsArray().Select(item => $"{item!["kind"]} {item["name"]} {item["units"]} {item["bytes"]}"));

        await StartAsync(browser, source.ConnectionString, [new { kind = "container", name = "docs", to = "papers" }, new { kind = "queue", name = "docs", to = "jobs" }]);
        state = await EndAsync(browser);
        Assert.Equal(("finished", false, 0), ((string?)state["state"], (bool)state["isCheck"]!, (int)state["problemCount"]!));
        Assert.Equal(["done papers 1", "done jobs 0"], state["items"]!.AsArray().Select(item => $"{item!["state"]} {item["to"]} {item["units"]}"));
        using var handler = server.CreateHandler();
        using var http = new HttpClient(handler);
        var connection = https ? server.ConnectionString.Replace("http:", "https:", StringComparison.Ordinal) : server.ConnectionString;
        var to = new BlobServiceClient(connection, new BlobClientOptions { Transport = new HttpClientTransport(http) });
        Assert.Equal(["papers"], await to.GetBlobContainersAsync().Select(container => container.Name).ToListAsync());
        Assert.Equal("docs", (await to.GetBlobContainerClient("papers").GetPropertiesAsync()).Value.Metadata["owner"]);

        // What is remembered is only good for the next copy, and not a part of the store.
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Delete, Path));
        Assert.Equal("none", (string?)(await StateAsync(browser))["state"]);
        await server.StopAsync();
        Assert.Equal(0, (await server.VerifyAsync()).ExitCode);
    }

    [Theory]
    [InlineData(190)]
    [InlineData(290)]
    public async Task A_key_is_not_shown_in_part_when_a_long_message_is_cut(int before)
    {
        await using var server = await EmulatorProcess.StartAsync();
        await using var source = new WatchingProxy(server.BlobPort);
        source.OnRequest = _ => Task.FromResult<string?>(WatchingProxy.Response(403,
            $"<?xml version=\"1.0\"?><Error><Code>No</Code><Message>{new string('x', before)}{TestAccount.Key}</Message></Error>"));
        using var browser = await Browser.SignedInAsync(server);
        await StartAsync(browser, server.ConnectionString.Replace($":{server.BlobPort}/", $":{source.Port}/", StringComparison.Ordinal), null);
        var state = await EndAsync(browser);
        var seen = state.ToJsonString() + await browser.Http.GetStringAsync(Path + "/problems") + server.Output;
        Assert.Contains(new string('x', before), seen, StringComparison.Ordinal);
        Assert.DoesNotContain(TestAccount.Key[..6], seen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Problems_can_be_downloaded_and_nothing_shows_a_key()
    {
        const string wrongKey = "c2VjcmV0LWtleS1vZi1zb21lb25lLWVsc2U=";
        await using var source = await EmulatorProcess.StartAsync();
        await using var server = await EmulatorProcess.StartAsync();
        using var browser = await Browser.SignedInAsync(server);
        await StartAsync(browser, source.ConnectionString.Replace(TestAccount.Key, wrongKey, StringComparison.Ordinal), null);
        var state = await EndAsync(browser);
        Assert.Equal("failed", (string?)state["state"]);
        Assert.Contains("403", (string?)state["problems"]![0]!["reason"], StringComparison.Ordinal);
        var list = await browser.Http.GetStringAsync(Path + "/problems");
        Assert.Equal((int)state["problemCount"]!, list.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        // The SDK repeats the whole text in some messages when it cannot read it.
        await StartAsync(browser, $"AccountKey={wrongKey};AccountName", null);
        var broken = await EndAsync(browser);
        var seen = state.ToJsonString() + list + broken.ToJsonString() + server.Output;
        foreach (var file in Directory.EnumerateFiles(server.Root, "*", SearchOption.AllDirectories).Where(file => file.EndsWith(".jsonl", StringComparison.Ordinal) || file.EndsWith(".log", StringComparison.Ordinal)))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            seen += await new StreamReader(stream).ReadToEndAsync();
        }

        Assert.DoesNotContain(wrongKey, seen, StringComparison.Ordinal);
        Assert.DoesNotContain(TestAccount.Key, seen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_page_itself_can_start_a_copy_and_it_can_be_turned_off()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using (var stranger = new Browser(server))
            Assert.Equal(HttpStatusCode.Unauthorized, await stranger.StatusAsync(HttpMethod.Post, Path));
        using (var browser = await Browser.SignedInAsync(server))
        {
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
            {
                Assert.Equal(HttpStatusCode.Forbidden, await browser.StatusAsync(method, Path, ("Sec-Fetch-Site", "same-site")));
                Assert.Equal(HttpStatusCode.Forbidden, await browser.StatusAsync(method, Path, ("Origin", "https://example.com")));
            }

            foreach (object input in new object[]
            {
                new { source = "" }, new { source = "s3://bucket" }, new { source = "x", items = Array.Empty<object>() },
                new { source = "x", items = new[] { new { kind = "disk", name = "a", to = "a" } } }, new { source = "x", items = new[] { new { kind = "table", name = "a" } } }
            })
            {
                using var response = await browser.SendAsync(HttpMethod.Post, Path, JsonContent.Create(input));
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            }
        }

        await server.StopAsync();
        server.Settings["UI_MIGRATION"] = "off";
        await server.StartAgainAsync();
        using var again = await Browser.SignedInAsync(server);
        Assert.False((bool)(await again.Http.GetFromJsonAsync<JsonNode>("/api/session"))!["migration"]!);
        Assert.Equal(HttpStatusCode.NotFound, await again.StatusAsync(HttpMethod.Get, Path));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("server")]
    [InlineData("kill")]
    public async Task A_copy_that_hangs_ends_with_the_page_or_the_server(string ending)
    {
        // Accepts every connection and never answers.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var server = await EmulatorProcess.StartAsync();
        using var browser = await Browser.SignedInAsync(server);
        await StartAsync(browser, $"DefaultEndpointsProtocol=http;AccountName=a;AccountKey=a2V5;BlobEndpoint=http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/a", null);
        using (var second = await browser.SendAsync(HttpMethod.Post, Path, JsonContent.Create(new { source = "x" })))
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        var id = Assert.Single((await RunAsync("pgrep", "-P", $"{server.ProcessId}")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var tool = Process.GetProcessById(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
        var visible = OperatingSystem.IsLinux() ? await File.ReadAllTextAsync($"/proc/{id}/environ") + await File.ReadAllTextAsync($"/proc/{id}/cmdline") : await RunAsync("ps", "eww", "-o", "command=", "-p", id);
        Assert.Contains("AWS_EC2_METADATA_DISABLED", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("BLOB_ACCOUNT_KEY", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("a2V5", visible, StringComparison.Ordinal);

        var watch = Stopwatch.StartNew();
        switch (ending)
        {
            case "page":
                Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Delete, Path));
                Assert.Equal("stopped", (string?)(await EndAsync(browser))["state"]);
                break;
            case "server":
                await server.StopAsync();
                break;
            default:
                await server.KillAsync();
                break;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await tool.WaitForExitAsync(timeout.Token);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 15);
    }

    [Fact]
    public async Task A_new_container_gets_its_bucket_before_its_first_blob()
    {
        Assert.SkipUnless(TestContent.IsS3, "Needs an S3 service.");
        await using var source = await EmulatorProcess.StartAsync();
        await using var server = await EmulatorProcess.StartAsync();
        var from = new BlobContainerClient(source.ConnectionString, "docs");
        await from.CreateAsync(PublicAccessType.Blob, new Dictionary<string, string> { ["owner"] = "me" });
        await from.GetBlobClient("a.txt").UploadAsync(new BinaryData("text"));
        using var browser = await Browser.SignedInAsync(server);
        var items = new object[] { new { kind = "container", name = "docs", to = "docs", bucket = "fbe-no-such-bucket" } };
        using (var response = await browser.SendAsync(HttpMethod.Post, Path, JsonContent.Create(new { source = source.ConnectionString, items })))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(await new BlobContainerClient(server.ConnectionString, "docs").ExistsAsync());

        var bucket = S3Content.OtherBucket;
        await StartAsync(browser, source.ConnectionString, [new { kind = "container", name = "docs", to = "docs", bucket }]);
        var state = await EndAsync(browser);
        Assert.Equal(("finished", 0), ((string?)state["state"], (int)state["problemCount"]!));
        var properties = (await new BlobContainerClient(server.ConnectionString, "docs").GetPropertiesAsync()).Value;
        Assert.Equal((PublicAccessType.Blob, "me"), (properties.PublicAccess, properties.Metadata["owner"]));
        Assert.Contains(await ((S3Content)server.Content).KeysAsync(bucket), key => key.Contains("a.txt", StringComparison.Ordinal));
    }

    private static async Task StartAsync(Browser browser, string source, object[]? items)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, Path, JsonContent.Create(new { source, items }));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonNode> StateAsync(Browser browser) => (await browser.Http.GetFromJsonAsync<JsonNode>(Path))!;

    private static async Task<JsonNode> EndAsync(Browser browser)
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromSeconds(60); await Task.Delay(100))
        {
            var state = await StateAsync(browser);
            if (Ended.Contains((string?)state["state"], StringComparer.Ordinal))
                return state;
        }

        throw new TimeoutException("The copy did not end: " + (await StateAsync(browser)).ToJsonString());
    }

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
