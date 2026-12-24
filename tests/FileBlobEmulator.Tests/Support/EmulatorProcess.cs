using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
    private readonly StringBuilder _output = new();
    private string? _thumbprint;
    private Process? _process;

    private EmulatorProcess(string root, bool https)
    {
        Root = root;
        Https = https;
        var ports = FreePorts(3);
        (BlobPort, QueuePort, TablePort) = (ports[0], ports[1], ports[2]);
    }

    public string Root { get; }
    public string DataRoot => Path.Combine(Root, "data");
    public bool Https { get; }
    public int BlobPort { get; }
    public int QueuePort { get; }
    public int TablePort { get; }
    public string ConnectionString =>
        $"DefaultEndpointsProtocol=http;AccountName={TestAccount.Name};AccountKey={TestAccount.Key};BlobEndpoint=http://127.0.0.1:{BlobPort}/{TestAccount.Name};" +
        $"QueueEndpoint=http://127.0.0.1:{QueuePort}/{TestAccount.Name};TableEndpoint=http://127.0.0.1:{TablePort}/{TestAccount.Name};";
    public string Output { get { lock (_output) return _output.ToString(); } }

    public static async Task<EmulatorProcess> StartAsync(bool https = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "fbe-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var server = new EmulatorProcess(root, https);
        if (https)
            server.CreateCertificate();
        await server.StartAgainAsync();
        return server;
    }

    public async Task StartAgainAsync()
    {
        Launch();
        using var handler = CreateHandler();
        using var http = new HttpClient(handler);
        for (var attempt = 0; attempt < 200; attempt++)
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await _process!.WaitForExitAsync(timeout.Token);
        return _process.ExitCode;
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

    /// <summary>Ends the process at once, like a power cut as far as the program is concerned.</summary>
    public async Task KillAsync()
    {
        _process!.Kill();
        await _process.WaitForExitAsync();
    }

    public async Task StopAsync()
    {
        using var signal = Process.Start("kill", ["-TERM", _process!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        await _process.WaitForExitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
            await KillAsync();
        _process?.Dispose();
        Directory.Delete(Root, recursive: true);
    }

    private void Launch()
    {
        lock (_output)
            _output.Clear();
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "FileBlobEmulator.dll")])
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
        if (Https)
        {
            Set("HTTPS_CERT_PATH", Path.Combine(Root, "cert.pem"));
            Set("HTTPS_KEY_PATH", Path.Combine(Root, "key.pem"));
        }

        _process = Process.Start(start)!;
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

    private void CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _thumbprint = certificate.Thumbprint;
        File.WriteAllText(Path.Combine(Root, "cert.pem"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(Root, "key.pem"), key.ExportPkcs8PrivateKeyPem());
    }

    private static List<int> FreePorts(int count)
    {
        // All are held open together, otherwise the same port could be handed out twice.
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        listeners.ForEach(listener => listener.Start());
        var ports = listeners.ConvertAll(listener => ((IPEndPoint)listener.LocalEndpoint).Port);
        listeners.ForEach(listener => listener.Dispose());
        return ports;
    }
}
