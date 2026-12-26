using System.Globalization;
using System.Net;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Blobs;

/// <summary>Legal holds, retention dates and expiry, which need no setting of the server.</summary>
[Collection(StorageCollection.Name)]
public sealed class ProtectionTests(StorageFixture storage)
{
    private const string OnHold = "BlobImmutableDueToLegalHold", ByPolicy = "BlobImmutableDueToPolicy";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_protected_blob_can_not_be_changed_in_any_way(bool hold)
    {
        var container = await storage.NewContainerAsync();
        var code = hold ? OnHold : ByPolicy;
        var block = container.GetBlockBlobClient("block");
        var append = container.GetAppendBlobClient("append");
        var page = container.GetPageBlobClient("page");
        await block.UploadAsync(new MemoryStream([1]));
        await append.CreateAsync();
        await page.CreateAsync(512);
        foreach (var blob in new BlobBaseClient[] { block, append, page })
            await ProtectAsync(blob);
        var other = container.GetBlobClient("other");
        await other.UploadAsync(BinaryData.FromString("other"));
        await block.StageBlockAsync("AAAA", new MemoryStream([2]));

        foreach (var change in new Func<Task>[]
                 {
                     () => block.UploadAsync(new MemoryStream([2])),
                     () => block.CommitBlockListAsync(["AAAA"]),
                     () => block.SyncCopyFromUriAsync(other.Uri),
                     () => block.StartCopyFromUriAsync(other.Uri),
                     () => block.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" }),
                     () => block.SetHttpHeadersAsync(new BlobHttpHeaders { ContentType = "text/plain" }),
                     () => block.DeleteAsync(),
                     () => append.AppendBlockAsync(new MemoryStream([2])),
                     () => append.SealAsync(),
                     () => page.UploadPagesAsync(new MemoryStream(new byte[512]), 0),
                     () => page.ClearPagesAsync(new HttpRange(0, 512)),
                     () => page.ResizeAsync(1024),
                     () => page.UpdateSequenceNumberAsync(SequenceNumberAction.Increment, null)
                 })
        {
            await Expect.ErrorAsync(409, code, change);
        }

        await Expect.ErrorAsync(409, "ContainerProtectedFromDeletion", () => container.DeleteAsync());
        Assert.Equal([1], (await block.DownloadContentAsync()).Value.Content.ToArray());

        // Tags and tier do not change what is protected.
        await block.SetTagsAsync(new Dictionary<string, string> { ["k"] = "v" });
        await block.SetAccessTierAsync(AccessTier.Cool);
        foreach (var blob in new BlobBaseClient[] { block, append, page })
        {
            if (hold)
                await blob.SetLegalHoldAsync(false);
            else
                await blob.DeleteImmutabilityPolicyAsync();
        }

        await block.DeleteAsync();
        await container.DeleteAsync();

        async Task ProtectAsync(BlobBaseClient blob)
        {
            if (hold)
                await blob.SetLegalHoldAsync(true);
            else
                await blob.SetImmutabilityPolicyAsync(Until(TimeSpan.FromDays(1), BlobImmutabilityPolicyMode.Unlocked));
        }
    }

    [Fact]
    public async Task A_blob_can_be_created_with_a_hold_and_a_retention_date()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        var policy = Until(TimeSpan.FromDays(2), BlobImmutabilityPolicyMode.Unlocked);
        await blob.UploadAsync(BinaryData.FromString("x"), new BlobUploadOptions { LegalHold = true, ImmutabilityPolicy = policy });
        BlobProperties properties = await blob.GetPropertiesAsync();
        Assert.True(properties.HasLegalHold);
        Assert.Equal((policy.ExpiresOn, policy.PolicyMode), (properties.ImmutabilityPolicy.ExpiresOn, properties.ImmutabilityPolicy.PolicyMode));

