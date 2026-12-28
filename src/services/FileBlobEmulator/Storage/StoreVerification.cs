using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage;

/// <summary>
/// The command verify. It compares the content with the metadata and reports what does not match. It never deletes or
/// repairs anything, so it can run at any time, also while a server uses the store.
/// </summary>
internal sealed class StoreVerification(StoreReader store, ILogger logger)
{
    // An upload that is still running has content without metadata. The client gives up long before this.
    private static readonly TimeSpan MinAge = TimeSpan.FromDays(1);

    /// <summary>Returns true when every blob has its content.</summary>
    public static async Task<bool> RunAsync(StorageOptions options, ILoggerFactory loggers)
    {
        using var directory = options.UsesDataDirectory ? DataDirectory.View(options.DataRoot) : null;
        var content = options.CreateContentStore(directory, loggers);
        await using (content.ConfigureAwait(false))
        {
            var logger = loggers.CreateLogger<StoreVerification>();
            return await new StoreVerification(new StoreReader(options.CreateDialect(directory), content, logger), logger).RunAsync();
        }
    }

    private async Task<bool> RunAsync()
    {
        await store.CheckAsync();
        // Reading the metadata before and after the listing tells real differences from changes that happen meanwhile.
        var before = store.Read(ReadKnown);
        var stored = new Dictionary<string, StoredContent>(StringComparer.Ordinal);
        await foreach (var item in store.Content.ListAsync())
            stored[item.Id] = item;
        var after = store.Read(ReadKnown);

        var needed = before.Chunks.Where(chunk => after.Chunks.ContainsKey(chunk.Key)).ToList();
        var missing = needed.Where(chunk => !stored.ContainsKey(chunk.Key)).Select(chunk => chunk.Key).ToList();
        var damaged = needed.Where(chunk => stored.TryGetValue(chunk.Key, out var item) && item.Length != chunk.Value).Select(chunk => chunk.Key).ToList();
        var unknown = stored.Values.Where(item => !before.Contains(item.Id) && !after.Contains(item.Id)).ToList();
        var unused = unknown.Where(item => item.WrittenAt < DateTime.UtcNow - MinAge).ToList();

        logger.LogInformation("{Count} pieces of content, {Bytes} bytes in {Place}", stored.Count, stored.Values.Sum(item => item.Length), store.Content.Description);
        store.ReportLost("missing", missing);
        store.ReportLost("not as long as they should be", damaged);
        foreach (var item in unused.Take(StoreReader.MaxReported))
            logger.LogWarning("Unused: {Id}, {Bytes} bytes, written {Time:u}", item.Id, item.Length, item.WrittenAt);
        logger.LogInformation(
            "{Missing} missing, {Damaged} with a wrong length, {Unused} unused with {Bytes} bytes, {Recent} without metadata but younger than a day. Nothing was changed",
            missing.Count, damaged.Count, unused.Count, unused.Sum(item => item.Length), unknown.Count - unused.Count);
        return missing.Count == 0 && damaged.Count == 0;
    }

    private static Known ReadKnown(Db db) => new(
        db.Query("SELECT id, length FROM chunks", row => (Id: row.GetString(0), Length: row.GetInt64(1)))
            .ToDictionary(chunk => chunk.Id, chunk => chunk.Length, StringComparer.Ordinal),
        db.Query("SELECT chunk_id FROM pending_deletes", row => row.GetString(0)).ToHashSet(StringComparer.Ordinal));

    private sealed record Known(Dictionary<string, long> Chunks, HashSet<string> Released)
    {
        public bool Contains(string id) => Chunks.ContainsKey(id) || Released.Contains(id);
    }
}
