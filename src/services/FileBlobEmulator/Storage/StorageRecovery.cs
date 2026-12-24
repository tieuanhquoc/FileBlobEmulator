namespace FileBlobEmulator.Storage;

public sealed record RecoveryReport(int Quarantined, int Restored, IReadOnlyList<string> MissingChunks);

/// <summary>
/// Runs once at startup, before the first request. Files without metadata come from writes that were never
/// acknowledged. They are moved to quarantine, never deleted, so a wrong or old metadata.db cannot destroy content.
/// </summary>
internal static class StorageRecovery
{
    public static RecoveryReport Run(DataDirectory directory, MetadataDatabase database, ILogger logger)
    {
        var expected = database.Read(db => db.Query("SELECT id FROM chunks", row => row.GetString(0)))
            .ToHashSet(StringComparer.Ordinal);
        var quarantined = 0;
        foreach (var file in Directory.EnumerateFiles(directory.Incoming).ToList())
            quarantined += MoveToQuarantine(directory, file);

        foreach (var file in Directory.EnumerateFiles(directory.Chunks, "*", SearchOption.AllDirectories).ToList())
        {
            if (!expected.Remove(Path.GetFileName(file)))
                quarantined += MoveToQuarantine(directory, file);
        }

        // What is left in the set has metadata but no file. An earlier start with an older metadata.db may have moved it.
        var restored = 0;
        var missing = new List<string>();
        foreach (var id in expected)
        {
            var candidate = Path.Combine(directory.Quarantine, id);
            if (File.Exists(candidate))
            {
                DurableFileSystem.Move(candidate, Path.Combine(directory.Chunks, id[..2], id));
                restored++;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (quarantined > 0)
            logger.LogWarning("Moved {Count} files of unfinished writes to {Path}", quarantined, directory.Quarantine);
        if (restored > 0)
            logger.LogWarning("Restored {Count} content files from quarantine", restored);
        if (missing.Count > 0)
            logger.LogError("{Count} content files are missing. Reading the affected blobs fails. First: {Ids}", missing.Count,
                string.Join(", ", missing.Take(5)));
        return new RecoveryReport(quarantined, restored, missing);
    }

    private static int MoveToQuarantine(DataDirectory directory, string file)
    {
        DurableFileSystem.Move(file, Path.Combine(directory.Quarantine, Path.GetFileName(file)));
        return 1;
    }
}
