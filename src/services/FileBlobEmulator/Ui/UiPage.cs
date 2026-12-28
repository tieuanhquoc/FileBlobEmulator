using Microsoft.Extensions.FileProviders;

namespace FileBlobEmulator.Ui;

/// <summary>
/// The files of the web page. They are built from src/web/storage-ui and lie next to the program. A build without them
/// works, it only has no page.
/// </summary>
internal static class UiPage
{
    private const string AssetsPath = "/assets";

    private const string MissingText =
        "The web page is not part of this build. Run \"pnpm install\" and \"pnpm build\" in src/web/storage-ui, then build the server again.\n" +
        "The storage services are not affected.";

    public static void Map(IApplicationBuilder app)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "ui");
        var index = Path.Combine(directory, "index.html");
        var hasPage = File.Exists(index);
        app.Use((HttpContext http, Func<Task> next) => http.RequestServices.GetRequiredService<UiEndpoint>().HandleAsync(http, next));
        if (hasPage)
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(directory),
                // The names of these files contain a hash of their content.
                OnPrepareResponse = file => file.Context.Response.Headers.CacheControl =
                    file.Context.Request.Path.StartsWithSegments(AssetsPath, StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache"
            });
        }

        app.Run(async http =>
        {
            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            if (!hasPage || http.Request.Path.StartsWithSegments(AssetsPath, StringComparison.Ordinal))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await http.Response.WriteAsync(hasPage ? "Not found" : MissingText, http.RequestAborted);
                return;
            }

            // Every other address is a view of the page, which reads the address itself.
            http.Response.ContentType = "text/html; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            await http.Response.SendFileAsync(index, http.RequestAborted);
        });
    }
}