        var listed = await container.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.All }).SingleAsync();
        Assert.True(listed.Properties.HasLegalHold);
        Assert.Equal(policy.ExpiresOn, listed.Properties.ImmutabilityPolicy.ExpiresOn);

        await blob.SetLegalHoldAsync(false);
        await Expect.ErrorAsync(409, ByPolicy, () => blob.DeleteAsync());
        await blob.DeleteImmutabilityPolicyAsync();
        await blob.DeleteAsync();
    }

    [Fact]
    public async Task A_locked_retention_date_can_only_be_extended()
    {
        var blob = (await storage.NewContainerAsync()).GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("x"));
        var etag = (await blob.GetPropertiesAsync()).Value.ETag;
        await blob.SetImmutabilityPolicyAsync(Until(TimeSpan.FromSeconds(4), BlobImmutabilityPolicyMode.Locked));
        await Expect.ErrorAsync(409, ByPolicy, () => blob.DeleteImmutabilityPolicyAsync());
        await Expect.ErrorAsync(409, ByPolicy, () => blob.SetImmutabilityPolicyAsync(Until(TimeSpan.FromSeconds(2), BlobImmutabilityPolicyMode.Locked)));
        await Expect.ErrorAsync(409, ByPolicy, () => blob.SetImmutabilityPolicyAsync(Until(TimeSpan.FromDays(2), BlobImmutabilityPolicyMode.Unlocked)));
        await blob.SetImmutabilityPolicyAsync(Until(TimeSpan.FromSeconds(6), BlobImmutabilityPolicyMode.Locked));
        Assert.Equal(etag, (await blob.GetPropertiesAsync()).Value.ETag);
        await Expect.ErrorAsync(409, ByPolicy, () => blob.DeleteAsync());
        await Task.Delay(TimeSpan.FromSeconds(7));
        await blob.DeleteAsync();
    }

    [Fact]
    public async Task Protection_is_refused_where_it_would_be_ignored_and_without_permission()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("x"));
        var all = blob.GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        foreach (var (name, value) in new[] { ("x-ms-legal-hold", "true"), ("x-ms-immutability-policy-mode", "Locked"), ("x-ms-expiry-option", "NeverExpire") })
            Assert.Equal((HttpStatusCode.BadRequest, "UnsupportedHeader"), await PutAsync($"{all}&comp=metadata", (name, value)));

        var write = blob.GenerateSasUri(BlobSasPermissions.Write | BlobSasPermissions.Create, DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal((HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch"),
            await PutAsync($"{write}", ("x-ms-blob-type", "BlockBlob"), ("x-ms-legal-hold", "true")));
        Assert.Equal((HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch"), await PutAsync($"{write}&comp=legalhold", ("x-ms-legal-hold", "true")));
        Assert.Equal((HttpStatusCode.Created, null), await PutAsync($"{write}", ("x-ms-blob-type", "BlockBlob")));
        Assert.Equal((HttpStatusCode.OK, null), await PutAsync($"{all}&comp=legalhold", ("x-ms-legal-hold", "true")));
    }

    [Fact]
    public async Task Only_a_time_names_a_snapshot_or_a_version()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("x"));
        var url = container.GenerateSasUri(BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        var address = $"{blob.Uri}{url.Query}";
        const string time = "2026-01-01T00:00:00.0000000Z";
        foreach (var query in new[] { "snapshot=~", "snapshot=", "versionid=~", "snapshot=~v" + time, $"snapshot={time}&versionid={time}" })
        {
            using var response = await storage.Http.GetAsync($"{address}&{query}");
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{query}: {response.StatusCode}");
        }

        // The base blob would be changed instead of what was named.
        foreach (var query in new[] { $"comp=metadata&snapshot={time}", $"comp=metadata&versionid={time}", $"comp=undelete&versionid={time}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync($"{address}&{query}")).Status);
    }

    [Fact]
    public async Task An_expired_blob_is_gone_and_its_name_can_be_used_again()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetBlockBlobClient("blob");
        await blob.UploadAsync(new MemoryStream([1]));
        await blob.CreateSnapshotAsync();
        var url = $"{((BlobBaseClient)blob).GenerateSasUri(BlobSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1))}&comp=expiry";
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(url)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(url, ("x-ms-expiry-option", "RelativeToNow"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(url, ("x-ms-expiry-option", "Absolute"), ("x-ms-expiry-time", "Thu, 01 Jan 2026 00:00:00 GMT"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(url, ("x-ms-expiry-option", "RelativeToCreation"), ("x-ms-expiry-time", "86400000"))).Status);
        Assert.Equal((await blob.GetPropertiesAsync()).Value.CreatedOn.AddDays(1), (await blob.GetPropertiesAsync()).Value.ExpiresOn);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(url, ("x-ms-expiry-option", "NeverExpire"))).Status);
        Assert.Equal(default, (await blob.GetPropertiesAsync()).Value.ExpiresOn);

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(url, ("x-ms-expiry-option", "RelativeToNow"), ("x-ms-expiry-time", "1500"))).Status);
        var snapshot = (await blob.CreateSnapshotAsync()).Value.Snapshot;
        await Task.Delay(2000);
        Assert.False(await blob.ExistsAsync());
        Assert.Empty(await container.GetBlobsAsync().ToListAsync());
        await Expect.ErrorAsync(404, "BlobNotFound", () => blob.SetMetadataAsync(new Dictionary<string, string>()));
        await Expect.ErrorAsync(404, "CannotVerifyCopySource", () => container.GetBlobClient("copy").SyncCopyFromUriAsync(blob.Uri));
        await blob.UploadAsync(new MemoryStream([2]), new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } });
        Assert.Equal([2], (await blob.DownloadContentAsync()).Value.Content.ToArray());
        Assert.Equal(default, (await blob.GetPropertiesAsync()).Value.ExpiresOn);
        Assert.False(await blob.WithSnapshot(snapshot).ExistsAsync());
    }

    /// <summary>The name is freed by removing the expired blob, and its snapshots go with it. One of them is the source here.</summary>
    [Fact]
    public async Task A_snapshot_copied_onto_its_expired_blob_is_not_replaced_by_zeros()
    {
        var container = await storage.NewContainerAsync();
        var blob = container.GetPageBlobClient("blob");
        await blob.CreateAsync(512);
        var content = Expect.RandomBytes(512);
        await blob.UploadPagesAsync(new MemoryStream(content), 0);
        var snapshot = blob.WithSnapshot((await blob.CreateSnapshotAsync()).Value.Snapshot);
        // A signature for one blob would not open its snapshots.
        var signature = container.GenerateSasUri(BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1)).Query[1..];
        var url = $"{blob.Uri}?{signature}";
        Assert.Equal(HttpStatusCode.OK, (await PutAsync($"{url}&comp=expiry", ("x-ms-expiry-option", "RelativeToNow"), ("x-ms-expiry-time", "500"))).Status);
        await Task.Delay(1000);

        var source = ("x-ms-copy-source", $"{snapshot.Uri}&{signature}");
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(url, source)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync($"{url}&comp=incrementalcopy", source)).Status);
        // Nothing was removed by the refused copies, so the content can still be saved under another name.
        var saved = container.GetPageBlobClient("saved");
        await saved.SyncCopyFromUriAsync(new Uri($"{snapshot.Uri}&{signature}"));
        Assert.Equal(content, (await saved.DownloadContentAsync()).Value.Content.ToArray());
    }

    private static BlobImmutabilityPolicy Until(TimeSpan time, BlobImmutabilityPolicyMode mode)
    {
        // The header has no fractions of a second.
        var end = DateTimeOffset.UtcNow + time;
        return new BlobImmutabilityPolicy { ExpiresOn = end.AddTicks(-(end.Ticks % TimeSpan.TicksPerSecond)), PolicyMode = mode };
    }

    private async Task<(HttpStatusCode Status, string? Code)> PutAsync(string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent([]) };
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        using var response = await storage.Http.SendAsync(request);
        return (response.StatusCode, response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.Single() : null);
    }
}

