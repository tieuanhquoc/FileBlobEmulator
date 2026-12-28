using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>
/// The command backup. It can run while a server uses the store, because content never changes: all tables are read as
/// of one moment, and content that is deleted before it was copied only means that the tables have to be read again.
/// </summary>
internal sealed class StoreBackup(StoreReader store, BackupDirectory target, ILogger logger)
{
    // A round copies only what the one before did not have, so each is much shorter than the last.
    private const int MaxRounds = 10;
    private const int ParallelCopies = 8;

    private readonly ConcurrentDictionary<string, string> _hashes = new(StringComparer.Ordinal);
    private long _copied;
    private long _copiedBytes;

    /// <summary>Returns true when the backup has the content of every blob.</summary>
    public static async Task<bool> RunAsync(StorageOptions options, string target, ILoggerFactory loggers)
    {
        var path = Path.GetFullPath(target);
        if (options.UsesDataDirectory && IsInside(path, Path.GetFullPath(options.DataRoot)))
            throw new BackupException($"'{path}' is inside the data directory. A backup there would be lost together with the data.");
        using var directory = options.UsesDataDirectory ? DataDirectory.View(options.DataRoot) : null;
        var content = options.CreateContentStore(directory, loggers);
        await using (content.ConfigureAwait(false))
        {
            var logger = loggers.CreateLogger<StoreBackup>();
            var store = new StoreReader(options.CreateDialect(directory), content, logger);
            var id = await store.CheckAsync();
            var backups = new BackupDirectory(path);
            using var held = backups.OpenForWriting();
            return await new StoreBackup(store, backups, logger).RunAsync(id);
        }
    }

    private async Task<bool> RunAsync(string storeId)
    {
        if (target.Names().Count > 0)
        {
            var last = target.Open(null);
            if (!last.Manifest.StoreId.Equals(storeId, StringComparison.Ordinal))
                throw new BackupException($"'{target.Root}' has backups of another store. Use a directory of its own for this one.");
            await last.CheckTablesAsync();
            foreach (var chunk in last.Chunks().Where(chunk => chunk.Sha256 is not null))
                _hashes[chunk.Id] = chunk.Sha256!;
        }

        var name = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var partial = target.Begin(name);
        for (var round = 1; round <= MaxRounds; round++)
        {
            var created = DateTimeOffset.UtcNow;
            var metadata = store.ReadAddresses(db => ReadTables(db, partial));
            var absent = await CopyContentAsync(metadata.Chunks);
            // The server drops content from the metadata before it deletes it. What is still there now is really gone.
            var known = absent.Count == 0 ? [] : store.Read(db => db.Query("SELECT id FROM chunks", row => row.GetString(0))).ToHashSet(StringComparer.Ordinal);
            var lost = absent.Where(known.Contains).ToList();
            if (lost.Count == absent.Count)
            {
                metadata.Tables.Add(WriteChunks(partial, metadata.Chunks, lost));
                target.Finish(partial, new BackupManifest(BackupManifest.CurrentFormat, Schema.Version, storeId, created, metadata.LastTick, metadata.Tables));
                Report(name, metadata, lost);
                return lost.Count == 0;
            }

            logger.LogInformation("{Count} pieces of content were deleted meanwhile, reading the metadata again", absent.Count - lost.Count);
            foreach (var table in metadata.Tables)
                BackupDirectory.RemoveTable(partial, table.Name);
        }

        throw new BackupException($"The store changes faster than it can be copied. No backup was made after {MaxRounds} attempts. Try again when fewer blobs are replaced.");
    }

    private static Metadata ReadTables(Db db, string partial)
    {
        var tables = StoreTables.All.Select(table =>
        {
            using var file = new TableFile(partial, table.Name);
            var values = new object?[table.Columns.Length];
            table.ForEachRow(db, row =>
            {
                ReadRow(row, table.Columns, values);
                file.Add(values);
            });
            return file.Finish(table.Columns.Select(column => column.Name));
        }).ToList();
        var chunks = new Dictionary<ChunkAddress, long>();
        db.ForEach("SELECT id, place_id, object_key, length FROM chunks", row => chunks.Add(ChunkAddress.Read(row, 0), row.GetInt64(3)));
        return new Metadata(tables, chunks, db.Scalar<long>("SELECT last_tick FROM writer WHERE id = 1"));
    }

    private static void ReadRow(DbDataReader row, StoreColumn[] columns, object?[] values)
    {
        var ordinal = 0;
        for (var index = 0; index < columns.Length; index++)
        {
            var column = columns[index];
            values[index] = row.IsDBNull(ordinal) ? null : column.Kind switch
            {
                ColumnKind.Number or ColumnKind.Id or ColumnKind.Reference => row.GetInt64(ordinal),
                ColumnKind.Name => KeyCodec.Read(row, ordinal),
                ColumnKind.LongName or ColumnKind.EntityKey => KeyCodec.Read(row, ordinal, ordinal + 1),
                _ => row.GetString(ordinal)
            };
            ordinal += column.IsPair ? 2 : 1;
        }
    }

    /// <summary>Copies what the backup does not have yet. Returns the ids that the store does not have in full.</summary>
    private async Task<IReadOnlyCollection<string>> CopyContentAsync(Dictionary<ChunkAddress, long> chunks)
    {
        var absent = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = ParallelCopies }, async (chunk, token) =>
        {
            var (address, length) = chunk;
            var id = address.Id;
            if (target.HasContent(id, length))
            {
                // Copied by a backup that did not finish, so no manifest has its hash.
                if (!_hashes.ContainsKey(id))
                    _hashes[id] = await target.HashAsync(id, token);
                return;
            }

            if (await CopyAsync(address, length, token) is not { } hash)
            {
                absent.Add(id);
                return;
            }

            _hashes[id] = hash;
            Interlocked.Increment(ref _copied);
            Interlocked.Add(ref _copiedBytes, length);
        });
        return absent;
    }

    private async Task<string?> CopyAsync(ChunkAddress chunk, long length, CancellationToken cancellationToken)
    {
        try
        {
            var source = await store.Content.OpenReadAsync(chunk, 0, length, cancellationToken);
            await using (source.ConfigureAwait(false))
                return await target.AddContentAsync(chunk.Id, length, source, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or EndOfStreamException)
        {
            return null;
        }
    }

    // Where the content was is left out, because it says nothing about the store that the backup is restored into.
    private BackupTable WriteChunks(string partial, Dictionary<ChunkAddress, long> chunks, List<string> lost)
    {
        var without = lost.ToHashSet(StringComparer.Ordinal);
        using var file = new TableFile(partial, StoreTables.Chunks);
        foreach (var (chunk, length) in chunks)
            file.Add([chunk.Id, length, without.Contains(chunk.Id) ? null : _hashes[chunk.Id]]);
        return file.Finish(["id", "length", "sha256"]);
    }

    private void Report(string name, Metadata metadata, List<string> lost)
    {
        store.ReportLost("missing or too short in the store, so the backup does not have them either", lost);
        logger.LogInformation("Backup {Name} in '{Place}': {Rows} rows, {Count} pieces of content with {Bytes} bytes, of which {Copied} with {CopiedBytes} bytes are new",
            name, target.Root, metadata.Tables.Sum(table => table.Rows), metadata.Chunks.Count, metadata.Chunks.Values.Sum(), _copied, _copiedBytes);
    }

    private static bool IsInside(string path, string parent) =>
        Path.GetRelativePath(parent, path) is var relative && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);

    private sealed record Metadata(List<BackupTable> Tables, Dictionary<ChunkAddress, long> Chunks, long LastTick);
}
