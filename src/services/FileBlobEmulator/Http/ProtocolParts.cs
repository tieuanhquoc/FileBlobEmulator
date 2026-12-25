using System.Xml.Linq;

namespace FileBlobEmulator.Http;

/// <summary>Parameters, headers and XML parts that Blob and Queue have in common.</summary>
internal static class ProtocolParts
{
    private const int MaxListResults = 5000;

    public static int MaxResults(StorageRequest request) => request.LongQuery("maxresults") switch
    {
        null => MaxListResults,
        <= 0 => throw new StorageException(400, "OutOfRangeQueryParameterValue", "maxresults must be greater than zero."),
        { } value => (int)Math.Min(value, MaxListResults)
    };

    public static string[] Includes(StorageRequest request) => request.Query("include")?.Split(',', StringSplitOptions.TrimEntries) ?? [];

    public static XElement MetadataXml(Dictionary<string, string> metadata) =>
        new("Metadata", metadata.Select(pair => new XElement(pair.Key, pair.Value)));

    public static void WriteMetadataHeaders(IHeaderDictionary headers, Dictionary<string, string> metadata)
    {
        foreach (var (name, value) in metadata)
            headers["x-ms-meta-" + name] = value;
    }

    /// <summary>An element, or nothing when there is no value.</summary>
    public static XElement? Optional(string name, string? value) => string.IsNullOrEmpty(value) ? null : new XElement(name, value);

    public static StorageException Unsupported() =>
        new(400, "UnsupportedQueryParameter", "The combination of HTTP method and query parameters is not supported.");
}
