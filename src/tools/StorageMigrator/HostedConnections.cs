using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using Amazon.Runtime;

namespace StorageMigrator;

/// <summary>
/// The connections when a server runs this tool for someone at its web page. That person chooses the address of the
/// source, and is not the owner of the machine.
/// </summary>
internal sealed class HostedConnections : IDisposable
{
    // Every program on a machine in a cloud can ask these addresses for its identity and keys, without a password.
    private static readonly IPNetwork[] Reserved =
    [
        IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("fe80::/10"),
        // Amazon, Google and Oracle with IPv6, Azure, Alibaba.
        IPNetwork.Parse("fd00:ec2::/32"), IPNetwork.Parse("fd20:ce::/32"), IPNetwork.Parse("fd00:c1::/32"),
        IPNetwork.Parse("168.63.129.16/32"), IPNetwork.Parse("100.100.100.200/32")
    ];

    /// <param name="targetCertificate">SHA-256 of the certificate of the target, which seldom is valid for its local address.</param>
    public HostedConnections(string? targetCertificate)
    {
        Source = new HttpClient(new SocketsHttpHandler
        {
            // With a proxy, only the address of the proxy could be looked at.
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(15), ConnectCallback = ConnectToSourceAsync
        });
        Target = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == SslPolicyErrors.None ||
                    (certificate is not null && certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(targetCertificate, StringComparison.OrdinalIgnoreCase))
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public HttpClient Source { get; }
    public HttpClient Target { get; }

    /// <summary>The connections to the source for the SDK of AWS.</summary>
    public HttpClientFactory SourceFactory => new SharedClient(Source);

    public void Dispose()
    {
        Source.Dispose();
        Target.Dispose();
    }

    /// <summary>Looks at the address itself, because any host name can lead to it.</summary>
    private static async ValueTask<Stream> ConnectToSourceAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        if (addresses.Any(IsReserved))
            throw new HttpRequestException($"{context.DnsEndPoint.Host} is an address that machines in a cloud use for themselves, not a storage service");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsReserved(IPAddress address)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        // Without the number of the network card, which a link-local address can have.
        if (plain.AddressFamily == AddressFamily.InterNetworkV6)
            plain = new IPAddress(plain.GetAddressBytes());
        return Array.Exists(Reserved, network => network.Contains(plain));
    }

    private sealed class SharedClient(HttpClient client) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => client;
        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;
    }
}
