using System.Data;
using System.Data.Common;
using Npgsql;

namespace FileBlobEmulator.Storage.Metadata;

public sealed class PostgresDialect : RemoteDialect
{
    private readonly NpgsqlConnectionStringBuilder _settings;

    public PostgresDialect(string connectionString)
    {
        _settings = new NpgsqlConnectionStringBuilder(connectionString)
        {
            // The server keeps its own connections open for as long as it runs.
            Pooling = false,
            ApplicationName = "FileBlobEmulator",
            TcpKeepAlive = true
        };
        if (!_settings.ContainsKey("Max Auto Prepare") || _settings.MaxAutoPrepare == 0)
        {
            _settings.MaxAutoPrepare = 100;
            _settings.AutoPrepareMinUsages = 2;
        }
    }

    public override string Description => $"PostgreSQL database '{_settings.Database}' on {_settings.Host}:{_settings.Port}";

    protected override string CountTables => "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = current_schema()";

    protected override IReadOnlyDictionary<string, string> TypeNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["create"] = "CREATE TABLE",
        ["identity"] = "BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY",
        ["int"] = "BIGINT",
        // Without a fixed collation, the order would depend on the locale the database was created with.
        ["id"] = "TEXT COLLATE \"C\"",
        ["text"] = "TEXT",
        ["name"] = "BYTEA",
        ["short"] = "BYTEA",
        ["entity"] = "BYTEA",
        ["full"] = "BYTEA",
        ["nonclustered"] = ""
    };

    // The driver sends BEGIN together with the first query, so it costs no round trip.
    public override void BeginRead(DbConnection connection) => connection.BeginTransaction(IsolationLevel.RepeatableRead);

    protected override string Rewrite(string sql) => ParameterPattern().Replace(sql, "$$$1");

    public override DbParameter Parameter(int number, object? value) => new NpgsqlParameter { Value = value ?? DBNull.Value };

    protected override DbConnection Create() => new NpgsqlConnection(_settings.ToString());

    protected override void Configure(DbConnection connection, bool forWriting)
    {
        if (!forWriting)
            return;
        // Every other value waits for the disk at least, and may have been chosen for a replica.
        Run(connection, "SELECT set_config('synchronous_commit', 'on', false) WHERE current_setting('synchronous_commit') = 'off'");
        Run(connection, $"SELECT set_config('idle_in_transaction_session_timeout', '{AbandonedSessionSeconds}s', false)");
        // A stricter default of the database would make it reject transactions that wait for the writer row.
        Run(connection, "SELECT set_config('default_transaction_isolation', 'read committed', false)");
    }

    protected override void CheckSettings(DbConnection connection)
    {
        if (Ask(connection, "SELECT current_setting('fsync')") is not "on")
            throw UnsafeSetting("fsync = off", "Set fsync = on in postgresql.conf.");
    }
}
