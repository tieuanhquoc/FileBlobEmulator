using System.Security.Cryptography;
using System.Text;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

/// <summary>
/// SharedKey and SharedKeyLite signatures.
/// The layouts follow the public protocol description and Azurite (MIT, https://github.com/Azure/Azurite).
/// </summary>
internal static class SharedKey
{
    private static readonly string[] StandardHeaders =
    [
        "Content-Encoding", "Content-Language", "Content-Length", "Content-MD5", "Content-Type", "Date",
        "If-Modified-Since", "If-Match", "If-None-Match", "If-Unmodified-Since", "Range"
    ];

    public static bool IsValid(StorageRequest request, string scheme, string signature, IReadOnlyList<byte[]> keys)
    {
        // SDKs sort header names either by character code or linguistically. The two differ only when a metadata
        // name contains an underscore, so both orders are accepted.
        return new[] { StringComparer.Ordinal, StringComparer.InvariantCulture }
            .Select(order => TextToSign(request, scheme, order))
            .Distinct(StringComparer.Ordinal)
            .Any(text => keys.Any(key => Matches(Sign(key, text), signature)));
    }

    private static string TextToSign(StorageRequest request, string scheme, StringComparer order)
    {
        var lite = scheme.Equals("SharedKeyLite", StringComparison.OrdinalIgnoreCase);
        return (request.Service, lite) switch
        {
            (ServiceKind.Table, true) => $"{SignedDate(request)}\n{ShortResource(request)}",
            (ServiceKind.Table, false) =>
                $"{request.Method}\n{request.Header("Content-MD5")}\n{request.Header("Content-Type")}\n{SignedDate(request)}\n{ShortResource(request)}",
            (_, true) =>
                $"{request.Method}\n{request.Header("Content-MD5")}\n{request.Header("Content-Type")}\n{DateUnlessStorageDate(request)}\n{StorageHeaders(request, order)}{ShortResource(request)}",
            _ => FullText(request, order)
        };
    }

    public static string Sign(byte[] key, string text) => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));

    /// <summary>Compares in constant time, so the response time does not reveal how much of a guess was right.</summary>
    public static bool Matches(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static string FullText(StorageRequest request, StringComparer order)
    {
        var text = new StringBuilder(request.Method).Append('\n');
        foreach (var name in StandardHeaders)
        {
            var value = name switch
            {
                "Date" => DateUnlessStorageDate(request),
                "Content-Length" when string.Equals(request.Header(name), "0", StringComparison.Ordinal) => "",
                _ => request.Header(name)
            };
            text.Append(value).Append('\n');
        }

        text.Append(StorageHeaders(request, order)).Append('/').Append(request.Account).Append(request.RawPath);
        foreach (var group in request.RawQuery.GroupBy(pair => pair.Name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var values = group.Select(pair => StorageRequest.DecodeQueryValue(pair.Value))
                .Order(StringComparer.Ordinal);
            text.Append('\n').Append(group.Key).Append(':').AppendJoin(',', values);
        }

        return text.ToString();
    }

    private static string StorageHeaders(StorageRequest request, StringComparer order)
    {
        var text = new StringBuilder();
        var headers = request.Http.Request.Headers
            .Where(header => header.Key.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase))
            .Select(header => (Name: header.Key.ToLowerInvariant(), Value: header.Value.ToString()))
            .OrderBy(header => header.Name, order);
        foreach (var (name, value) in headers)
            text.Append(name).Append(':').Append(value.TrimStart()).Append('\n');
        return text.ToString();
    }

    private static string ShortResource(StorageRequest request)
    {
        var comp = request.RawQuery.FirstOrDefault(pair => pair.Name.Equals("comp", StringComparison.Ordinal)).Value;
        return $"/{request.Account}{request.RawPath}{(comp is null ? "" : "?comp=" + comp)}";
    }

    private static string? DateUnlessStorageDate(StorageRequest request) =>
        request.Header("x-ms-date") is null ? request.Header("Date") : "";

    private static string? SignedDate(StorageRequest request) => request.Header("x-ms-date") ?? request.Header("Date");
}
