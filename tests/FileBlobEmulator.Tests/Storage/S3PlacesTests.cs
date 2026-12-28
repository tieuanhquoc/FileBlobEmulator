using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>Where the server puts objects in S3: how it names them, and how containers choose a bucket.</summary>
public sealed class S3PlacesTests
{
    private const string NeedsS3 = "The content is not in S3.";
    private const string Default = S3Content.Bucket;
    private const string Other = S3Content.OtherBucket;

    // Too long for a key. The cut is near the end of the fourth folder, which then has no room for the id.
    private static readonly string Folders = string.Join('/', Enumerable.Repeat(new string('f', 230), 3)) + "/" + new string('f', 255);

    [Fact]
    public async Task Objects_are_named_after_what_they_belong_to()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "invoices");
        string[] names = ["2026/12/hóa đơn 01.pdf", "a", "a/b", "a%20b", "a b", "x//y", "back\\slash", "~parts/z", new string('n', 1024), "ü/" + new string('ü', 500), Folders + "/" + new string('g', 70)];
        foreach (var name in names)
            await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name));
        Assert.Equal(
            Sorted("invoices/2026/12/hóa đơn 01.pdf~", "invoices/a~", "invoices/a/b~", "invoices/a_20b~", "invoices/a b~", "invoices/x/_/y~",
                "invoices/back_slash~", "invoices/~parts/z~", $"invoices/{new string('n', 222)}~", $"invoices/ü/{new string('ü', 111)}~",
                $"invoices/{Folders[..((3 * 231) + 222)]}~"),
            await FoldersAsync(server));
        // Services that keep each object as a file refuse more.
        Assert.All(await ((S3Content)server.Content).KeysAsync(), key => Assert.All(key.Split('/'), part => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(part), 1, 255)));
        foreach (var name in names)
            Assert.Equal(name, (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString());
        foreach (var name in names)
            await container.DeleteBlobAsync(name);

        var blocks = container.GetBlockBlobClient("big/video.mp4");
        await blocks.StageBlockAsync(Convert.ToBase64String("1"u8), Text("one"));
        await container.GetAppendBlobClient("log").CreateAsync();
        await container.GetAppendBlobClient("log").AppendBlockAsync(Text("line"));
        await container.GetPageBlobClient("disk").CreateAsync(1024);
        await container.GetPageBlobClient("disk").UploadPagesAsync(new MemoryStream(new byte[512]), 512);
        var file = Lake(server, "invoices").GetFileClient("lake/file");
        await file.UploadAsync(Text("lake"));
        var share = new ShareClient(server.ConnectionString, "team");
        await share.CreateAsync();
        var directory = share.GetDirectoryClient("Ảnh");
        await directory.CreateAsync();
        var picture = directory.GetFileClient("1.png");
        await picture.CreateAsync(4);
        await picture.UploadAsync(Text("file"));
        await server.StopAsync();
        Assert.Equal(
            Sorted("_shares/team/Ảnh/1.png~parts/", "invoices/big/video.mp4~parts/", "invoices/disk~parts/", "invoices/lake/file~parts/", "invoices/log~parts/"),
            await FoldersAsync(server));
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task A_folder_that_is_created_can_be_seen_in_S3_until_it_is_deleted()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "box");
        var lake = Lake(server, "box");
        var folder = lake.GetDirectoryClient("a/ngăn trống");
        await folder.CreateAsync();
        await folder.CreateAsync();
        await folder.CreateIfNotExistsAsync();
        await SeenAsync("box/a/ngăn trống/~");

        // Refused before and after the object was written. Neither may leave one.
        await container.GetBlobClient("file").UploadAsync(new MemoryStream());
        await container.GetBlobClient("implied/file").UploadAsync(new MemoryStream());
        var absent = new Azure.Storage.Files.DataLake.Models.DataLakePathCreateOptions
        {
            Conditions = new Azure.Storage.Files.DataLake.Models.DataLakeRequestConditions { IfNoneMatch = ETag.All }
        };
        await Expect.ErrorAsync(409, "PathAlreadyExists", () => lake.GetDirectoryClient("file").CreateAsync(absent));
        await Expect.ErrorAsync(409, "PathAlreadyExists", () => lake.GetDirectoryClient("implied").CreateAsync(absent));
        await SeenAsync("box/a/ngăn trống/~");

        var blob = container.GetBlobClient("a/ngăn trống");
        // The object of the first folder is still waiting to be deleted when the second one gets its own.
        await blob.CreateSnapshotAsync();
        await blob.SetMetadataAsync(new Dictionary<string, string> { ["k"] = "v" });
        await blob.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
        await folder.CreateAsync();
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        await SeenAsync("box/a/ngăn trống/~");

        await server.StartAgainAsync();
        await lake.GetDirectoryClient("a").DeleteAsync(recursive: true);
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        await SeenAsync();

        // Files on disk have no names, so there is nothing to see there and nothing is written.
        async Task SeenAsync(params string[] keys)
        {
            if (TestContent.IsS3)
                Assert.Equal(keys, await FoldersAsync(server));
            else
                Assert.Empty(await server.Content.IdsAsync());
        }
    }

    [Fact]
    public async Task What_the_object_of_a_folder_says_is_never_taken_for_content()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "box");
        var lake = Lake(server, "box");
        await lake.GetDirectoryClient("folder").CreateAsync();
        var blob = container.GetBlobClient("folder");
        Assert.Empty((await blob.DownloadContentAsync()).Value.Content.ToArray());
        var share = new ShareClient(server.ConnectionString, "team");
        await share.CreateAsync();
        var shared = share.GetRootDirectoryClient().GetFileClient("copy");
        await shared.StartCopyAsync(blob.GenerateSasUri(Azure.Storage.Sas.BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)));
        await shared.SetHttpHeadersAsync(new Azure.Storage.Files.Shares.Models.ShareFileSetHttpHeadersOptions { NewSize = 200 });
        await using (var content = (await shared.DownloadAsync()).Value.Content)
        {
            using var copied = new MemoryStream();
            await content.CopyToAsync(copied);
            Assert.Equal(new byte[200], copied.ToArray());
        }

        var plain = new BlobCopyFromUriOptions { Metadata = new Dictionary<string, string> { ["k"] = "v" } };
        await (await container.GetBlobClient("plain").StartCopyFromUriAsync(blob.Uri, plain)).WaitForCompletionAsync();
        await lake.GetFileClient("plain").AppendAsync(Text("text"), 0);
        await lake.GetFileClient("plain").FlushAsync(4);
        Assert.Equal("text", (await container.GetBlobClient("plain").DownloadContentAsync()).Value.Content.ToString());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task New_content_goes_to_the_bucket_of_the_container_and_the_rest_stays_where_it_is()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "project-a");
        var second = await NewContainerAsync(server, "project-b");
        await container.GetBlobClient("old").UploadAsync(BinaryData.FromString("old"));
        await container.GetBlobClient("replaced").UploadAsync(BinaryData.FromString("1"));

        using var page = await SignInAsync(server);
        Assert.Equal($"{Default} [{Default}] []", await DescribeAsync(page));
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(page, null, Other)).Status);
        Assert.Equal($"{Default} [{Default}, {Other}] []", await DescribeAsync(page));
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(page, "project-a", Other)).Status);
        Assert.Equal($"{Default} [{Default}, {Other}] [project-a={Other}]", await DescribeAsync(page));

        await container.GetBlobClient("new").UploadAsync(BinaryData.FromString("new"));
        await container.GetBlobClient("replaced").UploadAsync(BinaryData.FromString("2"), overwrite: true);
        await second.GetBlobClient("other").UploadAsync(BinaryData.FromString("other"));
        // Shares its content with the original, in the bucket of the original.
        await (await second.GetBlobClient("copy").StartCopyFromUriAsync(container.GetBlobClient("new").Uri)).WaitForCompletionAsync();
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        await CheckAsync();
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Equal(["project-a/old~", "project-b/other~"], await FoldersAsync(server));
        Assert.Equal(["project-a/new~", "project-a/replaced~"], await FoldersAsync(server, Other));

        // The settings decide only about new content of containers that chose nothing.
        server.Settings["S3_BUCKET"] = Other;
        await server.StartAgainAsync();
        await CheckAsync();
        await second.GetBlobClient("later").UploadAsync(BinaryData.FromString("later"));
        (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        await container.DeleteAsync();
        await second.DeleteAsync();
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Empty(await server.Content.IdsAsync());

        // Nothing needs the first bucket any more, so it can go away.
        await ((S3Content)server.Content).LoseStoreIdAsync(Default);
        await server.StartAgainAsync();
        await NewContainerAsync(server, "project-c");

        async Task CheckAsync()
        {
            foreach (var (blob, text) in new[] { (container.GetBlobClient("old"), "old"), (container.GetBlobClient("new"), "new"),
                         (container.GetBlobClient("replaced"), "2"), (second.GetBlobClient("other"), "other"), (second.GetBlobClient("copy"), "new") })
                Assert.Equal(text, (await blob.DownloadContentAsync()).Value.Content.ToString());
        }
    }

    [Theory]
    [InlineData("no-such-bucket-here", 503, "no-such-bucket-here")]
    [InlineData("UPPER/../x", 400, "not a valid name")]
    [InlineData("foreign", 409, "contains data that does not belong to this store")]
    [InlineData("store", 409, "belongs to another store")]
    public async Task A_bucket_that_cannot_be_used_is_refused_and_nothing_changes(string bucket, int status, string message)
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var content = (S3Content)server.Content;
        var container = await NewContainerAsync(server, "box");
        if (bucket is "foreign")
            await content.PutAsync("thesis.txt", "x", Other);
        if (bucket is "store")
            await content.PutAsync("store.id", Guid.NewGuid().ToString("N"), Other);
        var before = await content.FingerprintAsync();
        using var page = await SignInAsync(server);
        var (answer, text) = await ChooseAsync(page, "box", bucket is "foreign" or "store" ? Other : bucket);
        Assert.Equal(status, (int)answer);
        Assert.Contains(message, text, StringComparison.Ordinal);
        Assert.Equal(before, await content.FingerprintAsync());
        Assert.Equal($"{Default} [{Default}] []", await DescribeAsync(page));
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        Assert.Equal(["box/x~"], await FoldersAsync(server));
    }

    [Fact]
    public async Task Only_a_signed_in_person_can_choose_and_only_for_a_container_that_exists()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var stranger = NewPage(server);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(new Uri("/api/buckets", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChooseAsync(stranger, null, Other)).Status);
        using var page = await SignInAsync(server);
        Assert.Equal(HttpStatusCode.NotFound, (await ChooseAsync(page, "nothing", "")).Status);
        Assert.Equal(TestContent.IsS3 ? HttpStatusCode.OK : HttpStatusCode.NotFound, (await page.GetAsync(new Uri("/api/buckets", UriKind.Relative))).StatusCode);
    }

    /// <summary>Otherwise nobody could choose another bucket.</summary>
    [Fact]
    public async Task A_chosen_bucket_that_is_gone_stops_the_server_only_when_it_has_content()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var content = (S3Content)server.Content;
        var container = await NewContainerAsync(server, "box");
        var second = await NewContainerAsync(server, "second");
        using (var page = await SignInAsync(server))
            Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(page, "box", Other)).Status);
        await server.StopAsync();
        await content.LoseStoreIdAsync(Other);
        await content.PutAsync("thesis.txt", "x", Other);

        await server.StartAgainAsync();
        await second.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await Expect.ErrorAsync(503, "ServerBusy", () => container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x")));
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        using (var page = await SignInAsync(server))
        {
            Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(page, "box", "")).Status);
            await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
            Assert.Equal(HttpStatusCode.Conflict, (await ChooseAsync(page, "box", Other)).Status);
            await content.DeleteAsync("thesis.txt", Other);
            Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(page, "box", Other)).Status);
        }

        await container.GetBlobClient("y").UploadAsync(BinaryData.FromString("y"));
        await server.StopAsync();
        await content.LoseStoreIdAsync(Other);
        var before = await content.FingerprintAsync();
        Assert.NotEqual(0, await server.StartExpectingExitAsync());
        Assert.Contains("has no store.id", server.Output, StringComparison.Ordinal);
        Assert.Contains(Other, server.Output, StringComparison.Ordinal);
        Assert.Equal(before, await content.FingerprintAsync());
    }

    /// <summary>The bucket was deleted before the server could delete the objects in it.</summary>
    [Fact]
    public async Task A_bucket_that_is_gone_does_not_stop_the_deletions_in_the_others()
    {
        Assert.SkipUnless(TestContent.IsS3 && TestDatabase.IsLocal, "This changes the metadata by hand.");
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "box");
        await container.GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await server.StopAsync();
        server.Database.Run("INSERT INTO content_places(bucket, prefix) VALUES('no-such-bucket-here', 'p/')");
        // More than the server keeps in memory.
        server.Database.Run(
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 12000)
            INSERT INTO pending_deletes(chunk_id, place_id, object_key)
              SELECT printf('%032x', i), (SELECT MAX(id) FROM content_places), 'box/gone~' || printf('%032x', i) FROM n
            """);
        await server.StartAgainAsync();
        await container.DeleteBlobAsync("x");
        for (var end = DateTime.UtcNow.AddSeconds(40); (await server.Content.IdsAsync()).Count > 0; await Task.Delay(500))
            Assert.True(DateTime.UtcNow < end, "The object is still there.");
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Stores_inside_each_other_are_refused_and_never_reported_as_unused()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var content = (S3Content)server.Content;
        await (await NewContainerAsync(server, "box")).GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await using var inner = await EmulatorProcess.CreateAsync();
        inner.Settings["S3_PREFIX"] = content.Prefix + "inner";
        Assert.NotEqual(0, await inner.StartExpectingExitAsync());
        Assert.Contains("inside another store", inner.Output, StringComparison.Ordinal);

        // Older servers did not refuse that.
        await content.PutAsync("inner/store.id", Guid.NewGuid().ToString("N"));
        await content.PutAsync("inner/chunks/" + Guid.NewGuid().ToString("N"), "of the other store");
        await content.PutAsync("inner/box/x~" + Guid.NewGuid().ToString("N"), "of the other store");
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
        Assert.Contains("0 missing, 0 with a wrong length, 0 unused with 0 bytes, 0 without metadata", output, StringComparison.Ordinal);

        // The same seen from the inner one, which cannot know what belongs to the outer one.
        await using var second = await EmulatorProcess.StartAsync();
        var outside = second.Settings["S3_PREFIX"] = content.Prefix + "second";
        await second.StopAsync();
        second.Database.Run("DELETE FROM content_places");
        await content.PutAsync("second/store.id", second.Database.Column("SELECT value FROM meta WHERE value LIKE '__%'").Single());
        await second.StartAgainAsync();
        await content.PutAsync("second/x~" + Guid.NewGuid().ToString("N"), "of the outer store");
        (exitCode, output) = await second.VerifyAsync();
        Assert.True(exitCode == 0, output);
        Assert.Contains(outside, output, StringComparison.Ordinal);
        Assert.Contains("0 unused with 0 bytes, 0 without metadata", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// The upgrade writes down that all content is where the settings point to, so it must not happen when it is not.
    /// store-version-3.zip has its content in files, the other one in a bucket that is empty here.
    /// </summary>
    [Theory]
    [InlineData("store-version-3.zip")]
    [InlineData("store-version-3-s3.zip")]
    public async Task An_older_store_is_not_upgraded_when_its_content_is_somewhere_else(string store)
    {
        Assert.SkipUnless(TestDatabase.IsLocal && TestContent.IsS3, "The store was written with SQLite.");
        await using var server = await EmulatorProcess.CreateAsync();
        await ZipFile.ExtractToDirectoryAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", store), server.DataRoot);
        await RefusesAsync("3");
        if (store is "store-version-3.zip")
        {
            // The same after an upgrade with the right settings.
            foreach (var (name, _) in server.Content.Settings)
                server.Settings[name] = "";
            await server.StartAgainAsync();
            await server.StopAsync();
            foreach (var (name, value) in server.Content.Settings)
                server.Settings[name] = value;
            await RefusesAsync("4");
        }

        async Task RefusesAsync(string version)
        {
            Assert.NotEqual(0, await server.StartExpectingExitAsync());
            Assert.Contains("belongs to a store with content", server.Output, StringComparison.Ordinal);
            Assert.Equal([version], server.Database.Column("SELECT value FROM meta WHERE value NOT LIKE '__%'"));
            Assert.Empty(await ((S3Content)server.Content).FingerprintAsync());
        }
    }

    [Fact]
    public async Task Metadata_with_content_in_S3_are_refused_when_the_settings_say_files()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        await (await NewContainerAsync(server, "box")).GetBlobClient("x").UploadAsync(BinaryData.FromString("x"));
        await server.StopAsync();
        foreach (var (name, _) in server.Content.Settings)
            server.Settings[name] = "";
        Assert.NotEqual(0, await server.StartExpectingExitAsync());
        Assert.Contains("CONTENT_STORE is disk", server.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restored_store_has_everything_in_its_own_bucket_with_names()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "box");
        await container.GetBlobClient("dir/whole").UploadAsync(BinaryData.FromString("whole"));
        using (var page = await SignInAsync(server))
            await ChooseAsync(page, "box", Other);
        await container.GetBlobClient("elsewhere").UploadAsync(BinaryData.FromString("elsewhere"));
        await Lake(server, "box").GetDirectoryClient("dir/empty").CreateAsync();
        Assert.Equal(["box/dir/empty/~", "box/elsewhere~"], await FoldersAsync(server, Other));
        await container.GetAppendBlobClient("log").CreateAsync();
        await container.GetAppendBlobClient("log").AppendBlockAsync(Text("1"));
        await container.GetAppendBlobClient("log").AppendBlockAsync(Text("2"));
        await container.GetBlockBlobClient("staged").StageBlockAsync(Convert.ToBase64String("1"u8), Text("s"));
        var share = new ShareClient(server.ConnectionString, "team");
        await share.CreateAsync();
        await share.GetDirectoryClient("a").CreateAsync();
        await share.GetDirectoryClient("a").GetSubdirectoryClient("b").CreateAsync();
        var file = share.GetDirectoryClient("a/b").GetFileClient("f");
        await file.CreateAsync(4);
        await file.UploadAsync(Text("file"));

        var backup = Path.Combine(server.Root, "backup");
        var (exitCode, output) = await server.RunCommandAsync("backup", backup);
        Assert.True(exitCode == 0, output);
        await using var restored = await EmulatorProcess.CreateAsync();
        (exitCode, output) = await restored.RunCommandAsync("restore", backup);
        Assert.True(exitCode == 0, output);
        Assert.Empty(await ((S3Content)restored.Content).KeysAsync(Other));
        Assert.Equal(Sorted("_shares/team/a/b/f~parts/", "box/dir/empty/~", "box/dir/whole~", "box/elsewhere~", "box/log~parts/", "box/log~parts/", "box/staged~parts/"),
            await FoldersAsync(restored));
        await restored.StartAgainAsync();
        var copy = new BlobServiceClient(restored.ConnectionString, StorageFixture.BlobOptions()).GetBlobContainerClient("box");
        Assert.Equal("elsewhere", (await copy.GetBlobClient("elsewhere").DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal("12", (await copy.GetBlobClient("log").DownloadContentAsync()).Value.Content.ToString());
    }

    [Fact]
    public async Task Nothing_is_lost_when_the_server_is_killed_while_buckets_change()
    {
        Assert.SkipUnless(TestContent.IsS3, NeedsS3);
        const int writers = 6;
        await using var server = await EmulatorProcess.StartAsync();
        var container = await NewContainerAsync(server, "box");
        var expected = new ConcurrentDictionary<string, (int Sure, int Maybe)>(StringComparer.Ordinal);
        var done = 0L;
        using var page = await SignInAsync(server);
        using var stopping = new CancellationTokenSource();
        var changing = Task.Run(() => KeepChangingAsync(page, "box", stopping.Token));
        var writing = Enumerable.Range(0, writers).Select(writer => Task.Run(async () =>
        {
            for (var step = 1; !stopping.IsCancellationRequested; step++)
            {
                // Every third one is never replaced, so that both buckets keep content from before the last change.
                var name = step % 3 == 0 ? $"{writer}/kept {step}" : $"{writer}/{step % 3}";
                var sure = expected.GetValueOrDefault(name).Sure;
                expected[name] = (sure, step);
                try
                {
                    await container.GetBlobClient(name).UploadAsync(BinaryData.FromString($"{step}"), overwrite: true, stopping.Token);
                }
                catch (Exception ex) when (ex is RequestFailedException or OperationCanceledException or AggregateException)
                {
                    return;
                }

                expected[name] = (step, step);
                Interlocked.Increment(ref done);
            }
        })).ToList();
        await server.KillDuringWorkAsync(() => Interlocked.Read(ref done), 150);
        await stopping.CancelAsync();
        await Task.WhenAll([.. writing, changing]);
        Assert.True(done >= 150, $"Only {done} blobs were written, too few to prove anything.");
        await server.StartAgainAsync();
        foreach (var (name, (sure, maybe)) in expected.Where(item => item.Value.Sure > 0))
        {
            var text = (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString();
            Assert.True(text == $"{sure}" || text == $"{maybe}", $"{name} has {text} instead of {sure} or {maybe}.");
        }

        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, writers);
        Assert.NotEmpty(await ((S3Content)server.Content).KeysAsync(Other));
        Assert.NotEmpty(await ((S3Content)server.Content).KeysAsync(Default));
        var (exitCode, output) = await server.VerifyAsync();
        Assert.True(exitCode == 0, output);
    }

    /// <summary>Goes back and forth between the two buckets until the server is gone.</summary>
    private static async Task KeepChangingAsync(HttpClient page, string container, CancellationToken stopping)
    {
        for (var round = 0; !stopping.IsCancellationRequested; round++)
        {
            try
            {
                await ChooseAsync(page, container, round % 2 == 0 ? Other : "");
            }
            catch (HttpRequestException)
            {
                return;
            }
        }
    }

    private static string[] Sorted(params string[] keys) => [.. keys.Order(StringComparer.Ordinal)];

    /// <summary>The keys without the ids at their ends.</summary>
    private static async Task<string[]> FoldersAsync(EmulatorProcess server, string bucket = Default) =>
        Sorted([.. (await ((S3Content)server.Content).KeysAsync(bucket)).Select(key => key[..^32])]);

    private static DataLakeFileSystemClient Lake(EmulatorProcess server, string container) =>
        new DataLakeServiceClient(new Uri($"http://127.0.0.1:{server.BlobPort}/{TestAccount.Name}"),
            new Azure.Storage.StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key)).GetFileSystemClient(container);

    private static MemoryStream Text(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));

    private static async Task<BlobContainerClient> NewContainerAsync(EmulatorProcess server, string name)
    {
        var options = StorageFixture.BlobOptions();
        options.Retry.MaxRetries = 0;
        return (await new BlobServiceClient(server.ConnectionString, options).CreateBlobContainerAsync(name)).Value;
    }

    private static HttpClient NewPage(EmulatorProcess server)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.UiPort}") };
        http.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        return http;
    }

    private static async Task<HttpClient> SignInAsync(EmulatorProcess server)
    {
        var page = NewPage(server);
        using var response = await page.PostAsJsonAsync("/api/session", new { key = TestAccount.Key });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return page;
    }

    private static async Task<(HttpStatusCode Status, string Text)> ChooseAsync(HttpClient page, string? container, string bucket)
    {
        using var response = await page.PostAsJsonAsync("/api/buckets", new { container, bucket });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The default, all buckets, and what containers chose.</summary>
    private static async Task<string> DescribeAsync(HttpClient page)
    {
        var answer = await page.GetFromJsonAsync<JsonElement>("/api/buckets");
        var chosen = answer.GetProperty("chosen").EnumerateObject().Select(item => $"{item.Name}={item.Value.GetString()}");
        return $"{answer.GetProperty("default").GetString()} [{string.Join(", ", answer.GetProperty("known").EnumerateArray().Select(item => item.GetString()))}] [{string.Join(", ", chosen)}]";
    }
}
