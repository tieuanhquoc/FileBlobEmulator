using Azure.Core;
using Azure.Core.Pipeline;

namespace FileBlobEmulator.Tests.Support;

/// <summary>Settings for every SDK client in the tests.</summary>
public static class ClientDefaults
{
    // macOS keeps at most 128 connections waiting per port (kern.ipc.somaxconn) and resets the rest, whatever the
    // server does. Measured on 2026-12-24 with a bare listener: 128 of 200 connections were served.
    private const int MaxConnections = 64;

    private static readonly HttpClientTransport SharedTransport =
        new(new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = MaxConnections, UseCookies = false }));

    /// <summary>Turns retries off, because they would hide a wrong status code behind a long wait.</summary>
    public static T Apply<T>(T options, HttpPipelineTransport? transport = null) where T : ClientOptions
    {
        options.Retry.MaxRetries = 0;
        options.Transport = transport ?? SharedTransport;
        return options;
    }
}
