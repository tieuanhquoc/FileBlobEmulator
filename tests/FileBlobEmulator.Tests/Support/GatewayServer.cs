using System.Globalization;
using Azure.Core;
using Azure.Core.Pipeline;

namespace FileBlobEmulator.Tests.Support;

/// <summary>A server behind a proxy that ends HTTPS, reached only by names of one domain.</summary>
public sealed class GatewayServer : IAsyncDisposable
{
    /// <summary>The name of the web page.</summary>
    public const string Domain = "storage.example.test";

    /// <summary>What follows account and service in the other names.</summary>
    public const string Suffix = "core." + Domain;

    private GatewayServer(EmulatorProcess process)
    {
        Process = process;
        Http = new HttpClient(new Proxy(process.GatewayPort));
    }

    public EmulatorProcess Process { get; }

    /// <summary>Goes through the proxy, whatever the name in the address is.</summary>
    public HttpClient Http { get; }

    /// <summary>The short form, from which the SDKs build the names of the services themselves.</summary>
    public string ConnectionString =>
        $"DefaultEndpointsProtocol=https;AccountName={Account};AccountKey={TestAccount.Key};EndpointSuffix={Suffix}";

    private string Account => Process.Settings.GetValueOrDefault("BLOB_ACCOUNT_NAME", TestAccount.Name);

    public static async Task<GatewayServer> StartAsync(params (string Name, string Value)[] settings)
    {
        var process = await EmulatorProcess.CreateAsync();
        process.Settings["GATEWAY_URL"] = "https://" + Domain;
        process.Settings["GATEWAY_PORT"] = process.GatewayPort.ToString(CultureInfo.InvariantCulture);
        foreach (var (name, value) in settings)
            process.Settings[name] = value;
        await process.StartAgainAsync();
        return new GatewayServer(process);
    }

    public T Options<T>(T options) where T : ClientOptions => ClientDefaults.Apply(options, new HttpClientTransport(Http));

    /// <summary>Status and text of a plain GET.</summary>
    public async Task<(int Status, string Text)> GetAsync(string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await Http.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Process.DisposeAsync();
    }

    /// <summary>Sends everything to one port over plain HTTP and keeps the name that was asked for, like a real proxy.</summary>
    private sealed class Proxy(int port) : DelegatingHandler(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var asked = request.RequestUri!;
            request.Headers.Host = asked.Authority;
            request.RequestUri = new Uri($"http://127.0.0.1:{port}{asked.PathAndQuery}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
            return base.SendAsync(request, cancellationToken);
        }
    }
}
