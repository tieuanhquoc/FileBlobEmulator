using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace FileBlobEmulator.Storage.Metadata;

public sealed partial class SqlServerDialect : RemoteDialect
{
    // Longest values that are not "max" types. A fixed size keeps one query plan per statement instead of one per length.
    private const int TextSize = 4000;
    private const int BytesSize = 8000;

    private readonly SqlConnectionStringBuilder _settings;

    public SqlServerDialect(string connectionString)
    {
        _settings = new SqlConnectionStringBuilder(connectionString)
        {
            // The server keeps its own connections open for as long as it runs, and has to know when one was lost.
            Pooling = false,
            ConnectRetryCount = 0,
            MultipleActiveResultSets = false,
            ApplicationName = "FileBlobEmulator"
        };
    }

    public override string Description => $"SQL Server database '{_settings.InitialCatalog}' on {_settings.DataSource}";

    // BEGIN TRANSACTION in a batch fails with error 266, so the sessions use implicit transactions.
    public override string? BeginWrite => null;
    // An error may have ended the transaction already. COMMIT has no such condition, it must fail then.
    public override string Rollback => "IF @@TRANCOUNT > 0 ROLLBACK";
    public override string Savepoint => "SAVE TRANSACTION item";
    public override string RollbackToSavepoint => "ROLLBACK TRANSACTION item";
    public override string? ReleaseSavepoint => null;

    protected override string CountTables => "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID()";
    protected override string WiderContainerName => "ALTER TABLE containers ALTER COLUMN name VARBINARY(200) NOT NULL";

    protected override IReadOnlyDictionary<string, string> TypeNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["create"] = "CREATE TABLE",
        ["identity"] = "BIGINT IDENTITY(1, 1) PRIMARY KEY",
        ["int"] = "BIGINT",
        ["id"] = "NVARCHAR(200) COLLATE Latin1_General_100_BIN2",
        ["text"] = "NVARCHAR(MAX)",
        ["name"] = $"VARBINARY({Schema.NameBytes + KeyCodec.HashBytes})",
        ["short"] = "VARBINARY(100)",
        ["entity"] = $"VARBINARY({Schema.EntityKeyBytes + KeyCodec.HashBytes})",
        ["full"] = "VARBINARY(MAX)",
        // The clustered index of blocks would be limited to 900 bytes.
        ["nonclustered"] = "NONCLUSTERED"
    };

    // The first query starts the transaction.
    public override void BeginRead(DbConnection connection)
    {
    }

    public override string ReturningId(string insert) => insert.Replace("VALUES(", "OUTPUT INSERTED.id VALUES(", StringComparison.Ordinal);

    protected override string Rewrite(string sql) => base.Rewrite(LimitPattern().Replace(sql, "OFFSET 0 ROWS FETCH NEXT ?$1 ROWS ONLY"));

    public override DbParameter Parameter(int number, object? value)
    {
        var name = "@p" + number.ToString(CultureInfo.InvariantCulture);
        return value switch
        {
            long => new SqlParameter(name, SqlDbType.BigInt) { Value = value },
            byte[] bytes => new SqlParameter(name, SqlDbType.VarBinary, bytes.Length <= BytesSize ? BytesSize : -1) { Value = value },
            string text => new SqlParameter(name, SqlDbType.NVarChar, text.Length <= TextSize ? TextSize : -1) { Value = value },
            null => new SqlParameter(name, SqlDbType.NVarChar, TextSize) { Value = DBNull.Value },
            _ => throw new InvalidOperationException($"Values of type {value.GetType()} are not stored.")
        };
    }

    protected override DbConnection Create() => new SqlConnection(_settings.ToString());

    protected override void Configure(DbConnection connection, bool forWriting)
    {
        // With XACT_ABORT every error ends the transaction, so nothing can be committed in part. A session whose client
        // vanished needs no timeout of its own, SQL Server ends it when TCP keep-alive fails after about 30 seconds.
        Run(connection, forWriting
            ? "SET XACT_ABORT ON; SET TRANSACTION ISOLATION LEVEL READ COMMITTED; SET IMPLICIT_TRANSACTIONS ON"
            : "SET TRANSACTION ISOLATION LEVEL SNAPSHOT; SET IMPLICIT_TRANSACTIONS ON");
    }

    protected override void CheckSettings(DbConnection connection)
    {
        if (Ask(connection, "SELECT delayed_durability_desc FROM sys.databases WHERE database_id = DB_ID()") is "FORCED")
            throw UnsafeSetting("DELAYED_DURABILITY = FORCED", "Run: ALTER DATABASE CURRENT SET DELAYED_DURABILITY = DISABLED");
        if (Number(Ask(connection, "SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()")) != 1)
            throw new StoreException(
                $"{Description} does not allow snapshot isolation, which reading needs. Nothing was changed. Run: ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
    }

    [GeneratedRegex(@"LIMIT \?(\d+)")]
    private static partial Regex LimitPattern();
}
