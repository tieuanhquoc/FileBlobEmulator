using FileBlobEmulator.Http;

namespace FileBlobEmulator.Hosting;

/// <summary>A part of the server that answers requests.</summary>
public enum SiteKind
{
    Storage,
    Page,
    Website
}

/// <summary>What a request is addressed to.</summary>
/// <param name="Kind">The part of the server.</param>
/// <param name="Service">Which storage service, only for <see cref="SiteKind.Storage"/>.</param>
public readonly record struct Site(SiteKind Kind, ServiceKind Service = default);

/// <summary>
/// One port for everything, where the host name decides instead of the port. The names are built like those of Azure,
/// so that every SDK reads them correctly. A path such as /blob/account would not do: clients take the first segment
/// for the container, and a proxy that removes it breaks the signature.
/// </summary>
/// <param name="Port">The port the server listens on. A proxy can publish it under another one.</param>
/// <param name="Address">How clients reach the gateway. The name itself shows the web page.</param>
/// <param name="Account">The account that is the first part of the other names.</param>
public sealed record Gateway(int Port, Uri Address, string Account)
{
    /// <summary>
    /// The end of the names, for the EndpointSuffix of a connection string. The SDK for Python finds the account in a
    /// name only when "core" follows the service, like in myaccount.blob.core.windows.net.
    /// </summary>
    public string Suffix => "core." + Address.Host;

    private static readonly Dictionary<string, Site> Sites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["blob"] = new Site(SiteKind.Storage, ServiceKind.Blob),
        // Data Lake has a name of its own for the data of blobs.
        ["dfs"] = new Site(SiteKind.Storage, ServiceKind.Blob),
        ["queue"] = new Site(SiteKind.Storage, ServiceKind.Queue),
        ["table"] = new Site(SiteKind.Storage, ServiceKind.Table),
        ["file"] = new Site(SiteKind.Storage, ServiceKind.File),
        ["web"] = new Site(SiteKind.Website)
    };

    /// <summary>What a host name stands for, or null when it is none of this gateway.</summary>
    public Site? Find(string host)
    {
        if (host.Equals(Address.Host, StringComparison.OrdinalIgnoreCase))
            return new Site(SiteKind.Page);
        var suffix = "." + Suffix;
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return null;
        var labels = host[..^suffix.Length].Split('.');
        return labels.Length == 2 && StorageRequest.IsAccountLabel(labels[0], Account) && Sites.TryGetValue(labels[1], out var site)
            ? site
            : null;
    }

    /// <summary>The address of a service for clients. It has the account in its name.</summary>
    public string EndpointOf(ServiceKind kind)
    {
        // The first one, which is blob and not dfs.
        var name = Sites.First(site => site.Value == new Site(SiteKind.Storage, kind)).Key;
        return $"{Address.Scheme}://{Account}.{name}.{Suffix}{(Address.IsDefaultPort ? "" : $":{Address.Port}")}";
    }

    /// <summary>
    /// A proxy that ends HTTPS passes requests on without it, and the address says that clients use it. A proxy that
    /// accepts plain HTTP too can say so with its header, which only ever makes the server stricter.
    /// </summary>
    public void RestoreScheme(HttpRequest request)
    {
        var forwarded = request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim();
        if (Address.Scheme == Uri.UriSchemeHttps && !forwarded.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            request.Scheme = Uri.UriSchemeHttps;
    }
}
