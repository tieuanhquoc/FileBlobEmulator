using System.Collections.Concurrent;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>
/// What can go wrong when the metadata is on a database server: the network breaks at the worst moment, and a second
/// server uses the same database.
/// </summary>
public sealed class RemoteMetadataTests
{
    private const string NeedsServer = "SQLite is not reached over a network.";

    /// <summary>
    /// When a commit is not answered, the server has to find out what happened. A reply of 201 means that the blob is
    /// there, 503 means that nothing was changed, and content is neither lost nor left behind.
    /// </summary>
    [Theory]
    [InlineData(CommitFault.CutBefore, 503)]
    [InlineData(CommitFault.CutAfter, 201)]
    [InlineData(CommitFault.Delay, 201)]
    public async Task The_reply_is_true_when_the_connection_breaks_at_the_commit(CommitFault fault, int expectedStatus)
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var proxy = TestDatabase.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        var statuses = new List<int>();
        var stored = new List<string>();
        for (var index = 0; index < 5; index++)
        {
            var name = $"blob-{index}";
            var before = proxy.Faults;
            proxy.BreakNextCommit(fault);
            var status = await UploadAsync(container, name);
            // The fault may have hit a sign of life of the server instead, then this upload says nothing.
            if (proxy.Faults > before)
                statuses.Add(status);
            if (status == 201)
                stored.Add(name);
            // A sign of life may still take the fault that was not used up.
            proxy.BreakNextCommit(CommitFault.None);
        }

