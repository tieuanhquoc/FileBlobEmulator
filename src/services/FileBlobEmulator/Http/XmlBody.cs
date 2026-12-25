using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FileBlobEmulator.Http;

/// <summary>Reads and writes the XML bodies of the Blob and Queue protocols.</summary>
internal static class XmlBody
{
    // Control bodies are small. The limit stops a client from filling memory with one.
    private const long MaxLength = 16 * 1024 * 1024;

    private static readonly XmlReaderSettings ReaderSettings = new()
        { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxLength };

    private static readonly XmlWriterSettings WriterSettings = new()
        { Encoding = new UTF8Encoding(false), CheckCharacters = false };

    /// <summary>Returns null for an empty body.</summary>
    public static async Task<XElement?> ReadAsync(StorageRequest request)
    {
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(request.Http.Request.Body, buffer, request.Aborted);
        if (buffer.Length == 0)
            return null;
        BodyChecksums.Verify(request, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        buffer.Position = 0;
        try
        {
            using var reader = XmlReader.Create(buffer, ReaderSettings);
            return await XElement.LoadAsync(reader, LoadOptions.PreserveWhitespace, request.Aborted);
        }
        catch (XmlException ex)
        {
            throw StorageException.InvalidXml("The XML specified is not syntactically valid. " + ex.Message);
        }
    }

    public static async Task WriteAsync(HttpContext http, int status, XElement root)
    {
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, WriterSettings))
            new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(writer);
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/xml";
        http.Response.ContentLength = buffer.Length;
        if (!HttpMethods.IsHead(http.Request.Method))
            await http.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), http.RequestAborted);
    }

    public static async Task CopyLimitedAsync(Stream source, MemoryStream target, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (target.Length + read > MaxLength)
                throw new StorageException(413, "RequestBodyTooLarge", "The request body is too large and exceeds the maximum permissible limit.");
            target.Write(buffer.AsSpan(0, read));
        }
    }

    public static string Rfc1123(DateTimeOffset time) => time.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Round-trip timestamp with seven fractional digits, as used by snapshots and access policies.</summary>
    public static string Iso8601(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
}
