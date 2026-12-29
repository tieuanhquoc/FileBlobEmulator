using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// Passes connections on to a port of this machine and tells about each request before the server gets it. The test can
/// do something at that moment, or answer in place of the server. It changes nothing, so signatures stay valid.
/// </summary>
internal sealed class WatchingProxy : IAsyncDisposable
{
    private static readonly string[] Methods = ["GET ", "PUT ", "POST ", "HEAD ", "DELETE ", "PATCH ", "MERGE "];

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly int _target;
    private readonly Task _accepting;

    public WatchingProxy(int target)
    {
        _target = target;
        _listener.Start(backlog: 128);
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    /// Closes the connection without an answer, and the server never gets the request. A test that kills the client needs
    /// this, because a request that is passed on could still take effect after the client is gone.
    /// </summary>
    public const string Dropped = "";

    /// <summary>Gets method and address of a request. Returns null to pass it on, <see cref="Dropped"/>, or a whole response.</summary>
    public Func<string, Task<string?>> OnRequest { get; set; } = _ => Task.FromResult<string?>(null);

    public static string Response(int status, string body, string type = "application/xml") =>
        $"HTTP/1.1 {status} Test\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = PassAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    private async Task PassAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        {
            try
            {
                await server.ConnectAsync(IPAddress.Loopback, _target, _stop.Token);
                var (near, far) = (client.GetStream(), server.GetStream());
                await Task.WhenAny(PassRequestsAsync(near, far), far.CopyToAsync(near, _stop.Token));
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // One of both has closed the connection.
            }
        }
    }

    private async Task PassRequestsAsync(NetworkStream near, NetworkStream far)
    {
        var buffer = new byte[64 * 1024];
        while (await near.ReadAsync(buffer, _stop.Token) is > 0 and var length)
        {
            // The clients of the tests send the next request only after the response, so it starts a piece of its own.
            var line = Encoding.ASCII.GetString(buffer, 0, Math.Min(length, 2000)).Split('\r')[0];
            if (Methods.Any(method => line.StartsWith(method, StringComparison.Ordinal)) && line.EndsWith("HTTP/1.1", StringComparison.Ordinal) &&
                await OnRequest(line[..^" HTTP/1.1".Length]) is { } response)
            {
                await near.WriteAsync(Encoding.UTF8.GetBytes(response), _stop.Token);
                return;
            }

            await far.WriteAsync(buffer.AsMemory(0, length), _stop.Token);
        }
    }
}
