using System.Data.Common;
using System.Globalization;
using MySqlConnector;

namespace FileBlobEmulator.Storage.Metadata;

public sealed class MySqlDialect : RemoteDialect
{
    private readonly MySqlConnectionStringBuilder _settings;

    public MySqlDialect(string connectionString)
    {
        _settings = new MySqlConnectionStringBuilder(connectionString)
        {
            // The server keeps its own connections open for as long as it runs.
            Pooling = false,
            // An UPDATE reports the rows it found, even when their values stay the same.
            UseAffectedRows = false,
            ApplicationName = "FileBlobEmulator"
        };
    }

    public override string Description => $"MySQL database '{_settings.Database}' on {_settings.Server}:{_settings.Port}";

    protected override string CountTables => "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()";
    protected override string WiderContainerName => "ALTER TABLE containers MODIFY name VARBINARY(200) NOT NULL";

    protected override IReadOnlyDictionary<string, string> TypeNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Creating a table commits at once, so a start that was interrupted leaves some of them behind.
        ["create"] = "CREATE TABLE IF NOT EXISTS",
        ["identity"] = "BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY",
        ["int"] = "BIGINT",
        ["id"] = "VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin",
        ["text"] = "LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin",
        ["name"] = $"VARBINARY({Schema.NameBytes + KeyCodec.HashBytes})",
        ["short"] = "VARBINARY(100)",
        ["entity"] = $"VARBINARY({Schema.EntityKeyBytes + KeyCodec.HashBytes})",
        ["full"] = "LONGBLOB",
        ["nonclustered"] = ""
    };

    // Sessions for reading run without autocommit, so the first query starts the transaction.
    public override void BeginRead(DbConnection connection)
    {
    }

    public override string ReturningId(string insert) => insert + "; SELECT LAST_INSERT_ID()";

    public override DbParameter Parameter(int number, object? value) =>
        new MySqlParameter("@p" + number.ToString(CultureInfo.InvariantCulture), value ?? DBNull.Value);

    protected override DbConnection Create() => new MySqlConnection(_settings.ToString());

    protected override void Configure(DbConnection connection, bool forWriting)
    {
        // MariaDB differs in the statements and settings this server relies on, and nobody has tested it.
        if (connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
            throw new StoreException($"{Description} is a MariaDB server, which is not supported. Nothing was changed.");
        Run(connection,
            "SET SESSION sql_mode = 'ANSI_QUOTES,STRICT_ALL_TABLES,NO_ENGINE_SUBSTITUTION', SESSION transaction_isolation = 'REPEATABLE-READ', SESSION default_storage_engine = 'InnoDB'");
        Run(connection, forWriting ? $"SET SESSION wait_timeout = {AbandonedSessionSeconds}" : "SET SESSION autocommit = 0");
    }

    protected override void CheckSettings(DbConnection connection)
    {
        if (Number(Ask(connection, "SELECT @@innodb_flush_log_at_trx_commit")) != 1)
            throw UnsafeSetting("innodb_flush_log_at_trx_commit other than 1", "Set innodb_flush_log_at_trx_commit = 1.");
        // After a crash, MySQL decides by the binary log which transactions count.
        if (Number(Ask(connection, "SELECT @@log_bin")) == 1 && Number(Ask(connection, "SELECT @@sync_binlog")) != 1)
            throw UnsafeSetting("sync_binlog other than 1", "Set sync_binlog = 1, or turn the binary log off.");
    }

    protected override void CreateObject(DbConnection connection, string statement)
    {
        try
        {
            base.CreateObject(connection, statement);
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.DuplicateKeyName or MySqlErrorCode.DuplicateFieldName)
        {
            // The index or column is left from a start that was interrupted. Neither has an IF NOT EXISTS.
        }
    }
}
