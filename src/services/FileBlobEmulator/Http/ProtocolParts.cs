using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace FileBlobEmulator.Http;

/// <summary>Parameters, headers and XML parts that several services have in common.</summary>
internal static class ProtocolParts
{
    private const int MaxListResults = 5000;

    public static int MaxResults(StorageRequest request) => request.LongQuery("maxresults") switch
    {
        null => MaxListResults,
        <= 0 => throw new StorageException(400, "OutOfRangeQueryParameterValue", "maxresults must be greater than zero."),
        { } value => (int)Math.Min(value, MaxListResults)
    };

    /// <summary>What a listing should contain. A value the operation does not know is refused, because the answer would lack it.</summary>
    public static HashSet<string> Includes(StorageRequest request, params ReadOnlySpan<string> known)
    {
        var includes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in request.Query("include")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [])
        {
            var isKnown = false;
            foreach (var name in known)
                isKnown |= name.Equals(value, StringComparison.OrdinalIgnoreCase);
            if (!isKnown)
                throw StorageException.InvalidQuery("include", value);
            includes.Add(value);
        }

        return includes;
    }

    public static XElement MetadataXml(Dictionary<string, string> metadata) =>
        new("Metadata", metadata.Select(pair => new XElement(pair.Key, pair.Value)));

    public static void WriteMetadataHeaders(IHeaderDictionary headers, Dictionary<string, string> metadata)
    {
        foreach (var (name, value) in metadata)
            headers["x-ms-meta-" + name] = value;
    }

    /// <summary>An element, or nothing when there is no value.</summary>
    public static XElement? Optional(string name, string? value) => string.IsNullOrEmpty(value) ? null : new XElement(name, value);

    /// <summary>Names may hold characters that XML cannot carry. The protocol then sends them percent-encoded.</summary>
    public static XElement NameXml(string element, string name) => IsXmlText(name)
        ? new XElement(element, name)
        : new XElement(element, new XAttribute("Encoded", "true"), Uri.EscapeDataString(name));

    // A carriage return is legal XML but every parser turns it into a line feed.
    private static bool IsXmlText(string text)
    {
        try
        {
            XmlConvert.VerifyXmlChars(text);
            return !text.Contains('\r', StringComparison.Ordinal);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    public static bool IsTrue(StorageRequest request, string name) =>
        string.Equals(request.Header(name), "true", StringComparison.OrdinalIgnoreCase);

    public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static void WriteVersionHeaders(HttpResponse response, string etag, DateTimeOffset lastModified)
    {
        response.Headers.ETag = etag;
        response.Headers.LastModified = XmlBody.Rfc1123(lastModified);
    }

    public static void RequireEmptyBody(StorageRequest request)
    {
        if (request.Http.Request.ContentLength is not (null or 0))
            throw StorageException.InvalidHeader("Content-Length", request.Header("Content-Length"));
    }

    public static StorageException Unsupported() =>
        new(400, "UnsupportedQueryParameter", "The combination of HTTP method and query parameters is not supported.");
}
