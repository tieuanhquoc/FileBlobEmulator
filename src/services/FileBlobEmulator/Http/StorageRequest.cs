using System.Globalization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Storage.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Http;

/// <summary>
/// A request parsed from the raw request line. Signatures cover the encoded path, so the decoded path that
/// ASP.NET Core offers is not enough.
/// </summary>
public sealed class StorageRequest
{
    private const string SecondarySuffix = "-secondary";
    private static readonly string[] MomentParameters = ["snapshot", "versionid", "sharesnapshot"];

    private StorageRequest(HttpContext http, ServiceKind service, string rawPath, string rawQuery, Mount? mount = null)
    {
        Mount = mount;
        Http = http;
        Service = service;
        RawPath = rawPath;
        RawQuery = ParseQuery(rawQuery);
        foreach (var (name, value) in RawQuery)
            _query[name] = DecodeQueryValue(value);
    }

    private readonly Dictionary<string, string> _query = new(StringComparer.OrdinalIgnoreCase);

    public HttpContext Http { get; }
    public ServiceKind Service { get; }
    public string RequestId { get; } = Guid.NewGuid().ToString();
    public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;

    /// <summary>Set when the account is in neither the host name nor the path.</summary>
    public Mount? Mount { get; }

    /// <summary>How a client may have written the name of a store or key when it signed the request.</summary>
    public IReadOnlyList<string> SigningNames(string name) => Mount is null ? [name] : [name, Mount.SigningName(name, Service)];

    /// <summary>Encoded path exactly as sent, without the query.</summary>
    public string RawPath { get; }

    /// <summary>Lower-case names with still encoded values, in request order.</summary>
    public IReadOnlyList<(string Name, string Value)> RawQuery { get; }

    /// <summary>What the client calls the store.</summary>
    public string Account { get; private set; } = "";

    /// <summary>The store that is meant, or null when this server has none of that name.</summary>
    public StoreScope? FoundStore { get; private set; }

    public StoreScope Store => FoundStore ??
        throw new StorageException(404, "ResourceNotFound", $"The storage account '{Account}' does not exist on this server.");

    /// <summary>The container, queue or share of this request, together with its store.</summary>
    public ResourceKey Key => Store.Resource(Resource);

    public bool IsSecondary { get; private set; }

    /// <summary>True when the account is not in the path.</summary>
    public bool IsHostStyle { get; private set; }

    /// <summary>First path segment after the account: container, queue or table expression.</summary>
    public string? Resource { get; private set; }

    /// <summary>Everything after the first segment: blob name or message path.</summary>
    public string? Item { get; private set; }

    public string Method => Http.Request.Method;
    public CancellationToken Aborted => Http.RequestAborted;

    /// <summary>Base URL of the account as the client sees it.</summary>
    public string Endpoint =>
        $"{Http.Request.Scheme}://{Http.Request.Host}{(IsHostStyle ? Mount?.Prefix : "/" + Account + (IsSecondary ? SecondarySuffix : ""))}";

    /// <summary>
    /// The address of a copy source for everyone who can read the copy. The signature of a SAS must not be kept.
    /// </summary>
    public string UrlWithoutToken()
    {
        var url = $"{Http.Request.Scheme}://{Http.Request.Host}{RawPath}";
        foreach (var name in MomentParameters)
        {
            if (Query(name) is { } moment)
                return $"{url}?{name}={Uri.EscapeDataString(moment)}";
        }

        return url;
    }

    /// <param name="http">The request.</param>
    /// <param name="service">The service it is for.</param>
    /// <param name="accounts">The stores of this server.</param>
    /// <param name="mount">Where the service starts, when the address does not say which store is meant.</param>
    /// <param name="assumed">The store in that case, for a request inside another one that has no credentials of its own.</param>
    public static StorageRequest Parse(HttpContext http, ServiceKind service, AccountDirectory accounts, Mount? mount = null, StoreScope? assumed = null)
    {
        var (path, query) = SplitTarget(http.Features.Get<IHttpRequestFeature>()!.RawTarget);
        var request = new StorageRequest(http, service, path, query, mount);
        request.SplitPath(accounts, assumed);
        return request;
    }

    /// <summary>The name in an Authorization header with a signature. Nothing is proven by it.</summary>
    public static string SignedName(string authorization) =>
        authorization[(authorization.IndexOf(' ', StringComparison.Ordinal) + 1)..].Split(':')[0];

    /// <summary>
    /// Sets the store of a request whose address does not have it, after its token has shown which one is meant. Has to
    /// happen before anything is read for the request.
    /// </summary>
    internal void EnterStore(AccountDirectory accounts, StoreScope store) => (FoundStore, Account) = (store, accounts.NameOf(store));

