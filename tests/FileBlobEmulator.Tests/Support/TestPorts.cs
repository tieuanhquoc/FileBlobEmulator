using System.Net;
using System.Net.Sockets;

namespace FileBlobEmulator.Tests.Support;

/// <summary>
/// Ports for servers that are started later, and started again on the same ports. The system gives a port of its own
/// choice to any connection as soon as it is free, so these come from below its range, which begins at 32768 on Linux
/// and at 49152 on macOS and Windows. Every test process has a block for itself, and holds the first port of it to show
/// that. The tests of the web page do the same in e2e/ports.ts.
/// </summary>
internal static class TestPorts
{
    private const int First = 20000;
    private const int BlockSize = 500;
    private const int Blocks = 24;

    private static readonly Lock Taking = new();
    private static readonly TcpListener Claim = ClaimBlock();
    private static int _taken;

    public static List<int> Take(int count)
    {
        var ports = new List<int>();
        lock (Taking)
        {
            for (var tries = 0; ports.Count < count; tries++)
            {
                if (tries == BlockSize)
                    throw new InvalidOperationException("All ports of this test process are in use.");
                // A port comes up again only after all others, when the server that had it is long gone.
                var port = ((IPEndPoint)Claim.LocalEndpoint).Port + 1 + _taken++ % (BlockSize - 1);
                if (TryListen(port) is not { } listener)
                    continue;
                listener.Dispose();
                ports.Add(port);
            }
        }

        return ports;
    }

    private static TcpListener ClaimBlock() =>
        Enumerable.Range(0, Blocks).Select(block => TryListen(First + block * BlockSize)).FirstOrDefault(listener => listener is not null)
        ?? throw new InvalidOperationException("Too many test processes run at the same time.");

    private static TcpListener? TryListen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException)
        {
            listener.Dispose();
            return null;
        }
    }
}
