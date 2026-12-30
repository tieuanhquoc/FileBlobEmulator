using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Share;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using FileBlobEmulator.Table;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>
/// The command restore. It fills an empty store of any kind. Content comes first, then all tables in one transaction,
/// so a restore that is interrupted leaves an empty store behind and never a part of one.
/// </summary>
internal sealed class StoreRestore(StorageEngine storage, BackupDirectory directory, BackupSnapshot snapshot, ILogger logger)
{
    private const int ParallelCopies = 8;

    private readonly ConcurrentDictionary<string, NewChunk> _chunks = new(StringComparer.Ordinal);

    /// <summary>Returns true when the restored store has the content of every blob.</summary>
    /// <param name="options">The store to fill.</param>
    /// <param name="mainName">What the settings call the main store.</param>
    /// <param name="source">Directory with backups.</param>
    /// <param name="name">Name of one of them, or null for the newest.</param>
    /// <param name="loggers">For what is shown while it runs.</param>
    public static async Task<bool> RunAsync(StorageOptions options, string mainName, string source, string? name, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger<StoreRestore>();
        var directory = new BackupDirectory(source);
        var snapshot = directory.Open(name);
        CheckFits(snapshot);
        await snapshot.CheckTablesAsync();
        // The server would refuse to start with what was restored.
        Accounts.RequireOwnName(mainName, [.. snapshot.Texts("stores", "name"), .. snapshot.Texts("access_keys", "name")]);

        var storage = await StorageEngine.OpenAsync(options, loggers, () => { });
        await using (storage.ConfigureAwait(false))
            await new StoreRestore(storage, directory, snapshot, logger).RunAsync();
        return await StoreVerification.RunAsync(options, loggers);
    }

    /// <summary>What this version does not know would be left out silently.</summary>
    private static void CheckFits(BackupSnapshot snapshot)
    {
        var manifest = snapshot.Manifest;
        var isKnown = manifest.Schema <= Schema.Version && manifest.Tables.TrueForAll(saved => saved.Name is StoreTables.Chunks ||
            (Array.Find(StoreTables.All, table => table.Name.Equals(saved.Name, StringComparison.Ordinal)) is { } known &&
             saved.Columns.TrueForAll(name => Array.Exists(known.Columns, column => column.Name.Equals(name, StringComparison.Ordinal)))));
        if (!isKnown)
            throw new BackupException($"The backup '{snapshot.Name}' was made by a newer version of this server (schema {manifest.Schema}). Restore it with that version. Nothing was changed.");
    }

    private async Task RunAsync()
    {
        if (await storage.Database.ReadAsync(db => Array.Find(StoreTables.All, table => table.HasRows(db))) is { } used)
            throw new BackupException($"The store is not empty, there are rows in {used.Name}. A backup can only be restored into an empty store. Nothing was changed.");
        logger.LogInformation("Restoring {Name}, made {Time:u}", snapshot.Name, snapshot.Manifest.Created);
        try
        {
            await CopyContentAsync(snapshot.Chunks());
            // ETags are made from these times and must not repeat.
            storage.ContinueAfter(snapshot.Manifest.LastTick);
            await storage.Database.WriteAsync(InsertTables);
        }
        catch (Exception ex) when (ex is not CommitUnknownException)
        {
            foreach (var chunk in _chunks.Values)
                await storage.Chunks.DiscardAsync(chunk);
            throw;
        }

        logger.LogInformation("Restored {Rows} rows and {Count} pieces of content", snapshot.Manifest.Tables.Sum(table => table.Rows), _chunks.Count);
    }

