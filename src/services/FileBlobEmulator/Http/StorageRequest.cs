using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Http;

/// <summary>
/// A request parsed from the raw request line. Signatures cover the encoded path, so the decoded path that
/// ASP.NET Core offers is not enough.
/// </summary>
public sealed class StorageRequest
{
    private const string SecondarySuffix = "-secondary";

    private StorageRequest(HttpContext http, ServiceKind service, string rawPath, string rawQuery)
    {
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

    /// <summary>Encoded path exactly as sent, without the query.</summary>
    public string RawPath { get; }

    /// <summary>Lower-case names with still encoded values, in request order.</summary>
    public IReadOnlyList<(string Name, string Value)> RawQuery { get; }

    public string Account { get; private set; } = "";
    public bool IsSecondary { get; private set; }

    /// <summary>True when the account is in the host name instead of the path.</summary>
    public bool IsHostStyle { get; private set; }

    /// <summary>First path segment after the account: container, queue or table expression.</summary>
    public string? Resource { get; private set; }

    /// <summary>Everything after the first segment: blob name or message path.</summary>
    public string? Item { get; private set; }

    public string Method => Http.Request.Method;
    public CancellationToken Aborted => Http.RequestAborted;

    /// <summary>Base URL of the account as the client sees it.</summary>
    public string Endpoint =>
        $"{Http.Request.Scheme}://{Http.Request.Host}{(IsHostStyle ? "" : "/" + Account + (IsSecondary ? SecondarySuffix : ""))}";

    public static StorageRequest Parse(HttpContext http, ServiceKind service, string configuredAccount)
    {
        var target = http.Features.Get<IHttpRequestFeature>()!.RawTarget;
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && !target.StartsWith('/'))
            target = absolute.PathAndQuery;
        var question = target.IndexOf('?', StringComparison.Ordinal);
        var path = question < 0 ? target : target[..question];
        var request = new StorageRequest(http, service, path, question < 0 ? "" : target[(question + 1)..]);
        request.SplitPath(configuredAccount);
        return request;
    }

    /// <summary>The same request with the query of another one, for parts of a batch that share its token.</summary>
    public StorageRequest WithQueryOf(StorageRequest other)
    {
        var copy = new StorageRequest(Http, Service, RawPath, string.Join('&', other.RawQuery.Select(pair => $"{pair.Name}={pair.Value}")));
        (copy.Account, copy.IsSecondary, copy.IsHostStyle, copy.Resource, copy.Item) = (Account, IsSecondary, IsHostStyle, Resource, Item);
        return copy;
    }

    public string? Query(string name) => _query.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

    public bool HasQuery(string name) => _query.ContainsKey(name);

    /// <summary>Some SDKs send a space in a query value as a plus sign, for example in a SAS file name.</summary>
    public static string DecodeQueryValue(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    public string? Header(string name)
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
            var key = name[prefix.Length..];
            if (key.Length == 0 || !(char.IsAsciiLetter(key[0]) || key[0] == '_') || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new StorageException(400, "InvalidMetadata", $"The metadata name '{key}' is invalid. Names must be C# identifiers.");
            metadata[key] = value.ToString();
        }

        return metadata;
    }

    private static long? ParseLong(string? text, Func<StorageException> error)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : throw error();
    }

    private void SplitPath(string configuredAccount)
    {
        var rest = RawPath.TrimStart('/');
        var host = Http.Request.Host.Host;
        var label = host.Split('.')[0];
        IsHostStyle = host.Contains('.', StringComparison.Ordinal) && StripSecondary(label, out _)
            .Equals(configuredAccount, StringComparison.OrdinalIgnoreCase);
        string accountPart;
        if (IsHostStyle)
        {
            accountPart = label;
        }
        else
        {
            (accountPart, var remainder) = SplitFirst(rest);
            rest = remainder ?? "";
        }

        Account = StripSecondary(Uri.UnescapeDataString(accountPart), out var secondary);
        IsSecondary = secondary;
        var (first, second) = SplitFirst(rest);
        Resource = first.Length == 0 ? null : Uri.UnescapeDataString(first);
        Item = string.IsNullOrEmpty(second) ? null : Uri.UnescapeDataString(second);
    }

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

    private static List<(string, string)> ParseQuery(string query)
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
