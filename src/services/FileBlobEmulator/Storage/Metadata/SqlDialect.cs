using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>What the database holds before the server changes anything.</summary>
/// <param name="Version">Schema version, 0 for a database without tables of this server.</param>
/// <param name="StoreId">Identity shared with the content store, null when the first start did not get that far.</param>
/// <param name="HasChunks">The metadata refers to content.</param>
public sealed record DatabaseState(long Version, string? StoreId, bool HasChunks);

/// <summary>
/// Everything in which the databases differ. The statements of the server are written once, in a common form:
/// parameters are ?1, ?2 and so on, quoted identifiers use double quotes, and LIMIT comes last after an ORDER BY.
/// </summary>
public abstract partial class SqlDialect
{
    private readonly ConcurrentDictionary<string, string> _translated = new(StringComparer.Ordinal);

    /// <summary>
    /// The database is another process, possibly on another machine. Every statement then costs a round trip, the
    /// connection can break at any time, and a second server could use the same database.
    /// </summary>
    public abstract bool IsRemote { get; }

    /// <summary>Where the metadata is, for messages. Never contains credentials.</summary>
    public abstract string Description { get; }

    /// <summary>Names of blobs and everything else that is not an entity key.</summary>
    public abstract KeyCodec Names { get; }

    public abstract KeyCodec EntityKeys { get; }

    /// <summary>Opens a connection. Commits on it return only after the change is on stable storage.</summary>
    public abstract DbConnection Connect(bool forWriting);

    /// <summary>Looks at the database without changing it.</summary>
    public abstract DatabaseState Inspect();

    /// <summary>Creates the tables, or brings them from an older version to <see cref="Schema.Version"/>.</summary>
    /// <param name="version">What <see cref="Inspect"/> found.</param>
    /// <param name="content">Where the content is when that is S3. The caller has checked that it is there.</param>
    public abstract void PrepareSchema(long version, S3Options? content);

    /// <summary>Starts a transaction in which all queries see the same state of the database.</summary>
    public virtual void BeginRead(DbConnection connection) => Run(connection, "BEGIN");

    /// <summary>Null when the first statement on a connection for writing starts the transaction.</summary>
    public virtual string? BeginWrite => "BEGIN";
    public virtual string Commit => "COMMIT";
    public virtual string Rollback => "ROLLBACK";
    public virtual string Savepoint => "SAVEPOINT item";
    public virtual string RollbackToSavepoint => "ROLLBACK TO SAVEPOINT item";

    /// <summary>Null when savepoints of the same name simply replace each other.</summary>
    public virtual string? ReleaseSavepoint => "RELEASE SAVEPOINT item";

    /// <summary>Seconds. Deleting a container with very many blobs is one statement.</summary>
    public const int CommandTimeout = 120;

    /// <summary>
    /// For the steps of an upgrade, which can touch every row. One that is stopped would only start over at the next
    /// start, and never end.
    /// </summary>
    protected const int NoTimeout = 0;

    /// <summary>Turns a statement from the common form into the one this database understands.</summary>
    public string Translate(string sql) => _translated.GetOrAdd(sql, Rewrite);

    protected virtual string Rewrite(string sql) => ParameterPattern().Replace(sql, "@p$1");

    /// <summary>
    /// Extends an INSERT so that it returns the id the database assigned. Results without columns may come before it.
    /// </summary>
    public virtual string ReturningId(string insert) => insert + " RETURNING id";

    public abstract DbParameter Parameter(int number, object? value);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Callers pass constants of this program, never values from a request.")]
    protected static void Run(DbConnection connection, string sql, int timeout = CommandTimeout, params ReadOnlySpan<DbParameter> parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The part of <see cref="Schema.ToVersion4"/> that needs the settings: all content from before is where they point
    /// to. Like the other steps it can run a second time, when MySQL kept the first half of an interrupted upgrade.
    /// </summary>
    protected void SavePlace(DbConnection connection, S3Options content)
    {
        Run(connection, "DELETE FROM content_places", NoTimeout);
        Run(connection, Translate("INSERT INTO content_places(bucket, prefix) VALUES(?1, ?2)"), NoTimeout,
            Parameter(1, content.Bucket), Parameter(2, content.Prefix));
        Run(connection, "UPDATE chunks SET place_id = (SELECT MIN(id) FROM content_places)", NoTimeout);
        Run(connection, "UPDATE pending_deletes SET place_id = (SELECT MIN(id) FROM content_places)", NoTimeout);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Callers pass constants of this program, never values from a request.")]
    protected static object? Ask(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = CommandTimeout;
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    /// <summary>SQL for the words in braces in <see cref="Schema"/>.</summary>
    protected abstract IReadOnlyDictionary<string, string> TypeNames { get; }

    protected string WithTypes(string statement) =>
        TypeNames.Aggregate(statement, (sql, type) => sql.Replace("{" + type.Key + "}", type.Value, StringComparison.Ordinal));

    /// <summary>The last statement of a migration. Without it, the next start runs the migration again.</summary>
    /// <remarks>
    /// One statement, because MySQL commits each one of a migration on its own. A store that lost its version between two
    /// of them would look empty, and no server would open it again.
    /// </remarks>
    protected static void SaveVersion(DbConnection connection)
    {
        var version = Schema.Version.ToString(CultureInfo.InvariantCulture);
        Run(connection, Ask(connection, """SELECT value FROM meta WHERE "key" = 'schema_version'""") is null
            ? $"INSERT INTO meta VALUES('schema_version', '{version}')"
            : $"""UPDATE meta SET value = '{version}' WHERE "key" = 'schema_version'""");
    }

    protected static StoreException Unsupported(long version) =>
        new($"The metadata uses schema version {version}, this server supports up to {Schema.Version}. Nothing was changed.");

    [GeneratedRegex(@"\?(\d+)")]
    protected static partial Regex ParameterPattern();
}
