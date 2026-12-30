using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// The server as a separate process, the way it runs in production. Tests that end it abruptly need a real process,
/// and it keeps the tests independent of how the server is built internally.
/// </summary>
public sealed class EmulatorProcess : IAsyncDisposable
{
    // After a server was killed, the next one watches a database server for 7 seconds before it writes. Opening the
    // database and S3 comes on top, and takes several seconds more on a busy machine.
    private static readonly TimeSpan StartTime = TimeSpan.FromSeconds(40);

    private readonly StringBuilder _output = new();
    private string? _thumbprint;
    private Process? _process;
    private TestDatabase? _ownDatabase;
    private TestContent _ownContent = null!;

    private EmulatorProcess(string root, bool https)
    {
        Root = root;
        Https = https;
        var ports = TestPorts.Take(7);
        (BlobPort, QueuePort, TablePort, UiPort, FilePort, WebPort, GatewayPort) = (ports[0], ports[1], ports[2], ports[3], ports[4], ports[5], ports[6]);
        UiSetting = UiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public string Root { get; }
    public string DataRoot => Path.Combine(Root, "data");

    /// <summary>Can be exchanged while the server is stopped.</summary>
    public TestDatabase Database { get; set; } = null!;

    /// <inheritdoc cref="Database"/>
    public TestContent Content { get; set; } = null!;
    public bool Https { get; }
    public int ProcessId => _process!.Id;
    public int BlobPort { get; }
    public int QueuePort { get; }
    public int TablePort { get; }
    public int UiPort { get; }
    public int FilePort { get; }
    public int WebPort { get; }

    /// <summary>Only open when a test sets GATEWAY_URL and GATEWAY_PORT.</summary>
    public int GatewayPort { get; }

    /// <summary>What the server is told about its web page. Can be exchanged while the server is stopped.</summary>
    public string UiSetting { get; set; }

    /// <summary>More settings for the server. Can be changed while it is stopped.</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);

    public string ConnectionString => ConnectionStringFor(TestAccount.Name, TestAccount.Name, TestAccount.Key);
    public string Output { get { lock (_output) return _output.ToString(); } }

    /// <param name="store">The store in the addresses.</param>
    /// <param name="name">Name of the key, which is what a client signs with.</param>
    /// <param name="key">The key.</param>
    public string ConnectionStringFor(string store, string name, string key) =>
        $"DefaultEndpointsProtocol=http;AccountName={name};AccountKey={key};BlobEndpoint=http://127.0.0.1:{BlobPort}/{store};" +
        $"QueueEndpoint=http://127.0.0.1:{QueuePort}/{store};TableEndpoint=http://127.0.0.1:{TablePort}/{store};" +
        $"FileEndpoint=http://127.0.0.1:{FilePort}/{store};";

    public static async Task<EmulatorProcess> StartAsync(bool https = false)
    {
        var server = await CreateAsync(https);
        await server.StartAgainAsync();
        return server;
    }

    /// <summary>Starts a server with its own directory on the database of another one.</summary>
    public static async Task<EmulatorProcess> StartOnAsync(TestDatabase database)
    {
        var server = await CreateAsync();
        server.Database = database;
        await server.StartAgainAsync();
        return server;
    }

    /// <summary>Prepares a server with an empty store without starting it.</summary>
    public static async Task<EmulatorProcess> CreateAsync(bool https = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "fbe-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var server = new EmulatorProcess(root, https);
        server.Database = server._ownDatabase = await TestDatabase.CreateAsync(server.DataRoot);
        server.Content = server._ownContent = TestContent.Create(server.DataRoot);
        if (TestContent.IsS3)
            await S3Content.PrepareAsync();
        if (https)
            server.CreateCertificate();
        return server;
    }

    public async Task StartAgainAsync()
    {
        Launch();
        using var handler = CreateHandler();
        using var http = new HttpClient(handler);
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < StartTime;)
        {
            if (_process!.HasExited)
                throw new InvalidOperationException("The server exited: " + Output);
            try
            {
                using var response = await http.GetAsync(new Uri($"{(Https ? "https" : "http")}://127.0.0.1:{BlobPort}/health"));
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            await Task.Delay(50);
        }

        // Nobody gets this server, so nobody else would stop it.
        await KillAsync();
        throw new TimeoutException("The server did not become healthy: " + Output);
    }

    /// <summary>A handler that trusts the certificate of this server and no other.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "MA0039:Do not write your own certificate validation method",
        Justification = "The self-signed certificate is created for this one server and compared by thumbprint.")]
    public HttpClientHandler CreateHandler() => new()
    {
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            string.Equals(certificate?.Thumbprint, _thumbprint, StringComparison.Ordinal)
    };

    /// <summary>Starts a server that is expected to refuse its data directory. Returns its exit code.</summary>
    public async Task<int> StartExpectingExitAsync()
    {
        Launch();
        return await WaitForExitAsync();
    }

    /// <summary>Starts another server on the same data directory while this one runs.</summary>
    public async Task<int> StartSecondExpectingExitAsync()
    {
        var first = _process;
        try
        {
            return await StartExpectingExitAsync();
        }
        finally
        {
            _process!.Dispose();
            _process = first;
        }
    }

    /// <summary>Waits until the server ends by itself. Returns its exit code.</summary>
    public async Task<int> WaitForExitAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _process!.WaitForExitAsync(timeout.Token);
        return _process.ExitCode;
    }

    /// <summary>Ends the process at once, like a power cut as far as the program is concerned.</summary>
    public async Task KillAsync()
    {
        _process!.Kill();
        await _process.WaitForExitAsync();
    }

    /// <summary>
    /// Kills the process while clients work, at a random moment after they got enough done. After a fixed time, a server
    /// with a slow database has done hardly anything, and the test proves nothing.
    /// </summary>
    /// <param name="done">How much the clients have got done so far.</param>
    /// <param name="enough">How much of it has to be done after this call.</param>
    public async Task KillDuringWorkAsync(Func<long> done, int enough)
    {
        var (start, watch) = (done(), Stopwatch.StartNew());
        // The test itself complains when there was too little work.
        while (done() - start < enough && watch.Elapsed < TimeSpan.FromMinutes(1))
            await Task.Delay(10);
        await Task.Delay(Random.Shared.Next(0, 500));
        await KillAsync();
    }

    /// <summary>A server that crashed would otherwise only look like one that refuses requests.</summary>
    public void EnsureRunning()
    {
        if (_process!.HasExited)
            throw new InvalidOperationException($"The server ended by itself with exit code {_process.ExitCode}: {Output}");
    }

    public async Task StopAsync()
    {
        EnsureRunning();
        using var signal = Process.Start("kill", ["-TERM", _process!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        await _process.WaitForExitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
            await KillAsync();
        _process?.Dispose();
        if (_ownDatabase is not null)
            await _ownDatabase.DropAsync();
        await _ownContent.DeleteAllAsync();
        // For finding out what a server did in a test that failed.
        if (Environment.GetEnvironmentVariable("TEST_LOG_DIR") is { Length: > 0 } logs)
        {
            Directory.CreateDirectory(logs);
            await File.WriteAllTextAsync(Path.Combine(logs, Path.GetFileName(Root) + ".log"), Output);
        }

        Directory.Delete(Root, recursive: true);
    }

    /// <summary>Runs the command verify on the store of this server, which may be running. Returns exit code and output.</summary>
    public Task<(int ExitCode, string Output)> VerifyAsync() => RunCommandAsync("verify");

    /// <summary>Runs a command with the settings of this server, which may be running. Returns exit code and output.</summary>
    public async Task<(int ExitCode, string Output)> RunCommandAsync(params string[] arguments)
    {
        using var command = StartCommand(arguments);
        var errors = command.StandardError.ReadToEndAsync();
        var output = await command.StandardOutput.ReadToEndAsync();
        await command.WaitForExitAsync();
        return (command.ExitCode, output + await errors);
    }

    /// <summary>Starts a command for a test that ends it early.</summary>
    public Process StartCommand(params string[] arguments) => Process.Start(StartInfo(arguments))!;

    /// <summary>Makes a server that was not started keep everything in files, whatever the other tests use.</summary>
    public void UseFiles()
    {
        foreach (var (name, _) in Database.Settings.Concat(Content.Settings))
            Settings[name] = "";
    }

    private void Launch()
    {
        lock (_output)
            _output.Clear();
        _process = Process.Start(StartInfo())!;
        void Collect(object _, DataReceivedEventArgs line)
        {
            lock (_output)
                _output.AppendLine(line.Data);
        }

        _process.OutputDataReceived += Collect;
        _process.ErrorDataReceived += Collect;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private ProcessStartInfo StartInfo(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "FileBlobEmulator.dll"), .. arguments])
        {
            UseShellExecute = false, WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true
        };
        void Set(string name, object value) => start.Environment[name] = value.ToString();
        Set("BLOB_ACCOUNT_NAME", TestAccount.Name);
        Set("BLOB_ACCOUNT_KEY", TestAccount.Key);
        Set("BLOB_ROOT", DataRoot);
        Set("BLOB_PORTS", BlobPort);
        Set("QUEUE_PORTS", QueuePort);
        Set("TABLE_PORTS", TablePort);
        Set("FILE_PORTS", FilePort);
        Set("UI_PORT", UiSetting);
        Set("WEB_PORT", WebPort);
        foreach (var (name, value) in Database.Settings.Concat(Content.Settings))
            Set(name, value);
        foreach (var (name, value) in Settings)
            Set(name, value);
        if (Https)
        {
            Set("HTTPS_CERT_PATH", Path.Combine(Root, "cert.pem"));
            Set("HTTPS_KEY_PATH", Path.Combine(Root, "key.pem"));
        }

        return start;
    }

    private void CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _thumbprint = certificate.Thumbprint;
        File.WriteAllText(Path.Combine(Root, "cert.pem"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(Root, "key.pem"), key.ExportPkcs8PrivateKeyPem());
    }
}
