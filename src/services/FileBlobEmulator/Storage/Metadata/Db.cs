using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// Thin query helper over one connection. Statements use the common form described at <see cref="SqlDialect"/>.
/// </summary>
public class Db(DbConnection connection, SqlDialect dialect) : IDisposable
{
    // Commands are kept so that a database that compiles statements does it once per connection. The SQL is always a
    // constant, so the cache stays small.
    private readonly Dictionary<string, DbCommand> _commands = new(StringComparer.Ordinal);

    protected DbConnection Connection => connection;
    protected SqlDialect Dialect => dialect;

    /// <summary>How names are stored in key columns.</summary>
    public KeyCodec Names => dialect.Names;

    public KeyCodec EntityKeys => dialect.EntityKeys;

    /// <summary>False once the connection to a database server is lost.</summary>
    internal bool IsUsable => connection.State == ConnectionState.Open;

    /// <summary>
    /// The connection failed, as opposed to the database refusing a statement. Drivers are not strict about the
    /// exceptions they document, Npgsql 11 for example lets a SocketException through and still calls itself open.
    /// </summary>
    internal bool IsConnectionFailure(Exception ex) => dialect.IsRemote && (!IsUsable || ex is SocketException or IOException);

    /// <summary>The value of a name in a key column.</summary>
    public object Key(string name) => dialect.Names.Key(name);

    public T? Scalar<T>([ConstantExpected] string sql, params ReadOnlySpan<object?> args)
    {
        using var reader = Open(sql, args);
        if (!reader.Read() || reader.IsDBNull(0))
            return default;
        // Databases return different integer types for the same expression, for example COUNT.
        return reader.GetValue(0) switch
        {
            T value => value,
            var other => (T)Convert.ChangeType(other, typeof(T), CultureInfo.InvariantCulture)
        };
    }

    public T? First<T>([ConstantExpected] string sql, Func<DbDataReader, T> map, params ReadOnlySpan<object?> args)
        where T : class
    {
        using var reader = Open(sql, args);
        return reader.Read() ? map(reader) : null;
    }

    public List<T> Query<T>([ConstantExpected] string sql, Func<DbDataReader, T> map, params ReadOnlySpan<object?> args)
    {
        using var reader = Open(sql, args);
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(map(reader));
        return rows;
    }

    /// <summary>Goes through the rows one at a time, for tables that may not fit in memory.</summary>
    internal void ForEach([ConstantExpected] string sql, Action<DbDataReader> read)
    {
        using var reader = Open(sql, []);
        while (reader.Read())
            read(reader);
    }

    internal void BeginRead() => dialect.BeginRead(connection);
    internal void EndRead() => Run(dialect.Commit);
    internal void Rollback() => Run(dialect.Rollback);

    protected virtual DbDataReader Open(string sql, ReadOnlySpan<object?> args) => Prepare(sql, args).ExecuteReader();

    protected int Run(string sql, params ReadOnlySpan<object?> args) => Prepare(sql, args).ExecuteNonQuery();

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Every caller passes a constant, enforced by ConstantExpected and rule CA1857.")]
    private DbCommand Prepare(string sql, ReadOnlySpan<object?> args)
    {
        if (!_commands.TryGetValue(sql, out var command))
        {
            command = connection.CreateCommand();
            command.CommandText = dialect.Translate(sql);
            command.CommandTimeout = SqlDialect.CommandTimeout;
            _commands[sql] = command;
        }

        command.Parameters.Clear();
        for (var index = 0; index < args.Length; index++)
            command.Parameters.Add(dialect.Parameter(index + 1, args[index]));
        return command;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            foreach (var command in _commands.Values)
                command.Dispose();
            connection.Dispose();
        }
        catch (Exception) when (dialect.IsRemote)
        {
            // Often this is called because the connection is broken, from threads that must not end. The database ends
            // the session itself when the other side is gone.
        }
    }
}
