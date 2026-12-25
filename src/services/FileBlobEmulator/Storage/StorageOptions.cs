using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage;

public enum MetadataKind
{
    Sqlite,
    Postgres,
    SqlServer,
    MySql
}

/// <summary>Where the server keeps its data.</summary>
/// <param name="DataRoot">Directory for everything that is kept in files.</param>
/// <param name="Metadata">The kind of database.</param>
/// <param name="MetadataConnection">Connection string of a database server. It is a secret and must not be logged.</param>
/// <param name="S3">Where the content is in S3, null when it is in <paramref name="DataRoot"/>.</param>
public sealed record StorageOptions(string DataRoot, MetadataKind Metadata, string? MetadataConnection, S3Options? S3)
{
    /// <summary>False when neither content nor metadata is in files, so that the server needs no disk of its own.</summary>
    internal bool UsesDataDirectory => S3 is null || Metadata == MetadataKind.Sqlite;

    internal SqlDialect CreateDialect(DataDirectory? directory) => Metadata switch
    {
        MetadataKind.Sqlite => new SqliteDialect(directory!.DatabasePath),
        MetadataKind.Postgres => new PostgresDialect(MetadataConnection!),
        MetadataKind.SqlServer => new SqlServerDialect(MetadataConnection!),
        MetadataKind.MySql => new MySqlDialect(MetadataConnection!),
        _ => throw new InvalidOperationException($"Unknown metadata store {Metadata}.")
    };

    internal IContentStore CreateContentStore(DataDirectory? directory, ILoggerFactory loggers) => S3 is null
        ? new DiskContentStore(directory!, loggers.CreateLogger<DiskContentStore>())
        : new S3ContentStore(S3, loggers.CreateLogger<S3ContentStore>());

    // The generated text would contain the password of the database.
    public override string ToString() =>
        $"metadata in {Metadata}, content in {(S3 is null ? "files" : $"S3 bucket {S3.Bucket}/{S3.Prefix}")}{(UsesDataDirectory ? $", data directory {DataRoot}" : "")}";
}