    /// <summary>Path and query of a request line, which may also contain a whole URL.</summary>
    public static (string Path, string Query) SplitTarget(string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && !target.StartsWith('/'))
            target = absolute.PathAndQuery;
        var question = target.IndexOf('?', StringComparison.Ordinal);
        return question < 0 ? (target, "") : (target[..question], target[(question + 1)..]);
    }

    /// <summary>A request for one blob that does not come from a storage client. It has no query.</summary>
    public static StorageRequest ForBlob(HttpContext http, AccountDirectory accounts, ResourceKey container, string name) =>
        new(http, ServiceKind.Blob, "", "")
        {
            FoundStore = container.Store, Account = accounts.NameOf(container.Store), Resource = container.Name, Item = name
        };

    /// <summary>
    /// Reads the single segment of the path as the name of a blob in the root container. Has to happen before the access
    /// is checked. Otherwise a token for a container would open the root blob that has the same name.
    /// </summary>
    public void AddressRootBlob(string rootContainer) => (Resource, Item) = (rootContainer, Resource);

    /// <summary>The same request with the query of another one, for parts of a batch that share its token.</summary>
    public StorageRequest WithQueryOf(StorageRequest other)
    {
        var copy = new StorageRequest(Http, Service, RawPath, string.Join('&', other.RawQuery.Select(pair => $"{pair.Name}={pair.Value}")), Mount);
        (copy.Account, copy.FoundStore, copy.IsSecondary, copy.IsHostStyle, copy.Resource, copy.Item) =
            (Account, FoundStore, IsSecondary, IsHostStyle, Resource, Item);
        return copy;
    }

    public string? Query(string name) => _query.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

    public bool HasQuery(string name) => _query.ContainsKey(name);

    /// <summary>
    /// The time in a query parameter that names a snapshot or a version, or null without the parameter. Anything else
    /// than a time is refused, because the storage uses other values for rows a client may not address.
    /// </summary>
    public string? MomentQuery(string name)
    {
        if (!HasQuery(name))
            return null;
        var text = Query(name);
        return DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? text
            : throw StorageException.InvalidQuery(name, text);
    }

    /// <summary>Some SDKs send a space in a query value as a plus sign, for example in a SAS file name.</summary>
    public static string DecodeQueryValue(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    /// <summary>The value of a header. An empty one counts as missing, because some clients send every option they have.</summary>
    public string? Header(string name) => SentHeader(name) is { Length: > 0 } value ? value : null;

    /// <summary>The value as it was sent, for the headers whose empty value clears what is stored.</summary>
    public string? SentHeader(string name)
    {
        var values = Http.Request.Headers[name];
        return values.Count == 0 ? null : values.ToString();
    }

    public long? LongHeader(string name) => ParseLong(Header(name), () => StorageException.InvalidHeader(name, Header(name)));
    public long? LongQuery(string name) => ParseLong(Query(name), () => StorageException.InvalidQuery(name, Query(name)));

    public DateTimeOffset? DateHeader(string name)
    {
        var text = Header(name);
        if (string.IsNullOrEmpty(text))
            return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToUniversalTime()
            : throw StorageException.InvalidHeader(name, text);
    }

    /// <summary>User metadata. Names keep the case the client sent.</summary>
    public Dictionary<string, string> Metadata()
    {
        const string prefix = "x-ms-meta-";
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Http.Request.Headers)
        {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            metadata[CheckMetadataName(name[prefix.Length..])] = value.ToString();
        }

        return metadata;
    }

    public static string CheckMetadataName(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name
            : throw new StorageException(400, "InvalidMetadata", $"The metadata name '{name}' is invalid. Names must be C# identifiers.");

    private static long? ParseLong(string? text, Func<StorageException> error)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : throw error();
    }

    private void SplitPath(AccountDirectory accounts, StoreScope? assumed)
    {
        var rest = RawPath.TrimStart('/');
        var host = Http.Request.Host.Host;
        if (Mount is not null)
        {
            IsHostStyle = true;
            // Only a part of a batch can lack the prefix. It is left without a store, which is refused.
            var isInside = Mount.Contains(Mount.Prefix, RawPath);
            rest = isInside ? RawPath[Mount.Prefix.Length..].TrimStart('/') : "";
            if (isInside)
                EnterStore(accounts, accounts.ReadSigningName(SignedName(Header("Authorization") ?? ""))?.Store ?? assumed ?? StoreScope.Main);
        }
        else if (host.Contains('.', StringComparison.Ordinal) && FindStoreOfLabel(accounts, host.Split('.')[0], out var isSecondary) is { } named)
        {
            // Clients write host names in lower case, whatever the account is called.
            (IsHostStyle, IsSecondary) = (true, isSecondary);
            EnterStore(accounts, named);
        }
        else
        {
            (var account, var remainder) = SplitFirst(rest);
            Account = StripSecondary(Uri.UnescapeDataString(account), out var secondary);
            (IsSecondary, FoundStore, rest) = (secondary, accounts.FindStore(Account), remainder ?? "");
        }

        var (first, second) = SplitFirst(rest);
        Resource = first.Length == 0 ? null : Uri.UnescapeDataString(first);
        Item = string.IsNullOrEmpty(second) ? null : Uri.UnescapeDataString(second);
    }

    /// <summary>The store in the first part of a host name, which can also be its secondary endpoint.</summary>
    public static StoreScope? FindStoreOfLabel(AccountDirectory accounts, string label, out bool isSecondary) =>
        accounts.FindStoreOfHost(StripSecondary(label, out isSecondary));

    private static string StripSecondary(string account, out bool secondary)
    {
        secondary = account.EndsWith(SecondarySuffix, StringComparison.OrdinalIgnoreCase);
        return secondary ? account[..^SecondarySuffix.Length] : account;
    }

    private static (string First, string? Remainder) SplitFirst(string path)
    {
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? (path, null) : (path[..slash], path[(slash + 1)..]);
    }

    /// <summary>Lower-case names with still encoded values.</summary>
    public static IReadOnlyList<(string Name, string Value)> ParseQuery(string query)
    {
        var pairs = new List<(string, string)>();
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var name = Uri.UnescapeDataString(equals < 0 ? part : part[..equals]).ToLowerInvariant();
            pairs.Add((name, equals < 0 ? "" : part[(equals + 1)..]));
        }

        return pairs;
    }
}
