using System.Globalization;
using System.Xml.Linq;

namespace FileBlobEmulator.Http;

/// <summary>Cross-origin rules from the service properties. Browsers need them to use SAS URLs directly.</summary>
internal static class Cors
{
    public static void AnswerPreflight(StorageRequest request, XElement properties)
    {
        var origin = request.Header("Origin") ?? throw StorageException.InvalidHeader("Origin", null);
        var method = request.Header("Access-Control-Request-Method") ??
                     throw StorageException.InvalidHeader("Access-Control-Request-Method", null);
        var headers = Split(request.Header("Access-Control-Request-Headers"));
        var rule = Rules(properties).FirstOrDefault(rule =>
                       MatchesOrigin(rule, origin) && MatchesMethod(rule, method) &&
                       headers.All(header => MatchesHeader(Split(rule.Element("AllowedHeaders")?.Value), header)))
                   ?? throw new StorageException(403, "CorsPreflightFailure",
                       "CORS not enabled or no matching rule found for this request.");

        var response = request.Http.Response.Headers;
        AllowOrigin(request, rule, origin);
        response.AccessControlAllowMethods = method;
        if (headers.Length > 0)
            response.AccessControlAllowHeaders = string.Join(',', headers);
        response.AccessControlMaxAge = rule.Element("MaxAgeInSeconds")?.Value ?? "0";
        request.Http.Response.StatusCode = 200;
    }

    public static void AddHeaders(StorageRequest request, XElement properties)
    {
        if (request.Header("Origin") is not { } origin)
            return;
        var rule = Rules(properties).FirstOrDefault(rule => MatchesOrigin(rule, origin) && MatchesMethod(rule, request.Method));
        if (rule is null)
            return;
        AllowOrigin(request, rule, origin);
        if (rule.Element("ExposedHeaders")?.Value is { Length: > 0 } exposed)
            request.Http.Response.Headers.AccessControlExposeHeaders = exposed;
    }

    public static void Validate(XElement properties)
    {
        var rules = Rules(properties).ToList();
        if (rules.Count > 5)
            throw StorageException.InvalidXml("At most five CORS rules are allowed.");
        foreach (var rule in rules)
        {
            if (string.IsNullOrEmpty(rule.Element("AllowedOrigins")?.Value) || string.IsNullOrEmpty(rule.Element("AllowedMethods")?.Value))
                throw StorageException.InvalidXml("AllowedOrigins and AllowedMethods are required in a CORS rule.");
            if (!int.TryParse(rule.Element("MaxAgeInSeconds")?.Value ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw StorageException.InvalidXml("MaxAgeInSeconds must be a non-negative number.");
        }
    }

    private static IEnumerable<XElement> Rules(XElement properties) => properties.Element("Cors")?.Elements("CorsRule") ?? [];

    private static void AllowOrigin(StorageRequest request, XElement rule, string origin)
    {
        var headers = request.Http.Response.Headers;
        var any = Split(rule.Element("AllowedOrigins")?.Value).Contains("*", StringComparer.Ordinal);
        headers.AccessControlAllowOrigin = any ? "*" : origin;
        if (any)
            return;
        headers.Vary = "Origin";
        headers.AccessControlAllowCredentials = "true";
    }

    private static bool MatchesOrigin(XElement rule, string origin) =>
        Split(rule.Element("AllowedOrigins")?.Value).Any(allowed =>
            allowed.Equals("*", StringComparison.Ordinal) || allowed.Equals(origin, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesMethod(XElement rule, string method) =>
        Split(rule.Element("AllowedMethods")?.Value).Contains(method, StringComparer.OrdinalIgnoreCase);

    private static bool MatchesHeader(string[] allowed, string header) =>
        allowed.Any(pattern => pattern.EndsWith('*')
            ? header.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : header.Equals(pattern, StringComparison.OrdinalIgnoreCase));

    private static string[] Split(string? list) =>
        list?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}
