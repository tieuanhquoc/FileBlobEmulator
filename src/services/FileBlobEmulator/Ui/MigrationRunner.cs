using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Ui;

/// <summary>
/// Copies another storage service to this one for the web page. The migration tool does the work as a program of its
/// own, which uses the ports of this server like every other client. So it cannot harm the store, and nothing of it is
/// left in the server when it ends. One copy runs at a time.
/// </summary>
internal sealed class MigrationRunner(
    StorageEngine storage, Accounts accounts, ServerOptions options, IHostApplicationLifetime lifetime, ILogger<MigrationRunner> logger)
{
    // The tool ends itself after 8 seconds. While the server stops, there is less time, because Docker ends it after 10.
    private static readonly TimeSpan TimeToStop = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TimeToStopWithServer = TimeSpan.FromSeconds(5);

    // The tool gets nothing else. The other variables have the keys of this server, its database and its S3.
    private static readonly HashSet<string> SharedVariables = new(StringComparer.OrdinalIgnoreCase)
        { "PATH", "HOME", "USERPROFILE", "TMPDIR", "TMP", "TEMP", "SYSTEMROOT", "LANG", "LC_ALL", "SSL_CERT_FILE", "SSL_CERT_DIR" };

    private readonly Lock _lock = new();
    private MigrationRun? _run;
    private Process? _process;
    private Task _reading = Task.CompletedTask;

    /// <summary>False when it is turned off, or when this server was built without the tool.</summary>
    public bool IsAvailable => options.UiMigration && File.Exists(ProgramPath);

    /// <summary>The copy that runs or was the last one, null when there is none.</summary>
    public MigrationRun? Current
    {
        get { lock (_lock) return _run; }
    }

    private static string ProgramPath => Path.Combine(AppContext.BaseDirectory, "migrator", "StorageMigrator.dll");

    /// <summary>Starts to copy. Returns the reason when that is not possible.</summary>
    /// <param name="input">What to copy.</param>
    /// <param name="store">The store it goes to.</param>
    public async Task<string?> StartAsync(MigrationInput input, StoreScope store)
    {
        if (Check(input) is { } mistake)
            return mistake;
        foreach (var bucket in (input.Items ?? []).Select(item => item.Bucket).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            // Found out now instead of after hours.
            if (storage.Places is not { } places)
                return "This server does not store its content in S3, so there is no bucket to choose.";
            if (!ContentPlaces.IsBucketName(bucket))
                return $"'{bucket}' is not a valid name for a bucket.";
            await places.ChooseAsync(null, bucket);
        }

        if (OwnHost is null)
            return "This server listens only on an IPv6 address, which the clients of Azure cannot use. Set LISTEN_ADDRESS to an IPv4 address or to '::'.";

        lock (_lock)
        {
            if (_process is not null)
                return "Another copy is still running.";
            if (lifetime.ApplicationStopping.IsCancellationRequested)
                return "The server is stopping.";
            var run = new MigrationRun(input, SecretsOf(input), _run);
            try
            {
                _process = Launch();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return "The migration tool could not be started: " + ex.Message;
            }

            _run = run;
            _reading = FollowAsync(_process, run, store, TaskFor(input, store));
        }

        logger.LogInformation("Migration started, {Step} of {Source}", input.Items is null ? "check" : "copy", _run.Source.Label);
        return null;
    }

    /// <summary>Ends a copy that runs, and forgets one that has ended.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (_process is null)
            {
                _run = null;
                return;
            }

            EndInput(_process, TimeToStop);
            _run!.Stopping();
        }
    }

    /// <summary>Called when the server stops, while the ports are still open for what the tool has begun.</summary>
    public void StopWithServer()
    {
        Task reading;
        lock (_lock)
        {
            if (_process is null)
                return;
            _run!.Stopping();
            EndInput(_process, TimeToStopWithServer);
            reading = _reading;
        }

        reading.Wait(TimeToStopWithServer + TimeSpan.FromSeconds(1));
    }

    private static string? Check(MigrationInput input)
    {
        var address = input.Source?.Trim() ?? "";
        if (address.Length == 0)
            return "The source is missing.";
        if (MigrationSource.IsS3(address) && (string.IsNullOrEmpty(input.S3?.AccessKey) || string.IsNullOrEmpty(input.S3.SecretKey)))
            return "S3 needs an access key and a secret key.";
        if (input.Items is { } items && (items.Count == 0 || items.Any(item => !MigrationItem.Kinds.Contains(item.Kind ?? "") ||
                string.IsNullOrEmpty(item.Name) || string.IsNullOrEmpty(item.To))))
            return "There is nothing to copy, or a destination is missing.";
        return null;
    }

    private static Process Launch()
    {
        var start = new ProcessStartInfo(FindHost(), [ProgramPath, "--hosted"])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ProgramPath),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            if (SharedVariables.Contains(name) || name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase))
                start.Environment[name] = (string?)variable.Value;
        }

        // Without keys, the SDK would ask the machine for some.
        start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
        return Process.Start(start) ?? throw new InvalidOperationException("no process");
    }

    /// <summary>The program that runs this server. It need not be in PATH.</summary>
    private static string FindHost()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        // <root>/shared/Microsoft.NETCore.App/<version>/
        var path = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", name));
        return File.Exists(path) ? path : name;
    }

    /// <summary>Asks the tool to stop, which it does at the end of its input, and ends it when that takes too long.</summary>
    private void EndInput(Process process, TimeSpan patience)
    {
        // First, so that the tool ends even when its input cannot be closed.
        _ = KillLaterAsync();
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception ex)
        {
            // It has ended already, or a long task is still on its way to it.
            logger.LogDebug(ex, "The input of the migration tool could not be closed");
        }

        async Task KillLaterAsync()
        {
            await Task.Delay(patience);
            lock (_lock)
            {
                if (ReferenceEquals(process, _process))
                    process.Kill();
            }
        }
    }

    private async Task FollowAsync(Process process, MigrationRun run, StoreScope store, string task)
    {
        // Leaves the lock of the caller first.
        await Task.Yield();
        try
        {
            var errors = LogErrorsAsync(process, run);
            await SendAsync(process, task);
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (run.Read(line) is { } container)
                    await SendAsync(process, await PrepareAsync(run, store, container));
            }

            await errors;
            await process.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            // Nobody waits for this task, so the page has to show it.
            logger.LogError(ex, "The migration tool could not be followed");
            run.Fail("The server lost the connection to the migration tool. Its log says more.");
            process.Kill();
        }
        finally
        {
            // Both at once, so that whoever sees the end can start the next copy.
            lock (_lock)
            {
                _process = null;
                run.Ended();
                process.Dispose();
            }

            logger.LogInformation("Migration {State}, {Units} things and {Bytes} bytes, {Problems} problems", run.State, run.Units, run.Bytes, run.ProblemCount);
        }
    }

    /// <summary>Lets the content of a new container go to the bucket that was chosen for it. The tool waits for the answer.</summary>
    private async Task<string> PrepareAsync(MigrationRun run, StoreScope store, string container)
    {
        string? error = null;
        if (run.BucketOf(container) is { } bucket)
        {
            try
            {
                if (!await storage.Places!.ChooseAsync(store.Resource(container), bucket))
                    error = "The container was deleted in the meantime.";
            }
            catch (Exception ex) when (ex is StoreException or StorageUnavailableException)
            {
                error = ex.Message;
            }
        }

        return JsonSerializer.Serialize(new { error });
    }

    private async Task SendAsync(Process process, string line)
    {
        try
        {
            await process.StandardInput.WriteLineAsync(line);
            await process.StandardInput.FlushAsync();
        }
        catch (Exception ex)
        {
            // Stopped in the meantime, or the tool has ended. Its output says which.
            logger.LogDebug(ex, "The migration tool did not take its input");
        }
    }

    // What nobody reads would block the tool.
    private async Task LogErrorsAsync(Process process, MigrationRun run)
    {
        while (await process.StandardError.ReadLineAsync() is { } line)
            logger.LogWarning("Migration tool: {Line}", run.WithoutSecrets(line));
    }

    private string TaskFor(MigrationInput input, StoreScope store) => JsonSerializer.Serialize(new
    {
        source = input.Source!.Trim(),
        target = OwnConnectionString(accounts.Current.NameOf(store)),
        targetCertificate = options.Certificate?.GetCertHashString(HashAlgorithmName.SHA256),
        s3 = MigrationSource.IsS3(input.Source.Trim())
            ? new { endpoint = NullIfEmpty(input.S3!.Endpoint), region = NullIfEmpty(input.S3.Region), accessKey = input.S3.AccessKey, secretKey = input.S3.SecretKey }
            : null,
        journals = Path.Combine(options.Storage.DataRoot, "migrations"),
        overwrite = input.Overwrite,
        queueMessages = input.QueueMessages,
        dataLake = input.DataLake,
        items = input.Items?.Select(item => new { kind = item.Kind, name = item.Name, to = item.To })
    });

    /// <summary>The address of this server for a program on the same machine, null when the SDK cannot use it.</summary>
    private string? OwnHost => options.ListenAddress switch
    {
        var address when address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) => "127.0.0.1",
        { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } => null,
        var address => address.MapToIPv4().ToString()
    };

    // The account key of the settings opens every store.
    private string OwnConnectionString(string store)
    {
        var scheme = options.Certificate is null ? "http" : "https";
        string Endpoint(string setting, ServiceKind kind) =>
            options.Ports.Where(port => port.Value == kind).Select(port => $"{setting}={scheme}://{OwnHost}:{port.Key}/{store};").FirstOrDefault() ?? "";
        return $"DefaultEndpointsProtocol={scheme};AccountName={store};AccountKey={Convert.ToBase64String(options.Account.Keys[0])};" +
               Endpoint("BlobEndpoint", ServiceKind.Blob) + Endpoint("QueueEndpoint", ServiceKind.Queue) + Endpoint("TableEndpoint", ServiceKind.Table) +
               Endpoint("FileEndpoint", ServiceKind.File);
    }

    /// <summary>Everything that must not appear in a message, whatever an SDK or a server puts there.</summary>
    private List<string> SecretsOf(MigrationInput input)
    {
        var secrets = new List<string?> { input.S3?.SecretKey };
        secrets.AddRange(options.Account.Keys.Select(Convert.ToBase64String));
        foreach (var part in input.Source!.Split(';', '?', '&'))
        {
            var value = part[(part.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim();
            if (part.TrimStart().StartsWith("AccountKey=", StringComparison.OrdinalIgnoreCase))
                secrets.Add(value);
            else if (part.TrimStart().StartsWith("sig=", StringComparison.OrdinalIgnoreCase) || part.Contains("SharedAccessSignature=sig=", StringComparison.OrdinalIgnoreCase))
                secrets.AddRange([value.Split('=', 2)[^1], value, Uri.UnescapeDataString(value)]);
        }

        // Short ones are parts of ordinary words, and no real key.
        return secrets.OfType<string>().Where(secret => secret.Length >= 8).ToList();
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
