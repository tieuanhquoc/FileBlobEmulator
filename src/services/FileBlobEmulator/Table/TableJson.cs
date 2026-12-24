using System.Text.Encodings.Web;
using System.Text.Json;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Table;

/// <summary>JSON responses of the table service.</summary>
internal static class TableJson
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>$format wins over the Accept header. Plain JSON means minimal metadata.</summary>
    public static MetadataLevel LevelOf(StorageRequest request)
    {
        var format = request.Query("$format") ?? request.Header("Accept") ?? "";
        if (format.Contains("odata=nometadata", StringComparison.OrdinalIgnoreCase))
            return MetadataLevel.None;
        if (format.Contains("odata=fullmetadata", StringComparison.OrdinalIgnoreCase))
            return MetadataLevel.Full;
        return format.Contains("atom", StringComparison.OrdinalIgnoreCase) && !format.Contains("json", StringComparison.OrdinalIgnoreCase)
            ? throw new StorageException(415, "AtomFormatNotSupported", "Atom format is not supported.")
            : MetadataLevel.Minimal;
    }

    public static async Task WriteAsync(HttpContext http, int status, MetadataLevel level, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        await using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }

        var name = level switch { MetadataLevel.None => "nometadata", MetadataLevel.Full => "fullmetadata", _ => "minimalmetadata" };
        http.Response.StatusCode = status;
        http.Response.ContentType = $"application/json;odata={name};streaming=true;charset=utf-8";
        http.Response.ContentLength = buffer.Length;
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsHead(http.Request.Method))
            await http.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), http.RequestAborted);
    }

    public static void WriteError(Utf8JsonWriter json, StorageException error, string requestId)
    {
        json.WriteStartObject("odata.error");
        json.WriteString("code", error.Code);
        json.WriteStartObject("message");
        json.WriteString("lang", "en-US");
        json.WriteString("value", $"{error.Message}\nRequestId:{requestId}\nTime:{XmlBody.Iso8601(DateTimeOffset.UtcNow)}");
        json.WriteEndObject();
        json.WriteEndObject();
    }

    public static void WriteTable(Utf8JsonWriter json, string name, string endpoint, string account, MetadataLevel level)
    {
        if (level == MetadataLevel.Full)
        {
            json.WriteString("odata.type", account + ".Tables");
            json.WriteString("odata.id", $"{endpoint}/Tables('{name}')");
            json.WriteString("odata.editLink", $"Tables('{name}')");
        }

        json.WriteString("TableName", name);
    }

    public static void WriteEntity(Utf8JsonWriter json, EntityRow entity, StorageRequest request, string table, MetadataLevel level, string[]? select)
    {
        if (level != MetadataLevel.None)
        {
            if (level == MetadataLevel.Full)
            {
                json.WriteString("odata.type", $"{request.Account}.{table}");
                json.WriteString("odata.id", $"{request.Endpoint}/{Path(table, entity)}");
            }

            json.WriteString("odata.etag", entity.ETag);
            if (level == MetadataLevel.Full)
                json.WriteString("odata.editLink", Path(table, entity));
        }

        foreach (var name in select ?? ["PartitionKey", "RowKey", "Timestamp", .. entity.Properties.Keys])
        {
            // Asking for a property that an entity does not have returns null, not an error.
            if (entity.Find(name) is not { } value)
                json.WriteNull(name);
            else
                value.Write(json, name, name is "Timestamp" && level == MetadataLevel.Minimal ? MetadataLevel.None : level);
        }
    }

    public static string Path(string table, EntityRow entity) => $"{table}(PartitionKey='{Key(entity.PartitionKey)}',RowKey='{Key(entity.RowKey)}')";

    private static string Key(string value) => Uri.EscapeDataString(value.Replace("'", "''", StringComparison.Ordinal));
}
