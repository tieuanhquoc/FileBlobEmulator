using System.Xml.Linq;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Blob;

/// <summary>The static website of the account, as the service properties describe it.</summary>
/// <param name="IndexDocument">Name of the file that stands for a directory.</param>
/// <param name="DefaultDocument">Path of the file to answer with when there is none, as if it was the one asked for.</param>
/// <param name="NotFoundDocument">Path of the file to send with status 404.</param>
public sealed record Website(string? IndexDocument, string? DefaultDocument, string? NotFoundDocument)
{
    public const string Container = "$web";
    public const string Element = "StaticWebsite";

    private const string Enabled = "Enabled", Index = "IndexDocument", Default = "DefaultIndexDocumentPath", NotFound = "ErrorDocument404Path";

    /// <summary>Reads the setting. Null when the website is turned off.</summary>
    public static Website? Load(XElement? element) => string.Equals(element?.Element(Enabled)?.Value, "true", StringComparison.OrdinalIgnoreCase)
        ? new Website(Text(element!, Index), Text(element!, Default)?.TrimStart('/'), Text(element!, NotFound)?.TrimStart('/'))
        : null;

    /// <summary>Refuses a setting that would not do what it says.</summary>
    public static void Validate(XElement element)
    {
        if (element.Elements().FirstOrDefault(child => child.Name.LocalName is not (Enabled or Index or Default or NotFound)) is { } unknown)
            throw StorageException.InvalidXml($"Unknown element '{unknown.Name.LocalName}' in {Element}.");
        if (!bool.TryParse(element.Element(Enabled)?.Value, out _))
            throw StorageException.InvalidXml($"{Enabled} of {Element} has to be true or false.");
        if (Text(element, Index) is not null && Text(element, Default) is not null)
            throw StorageException.InvalidXml($"{Index} and {Default} exclude each other.");
    }

    private static string? Text(XElement element, string name) => element.Element(name)?.Value is { Length: > 0 } value ? value : null;
}
