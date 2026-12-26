using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage;

/// <summary>
/// The command verify. It compares the content with the metadata and reports what does not match. It never deletes or
/// repairs anything, so it can run at any time, also while a server uses the store.
/// </summary>
internal sealed class StoreVerification(SqlDialect dialect, IContentStore content, ILogger logger)
{
    // An upload that is still running has content without metadata. The client gives up long before this.
    private static readonly TimeSpan MinAge = TimeSpan.FromDays(1);

    private const int MaxReported = 100;

    /// <summary>Returns true when every blob has its content.</summary>
    public static async Task<bool> RunAsync(StorageOptions options, ILoggerFactory loggers)
    {
        using var directory = options.UsesDataDirectory ? DataDirectory.View(options.DataRoot) : null;
        var content = options.CreateContentStore(directory, loggers);
        await using (content.ConfigureAwait(false))
            return await new StoreVerification(options.CreateDialect(directory), content, loggers.CreateLogger<StoreVerification>()).RunAsync();
    }

    private async Task<bool> RunAsync()
    {
        var state = dialect.Inspect();
        if (state.Version != Schema.Version)
            throw new StoreException($"The metadata in {dialect.Description} has schema version {state.Version} instead of {Schema.Version}. Start the server on it once.");
        if (await content.ReadStoreIdAsync() is var id && !string.Equals(id, state.StoreId, StringComparison.Ordinal))
            throw new StoreException($"The metadata in {dialect.Description} and the content in {content.Description} belong to different stores.");

        using var db = new Db(dialect.Connect(forWriting: false), dialect);
        // Reading the metadata before and after the listing tells real differences from changes that happen meanwhile.
        var before = ReadKnown(db);
        var stored = new Dictionary<string, StoredContent>(StringComparer.Ordinal);
        await foreach (var item in content.ListAsync())
            stored[item.Id] = item;
        var after = ReadKnown(db);

        var needed = before.Chunks.Where(chunk => after.Chunks.ContainsKey(chunk.Key)).ToList();
        var missing = needed.Where(chunk => !stored.ContainsKey(chunk.Key)).Select(chunk => chunk.Key).ToList();
        var damaged = needed.Where(chunk => stored.TryGetValue(chunk.Key, out var item) && item.Length != chunk.Value).Select(chunk => chunk.Key).ToList();
        var unknown = stored.Values.Where(item => !before.Contains(item.Id) && !after.Contains(item.Id)).ToList();
        var unused = unknown.Where(item => item.WrittenAt < DateTime.UtcNow - MinAge).ToList();

        logger.LogInformation("{Count} pieces of content, {Bytes} bytes in {Place}", stored.Count, stored.Values.Sum(item => item.Length), content.Description);
        ReportLost("missing", missing, db);
        ReportLost("not as long as they should be", damaged, db);
        foreach (var item in unused.Take(MaxReported))
            logger.LogWarning("Unused: {Id}, {Bytes} bytes, written {Time:u}", item.Id, item.Length, item.WrittenAt);
        logger.LogInformation(
            "{Missing} missing, {Damaged} with a wrong length, {Unused} unused with {Bytes} bytes, {Recent} without metadata but younger than a day. Nothing was changed",
            missing.Count, damaged.Count, unused.Count, unused.Sum(item => item.Length), unknown.Count - unused.Count);
        return missing.Count == 0 && damaged.Count == 0;
    }

    private void ReportLost(string problem, List<string> chunks, Db db)
    {
        if (chunks.Count == 0)
            return;
        logger.LogError("{Count} pieces of content are {Problem}. Reading the blobs that use them fails", chunks.Count, problem);
        foreach (var chunk in chunks.Take(MaxReported))
        {
            var blobs = InSnapshot(db, () => db.Query(
                """
                SELECT containers.name, blobs.name, blobs.full_name FROM extents
                  JOIN blobs ON blobs.id = extents.blob_id JOIN containers ON containers.id = blobs.container_id
                  WHERE extents.chunk_id = ?1
                """, row => $"{KeyCodec.Read(row, 0)}/{KeyCodec.Read(row, 1, 2)}", chunk));
            var files = InSnapshot(db, () => db.Query(
                """
                SELECT shares.name, share_items.label FROM share_extents
                  JOIN share_items ON share_items.share_id = share_extents.share_id AND share_items.item_id = share_extents.item_id
                  JOIN shares ON shares.id = share_extents.share_id
                  WHERE share_extents.chunk_id = ?1
                """, row => $"file {row.GetString(1)} in share {KeyCodec.Read(row, 0)}", chunk));
            List<string> users = [.. blobs.Concat(files).Distinct(StringComparer.Ordinal).Take(5)];
            logger.LogError("{Id} is used by {Users}", chunk, users.Count > 0 ? string.Join(", ", users) : "a block that was not committed");
        }
    }

    private static Known ReadKnown(Db db) => InSnapshot(db, () => new Known(
        db.Query("SELECT id, length FROM chunks", row => (Id: row.GetString(0), Length: row.GetInt64(1)))
            .ToDictionary(chunk => chunk.Id, chunk => chunk.Length, StringComparer.Ordinal),
        db.Query("SELECT chunk_id FROM pending_deletes", row => row.GetString(0)).ToHashSet(StringComparer.Ordinal)));

    private static T InSnapshot<T>(Db db, Func<T> query)
    {
        db.BeginRead();
        var result = query();
        db.EndRead();
        return result;
    }

    private sealed record Known(Dictionary<string, long> Chunks, HashSet<string> Released)
    {
        public bool Contains(string id) => Chunks.ContainsKey(id) || Released.Contains(id);
    }
}
