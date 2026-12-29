using System.Collections.Concurrent;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Azure.Storage.Files.Shares;
using Azure.Storage.Files.Shares.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using FileBlobEmulator.Tests.Support;
using PublicAccessType = Azure.Storage.Blobs.Models.PublicAccessType;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>Others use the target while the migration tool writes to it. What they have there must survive every copy.</summary>
public sealed class SharedTargetTests : IAsyncLifetime
{
    private static readonly string[] Kinds = ["append", "block", "page", "versions"];

    private EmulatorProcess _source = null!;
    private EmulatorProcess _target = null!;
    private Migrator _migrator = null!;

    private BlobServiceClient Source => new(_source.ConnectionString);
    private BlobServiceClient Target => new(_target.ConnectionString);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_somebody_writes_during_the_copy_is_kept(bool isSecondRun)
    {
        var from = Source.GetBlobContainerClient("docs");
        var to = Target.GetBlobContainerClient("docs");
        await from.CreateAsync();
        await WriteAllAsync(from, "1");
        var (rows, copiedRows) = (new TableClient(_source.ConnectionString, "Rows"), new TableClient(_target.ConnectionString, "Rows"));
        await rows.CreateAsync();
        await rows.AddEntityAsync(new TableEntity("p", "r") { ["Value"] = "1" });
        await using var blobs = new WatchingProxy(_target.BlobPort);
        await using var tables = new WatchingProxy(_target.TablePort);
        using var migrator = new Migrator(_source.ConnectionString, Through(_target, (_target.BlobPort, blobs), (_target.TablePort, tables)));
        if (isSecondRun)
        {
            await migrator.SucceedsAsync();
            await WriteAllAsync(from, "2");
            await rows.UpsertEntityAsync(new TableEntity("p", "r") { ["Value"] = "2" });
        }

        // Somebody is always a moment faster than the first change of the tool.
        var seen = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        blobs.OnRequest = async request =>
        {
            var name = Kinds.FirstOrDefault(kind => request.Contains($"/docs/{kind}", StringComparison.Ordinal));
            if (name is not null && request[0] is 'P' or 'D' && seen.TryAdd(name!, true))
                await to.GetBlobClient(name).UploadAsync(new BinaryData("by a user"), new BlobUploadOptions());
            return null;
        };
        tables.OnRequest = async request =>
        {
            if (request.Contains("/Rows", StringComparison.Ordinal) && !request.StartsWith("GET", StringComparison.Ordinal) && !request.Contains("comp=acl", StringComparison.Ordinal) && seen.TryAdd("row", true))
                await copiedRows.UpsertEntityAsync(new TableEntity("p", "r") { ["Value"] = "by a user" });
            return null;
        };
        var (exitCode, output) = await migrator.RunAsync();
        Assert.Equal(5, seen.Count);
        Assert.Equal(2, exitCode);
        Assert.Equal(5, output.Split('\n').Count(line => line.Contains("somebody else has written", StringComparison.Ordinal)));

        // Neither this run nor the next one takes it for the rest of a copy.
        for (var run = 0; run < 2; run++)
        {
            foreach (var kind in Kinds)
                Assert.Equal("by a user", (await to.GetBlobClient(kind).DownloadContentAsync()).Value.Content.ToString());
            Assert.Equal("by a user", (await copiedRows.GetEntityAsync<TableEntity>("p", "r")).Value["Value"]);
            (exitCode, output) = await migrator.RunAsync();
            Assert.True(exitCode == 2 && output.Contains("not copied: 5", StringComparison.Ordinal), output);
        }
    }

