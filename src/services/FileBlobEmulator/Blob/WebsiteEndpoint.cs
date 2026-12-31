using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Blob;

/// <summary>
/// The port of the static website. Everyone who can reach it can read the container $web, whatever its access level
/// is, and nothing else. Nothing in the request counts besides the path and the headers of plain HTTP. Only the main store
/// has a website, because the port does not say which store is meant.
/// </summary>
internal sealed class WebsiteEndpoint(
    StorageEngine storage, Accounts accounts, ServiceProperties properties, BlobProtocol blobs, ILogger<WebsiteEndpoint> logger)
{
    private static readonly ResourceKey Container = StoreScope.Main.Resource(Website.Container);
    private static readonly string[] Conditions = ["Range", "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since"];

    public async Task HandleAsync(HttpContext http)
    {
        try
        {
            await AnswerAsync(http);
        }
        catch (StorageException ex)
        {
            // Mostly a condition, such as 304 for a file the browser already has.
            foreach (var (name, value) in ex.Headers)
                http.Response.Headers[name] = value;
            await SayAsync(http, ex.Status, ex.Status == 304 ? null : ex.Message);
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested)
        {
            // The visitor left.
        }
        catch (StorageUnavailableException ex)
        {
            logger.LogError(ex, "The website can't be read because the storage is not available");
            await SayAsync(http, 503, "The storage is not available at the moment.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The website could not answer");
            await SayAsync(http, 500, "The server encountered an internal error.");
        }
    }

    private async Task AnswerAsync(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.Headers.Allow = "GET, HEAD";
            await SayAsync(http, 405, "A static website can only be read.");
            return;
        }

        if (await properties.WebsiteAsync(StoreScope.Main) is not { } website)
        {
            await SayAsync(http, 404, "The static website of this account is turned off. Turn it on in the properties of the Blob service.");
            return;
        }

        KeepPlainHeaders(http.Request.Headers);
        // Metadata, the lease and the source of a copy are for those who can read the container.
        http.Response.OnStarting(() =>
        {
            RemoveStorageHeaders(http.Response.Headers);
            return Task.CompletedTask;
        });
        var path = PathOf(http);
        var file = path.Length == 0 || path.EndsWith('/') ? website.IndexDocument is { } index ? path + index : null : path;
        if (await FindAsync(file, website.DefaultDocument) is { } found)
        {
            await blobs.ServeAsync(StorageRequest.ForBlob(http, accounts.Current, Container,found));
            return;
        }

        if (await FindAsync(website.NotFoundDocument) is not { } notFound)
        {
            await SayAsync(http, 404, "There is no such page.");
            return;
        }

        // They were meant for the page that is missing.
        foreach (var name in Conditions)
            http.Request.Headers.Remove(name);
        http.Response.StatusCode = 404;
        await blobs.ServeAsync(StorageRequest.ForBlob(http, accounts.Current, Container,notFound));
    }

    /// <summary>The first of these files that exists. A directory of Data Lake is no file.</summary>
    private async Task<string?> FindAsync(params string?[] names) => await storage.Database.ReadAsync(db =>
        db.FindContainer(Container) is { } container
            ? names.FirstOrDefault(name => name is not null && db.FindBlob(container.Id, name) is { IsDirectory: false })
            : null);

    /// <summary>From the raw target, because a name can contain an encoded slash.</summary>
    private static string PathOf(HttpContext http)
    {
        var target = http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        if (!target.StartsWith('/') && Uri.TryCreate(target, UriKind.Absolute, out var absolute))
            target = absolute.PathAndQuery;
        return Uri.UnescapeDataString(target.Split('?')[0].TrimStart('/'));
    }

    private static void KeepPlainHeaders(IHeaderDictionary headers)
    {
        RemoveStorageHeaders(headers);
        // HTTP allows more than the storage protocol. The whole file is a valid answer to every range.
        if (headers.ContainsKey("If-Range") || !ByteRange.TryParse(headers.Range, out _))
            headers.Remove("Range");
    }

    private static void RemoveStorageHeaders(IHeaderDictionary headers)
    {
        foreach (var name in headers.Keys.Where(name => name.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase)).ToList())
            headers.Remove(name);
    }

    private static async Task SayAsync(HttpContext http, int status, string? text)
    {
        if (http.Response.HasStarted)
        {
            // Part of the file is already out. Cutting the connection is the only way to signal failure.
            http.Abort();
            return;
        }

        http.Response.StatusCode = status;
        http.Response.ContentLength = null;
        if (text is null || HttpMethods.IsHead(http.Request.Method))
            return;
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync(text, http.RequestAborted);
    }
}