    private Task CopyContentAsync(List<BackupChunk> chunks)
    {
        // Files do not show what they belong to.
        var owners = storage.Places is null ? [] : ChunkOwners.Read(snapshot);
        return Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = ParallelCopies }, async (chunk, token) =>
        {
            // The store had lost it. Blobs that use it stay visible, and reading them fails as before.
            _chunks[chunk.Id] = chunk.Sha256 is null
                ? new NewChunk(storage.Chunks.NewLostAddress(), chunk.Length, [], null)
                : await CopyAsync(chunk, owners.GetValueOrDefault(chunk.Id, ChunkOwners.Nobody), token);
        });
    }

    private async Task<NewChunk> CopyAsync(BackupChunk chunk, ContentOwner owner, CancellationToken cancellationToken)
    {
        if (!directory.HasContent(chunk.Id, chunk.Length))
            throw Damaged(chunk.Id);
        using var hash = SHA256.Create();
        var source = directory.OpenContent(chunk.Id);
        await using (source.ConfigureAwait(false))
        {
            var hashed = new CryptoStream(source, hash, CryptoStreamMode.Read);
            await using (hashed.ConfigureAwait(false))
            {
                var stored = await storage.Chunks.WriteAsync(owner, hashed, chunk.Length, withCrc64: false, cancellationToken);
                if (stored.Length == chunk.Length && Convert.ToHexString(hash.Hash!).Equals(chunk.Sha256, StringComparison.Ordinal))
                    return stored;
                await storage.Chunks.DiscardAsync(stored);
                throw Damaged(chunk.Id);
            }
        }
    }

    private static BackupException Damaged(string id) =>
        new($"The content {id} is missing or damaged in the backup. Nothing was restored. The command check-backup lists everything that is damaged.");

    /// <summary>Can run twice, so it starts from the beginning each time.</summary>
    private bool InsertTables(WriteDb db)
    {
        foreach (var chunk in _chunks.Values)
            db.RegisterChunk(chunk);
        var ids = new Dictionary<(string Table, long Id), long>();
        foreach (var table in StoreTables.All)
        {
            if (snapshot.Manifest.Find(table.Name) is not { } saved)
                continue;
            // Columns are found by name, an older backup may lack some.
            var positions = Array.ConvertAll(table.Columns, column => saved.Columns.IndexOf(column.Name));
            var arguments = new List<object?>();
            foreach (var row in snapshot.Rows(table.Name))
            {
                arguments.Clear();
                long? id = null;
                for (var index = 0; index < positions.Length; index++)
                {
                    var column = table.Columns[index];
                    var value = positions[index] < 0 ? default : row[positions[index]];
                    if (column.Kind == ColumnKind.Id)
                        id = value.GetInt64();
                    else
                        AddArguments(db, arguments, column, value, ids);
                }

                if (id is { } old)
                    ids[(table.Name, old)] = table.AddWithId(db, arguments);
                else
                    table.Add(db, arguments);
            }
        }

        return true;
    }

    private void AddArguments(Db db, List<object?> arguments, StoreColumn column, JsonElement value, Dictionary<(string Table, long Id), long> ids)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            arguments.Add(null);
            return;
        }

        switch (column.Kind)
        {
            case ColumnKind.Number: arguments.Add(value.GetInt64()); break;
            case ColumnKind.Reference: arguments.Add(ids[(column.Target!, value.GetInt64())]); break;
            case ColumnKind.Chunk: arguments.Add(_chunks[value.GetString()!].Address?.Id); break;
            case ColumnKind.Name: arguments.Add(db.Key(value.GetString()!)); break;
            case ColumnKind.LongName: AddKey(db.Names, value.GetString()!); break;
            case ColumnKind.EntityKey: AddKey(db.EntityKeys, value.GetString()!); break;
            case ColumnKind.TableLabel: arguments.AddRange([db.TableKey(value.GetString()!), value.GetString()]); break;
            case ColumnKind.ItemLabel: arguments.AddRange([db.Key(SharePath.Key(value.GetString()!)), value.GetString()]); break;
            case ColumnKind.Text: arguments.Add(value.GetString()); break;
            default: throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{column.Kind} is not a value of a column."));
        }

        void AddKey(KeyCodec codec, string name) => arguments.AddRange([codec.Key(name), codec.Full(name)]);
    }
}
