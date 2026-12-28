using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;
using FileBlobEmulator.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>
/// The threads that talk to the database must outlive every exception of a driver, also of a type that nobody
/// expected. One that escapes from such a thread ends the whole server.
/// </summary>
public sealed class DriverFaultTests : IAsyncLifetime
{
    private const string NeedsServer = "Only connections over a network are replaced.";

    // More than the threads that read, so each of them is hit.
    private const int Reads = 40;

    private TestDatabase? _database;
    private FaultyDialect _dialect = null!;
    private MetadataDatabase _metadata = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(TestDatabase.IsLocal, NeedsServer);
        _database = await TestDatabase.CreateAsync("");
        _dialect = new FaultyDialect(_database.CreateDialect());
        _dialect.PrepareSchema(_dialect.Inspect().Version, null);
        _metadata = new MetadataDatabase(_dialect, new StoreClock(), NullLogger.Instance, () => { });
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is null)
            return;
        await _metadata.DisposeAsync();
        await _database.DropAsync();
    }

    [Fact]
    public async Task A_commit_that_fails_is_refused_and_the_next_one_works()
    {
        // Both the commit and the first attempts to find out about it.
        _dialect.FailNext(commits: 1, connects: 2);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => WriteAsync("first"));
        await WriteAsync("second");
        Assert.Equal(["second"], await NamesAsync());
    }

    [Fact]
    public async Task A_change_that_cannot_be_undone_alone_takes_the_transaction_with_it()
    {
        _dialect.FailNext(undos: 1);
        await Assert.ThrowsAsync<StorageUnavailableException>(() => _metadata.WriteAsync(db =>
        {
            db.Execute("""INSERT INTO meta("key", value) VALUES('half', '')""");
            db.Scalar<long>("SELECT COUNT(*) FROM meta");
            throw new InvalidDataException("This change is refused.");
        }));
        await WriteAsync("second");
        Assert.Equal(["second"], await NamesAsync());
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("begin")]
    [InlineData("end")]
    public async Task Reading_goes_on_after_failures(string at)
    {
        await WriteAsync("x");
        switch (at)
        {
            case "connect":
                _dialect.FailNext(connects: Reads);
                break;
            case "begin":
                _dialect.FailNext(readTransactions: Reads);
                break;
            default:
                _dialect.FailNext(commits: Reads);
                break;
        }

        var answers = await Task.WhenAll(Enumerable.Range(0, Reads).Select(async _ =>
        {
            try
            {
                return (await NamesAsync()).Single();
            }
            catch (UndocumentedException)
            {
                return "failed";
            }
        }));
        // The answer is complete before the transaction ends.
        Assert.All(answers, answer => Assert.Equal(at == "end" ? "x" : "failed", answer));
        _dialect.FailNext();
        foreach (var names in await Task.WhenAll(Enumerable.Range(0, Reads).Select(_ => NamesAsync())))
            Assert.Equal(["x"], names);
    }

    private Task WriteAsync(string name) => _metadata.WriteAsync(db => db.Execute("""INSERT INTO meta("key", value) VALUES(?1, 'test')""", name));

    private Task<List<string>> NamesAsync() =>
        _metadata.ReadAsync(db => db.Query("""SELECT "key" FROM meta WHERE value IN ('test', '') ORDER BY "key" """, row => row.GetString(0)));
}

public sealed class BrokenConnectionTests
{
    [Fact]
    public void Closing_a_broken_connection_does_not_throw()
    {
        // Nothing connects here, the dialect only says that the database is a server.
        using var connection = new BrokenConnection();
        var db = new Db(connection, new PostgresDialect("Host=127.0.0.1"));
        db.Dispose();
        Assert.True(connection.WasClosed);
    }

    private sealed class BrokenConnection : DbConnection
    {
        public bool WasClosed { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";
        public override string Database => "";
        public override string DataSource => "";
        public override string ServerVersion => "";
        public override ConnectionState State => ConnectionState.Broken;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => throw new NotSupportedException();
        public override void Open() => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (WasClosed)
                return;
            WasClosed = true;
            throw new UndocumentedException();
        }
    }
}
