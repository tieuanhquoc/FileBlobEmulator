using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using FileBlobEmulator.Storage.Metadata;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// The metadata database of one server under test. By default that is a SQLite file. Set TEST_METADATA to postgres,
/// sqlserver or mysql and TEST_METADATA_CONNECTION to a connection string that may create databases to run the same
/// tests there. Every server gets a new database, which is dropped afterwards. The connection must not be encrypted,
/// because <see cref="FaultProxy"/> has to recognize the statements.
/// </summary>
public sealed class TestDatabase
{
    private const string Sqlite = "sqlite";
    private const string Postgres = "postgres";
    private const string SqlServer = "sqlserver";
    private const string MySql = "mysql";
    private static readonly string AdminConnection = Environment.GetEnvironmentVariable("TEST_METADATA_CONNECTION") ?? "";

    private readonly string _name;
    private readonly string _connectionString;

    private TestDatabase(string name, string connectionString)
    {
        _name = name;
        _connectionString = connectionString;
    }

    public static string Kind { get; } = Environment.GetEnvironmentVariable("TEST_METADATA") is { Length: > 0 } kind ? kind : Sqlite;

    /// <summary>The database is a file in the data directory.</summary>
    public static bool IsLocal => Kind is Sqlite;

    public static async Task<TestDatabase> CreateAsync(string dataRoot)
    {
        if (IsLocal)
        {
            var path = Path.Combine(dataRoot, "metadata.db");
            return new TestDatabase(path, $"Data Source={path};Pooling=False");
        }

        var name = "fbe_test_" + Guid.NewGuid().ToString("N");
        await CreateEmptyAsync(name);
        return new TestDatabase(name, "").Direct();
    }

    /// <summary>Settings that make a server use this database.</summary>
    public IEnumerable<(string Name, string Value)> Settings =>
        IsLocal ? [] : [("METADATA_STORE", Kind), ("METADATA_CONNECTION", _connectionString)];

    /// <summary>A network connection to the database that can be broken.</summary>
    public static FaultProxy CreateProxy()
    {
        var (host, port) = Kind switch
        {
            Postgres => new NpgsqlConnectionStringBuilder(AdminConnection) is var settings ? (settings.Host!, settings.Port) : default,
            SqlServer => new SqlConnectionStringBuilder(AdminConnection).DataSource.Split(',') is [var name, var number]
                ? (name, int.Parse(number, CultureInfo.InvariantCulture))
                : throw new InvalidOperationException("TEST_METADATA_CONNECTION has to name the port, like 127.0.0.1,1433."),
            MySql => new MySqlConnectionStringBuilder(AdminConnection) is var settings ? (settings.Server, (int)settings.Port) : default,
            _ => throw Unknown()
        };
        return new FaultProxy(host, port);
    }

    /// <summary>The same database, reached through a proxy.</summary>
    public TestDatabase Through(FaultProxy proxy) => new(_name, Kind switch
    {
        Postgres => new NpgsqlConnectionStringBuilder(_connectionString) { Host = "127.0.0.1", Port = proxy.Port }.ToString(),
        SqlServer => new SqlConnectionStringBuilder(_connectionString) { DataSource = $"127.0.0.1,{proxy.Port}" }.ToString(),
        MySql => new MySqlConnectionStringBuilder(_connectionString) { Server = "127.0.0.1", Port = (uint)proxy.Port }.ToString(),
        _ => throw Unknown()
    });

    /// <summary>The same database without the proxy.</summary>
    public TestDatabase Direct() => new(_name, Kind switch
    {
        Postgres => new NpgsqlConnectionStringBuilder(AdminConnection) { Database = _name, Pooling = false }.ToString(),
        SqlServer => new SqlConnectionStringBuilder(AdminConnection) { InitialCatalog = _name, Pooling = false }.ToString(),
        MySql => new MySqlConnectionStringBuilder(AdminConnection) { Database = _name, Pooling = false }.ToString(),
        _ => throw Unknown()
    });

    /// <summary>The way the server itself talks to this database.</summary>
    public SqlDialect CreateDialect() => Kind switch
    {
        Postgres => new PostgresDialect(_connectionString),
        SqlServer => new SqlServerDialect(_connectionString),
        MySql => new MySqlDialect(_connectionString),
        _ => throw Unknown()
    };

    public DbConnection Open()
    {
        var connection = Connect(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Runs a statement that the server itself never would.</summary>
    public void Run([ConstantExpected] string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Constants of the tests.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.ExecuteNonQuery();
    }

    /// <summary>The first column of all rows.</summary>
    public HashSet<string> Column([ConstantExpected] string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Constants of the tests.
        command.CommandText = sql;
#pragma warning restore CA2100
        using var reader = command.ExecuteReader();
        var values = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            values.Add(reader.GetString(0));
        return values;
    }

    /// <summary>Takes away what the schema versions 4 and 5 have added. For a store without content.</summary>
    public void GoBackToVersion3()
    {
        // The name of the column that holds the names is quoted differently everywhere. No other value has one character.
        Run("UPDATE meta SET value = '3' WHERE value NOT LIKE '__%'");
        Run("DROP TABLE permissions");
        Run("DROP TABLE access_keys");
        Run("DROP TABLE users");
        Run("DROP TABLE stores");
        Run("DROP TABLE content_places");
        if (Kind is Postgres or Sqlite)
            Run("DROP INDEX chunks_by_place");
        else
            Run("DROP INDEX chunks_by_place ON chunks");
        Run("ALTER TABLE chunks DROP COLUMN place_id");
        Run("ALTER TABLE chunks DROP COLUMN object_key");
        Run("ALTER TABLE pending_deletes DROP COLUMN place_id");
        Run("ALTER TABLE pending_deletes DROP COLUMN object_key");
        Run("ALTER TABLE containers DROP COLUMN place_id");
    }

    /// <summary>A name the way the server stores it in a key column.</summary>
    public static object Key(string name) => IsLocal ? name : Encoding.UTF8.GetBytes(name);

    /// <summary>Loses everything, like a database that was created anew.</summary>
    public async Task EraseAsync()
    {
        if (IsLocal)
        {
            File.Delete(_name);
            return;
        }

        await DropAsync();
        await CreateEmptyAsync(_name);
    }

    public async Task DropAsync()
    {
        switch (Kind)
        {
            case Sqlite:
                break;
            case Postgres:
                await RunAsAdminAsync($"DROP DATABASE {_name} WITH (FORCE)");
                break;
            case SqlServer:
                await RunAsAdminAsync($"ALTER DATABASE {_name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE");
                await RunAsAdminAsync($"DROP DATABASE {_name}");
                break;
            default:
                await RunAsAdminAsync($"DROP DATABASE {_name}");
                break;
        }
    }

    private static async Task CreateEmptyAsync(string name)
    {
        await RunAsAdminAsync($"CREATE DATABASE {name}");
        // The server refuses a database without it, because that setting is up to the administrator.
        if (Kind is SqlServer)
            await RunAsAdminAsync($"ALTER DATABASE {name} SET ALLOW_SNAPSHOT_ISOLATION ON");
    }

    private static DbConnection Connect(string connectionString) => Kind switch
    {
        Sqlite => new SqliteConnection(connectionString),
        Postgres => new NpgsqlConnection(connectionString),
        SqlServer => new SqlConnection(connectionString),
        MySql => new MySqlConnection(connectionString),
        _ => throw Unknown()
    };

    private static async Task RunAsAdminAsync(string sql)
    {
        await using var connection = Connect(AdminConnection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The names are generated by this class.
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private static InvalidOperationException Unknown() => new($"TEST_METADATA '{Kind}' is not known.");
}
