using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FileBlobEmulator.Tests.Support;

/// <summary>What happens to the connection when the server commits its next change.</summary>
public enum CommitFault
{
    None,

    /// <summary>The database never gets the commit.</summary>
    CutBefore,

    /// <summary>The database commits, but the answer is lost.</summary>
    CutAfter,

    /// <summary>The connection is gone for the server, while the commit reaches the database seconds later.</summary>
    Delay
}

/// <summary>A network between the server and its database that breaks on demand.</summary>
public sealed class FaultProxy : IAsyncDisposable
{
    public static readonly TimeSpan CommitDelay = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan ReplyTime = TimeSpan.FromMilliseconds(500);

    private readonly string _host;
    private readonly int _port;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<Link, bool> _links = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private volatile TaskCompletionSource _gate = new();
    private int _nextCommit;
    private RequestFault? _requestFault;
    private int _faults;

    public FaultProxy(string host, int port)
    {
        _host = host;
        _port = port;
        Thaw();
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The database cannot be reached. Connections that are open stay open.</summary>
    public bool IsDown { get; set; }

    /// <summary>How often a fault for one commit or one request took effect.</summary>
    public int Faults => _faults;

    public void BreakNextCommit(CommitFault fault) => Interlocked.Exchange(ref _nextCommit, (int)fault);

    /// <summary>The next request that contains the text arrives, but its answer is lost.</summary>
    public void LoseReplyTo(string text) => Volatile.Write(ref _requestFault, new RequestFault(Encoding.ASCII.GetBytes(text), null));

    /// <summary>The next request that contains the text does not arrive. The client gets this answer instead.</summary>
    public void ReplyTo(string text, string reply) =>
        Volatile.Write(ref _requestFault, new RequestFault(Encoding.ASCII.GetBytes(text), Encoding.ASCII.GetBytes(reply)));

    /// <summary>Holds back everything in both directions until <see cref="Thaw"/>, without closing a connection.</summary>
    public void Freeze() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Thaw() => _gate.TrySetResult();

    public void CutAll()
    {
        foreach (var link in _links.Keys)
            link.Close();
    }

    /// <summary>
    /// Breaks the connection again and again while clients work, until they have enough done. After a fixed time only, a
    /// server with a slow database has done hardly anything, and the test proves nothing.
    /// </summary>
    /// <param name="server">The server behind the connection. It has to survive this.</param>
    /// <param name="atLeast">How long to go on also when enough is done.</param>
    /// <param name="isEnough">Whether the test can prove something with what has been done.</param>
    public async Task BreakDuringWorkAsync(EmulatorProcess server, TimeSpan atLeast, Func<bool> isEnough)
    {
        var watch = Stopwatch.StartNew();
        // The test itself complains when there was too little work.
        while (watch.Elapsed < atLeast || (!isEnough() && watch.Elapsed < TimeSpan.FromMinutes(2)))
        {
            await Task.Delay(Random.Shared.Next(20, 400));
            IsDown = Random.Shared.Next(3) == 0;
            CutAll();
            server.EnsureRunning();
        }

        IsDown = false;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        Thaw();
        _listener.Stop();
        CutAll();
        await _accepting;
        _listener.Dispose();
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                if (IsDown)
                {
                    client.Dispose();
                    continue;
                }

                var link = new Link(this, client, new TcpClient { NoDelay = true });
                _links[link] = true;
                _ = link.RunAsync(_host, _port).ContinueWith(_ => _links.TryRemove(link, out bool _), TaskScheduler.Default);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopping, or a client that went away before it was accepted.
            }
        }
    }

    private CommitFault TakeFault()
    {
        var fault = (CommitFault)Interlocked.Exchange(ref _nextCommit, (int)CommitFault.None);
        if (fault != CommitFault.None)
            Interlocked.Increment(ref _faults);
        return fault;
    }

    private RequestFault? TakeRequestFault(ReadOnlySpan<byte> data)
    {
        var fault = Volatile.Read(ref _requestFault);
        if (fault is null || data.IndexOf(fault.Text) < 0 || Interlocked.CompareExchange(ref _requestFault, null, fault) != fault)
            return null;
        Interlocked.Increment(ref _faults);
        return fault;
    }

    private sealed record RequestFault(byte[] Text, byte[]? Reply);

    private sealed class Link(FaultProxy proxy, TcpClient client, TcpClient server)
    {
        private static readonly byte[][] CommitTexts = [Encoding.ASCII.GetBytes("COMMIT"), Encoding.Unicode.GetBytes("COMMIT")];
        private static readonly byte[][] WriterTexts = [Encoding.ASCII.GetBytes("UPDATE writer"), Encoding.Unicode.GetBytes("UPDATE writer")];

        private byte[]? _preparedCommit;
        private bool _isWriter;
        private volatile bool _swallowReply;
        private volatile bool _keepServer;

        public async Task RunAsync(string host, int port)
        {
            try
            {
                client.NoDelay = true;
                await server.ConnectAsync(host, port);
                await Task.WhenAny(SendAsync(), ReceiveAsync());
            }
            catch (SocketException)
            {
                // The database refuses connections, which the server has to notice as well.
            }

            client.Close();
            if (!_keepServer)
                server.Close();
        }

        public void Close()
        {
            client.Close();
            server.Close();
        }

        private async Task SendAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (await client.GetStream().ReadAsync(buffer) is > 0 and var count)
                {
                    await proxy._gate.Task;
                    var data = buffer.AsMemory(0, count);
                    if (proxy.TakeRequestFault(data.Span) is { } fault)
                    {
                        _swallowReply = true;
                        if (fault.Reply is not null)
                        {
                            await client.GetStream().WriteAsync(fault.Reply);
                            // Closing at once would throw away the answer together with the rest of the request.
                            await Task.Delay(ReplyTime);
                            return;
                        }
                    }

                    if (IsCommitOfWriter(data.Span))
                    {
                        switch (proxy.TakeFault())
                        {
                            case CommitFault.CutBefore:
                                return;
                            case CommitFault.CutAfter:
                                _swallowReply = true;
                                break;
                            case CommitFault.Delay:
                                _keepServer = true;
                                _ = CommitLaterAsync(data.ToArray());
                                return;
                            default:
                                break;
                        }
                    }

                    await server.GetStream().WriteAsync(data);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed by one of the two sides.
            }
        }

        private async Task ReceiveAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (await server.GetStream().ReadAsync(buffer) is > 0 and var count)
                {
                    if (_swallowReply)
                        return;
                    await proxy._gate.Task;
                    await client.GetStream().WriteAsync(buffer.AsMemory(0, count));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed by one of the two sides.
            }
        }

        private async Task CommitLaterAsync(byte[] commit)
        {
            await Task.Delay(CommitDelay);
            try
            {
                await server.GetStream().WriteAsync(commit);
                await Task.Delay(CommitDelay);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The test is over.
            }

            server.Close();
        }

        private bool IsCommitOfWriter(ReadOnlySpan<byte> data)
        {
            _isWriter |= Contains(data, WriterTexts);
            // PostgreSQL prepares statements: "name 0 COMMIT 0" once, and only the name from then on.
            var text = data.IndexOf("\0COMMIT\0"u8);
            if (text > 0)
            {
                var start = data[..text].LastIndexOfAnyExceptInRange((byte)'!', (byte)'~') + 1;
                if (start < text)
                    _preparedCommit = [0, .. data[start..text], 0];
            }

            return _isWriter && (Contains(data, CommitTexts) || (_preparedCommit is not null && data.IndexOf(_preparedCommit) >= 0));
        }

        private static bool Contains(ReadOnlySpan<byte> data, byte[][] texts)
        {
            foreach (var text in texts)
            {
                if (data.IndexOf(text) >= 0)
                    return true;
            }

            return false;
        }
    }
}