    /// <summary>These ways of writing keep the metadata, so a half copy still looks like one of the tool afterwards.</summary>
    [Theory]
    [InlineData("append", "comp=appendblock")]
    [InlineData("page", "comp=page")]
    [InlineData("append", "comp=metadata")]
    [InlineData("page", "comp=metadata")]
    public async Task What_somebody_adds_to_a_half_copy_is_kept(string name, string step)
    {
        var from = Source.GetBlobContainerClient("docs");
        var to = Target.GetBlobContainerClient("docs");
        await from.CreateAsync();
        await WriteAllAsync(from, "1");
        var isDone = false;
        await using var proxy = new WatchingProxy(_target.BlobPort);
        proxy.OnRequest = async request =>
        {
            if (isDone || !request.StartsWith("PUT", StringComparison.Ordinal) || !request.Contains($"/docs/{name}?", StringComparison.Ordinal) || !request.Contains(step, StringComparison.Ordinal))
                return null;
            isDone = true;
            if (name is "append")
                await to.GetAppendBlobClient(name).AppendBlockAsync(new BinaryData("by a user").ToStream());
            else
                await to.GetPageBlobClient(name).UploadPagesAsync(new MemoryStream([.. Enumerable.Repeat((byte)'u', 512)]), 512);
            return null;
        };
        using var migrator = new Migrator(_source.ConnectionString, Through(_target, (_target.BlobPort, proxy)));
        for (var run = 0; run < 3; run++)
        {
            var (exitCode, output) = await migrator.RunAsync();
            Assert.True(isDone && exitCode == 2 && output.Contains($"NOT COPIED  docs/{name}", StringComparison.Ordinal), output);
            Assert.Contains(name is "append" ? "by a user" : "uuu", (await to.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString(), StringComparison.Ordinal);
        }

        await migrator.SucceedsAsync("--overwrite");
        await CheckAllAsync(to, "1");
    }

    /// <summary>The copy fails right after somebody has taken a snapshot of the half that is there.</summary>
    [Theory]
    [InlineData("append", "comp=appendblock")]
    [InlineData("page", "comp=page")]
    public async Task A_snapshot_that_somebody_took_of_a_half_copy_is_kept(string name, string step)
    {
        var from = Source.GetBlobContainerClient("docs");
        var to = Target.GetBlobContainerClient("docs");
        await from.CreateAsync();
        await WriteAllAsync(from, "1");
        var isTaken = false;
        await using var proxy = new WatchingProxy(_target.BlobPort);
        proxy.OnRequest = async request =>
        {
            if (!request.StartsWith("PUT", StringComparison.Ordinal) || !request.Contains($"/docs/{name}?", StringComparison.Ordinal) || !request.Contains(step, StringComparison.Ordinal))
                return null;
            if (!isTaken)
                await to.GetBlobClient(name).CreateSnapshotAsync(new Dictionary<string, string> { ["by"] = "user" });
            isTaken = true;
            return WatchingProxy.Response(403, "");
        };
        using var migrator = new Migrator(_source.ConnectionString, Through(_target, (_target.BlobPort, proxy)));
        for (var run = 0; run < 3; run++)
        {
            var (exitCode, output) = await migrator.RunAsync();
            Assert.True(isTaken && exitCode == 2 && output.Contains($"NOT COPIED  docs/{name}", StringComparison.Ordinal), output);
            Assert.Equal(1, await to.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Traits = BlobTraits.Metadata }).CountAsync(blob => blob.Metadata.ContainsKey("by")));
            proxy.OnRequest = _ => Task.FromResult<string?>(null);
        }
    }

    /// <summary>A snapshot does not change the ETag of its blob.</summary>
    [Fact]
    public async Task A_snapshot_that_somebody_took_of_a_copy_is_kept()
    {
        var from = Source.GetBlobContainerClient("docs");
        var to = Target.GetBlobContainerClient("docs");
        await from.CreateAsync();
        await WriteAllAsync(from, "1");
        await _migrator.SucceedsAsync();
        foreach (var kind in Kinds)
            await to.GetBlobClient(kind).CreateSnapshotAsync(new Dictionary<string, string> { ["by"] = "user" });
        await WriteAllAsync(from, "2");
        var (exitCode, output) = await _migrator.RunAsync();
        Assert.True(exitCode == 2 && output.Contains("not copied: 4", StringComparison.Ordinal), output);
        Assert.Equal(4, await to.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Traits = BlobTraits.Metadata }).CountAsync(blob => blob.Metadata.ContainsKey("by")));
    }

    [Fact]
    public async Task A_failed_copy_is_made_up_for_unless_somebody_has_taken_the_name()
    {
        var from = Source.GetBlobContainerClient("docs");
        var to = Target.GetBlobContainerClient("docs");
        await from.CreateAsync();
        await WriteAllAsync(from, "1");
        await using var proxy = new WatchingProxy(_source.BlobPort);
        proxy.OnRequest = request => Task.FromResult<string?>(IsContent(request) ? WatchingProxy.Response(403, "") : null);
        using var broken = new Migrator(Through(_source, (_source.BlobPort, proxy)), _target.ConnectionString);

        var (exitCode, output) = await broken.RunAsync();
        Assert.True(exitCode == 2 && output.Contains("not copied: 4", StringComparison.Ordinal), output);
        Assert.Empty(await to.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.All }).ToListAsync());
        await to.GetBlobClient("append").UploadAsync(new BinaryData("by a user"));
        proxy.OnRequest = _ => Task.FromResult<string?>(null);
        (exitCode, output) = await broken.RunAsync();
        Assert.True(exitCode == 2 && output.Contains("not copied: 1", StringComparison.Ordinal) && output.Contains("NOT COPIED  docs/append", StringComparison.Ordinal), output);
        Assert.Equal("by a user", (await to.GetBlobClient("append").DownloadContentAsync()).Value.Content.ToString());
        await to.GetBlobClient("append").DeleteAsync();
        await broken.SucceedsAsync();
        await CheckAllAsync(to, "1");

        // A failure during a later run does not make the tool forget what it has written before.
        await WriteAllAsync(from, "2");
        proxy.OnRequest = request => Task.FromResult<string?>(IsContent(request) ? WatchingProxy.Response(403, "") : null);
        Assert.Equal(2, (await broken.RunAsync()).ExitCode);
        await CheckAllAsync(to, "1");
        proxy.OnRequest = _ => Task.FromResult<string?>(null);
        await broken.SucceedsAsync();
        await CheckAllAsync(to, "2");

        static bool IsContent(string request) => request.StartsWith("GET", StringComparison.Ordinal) && request.Contains("/docs/", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_of_what_is_already_there_are_only_replaced_when_told()
    {
        var expires = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        foreach (var (server, letters, team) in new[] { (_source, "r", "source"), (_target, "rw", "target") })
        {
            var metadata = new Dictionary<string, string> { ["team"] = team };
            var container = new BlobContainerClient(server.ConnectionString, "same");
            await container.CreateAsync(PublicAccessType.None, metadata);
            await container.SetAccessPolicyAsync(PublicAccessType.None,
                [new BlobSignedIdentifier { Id = "p", AccessPolicy = new BlobAccessPolicy { Permissions = letters, PolicyExpiresOn = expires } }]);
            var queue = new QueueClient(server.ConnectionString, "same");
            await queue.CreateAsync(metadata);
            await queue.SetAccessPolicyAsync([new QueueSignedIdentifier { Id = "p", AccessPolicy = new QueueAccessPolicy { Permissions = letters == "r" ? "r" : "ra", ExpiresOn = expires } }]);
            var table = new TableClient(server.ConnectionString, "Same");
            await table.CreateAsync();
            await table.SetAccessPolicyAsync([new TableSignedIdentifier("p", new TableAccessPolicy(null, expires, letters == "r" ? "r" : "ra"))]);
            var share = new ShareClient(server.ConnectionString, "same");
            await share.CreateAsync(metadata, quotaInGB: 5);
            await share.SetAccessPolicyAsync([new ShareSignedIdentifier { Id = "p", AccessPolicy = new ShareAccessPolicy { Permissions = letters, PolicyExpiresOn = expires } }]);
            await share.CreateDirectoryAsync("dir", new ShareDirectoryCreateOptions { Metadata = metadata });
            var lake = Lake(server, "lake");
            await lake.CreateAsync();
            await lake.GetDirectoryClient("dir").CreateAsync(new DataLakePathCreateOptions { Metadata = metadata });
            await lake.GetDirectoryClient("dir").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList(letters == "r" ? "user::rwx,group::r--,other::---" : "user::rwx,group::rwx,other::---"));
            await lake.GetFileClient("dir/file").UploadAsync(new BinaryData(team).ToStream());
            await lake.GetFileClient("dir/file").SetAccessControlListAsync(PathAccessControlExtensions.ParseAccessControlList(letters == "r" ? "user::rw-,group::r--,other::---" : "user::rw-,group::---,other::---"));
        }

        var (exitCode, output) = await _migrator.RunAsync("--data-lake");
        Assert.Equal(2, exitCode);
        foreach (var item in new[]
                 {
                     "metadata of container same", "public access and stored policies of container same", "metadata of queue same", "stored policies of queue same", "stored policies of table Same",
                     "metadata and quota of share same", "stored policies of share same", "directory same//dir", "lake/dir", "lake/dir/file"
                 })
            Assert.Contains($"NOT COPIED  {item}: the target has ", output, StringComparison.Ordinal);
        Assert.Equal(("rw", "ra", "ra", "rw", "target", "user::rwx,group::rwx,other::---", "user::rw-,group::---,other::---"), await StateAsync());

        await _migrator.SucceedsAsync("--data-lake", "--overwrite");
        Assert.Equal(("r", "r", "r", "r", "source", "user::rwx,group::r--,other::---", "user::rw-,group::r--,other::---"), await StateAsync());
        Assert.DoesNotContain("access control lists:", await _migrator.SucceedsAsync("--data-lake"), StringComparison.Ordinal);

        // What came from here may be brought up to date without being told.
        await new BlobContainerClient(_source.ConnectionString, "same").SetMetadataAsync(new Dictionary<string, string> { ["team"] = "new" });
        await _migrator.SucceedsAsync("--data-lake");
        Assert.Equal("new", (await new BlobContainerClient(_target.ConnectionString, "same").GetPropertiesAsync()).Value.Metadata["team"]);

        async Task<(string?, string?, string?, string?, string, string, string)> StateAsync() => (
            (await new BlobContainerClient(_target.ConnectionString, "same").GetAccessPolicyAsync()).Value.SignedIdentifiers.Single().AccessPolicy.Permissions,
            (await new QueueClient(_target.ConnectionString, "same").GetAccessPolicyAsync()).Value.Single().AccessPolicy.Permissions,
            (await new TableClient(_target.ConnectionString, "Same").GetAccessPoliciesAsync()).Value.Single().AccessPolicy.Permission,
            (await new ShareClient(_target.ConnectionString, "same").GetAccessPolicyAsync()).Value.Single().AccessPolicy.Permissions,
            (await new ShareClient(_target.ConnectionString, "same").GetDirectoryClient("dir").GetPropertiesAsync()).Value.Metadata["team"],
            PathAccessControlExtensions.ToAccessControlListString([.. (await Lake(_target, "lake").GetDirectoryClient("dir").GetAccessControlAsync()).Value.AccessControlList]),
            PathAccessControlExtensions.ToAccessControlListString([.. (await Lake(_target, "lake").GetFileClient("dir/file").GetAccessControlAsync()).Value.AccessControlList]));
    }

    [Fact]
    public async Task A_check_after_a_copy_does_not_miss_anything()
    {
        await new BlobContainerClient(_source.ConnectionString, "docs").CreateAsync();
        await new BlobContainerClient(_source.ConnectionString, "docs").GetBlobClient("a").UploadAsync(new BinaryData("a"));
        var table = new TableClient(_source.ConnectionString, "Rows");
        await table.CreateAsync();
        await table.AddEntityAsync(new TableEntity("p", "r") { ["Value"] = 1 });
        await new ShareClient(_source.ConnectionString, "files").CreateAsync();
        await new ShareClient(_source.ConnectionString, "files").GetRootDirectoryClient().GetFileClient("f").CreateAsync(3);
        await _migrator.SucceedsAsync();
        Assert.DoesNotContain("no longer in the source", await _migrator.SucceedsAsync("--dry-run"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reply_that_makes_no_sense_only_ends_the_copy_of_one_item()
    {
        foreach (var name in new[] { "bad", "good" })
        {
            await Source.CreateBlobContainerAsync(name);
            await Source.GetBlobContainerClient(name).GetBlobClient("a").UploadAsync(new BinaryData("a"));
        }

        await using var proxy = new WatchingProxy(_source.BlobPort);
        proxy.OnRequest = request => Task.FromResult<string?>(
            request.Contains("/bad?", StringComparison.Ordinal) && request.Contains("comp=list", StringComparison.Ordinal) ? WatchingProxy.Response(200, "<html><p>Please sign in<br></html>") : null);
        using var migrator = new Migrator(Through(_source, (_source.BlobPort, proxy)), _target.ConnectionString);
        var (exitCode, output) = await migrator.RunAsync();
        Assert.Equal(2, exitCode);
        Assert.Contains("NOT COPIED  container bad", output, StringComparison.Ordinal);
        Assert.Equal("a", (await Target.GetBlobContainerClient("good").GetBlobClient("a").DownloadContentAsync()).Value.Content.ToString());
    }

    [Theory]
    [InlineData("comp=metadata", false)]
    [InlineData("comp=range", false)]
    [InlineData("comp=range", true)]
    [InlineData("comp=metadata", true)]
    [InlineData("comp=properties", false)]
    [InlineData("comp=properties", true)]
    public async Task A_file_whose_last_steps_are_missing_is_finished(string step, bool isTaken)
    {
        var share = new ShareClient(_source.ConnectionString, "files");
        await share.CreateAsync();
        var file = share.GetRootDirectoryClient().GetFileClient("f");
        await file.CreateAsync(3, new ShareFileCreateOptions { Metadata = new Dictionary<string, string> { ["k"] = "v" }, SmbProperties = new FileSmbProperties { FileLastWrittenOn = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) } });
        await file.UploadRangeAsync(new Azure.HttpRange(0, 3), new BinaryData("abc").ToStream());
        await file.SetHttpHeadersAsync(new ShareFileSetHttpHeadersOptions { SmbProperties = new FileSmbProperties { FileLastWrittenOn = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) } });
        await using var proxy = new WatchingProxy(_target.FilePort);
        using var migrator = new Migrator(_source.ConnectionString, Through(_target, (_target.FilePort, proxy)));
        using (var process = migrator.Start())
        {
            proxy.OnRequest = request =>
            {
                if (!request.StartsWith("PUT", StringComparison.Ordinal) || !request.Contains("/files/f?", StringComparison.Ordinal) || !request.Contains(step, StringComparison.Ordinal))
                    return Task.FromResult<string?>(null);
                process.Kill();
                return Task.FromResult<string?>(WatchingProxy.Dropped);
            };
            await process.WaitForExitAsync();
            Assert.NotEqual(0, process.ExitCode);
        }

        proxy.OnRequest = _ => Task.FromResult<string?>(null);
        var copy = new ShareClient(_target.ConnectionString, "files").GetRootDirectoryClient().GetFileClient("f");
        if (isTaken)
            await copy.UploadRangeAsync(new Azure.HttpRange(0, 3), new BinaryData("own").ToStream());
        var (exitCode, output) = await migrator.RunAsync();
        Assert.True(exitCode == (isTaken ? 2 : 0), output);
        var properties = (await copy.GetPropertiesAsync()).Value;
        if (!isTaken)
            Assert.Equal("v", Assert.Single(properties.Metadata).Value);
        Assert.Equal(!isTaken, properties.SmbProperties.FileLastWrittenOn?.Year == 2020);
        Assert.Equal(isTaken ? "own" : "abc", (await BinaryData.FromStreamAsync((await copy.DownloadAsync()).Value.Content)).ToString());
    }

    private static string Through(EmulatorProcess server, params (int Port, WatchingProxy Proxy)[] proxies) => proxies.Aggregate(server.ConnectionString,
        (text, pair) => text.Replace($"127.0.0.1:{pair.Port}/", $"127.0.0.1:{pair.Proxy.Port}/", StringComparison.Ordinal));

    private static DataLakeFileSystemClient Lake(EmulatorProcess server, string name) =>
        new(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}/{name}"), new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));

    /// <summary>One blob for each way of writing one.</summary>
    private static async Task WriteAllAsync(BlobContainerClient container, string text)
    {
        await container.GetBlobClient("block").UploadAsync(new BinaryData(text), overwrite: true);
        await container.GetAppendBlobClient("append").CreateAsync();
        await container.GetAppendBlobClient("append").AppendBlockAsync(new BinaryData(text).ToStream());
        await container.GetPageBlobClient("page").CreateAsync(1024);
        await container.GetPageBlobClient("page").UploadPagesAsync(new MemoryStream([.. Enumerable.Repeat((byte)text[0], 512)]), 0);
        await container.GetBlobClient("versions").UploadAsync(new BinaryData("before " + text), overwrite: true);
        await container.GetBlobClient("versions").CreateSnapshotAsync();
        await container.GetBlobClient("versions").UploadAsync(new BinaryData(text), new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["k"] = text } });
    }

    private static async Task CheckAllAsync(BlobContainerClient container, string text)
    {
        foreach (var kind in Kinds)
        {
            Assert.StartsWith(text, (await container.GetBlobClient(kind).DownloadContentAsync()).Value.Content.ToString(), StringComparison.Ordinal);
            // The mark of a half copy is gone.
            var metadata = (await container.GetBlobClient(kind).GetPropertiesAsync()).Value.Metadata;
            Assert.Equal(kind is "versions" ? [text] : [], metadata.Values);
        }

        var snapshots = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots, Traits = BlobTraits.Metadata, Prefix = "versions" }).Where(blob => blob.Snapshot is not null).ToListAsync();
        Assert.Equal(text is "1" ? 1 : 2, snapshots.Count);
        Assert.All(snapshots, snapshot => Assert.DoesNotContain("storage_migrator", snapshot.Metadata.Keys));
    }
}
