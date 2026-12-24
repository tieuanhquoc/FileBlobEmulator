using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace FileBlobEmulator.Storage;

/// <summary>Thin query helper over one SQLite connection. Parameters are positional: ?1, ?2 and so on.</summary>
public class Db(SqliteConnection connection) : IDisposable
{
    // Statements are compiled once per connection. The SQL is always a constant, so the cache stays small.
    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);

    public int Execute([ConstantExpected] string sql, params ReadOnlySpan<object?> args) => Prepare(sql, args).ExecuteNonQuery();

    public long Insert([ConstantExpected] string sql, params ReadOnlySpan<object?> args)
    {
        Execute(sql, args);
        return Scalar<long>("SELECT last_insert_rowid()");
    }

    public T? Scalar<T>([ConstantExpected] string sql, params ReadOnlySpan<object?> args)
    {
        var value = Prepare(sql, args).ExecuteScalar();
        return value is null or DBNull ? default : (T)value;
    }

    public T? First<T>([ConstantExpected] string sql, Func<SqliteDataReader, T> map, params ReadOnlySpan<object?> args)
        where T : class
    {
        using var reader = Prepare(sql, args).ExecuteReader();
        return reader.Read() ? map(reader) : null;
    }

    public List<T> Query<T>([ConstantExpected] string sql, Func<SqliteDataReader, T> map, params ReadOnlySpan<object?> args)
    {
        using var reader = Prepare(sql, args).ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(map(reader));
        return rows;
    }

    /// <summary>Reads rows until <paramref name="visit"/> returns false.</summary>
    public void Scan([ConstantExpected] string sql, Func<SqliteDataReader, bool> visit, params ReadOnlySpan<object?> args)
    {
        using var reader = Prepare(sql, args).ExecuteReader();
        while (reader.Read() && visit(reader))
        {
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Every caller passes a constant, enforced by ConstantExpected and rule CA1857.")]
    private SqliteCommand Prepare(string sql, ReadOnlySpan<object?> args)
    {
        if (!_commands.TryGetValue(sql, out var command))
        {
            command = connection.CreateCommand();
            command.CommandText = sql;
            _commands[sql] = command;
        }

        command.Parameters.Clear();
        for (var index = 0; index < args.Length; index++)
            command.Parameters.AddWithValue($"?{index + 1}", args[index] ?? DBNull.Value);
        return command;
    }

    public void Dispose()
    {
        foreach (var command in _commands.Values)
            command.Dispose();
        connection.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A write inside the current transaction.</summary>
public sealed class WriteDb(SqliteConnection connection) : Db(connection)
{
    private readonly HashSet<string> _released = new(StringComparer.Ordinal);

    /// <summary>Makes a chunk that is already on disk known to the database.</summary>
    public void RegisterChunk(NewChunk chunk)
    {
        if (chunk.Id is not null)
            Execute("INSERT INTO chunks(id, length) VALUES(?1, ?2)", chunk.Id, chunk.Length);
    }

    /// <summary>
    /// Drops chunks that nothing refers to any more. Call it after removing references, in the same transaction.
    /// Foreign keys make SQLite itself refuse to drop a chunk that is still in use.
    /// </summary>
    public void ReleaseChunks(IEnumerable<string> candidates)
    {
        foreach (var id in candidates.Distinct(StringComparer.Ordinal))
        {
            var removed = Execute(
                """
                DELETE FROM chunks WHERE id = ?1
                  AND NOT EXISTS (SELECT 1 FROM extents WHERE chunk_id = ?1)
                  AND NOT EXISTS (SELECT 1 FROM blocks WHERE chunk_id = ?1)
                """, id);
            if (removed > 0)
                _released.Add(id);
        }
    }

    internal List<string> TakeReleased()
    {
        var released = _released.ToList();
        _released.Clear();
        return released;
    }

    internal void RestoreReleased(List<string> released) => _released.UnionWith(released);
}
