using System.Data.Common;
using System.Globalization;
using FileBlobEmulator.Storage.Content;
using Microsoft.Data.Sqlite;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>A local SQLite file. The lock on the data directory keeps a second server away.</summary>
public sealed class SqliteDialect(string path) : SqlDialect
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    public override bool IsRemote => false;
    public override string Description => $"'{path}'";
    public override KeyCodec Names => KeyCodec.Text;
    public override KeyCodec EntityKeys => KeyCodec.Text;
    public override string BeginWrite => "BEGIN IMMEDIATE";

    protected override IReadOnlyDictionary<string, string> TypeNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["create"] = "CREATE TABLE",
        ["identity"] = "INTEGER PRIMARY KEY AUTOINCREMENT",
        ["int"] = "INTEGER",
        ["id"] = "TEXT",
        ["text"] = "TEXT",
        ["name"] = "TEXT",
        ["short"] = "TEXT"
    };

    public override DbConnection Connect(bool forWriting)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            // FULL flushes the log on every commit. fullfsync matters on macOS only, where a plain fsync does not reach
            // the disk itself.
            Run(connection,
                "PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL; PRAGMA fullfsync = ON; PRAGMA checkpoint_fullfsync = ON; PRAGMA busy_timeout = 10000;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public override DatabaseState Inspect()
    {
        if (!File.Exists(path))
            return new DatabaseState(0, null, false);
        using var connection = Connect(forWriting: false);
        if (Ask(connection, "SELECT 1 FROM sqlite_master WHERE name = 'meta'") is null)
            return new DatabaseState(0, null, false);
        var version = Convert.ToInt64(Ask(connection, "SELECT value FROM meta WHERE key = 'schema_version'"), CultureInfo.InvariantCulture);
        return new DatabaseState(version, Ask(connection, "SELECT value FROM meta WHERE key = 'store_id'") as string,
            Ask(connection, "SELECT 1 FROM chunks LIMIT 1") is not null);
    }

    public override void PrepareSchema(long version, S3Options? content)
    {
        if (version > Schema.Version)
            throw Unsupported(version);
        using var connection = Connect(forWriting: true);
        // WAL keeps readers unblocked while a write is in progress. It cannot be changed inside a transaction.
        Run(connection, "PRAGMA journal_mode = WAL");
        if (version == Schema.Version)
            return;
        Run(connection, "BEGIN IMMEDIATE");
        // Before the first version was recorded, an interrupted start could leave the tables behind without any data.
        if (version == 0 && Ask(connection, "SELECT 1 FROM sqlite_master WHERE name = 'entities'") is not null)
            version = 1;
        string[] statements =
        [
            .. version < 1 ? SqliteSchema.Version1 : [],
            .. version < 2 ? SqliteSchema.ToVersion2 : [],
            .. version < 3 ? Schema.ToVersion3 : [],
            .. version < Schema.FirstWithPlaces ? Schema.ToVersion4 : [],
            .. Schema.ToVersion5
        ];
        foreach (var statement in statements)
            Run(connection, WithTypes(statement));
        if (version is > 0 and < Schema.FirstWithPlaces && content is not null)
            SavePlace(connection, content);
        SaveVersion(connection);
        Run(connection, "COMMIT");
    }

    // SQLite understands the common form as it is.
    protected override string Rewrite(string sql) => sql;

    public override DbParameter Parameter(int number, object? value) =>
        new SqliteParameter("?" + number.ToString(CultureInfo.InvariantCulture), value ?? DBNull.Value);
}
