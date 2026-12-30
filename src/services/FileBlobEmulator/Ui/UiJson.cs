using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Ui;

/// <summary>Reads and writes the JSON between the web page and this server.</summary>
internal static class UiJson
{
    private const long MaxBodySize = 64 * 1024;

    /// <summary>Returns null after it has answered a body that cannot be read.</summary>
    public static async Task<T?> ReadAsync<T>(HttpContext http, long maxSize = MaxBodySize) where T : class
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = maxSize;
        try
        {
            if (http.Request.HasJsonContentType() && await http.Request.ReadFromJsonAsync<T>(http.RequestAborted) is { } value)
                return value;
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            // Answered below.
        }

        await RefuseAsync(http, 400, "The request could not be read.");
        return null;
    }

    public static Task WriteAsync(HttpContext http, object value) => http.Response.WriteAsJsonAsync(value, http.RequestAborted);

    public static Task RefuseAsync(HttpContext http, int status, string message)
    {
        http.Response.StatusCode = status;
        return WriteAsync(http, new { error = message });
    }

    public static Task RefuseMethodAsync(HttpContext http) => RefuseAsync(http, 405, "This method is not supported here.");
}
