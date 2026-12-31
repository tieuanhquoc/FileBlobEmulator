using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using FileBlobEmulator.Storage.Backup;
using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>What PostgreSQL, SQL Server and MySQL have in common. They differ in types and in a few statements.</summary>
public abstract class RemoteDialect : SqlDialect
{
    /// <summary>
    /// Ends a session whose server vanished in the middle of a transaction, so that its lock on the writer row does
    /// not block the next one. The writer commits something at least every <see cref="MetadataWriter.IdleInterval"/>.
    /// </summary>
    protected const int AbandonedSessionSeconds = 30;

    public override bool IsRemote => true;
    public override KeyCodec Names { get; } = KeyCodec.Bytes(Schema.NameBytes);
    public override KeyCodec EntityKeys { get; } = KeyCodec.Bytes(Schema.EntityKeyBytes);

    /// <summary>Counts the tables in the schema that unqualified names refer to.</summary>
    protected abstract string CountTables { get; }

    /// <summary>
    /// Makes room for the name of a store in front of the name of a deleted container, which was up to 80 bytes of 100
    /// before schema version 5. Null when the type has no limit. Can run a second time.
    /// </summary>
    protected virtual string? WiderContainerName => null;

    protected abstract DbConnection Create();

    /// <summary>Applies the settings of a session.</summary>
    protected abstract void Configure(DbConnection connection, bool forWriting);

    /// <summary>Throws when a setting of the database server could lose committed changes.</summary>
    protected abstract void CheckSettings(DbConnection connection);

    public override DbConnection Connect(bool forWriting)
    {
        var connection = Create();
        try
        {
            connection.Open();
            Configure(connection, forWriting);
            return connection;
        }
        catch (Exception ex) when (ex is not StoreException)
        {
            connection.Dispose();
            // Drivers report a certificate that is not trusted, or a refused port, only in the innermost exception.
            var cause = ex.GetBaseException().Message;
            throw new StorageUnavailableException(
                $"Cannot connect to {Description}: {ex.Message}{(ex.Message.Contains(cause, StringComparison.Ordinal) ? "" : $" Cause: {cause}")}", ex);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public override DatabaseState Inspect()
    {
        using var connection = Connect(forWriting: false);
        try
        {
            CheckSettings(connection);
            return Number(Ask(connection, CountTables)) == 0 ? new DatabaseState(0, null, false) : ReadState(connection);
        }
        catch (Exception ex) when (ex is not StoreException && (ex is not DbException || connection.State != ConnectionState.Open))
        {
            throw new StorageUnavailableException($"The connection to {Description} broke: {ex.Message}", ex);
        }
    }

    private DatabaseState ReadState(DbConnection connection)
    {
        try
        {
            var version = Number(Ask(connection, """SELECT value FROM meta WHERE "key" = 'schema_version'"""));
            return version == 0
                ? new DatabaseState(0, null, false)
                : new DatabaseState(version, Ask(connection, """SELECT value FROM meta WHERE "key" = 'store_id'""") as string,
                    Number(Ask(connection, "SELECT COUNT(*) FROM chunks")) > 0);
        }
        catch (DbException ex) when (connection.State == ConnectionState.Open)
        {
            throw new StoreException(
                $"{Description} cannot be read as the metadata of a store: {ex.Message.TrimEnd('.')}. Either it already contains tables of another program, then use an empty database, or another server is upgrading it right now. Nothing was changed.", ex);
        }
    }

    public override void PrepareSchema(long version, S3Options? content)
    {
        if (version == Schema.Version)
            return;
        // Database servers are supported since version 2.
        if (version is not 0 and (< 2 or > Schema.Version))
            throw Unsupported(version);
        using var connection = Connect(forWriting: true);
        if (BeginWrite is { } begin)
            Run(connection, begin);
        string[] statements =
        [
            .. version < 2 ? Schema.RemoteStatements : [],
            .. version < 3 ? Schema.ToVersion3 : [],
            .. version < Schema.FirstWithPlaces ? Schema.ToVersion4 : [],
            .. Schema.ToVersion5,
            .. WiderContainerName is { } wider ? (string[])[wider] : []
        ];
        try
        {
            foreach (var statement in statements)
                CreateObject(connection, WithTypes(statement));
            CheckTables(connection);
        }
        catch (DbException ex) when (connection.State == ConnectionState.Open)
        {
            throw new StoreException(
                $"{Description} cannot be prepared for this version: {ex.Message.TrimEnd('.')}. Either another program has a table of the same name there, or the user may not change tables. The data of the store is unchanged, and the version that used it before can still open it.", ex);
        }

        if (version == 0)
        {
            Run(connection, "DELETE FROM writer");
            Run(connection, "INSERT INTO writer VALUES(1, 0, '', 0)");
        }
        else if (version < Schema.FirstWithPlaces && content is not null)
        {
            SavePlace(connection, content);
        }

        SaveVersion(connection);
        Run(connection, Commit);
    }

    /// <summary>
    /// Fails when a table has other columns than this version needs. MySQL skips a table that exists already, which can
    /// belong to another program, because names such as users are common.
    /// </summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "StoreTables has only constants.")]
    private static void CheckTables(DbConnection connection)
    {
        foreach (var table in StoreTables.All)
        {
            using var command = connection.CreateCommand();
            command.CommandText = table.Select;
            // Without the rows.
            using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        }
    }

    protected virtual void CreateObject(DbConnection connection, string statement) => Run(connection, statement, NoTimeout);

    protected static long Number(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    protected StoreException UnsafeSetting(string setting, string remedy) => new(
        $"{Description} runs with {setting}. It could lose changes that were already confirmed. Nothing was changed. {remedy}");
}
