using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Auth;

/// <summary>
/// Writes down when keys were last used. Not with every request, because each one would wait for the database then, also
/// those that only read.
/// </summary>
internal sealed class KeyUseRecorder(Accounts accounts, ILogger<KeyUseRecorder> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await SaveAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await SaveAsync();
    }

    private async Task SaveAsync()
    {
        try
        {
            await accounts.SaveUsesAsync();
        }
        catch (Exception ex)
        {
            // Only the time is missing, and the next run has it again. An exception that leaves this would stop the server.
            logger.LogWarning(ex, "The last use of keys could not be saved");
        }
    }
}
