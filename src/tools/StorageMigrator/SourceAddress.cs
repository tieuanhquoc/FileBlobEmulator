using Azure.Core;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;

namespace StorageMigrator;

/// <summary>
/// The clients for one side. Only services that the address names have one, because the SDK would make up an address in
/// Azure for the others and send the key there.
/// </summary>
internal sealed class SourceAddress
{
    private const string S3Scheme = "s3://";

    // Azurite refuses API versions that are newer than itself. This one is known to every version that has data worth moving.
    private const BlobClientOptions.ServiceVersion BlobVersion = BlobClientOptions.ServiceVersion.V2021_12_02;

    private static readonly (string Setting, string Service)[] Services =
        [("BlobEndpoint", "blob"), ("QueueEndpoint", "queue"), ("TableEndpoint", "table"), ("FileEndpoint", "file")];

    private SourceAddress()
    {
    }

    public BlobServiceClient? Blobs { get; private init; }

    /// <summary>Set instead of <see cref="Blobs"/> when the SAS opens one container.</summary>
    public BlobContainerClient? Container { get; private init; }

    public DataLakeServiceClient? Lake { get; private init; }
    public QueueServiceClient? Queues { get; private init; }
    public TableServiceClient? Tables { get; private init; }
    public ShareServiceClient? Shares { get; private init; }

    /// <summary>Tells one source or target from another. Contains no key and no SAS.</summary>
    public string Identity { get; private init; } = "";

    public static bool IsS3(string address) => address.StartsWith(S3Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>The bucket or container when the address names just one.</summary>
    public static string? SingleContainer(string address)
    {
        if (IsS3(address))
            return address[S3Scheme.Length..].Trim('/') is { Length: > 0 } bucket ? bucket : null;
        return Uri.TryCreate(address, UriKind.Absolute, out var url) && new BlobUriBuilder(url).BlobContainerName is { Length: > 0 } container ? container : null;
    }

    public static SourceAddress Parse(string address)
    {
        if (address.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(address, UriKind.Absolute, out var url))
            return FromUrl(url);
        var settings = address.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=', 2)).Where(part => part.Length == 2)
            .ToDictionary(part => part[0].Trim(), part => part[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var isDevelopment = settings.ContainsKey("UseDevelopmentStorage");
        var named = Services.Where(service => settings.ContainsKey(service.Setting)).Select(service => service.Service).ToHashSet(StringComparer.Ordinal);
        // Without any address, the account is one in Azure, which has all of them.
        bool Has(string service) => isDevelopment ? service is not "file" : named.Count == 0 || named.Contains(service);
        var blobs = Has("blob") ? new BlobServiceClient(address, BlobOptions()) : null;
        var shares = Has("file") ? new ShareServiceClient(address, new ShareClientOptions()) : null;
        return new SourceAddress
        {
            Blobs = blobs,
            Lake = Has("blob") ? new DataLakeServiceClient(address, LakeOptions()) : null,
            Queues = Has("queue") ? new QueueServiceClient(address, QueueOptions()) : null,
            Tables = Has("table") ? new TableServiceClient(address) : null,
            Shares = shares,
            Identity = Clean(blobs?.Uri ?? shares?.Uri) ?? string.Join(' ', named.Select(service => settings[service + "Endpoint"].Split('?')[0]))
        };
    }

    private static SourceAddress FromUrl(Uri url)
    {
        var parts = new BlobUriBuilder(url);
        if (parts.BlobName.Length > 0)
            throw new FormatException("The URL of the source names a blob. Use the URL of its container or of the account.");
        var lakeUrl = new DataLakeUriBuilder(url);
        lakeUrl.Host = lakeUrl.Host.Replace(".blob.", ".dfs.", StringComparison.Ordinal);
        var serviceUrl = new DataLakeUriBuilder(lakeUrl.ToUri()) { FileSystemName = "" }.ToUri();
        var isContainer = parts.BlobContainerName.Length > 0;
        return new SourceAddress
        {
            Blobs = isContainer ? null : new BlobServiceClient(url, BlobOptions()),
            Container = isContainer ? new BlobContainerClient(url, BlobOptions()) : null,
            Lake = new DataLakeServiceClient(serviceUrl, LakeOptions()),
            Identity = Clean(url)!
        };
    }

    private static string? Clean(Uri? url) => url?.GetLeftPart(UriPartial.Path).TrimEnd('/');

    private static BlobClientOptions BlobOptions() => WithRetry(new BlobClientOptions(BlobVersion));
    private static DataLakeClientOptions LakeOptions() => WithRetry(new DataLakeClientOptions(DataLakeClientOptions.ServiceVersion.V2021_12_02));
    private static QueueClientOptions QueueOptions() =>
        WithRetry(new QueueClientOptions(QueueClientOptions.ServiceVersion.V2021_12_02) { MessageEncoding = QueueMessageEncoding.None });

    /// <summary>Blobs that Azurite lost answer with a server error every time. Short pauses keep a source with many of them quick.</summary>
    private static T WithRetry<T>(T options) where T : ClientOptions
    {
        (options.Retry.Mode, options.Retry.Delay, options.Retry.MaxRetries) = (RetryMode.Exponential, TimeSpan.FromMilliseconds(200), 4);
        return options;
    }
}