        Assert.Contains(expectedStatus, statuses);
        Assert.All(statuses, status => Assert.True(status == 201 || status == expectedStatus, $"Unexpected status {status}."));
        Assert.Equal(stored, await NamesAsync(container));
        foreach (var name in stored)
            Assert.Equal(name, (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString());
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    /// <summary>The database stays away for longer than the server looks for an answer.</summary>
    [Fact]
    public async Task Content_is_kept_when_the_outcome_of_a_commit_stays_unknown()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var proxy = TestDatabase.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        var status = 0;
        // Tried again when a sign of life of the server took the fault.
        for (var attempt = 0; attempt < 5 && status != 500; attempt++)
        {
            proxy.IsDown = false;
            var before = proxy.Faults;
            proxy.BreakNextCommit(CommitFault.CutAfter);
            var upload = UploadAsync(container, "x");
            while (proxy.Faults == before)
            {
                server.EnsureRunning();
                await Task.Delay(1);
            }

            proxy.IsDown = true;
            status = await upload;
        }

        Assert.Equal(500, status);
        // Connections for reading were still open.
        proxy.CutAll();
        await Expect.ErrorAsync(503, "ServerBusy", () => container.GetBlobClient("x").DownloadContentAsync());
        proxy.IsDown = false;
        // The database did commit, so the blob is there and its content with it.
        Assert.Equal("x", (await container.GetBlobClient("x").DownloadContentAsync()).Value.Content.ToString());
        Assert.Equal(201, await UploadAsync(container, "y"));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task Every_reply_is_true_while_the_connection_breaks_all_the_time()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var proxy = TestDatabase.CreateProxy();
        await using var server = await StartThroughAsync(proxy);
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        var statuses = new ConcurrentDictionary<string, int>();
        using var stopping = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
        {
            for (var index = 0; !stopping.IsCancellationRequested; index++)
                statuses[$"{writer}-{index}"] = await UploadAsync(container, $"{writer}-{index}");
        })).ToList();
        await proxy.BreakDuringWorkAsync(server, TimeSpan.FromSeconds(20), () => statuses.Values.Count(status => status is 201) > 100 && statuses.Values.Count(status => status is 503) > 5);
        await stopping.CancelAsync();
        await Task.WhenAll(writers);
        var names = (await NamesAsync(container)).ToHashSet();
        var acknowledged = statuses.Where(pair => pair.Value == 201).Select(pair => pair.Key).ToList();
        var refused = statuses.Where(pair => pair.Value == 503).Select(pair => pair.Key).ToList();
        Assert.True(acknowledged.Count > 100, $"Only {acknowledged.Count} writes succeeded, too few to prove anything.");
        Assert.True(refused.Count > 5, $"Only {refused.Count} writes failed, too few to prove anything.");
        Assert.DoesNotContain(acknowledged, name => !names.Contains(name));
        Assert.DoesNotContain(refused, names.Contains);
        await Parallel.ForEachAsync(names, async (name, cancellation) =>
            Assert.Equal(name, (await container.GetBlobClient(name).DownloadContentAsync(cancellation)).Value.Content.ToString()));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    /// <summary>
    /// Changes that arrive together share a transaction, and the database reports an error for the transaction, not for
    /// a change.
    /// </summary>
    [Fact]
    public async Task A_change_that_the_database_rejects_does_not_harm_the_others()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var server = await EmulatorProcess.StartAsync();
        var container = (await Client(server).CreateBlobContainerAsync("box")).Value;
        // No request can make the server send something the database refuses, so the database gets an extra rule.
        server.Database.Run("ALTER TABLE blobs ADD CONSTRAINT refuse CHECK (metadata NOT LIKE '%refuse%')");
        var statuses = new ConcurrentDictionary<int, int>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 200), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (index, _) =>
            statuses[index] = await UploadAsync(container, $"blob-{index:D3}", index % 20 == 0 ? "refuse" : "accept"));
        Assert.All(statuses, pair => Assert.Equal(pair.Key % 20 == 0 ? 500 : 201, pair.Value));
        Assert.Equal(Enumerable.Range(0, 200).Where(index => index % 20 != 0).Select(index => $"blob-{index:D3}"), await NamesAsync(container));
        await server.StopAsync();
        await StoreCheck.IsConsistentAsync(server);
    }

    [Fact]
    public async Task A_second_server_on_the_same_database_is_refused()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var first = await EmulatorProcess.StartAsync();
        var container = (await Client(first).CreateBlobContainerAsync("box")).Value;
        await using var second = await EmulatorProcess.CreateAsync();
        second.Database = first.Database;
        Assert.Equal(1, await second.StartExpectingExitAsync());
        Assert.Contains("in use by another server", second.Output, StringComparison.Ordinal);
        Assert.Equal(201, await UploadAsync(container, "x"));
    }

    /// <summary>Otherwise the older server, which goes on working, could not start again on what it finds.</summary>
    [Fact]
    public async Task A_newer_server_does_not_upgrade_a_store_that_is_in_use()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var first = await EmulatorProcess.StartAsync();
        // The version is the only value of one character. The name of the other column is quoted differently everywhere.
        first.Database.Run("UPDATE meta SET value = '2' WHERE value NOT LIKE '__%'");
        await using var second = await EmulatorProcess.CreateAsync();
        second.Database = first.Database;
        Assert.Equal(1, await second.StartExpectingExitAsync());
        Assert.Contains("in use by another server", second.Output, StringComparison.Ordinal);
        Assert.Equal(["2"], first.Database.Column("SELECT value FROM meta WHERE value NOT LIKE '__%'"));
    }

    /// <summary>Names such as users are common, and MySQL would go on with a table that is there already.</summary>
    [Fact]
    public async Task A_table_of_another_program_stops_an_upgrade()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var server = await EmulatorProcess.StartAsync();
        await Client(server).CreateBlobContainerAsync("box");
        await server.StopAsync();
        server.Database.GoBackToVersion3();
        server.Database.Run("CREATE TABLE users(id INT NOT NULL PRIMARY KEY)");
        Assert.Equal(1, await server.StartExpectingExitAsync());
        Assert.Contains("another program has a table of the same name", server.Output, StringComparison.Ordinal);
        Assert.Equal(["3"], server.Database.Column("SELECT value FROM meta WHERE value NOT LIKE '__%'"));
        // What the attempt has left behind does not get in the way.
        server.Database.Run("DROP TABLE users");
        await server.StartAgainAsync();
        Assert.Equal(["box"], Client(server).GetBlobContainers().Select(container => container.Name));
    }

    /// <summary>
    /// An upgrade of a big store takes longer than a second server watches for signs of life. On MySQL each step is
    /// committed on its own, so a second server that took over would work on tables that are half upgraded.
    /// </summary>
    [Fact]
    public async Task Nobody_takes_over_a_store_during_a_long_upgrade()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var first = await EmulatorProcess.StartAsync();
        await Client(first).CreateBlobContainerAsync("box");
        await first.StopAsync();
        first.Database.GoBackToVersion3();
        await using var second = await EmulatorProcess.CreateAsync();
        second.Database = first.Database;

        await using var connection = first.Database.Open();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Keeps the upgrade waiting before the step that changes this table. No other table is connected to it.
        command.CommandText = "INSERT INTO pending_deletes(chunk_id) VALUES('x')";
        await command.ExecuteNonQueryAsync();
        var upgrading = first.StartAgainAsync();
        for (var end = DateTime.UtcNow.AddSeconds(20); !first.Output.Contains("Upgrading the metadata", StringComparison.Ordinal); await Task.Delay(50))
            Assert.True(DateTime.UtcNow < end, first.Output);
        await Task.Delay(1000);
        var refused = second.StartExpectingExitAsync();
        await Task.Delay(TimeSpan.FromSeconds(12));
        Assert.False(upgrading.IsCompleted, "The upgrade did not wait, so this proves nothing.");
        await transaction.RollbackAsync();

        Assert.Equal(1, await refused);
        Assert.True(second.Output.Contains("in use by another server", StringComparison.Ordinal) ||
            second.Output.Contains("was upgraded by another server", StringComparison.Ordinal), second.Output);
        await upgrading;
        Assert.Equal(["box"], Client(first).GetBlobContainers().Select(container => container.Name));
        var blob = Client(first).GetBlobContainerClient("box").GetBlobClient("after");
        await blob.UploadAsync(BinaryData.FromString("after"));
        Assert.Equal("after", (await blob.DownloadContentAsync()).Value.Content.ToString());
    }

    /// <summary>
    /// A server that was cut off, or frozen with its virtual machine, comes back after another one took over. What it
    /// had already sent arrives only then.
    /// </summary>
    [Fact]
    public async Task A_server_that_was_replaced_stops_and_changes_nothing()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        await using var proxy = TestDatabase.CreateProxy();
        await using var first = await StartThroughAsync(proxy);
        var container = (await Client(first).CreateBlobContainerAsync("box")).Value;
        proxy.Freeze();
        var late = UploadAsync(container, "late");
        await using var second = await EmulatorProcess.StartOnAsync(first.Database.Direct());
        proxy.Thaw();
        // Either it was refused, or the server had already closed its port.
        Assert.NotEqual(201, await late);
        Assert.Equal(1, await first.WaitForExitAsync());
        Assert.Contains("Another server has taken over", first.Output, StringComparison.Ordinal);
        var sameContainer = Client(second).GetBlobContainerClient("box");
        Assert.Empty(await NamesAsync(sameContainer));
        Assert.Equal(201, await UploadAsync(sameContainer, "new"));
        await second.StopAsync();
        await StoreCheck.IsConsistentAsync(second);
    }

    private static async Task<EmulatorProcess> StartThroughAsync(FaultProxy proxy)
    {
        var server = await EmulatorProcess.CreateAsync();
        server.Database = server.Database.Through(proxy);
        await server.StartAgainAsync();
        return server;
    }

    private static BlobServiceClient Client(EmulatorProcess server)
    {
        var options = ClientDefaults.Apply(new BlobClientOptions());
        // Finding out about a commit takes up to a minute.
        options.Retry.NetworkTimeout = TimeSpan.FromMinutes(3);
        return new BlobServiceClient(server.ConnectionString, options);
    }

    /// <summary>Returns the status, 0 when there was no reply at all.</summary>
    private static async Task<int> UploadAsync(BlobContainerClient container, string name, string note = "")
    {
        var options = new BlobUploadOptions { Metadata = new Dictionary<string, string> { ["note"] = note } };
        try
        {
            return (await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name), options)).GetRawResponse().Status;
        }
        catch (RequestFailedException ex)
        {
            return ex.Status;
        }
    }

    private static async Task<List<string>> NamesAsync(BlobContainerClient container) =>
        (await container.GetBlobsAsync(new GetBlobsOptions()).ToListAsync()).ConvertAll(blob => blob.Name);
}
