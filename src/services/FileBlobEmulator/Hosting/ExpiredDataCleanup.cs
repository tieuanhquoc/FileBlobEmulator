using FileBlobEmulator.Blob;
using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Hosting;

/// <summary>
/// The only job that deletes data on its own: blobs and containers whose time is over, and blocks that were uploaded
/// but never committed. It works by time alone, inside normal transactions, and never looks for files that seem unused.
/// </summary>
internal sealed class ExpiredDataCleanup(StorageEngine storage, ILogger<ExpiredDataCleanup> logger) : BackgroundService
{
    // The service discards uncommitted blocks one week after the last block of the blob.
    private static readonly TimeSpan MaxBlockAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    // Every transaction holds up other writes, so a large cleanup is done in small steps.
    private const int RowsPerTransaction = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var blocks = await storage.Database.WriteAsync(db => db.DeleteExpiredBlocks(DateTimeOffset.UtcNow - MaxBlockAge));
                if (blocks > 0)
                    logger.LogInformation("Removed expired uncommitted blocks of {Count} blobs", blocks);
                await DeleteExpiredAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // An exception that leaves a background service stops the whole server.
                logger.LogError(ex, "Removing expired data failed, the next run tries again");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DeleteExpiredAsync(CancellationToken stoppingToken)
    {
        var total = 0;
        int deleted;
        do
        {
            stoppingToken.ThrowIfCancellationRequested();
            deleted = await storage.Database.WriteAsync(db => db.DeleteExpired(DateTimeOffset.UtcNow, RowsPerTransaction));
            total += deleted;
        } while (deleted > 0);

        if (total > 0)
            logger.LogInformation("Removed {Count} blobs and containers whose time was over", total);
    }
}
