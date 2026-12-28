using System.Diagnostics;

namespace FileBlobEmulator.Tests.Migration;

/// <summary>Runs the migration tool as a process, with a journal of its own.</summary>
internal sealed class Migrator(string source, string target, params string[] always) : IDisposable
{
    public string Journal { get; } = Path.Combine(Path.GetTempPath(), "fbe-test-journal-" + Guid.NewGuid().ToString("N"));

    /// <summary>Further variables, for example the credentials for S3.</summary>
    public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);

    public void Dispose() => File.Delete(Journal);

    public async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        using var process = Start(arguments);
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output);
    }

    public async Task<string> SucceedsAsync(params string[] arguments)
    {
        var (exitCode, output) = await RunAsync(arguments);
        Assert.True(exitCode == 0, output);
        return output;
    }

    public Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "StorageMigrator.dll"), "--journal", Journal, .. always, .. arguments])
        {
            UseShellExecute = false, RedirectStandardOutput = true
        };
        start.Environment["MIGRATION_SOURCE"] = source;
        start.Environment["MIGRATION_TARGET"] = target;
        foreach (var (name, value) in Variables)
            start.Environment[name] = value;
        return Process.Start(start)!;
    }
}
