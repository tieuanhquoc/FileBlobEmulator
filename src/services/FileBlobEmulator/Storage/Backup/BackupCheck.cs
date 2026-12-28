using System.Collections.Concurrent;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>The command check-backup. Reads a whole backup and compares it with the hashes from when it was made.</summary>
internal static class BackupCheck
{
    private const int ParallelReads = 8;

    /// <summary>Returns true when everything that was backed up can be restored.</summary>
    public static async Task<bool> RunAsync(string path, string? name, ILogger logger)
    {
        var directory = new BackupDirectory(path);
        var snapshot = directory.Open(name);
        await snapshot.CheckTablesAsync();
        var chunks = snapshot.Chunks();
        var damaged = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(chunks.Where(chunk => chunk.Sha256 is not null), new ParallelOptions { MaxDegreeOfParallelism = ParallelReads },
            async (chunk, token) =>
            {
                if (!directory.HasContent(chunk.Id, chunk.Length) || !(await directory.HashAsync(chunk.Id, token)).Equals(chunk.Sha256, StringComparison.Ordinal))
                    damaged.Add(chunk.Id);
            });
        foreach (var id in damaged.Take(StoreReader.MaxReported))
            logger.LogError("The content {Id} is missing or damaged in the backup", id);
        var lost = chunks.Count(chunk => chunk.Sha256 is null);
        if (lost > 0)
            logger.LogWarning("{Count} pieces of content were already missing in the store when the backup was made", lost);
        logger.LogInformation("Backup {Name}, made {Time:u}: {Count} pieces of content with {Bytes} bytes, {Damaged} missing or damaged",
            snapshot.Name, snapshot.Manifest.Created, chunks.Count, chunks.Sum(chunk => chunk.Length), damaged.Count);
        return damaged.IsEmpty;
    }
}
