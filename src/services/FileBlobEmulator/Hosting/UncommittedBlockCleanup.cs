using FileBlobEmulator.Blob;
using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Hosting;

/// <summary>
/// Drops blocks that were uploaded but never committed. It works by age alone, inside a normal transaction, and never
/// looks for files that seem unused.
/// </summary>
internal sealed class UncommittedBlockCleanup(StorageEngine storage, ILogger<UncommittedBlockCleanup> logger) : BackgroundService
{
    // The service discards uncommitted blocks one week after the last block of the blob.
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var blobs = await storage.Database.WriteAsync(db => db.DeleteExpiredBlocks(DateTimeOffset.UtcNow - MaxAge));
                if (blobs > 0)
                    logger.LogInformation("Removed expired uncommitted blocks of {Count} blobs", blobs);
            }
            catch (Exception ex)
            {
                // An exception that leaves a background service stops the whole server.
                logger.LogError(ex, "Removing expired uncommitted blocks failed, the next run tries again");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