/// <summary>Keeping what is deleted or replaced, which has to be turned on.</summary>
public sealed class RetentionTests
{
    [Fact]
    public async Task Deleted_and_replaced_blobs_can_be_restored()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var service = Client(server);
        await TurnOnSoftDeleteAsync(service, 3);
        Assert.Equal(3, (await service.GetPropertiesAsync()).Value.DeleteRetentionPolicy.Days);
        var container = await service.CreateBlobContainerAsync("soft").AsClient();
        var blob = container.GetBlobClient("blob");
        await blob.UploadAsync(BinaryData.FromString("one"));
        await blob.UploadAsync(BinaryData.FromString("two"), overwrite: true);
        await blob.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" });
        var deleted = await blob.DeleteAsync();
        Assert.Equal("false", deleted.Headers.TryGetValue("x-ms-delete-type-permanent", out var permanent) ? permanent : null);
        Assert.False(await blob.ExistsAsync());
        Assert.Empty(await container.GetBlobsAsync().ToListAsync());

        var kept = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Deleted | BlobStates.Snapshots }).ToListAsync();
        Assert.Equal([true, true], kept.ConvertAll(item => item.Deleted));
        Assert.Single(kept, item => item.Snapshot is null);
        Assert.All(kept, item => Assert.InRange(item.Properties.RemainingRetentionDays!.Value, 2, 3));

        await blob.UndeleteAsync();
        Assert.Equal("two", (await blob.DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal("b", (await blob.GetPropertiesAsync()).Value.Metadata["a"]);
        var restored = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots }).ToListAsync();
        var snapshot = Assert.Single(restored, item => item.Snapshot is not null);
        Assert.Equal("one", (await blob.WithSnapshot(snapshot.Snapshot).DownloadContentAsync()).Value.Content.ToString());

        // Restoring a blob that was not deleted is fine, one that never existed is not.
        await blob.UndeleteAsync();
        await Expect.ErrorAsync(404, "BlobNotFound", () => container.GetBlobClient("never").UndeleteAsync());
    }

    [Fact]
    public async Task A_new_blob_does_not_lose_the_deleted_one_with_its_name()
    {
        await using var server = await EmulatorProcess.StartAsync();
        var service = Client(server);
        await TurnOnSoftDeleteAsync(service, 1);
        var container = await service.CreateBlobContainerAsync("soft").AsClient();
        var blob = container.GetBlobClient("blob");
        foreach (var text in new[] { "one", "two", "three" })
        {
            await blob.UploadAsync(BinaryData.FromString(text));
            if (text is not "three")
                await blob.DeleteAsync();
        }

        await blob.UndeleteAsync();
        Assert.Equal("three", (await blob.DownloadContentAsync()).Value.Content.ToString());
        var snapshots = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots }).Where(item => item.Snapshot is not null).ToListAsync();
        var texts = new List<string>();
        foreach (var snapshot in snapshots)
            texts.Add((await blob.WithSnapshot(snapshot.Snapshot).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(["one", "two"], texts);
    }

    [Fact]
    public async Task Every_change_that_makes_a_version_keeps_the_old_one()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        await server.StartAgainAsync();
        var container = await Client(server).CreateBlobContainerAsync("versions").AsClient();
        var blob = container.GetBlockBlobClient("blob");
        var first = (await blob.UploadAsync(new MemoryStream([1]))).Value.VersionId;
        var second = (await blob.SetMetadataAsync(new Dictionary<string, string> { ["a"] = "b" })).Value.VersionId;
        await blob.StageBlockAsync("AAAA", new MemoryStream([3]));
        var third = (await blob.CommitBlockListAsync(["AAAA"])).Value.VersionId;
        await blob.SetHttpHeadersAsync(new BlobHttpHeaders { ContentType = "text/plain" });
        Assert.Equal(3, new HashSet<string>([first, second, third]).Count);
        Assert.Equal(third, (await blob.GetPropertiesAsync()).Value.VersionId);
        Assert.True((await blob.GetPropertiesAsync()).Value.IsLatestVersion);

        Assert.Equal([1], await ReadAsync(first));
        Assert.Empty((await blob.WithVersion(first).GetPropertiesAsync()).Value.Metadata);
        Assert.Equal([1], await ReadAsync(second));
        Assert.Equal("b", (await blob.WithVersion(second).GetPropertiesAsync()).Value.Metadata["a"]);
        Assert.Equal([3], await ReadAsync(third));
        await Expect.ErrorAsync(403, "OperationNotAllowedOnRootBlob", () => blob.WithVersion(third).DeleteAsync());

        // A signature for one version opens no other.
        var signed = new BlobSasBuilder(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1))
        {
            BlobContainerName = "versions", BlobName = "blob", BlobVersionId = first, Resource = "bv"
        }.ToSasQueryParameters(new StorageSharedKeyCredential(TestAccount.Name, TestAccount.Key));
        using (var http = new HttpClient())
        {
            Assert.Equal([1], await http.GetByteArrayAsync(new Uri($"{blob.Uri}?versionid={first}&{signed}")));
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(new Uri($"{blob.Uri}?versionid={second}&{signed}"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(new Uri($"{blob.Uri}?{signed}"))).StatusCode);
        }

        await blob.DeleteAsync();
        Assert.False(await blob.ExistsAsync());
        Assert.Empty(await container.GetBlobsAsync().ToListAsync());
        var gone = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.DeletedWithVersions }).SingleAsync();
        Assert.True(gone.HasVersionsOnly);
        var versions = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Version }).ToListAsync();
        Assert.Equal([first, second, third], versions.ConvertAll(item => item.VersionId));
        Assert.All(versions, item => Assert.NotEqual(true, item.IsLatestVersion));

        // Copying an old version onto the blob brings it back.
        await blob.SyncCopyFromUriAsync(((BlobBaseClient)blob).WithVersion(first).GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal([1], (await blob.DownloadContentAsync()).Value.Content.ToArray());
        await blob.WithVersion(first).DeleteAsync();
        await Expect.ErrorAsync(404, "BlobNotFound", () => blob.WithVersion(first).DownloadContentAsync());
        Assert.Equal([1], (await blob.DownloadContentAsync()).Value.Content.ToArray());

        async Task<byte[]> ReadAsync(string version) => (await blob.WithVersion(version).DownloadContentAsync()).Value.Content.ToArray();
    }

    [Fact]
    public async Task A_deleted_version_can_be_restored_as_a_version()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        await server.StartAgainAsync();
        var service = Client(server);
        await TurnOnSoftDeleteAsync(service, 1);
        var container = await service.CreateBlobContainerAsync("versions").AsClient();
        var blob = container.GetBlobClient("blob");
        var first = (await blob.UploadAsync(BinaryData.FromString("one"))).Value.VersionId;
        await blob.UploadAsync(BinaryData.FromString("two"), overwrite: true);
        await blob.WithVersion(first).DeleteAsync();
        await Expect.ErrorAsync(404, "BlobNotFound", () => blob.WithVersion(first).DownloadContentAsync());
        var deleted = await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Deleted | BlobStates.Version }).SingleAsync(item => item.Deleted);
        Assert.Equal(first, deleted.VersionId);
        await blob.DeleteAsync();
        await blob.UndeleteAsync();
        // Restoring makes none of the versions the current one.
        Assert.False(await blob.ExistsAsync());
        Assert.Equal("one", (await blob.WithVersion(first).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(2, await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Version }).CountAsync());
    }

    [Fact]
    public async Task A_protected_version_survives_being_replaced_but_not_deleted()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        await server.StartAgainAsync();
        var container = await Client(server).CreateBlobContainerAsync("versions").AsClient();
        var blob = container.GetBlobClient("blob");
        var first = (await blob.UploadAsync(BinaryData.FromString("one"), new BlobUploadOptions { LegalHold = true })).Value.VersionId;
        await blob.UploadAsync(BinaryData.FromString("two"), overwrite: true);
        Assert.False((await blob.GetPropertiesAsync()).Value.HasLegalHold);
        await Expect.ErrorAsync(409, "BlobImmutableDueToLegalHold", () => blob.WithVersion(first).DeleteAsync());
        await blob.DeleteAsync();
        await Expect.ErrorAsync(409, "ContainerProtectedFromDeletion", () => container.DeleteAsync());
        await blob.WithVersion(first).SetLegalHoldAsync(false);
        await container.DeleteAsync();
    }

    [Fact]
    public async Task Turning_versioning_off_loses_no_version()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        await server.StartAgainAsync();
        var container = await Client(server).CreateBlobContainerAsync("versions").AsClient();
        var blob = container.GetBlobClient("blob");
        var first = (await blob.UploadAsync(BinaryData.FromString("one"))).Value.VersionId;
        await server.StopAsync();
        server.Settings["BLOB_VERSIONING"] = "false";
        await server.StartAgainAsync();
        Assert.Null((await blob.UploadAsync(BinaryData.FromString("two"), overwrite: true)).Value.VersionId);
        await blob.UploadAsync(BinaryData.FromString("three"), overwrite: true);
        Assert.Equal("one", (await blob.WithVersion(first).DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(2, await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Version }).CountAsync());
    }

    [Fact]
    public async Task A_deleted_container_can_be_restored_until_its_time_is_over()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["CONTAINER_RETENTION_DAYS"] = "2";
        await server.StartAgainAsync();
        var service = Client(server);
        for (var round = 0; round < 2; round++)
        {
            var container = await service.CreateBlobContainerAsync("box").AsClient();
            await container.UploadBlobAsync($"blob-{round}", BinaryData.FromString("x"));
            await container.DeleteAsync();
        }

        Assert.Empty(await service.GetBlobContainersAsync().ToListAsync());
        await Expect.ErrorAsync(404, "ContainerNotFound", () => service.GetBlobContainerClient("box").GetPropertiesAsync());
        var deleted = await service.GetBlobContainersAsync(states: BlobContainerStates.Deleted).ToListAsync();
        Assert.Equal(["box", "box"], deleted.ConvertAll(item => item.Name));
        Assert.All(deleted, item => Assert.True(item is { IsDeleted: true, Properties.RemainingRetentionDays: 1 or 2 }));
        // The listing can be continued between two deleted containers with the same name.
        var pages = await service.GetBlobContainersAsync(states: BlobContainerStates.Deleted).AsPages(pageSizeHint: 1).ToListAsync();
        Assert.Equal(deleted.ConvertAll(item => item.VersionId), pages.SelectMany(page => page.Values).Select(item => item.VersionId));

        var restored = await service.UndeleteBlobContainerAsync("box", deleted[0].VersionId);
        Assert.Equal("blob-0", (await restored.Value.GetBlobsAsync().SingleAsync()).Name);
        await Expect.ErrorAsync(409, "ContainerAlreadyExists", () => service.UndeleteBlobContainerAsync("box", deleted[1].VersionId));
        await Expect.ErrorAsync(409, "ContainerNotFound", () => service.UndeleteBlobContainerAsync("box-2", deleted[0].VersionId));

        await server.StopAsync();
        server.Database.Run("UPDATE containers SET expires = 1 WHERE expires IS NOT NULL");
        await server.StartAgainAsync();
        await CleanedUpAsync(server);
        Assert.False(await service.GetBlobContainersAsync(states: BlobContainerStates.Deleted).AnyAsync(item => item.IsDeleted == true));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
        Assert.Single(server.Database.Column("SELECT chunk_id FROM extents"));
    }

    [Fact]
    public async Task Blobs_match_a_model_while_versions_are_kept_and_the_process_is_killed()
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings["BLOB_VERSIONING"] = "true";
        await server.StartAgainAsync();
        await TurnOnSoftDeleteAsync(Client(server), 5);
        var container = await Client(server).CreateBlobContainerAsync("model").AsClient();
        // Every version the server confirmed has to stay readable, whatever happens to the blob afterwards.
        var confirmed = new Dictionary<(string Name, string Version), byte[]>();
        const int rounds = 4, workers = 6;
        for (var round = 0; round < rounds; round++)
        {
            var seed = round * 100;
            var changes = Enumerable.Range(0, workers)
                .Select(number => Task.Run(() => ChangeUntilKilledAsync(container, $"blob-{number}", new Random(seed + number), confirmed))).ToList();
            await server.KillDuringWorkAsync(() => confirmed.Count, 30);
            await Task.WhenAll(changes);
            await server.StartAgainAsync();
            foreach (var ((name, version), content) in confirmed)
                Assert.Equal(content, (await container.GetBlobClient(name).WithVersion(version).DownloadContentAsync()).Value.Content.ToArray());
        }

        Assert.True(confirmed.Count > 100, $"{confirmed.Count} versions are too few to prove anything.");
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, TestContent.IsS3 ? rounds * workers : 0);

        await server.StartAgainAsync();
        await DeleteEverythingAsync(container);
        await server.StopAsync();
        server.Database.Run("UPDATE blobs SET expires = 1 WHERE expires IS NOT NULL");
        await server.StartAgainAsync();
        await CleanedUpAsync(server);
        Assert.False(await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.All }).AnyAsync());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server, TestContent.IsS3 ? rounds * workers : 0);
        Assert.Empty(server.Database.Column("SELECT chunk_id FROM extents"));
    }

    private static async Task ChangeUntilKilledAsync(
        BlobContainerClient container, string name, Random random, Dictionary<(string Name, string Version), byte[]> confirmed)
    {
        var blob = container.GetBlobClient(name);
        byte[] current = [];
        try
        {
            while (true)
            {
                switch (random.Next(6))
                {
                    case 0:
                        await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
                        current = [];
                        break;
                    case 1 when current.Length > 0:
                        var metadata = new Dictionary<string, string> { ["n"] = random.Next().ToString(CultureInfo.InvariantCulture) };
                        Keep((await blob.SetMetadataAsync(metadata)).Value.VersionId);
                        break;
                    default:
                        var next = new byte[random.Next(1, 20_000)];
                        random.NextBytes(next);
                        var version = (await blob.UploadAsync(BinaryData.FromBytes(next), overwrite: true)).Value.VersionId;
                        current = next;
                        Keep(version);
                        break;
                }
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 0)
        {
            // The server is gone. An error it reports itself would fail the test.
        }

        void Keep(string version)
        {
            lock (confirmed)
                confirmed.Add((name, version), current);
        }
    }

    /// <summary>A deleted blob becomes a version, so the versions have to be deleted after the blobs.</summary>
    private static async Task DeleteEverythingAsync(BlobContainerClient container)
    {
        foreach (var item in await container.GetBlobsAsync().ToListAsync())
            await container.GetBlobClient(item.Name).DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots);
        foreach (var item in await container.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Version }).ToListAsync())
            await container.GetBlobClient(item.Name).WithVersion(item.VersionId).DeleteAsync();
    }

    [Theory]
    [InlineData("BLOB_VERSIONING", "maybe")]
    [InlineData("CONTAINER_RETENTION_DAYS", "-1")]
    [InlineData("CONTAINER_RETENTION_DAYS", "366")]
    public async Task A_setting_that_makes_no_sense_stops_the_server(string name, string value)
    {
        await using var server = await EmulatorProcess.CreateAsync();
        server.Settings[name] = value;
        Assert.NotEqual(0, await server.StartExpectingExitAsync());
        Assert.Contains(name, server.Output, StringComparison.Ordinal);
    }

    private static BlobServiceClient Client(EmulatorProcess server) => new(server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));

    private static async Task TurnOnSoftDeleteAsync(BlobServiceClient service, int days)
    {
        BlobServiceProperties properties = await service.GetPropertiesAsync();
        properties.DeleteRetentionPolicy = new BlobRetentionPolicy { Enabled = true, Days = days };
        await service.SetPropertiesAsync(properties);
    }

    /// <summary>
    /// Waits for the server to say that it removed what has expired. A listing hides it at once, so an empty one does not
    /// mean that it is gone.
    /// </summary>
    private static async Task CleanedUpAsync(EmulatorProcess server)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (server.Output.Contains("whose time was over", StringComparison.Ordinal))
                return;
            await Task.Delay(100);
        }

        Assert.Fail("The server did not remove what has expired in time.");
    }
}

internal static class ResponseExtensions
{
    public static async Task<BlobContainerClient> AsClient(this Task<Response<BlobContainerClient>> response) => (await response).Value;
}
