using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Backup;

namespace FileBlobEmulator.Hosting;

/// <summary>What the program can do instead of serving requests. It then works on the store of the same settings.</summary>
internal static class StoreCommands
{
    /// <summary>Runs the command that the arguments name. Returns its exit code, or null when they name none.</summary>
    public static async Task<int?> RunAsync(string[] args, ILoggerFactory loggers)
    {
        try
        {
            return await DispatchAsync(args, loggers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && args is [not "verify", ..])
        {
            throw new BackupException($"The command {args[0]} stopped: {ex.Message}", ex);
        }
    }

    private static async Task<int?> DispatchAsync(string[] args, ILoggerFactory loggers)
    {
        bool? isGood = args switch
        {
            ["verify"] => await StoreVerification.RunAsync(ServerOptions.FromEnvironment().Storage, loggers),
            ["backup", var target] => await StoreBackup.RunAsync(ServerOptions.FromEnvironment().Storage, target, loggers),
            ["check-backup", var source] => await BackupCheck.RunAsync(source, null, loggers.CreateLogger(nameof(BackupCheck))),
            ["check-backup", var source, var name] => await BackupCheck.RunAsync(source, name, loggers.CreateLogger(nameof(BackupCheck))),
            ["restore", var source] => await RestoreAsync(ServerOptions.FromEnvironment(), source, null, loggers),
            ["restore", var source, var name] => await RestoreAsync(ServerOptions.FromEnvironment(), source, name, loggers),
            // Without this, a command with a missing argument would start a server.
            ["verify" or "backup" or "check-backup" or "restore", ..] => throw new ConfigurationException(
                "Usage: verify, backup <directory>, check-backup <directory> [name], restore <directory> [name]"),
            _ => null
        };
        return isGood switch { null => null, true => 0, false => 1 };
    }

    private static Task<bool> RestoreAsync(ServerOptions options, string source, string? name, ILoggerFactory loggers) =>
        StoreRestore.RunAsync(options.Storage, options.Account.Name, source, name, loggers);
}
