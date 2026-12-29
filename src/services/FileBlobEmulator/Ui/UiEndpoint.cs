using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using Microsoft.AspNetCore.Http.Features;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;

namespace FileBlobEmulator.Ui;

/// <summary>
/// The port of the web page. It serves the page, signs people in, and passes their requests on to the storage services.
/// Data takes the same way as on the other ports, only the proof of access is a session instead of a signature.
/// </summary>
internal sealed class UiEndpoint(StorageDispatcher dispatcher, StorageEngine storage, ServerOptions options, UiSessions sessions, MigrationRunner migration)
{
    private const string ApiPrefix = "/api/";
    private const string SignedVersion = "2025-11-05";
    private const string BlobPermissions = "racwd";
    private const string ContainerPermissions = "racwdl";
    private const int MaxHours = 24 * 365;
    private const long MaxBodySize = 64 * 1024;

    // With a line for everything that is copied.
    private const long MaxMigrationSize = 8 * 1024 * 1024;

    // Everything the page needs comes from this server.
    private const string PagePolicy =
        "default-src 'none'; script-src {0}; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; " +
        "connect-src 'self'; media-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    // Stored content belongs to someone else. Opened as a page it must not run with the session of the person who looks at it.
    private const string ContentPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";

    private static readonly Grant AccountAccess = new(HasAccountKey: true);

    private static readonly (string Prefix, ServiceKind Kind)[] Services =
        [("blob", ServiceKind.Blob), ("queue", ServiceKind.Queue), ("table", ServiceKind.Table), ("file", ServiceKind.File)];

    public async Task HandleAsync(HttpContext http, Func<Task> servePage)
    {
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        // Below a prefix, the rest of the origin is stored content, which must not become a script of the page.
        headers.ContentSecurityPolicy = PagePolicy.Replace("{0}",
            http.Request.PathBase.HasValue ? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}/assets/" : "'self'", StringComparison.Ordinal);

        // The raw target, because names of blobs may contain encoded slashes.
        var target = http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        if (!target.StartsWith(ApiPrefix, StringComparison.Ordinal))
        {
            await servePage();
            return;
        }

        headers.CacheControl = "no-store";
        var route = target[ApiPrefix.Length..];
        if (!IsFromThisPage(http.Request, route))
        {
            await RefuseAsync(http, 403, "This request does not come from the storage page.");
            return;
        }

        if (route is "session")
        {
            await HandleSessionAsync(http);
            return;
        }

        if (!sessions.IsActive(http.Request.Cookies[CookieName(http.Request)]))
        {
            await RefuseAsync(http, 401, "Sign in first.");
            return;
        }

        await HandleSignedInAsync(http, route);
    }

    private async Task HandleSignedInAsync(HttpContext http, string route)
    {
        if (route is "sas" && HttpMethods.IsPost(http.Request.Method))
        {
            await CreateSasAsync(http);
            return;
        }

        if (route is "buckets" && storage.Places is { } places)
        {
            await HandleBucketsAsync(http, places);
            return;
        }

        if (migration.IsAvailable && route is "migration")
        {
            await HandleMigrationAsync(http);
            return;
        }

        if (migration.IsAvailable && route is "migration/problems" && HttpMethods.IsGet(http.Request.Method))
        {
            await SendProblemsAsync(http);
            return;
        }

        foreach (var (prefix, kind) in Services)
        {
            if (!route.StartsWith(prefix + "/", StringComparison.Ordinal))
                continue;
            await ForwardAsync(http, kind, route[prefix.Length..]);
            return;
        }

        await RefuseAsync(http, 404, "There is nothing at this address.");
    }

    private async Task ForwardAsync(HttpContext http, ServiceKind kind, string target)
    {
        if (HttpMethods.IsOptions(http.Request.Method))
        {
            // The rules of the storage services say who may call their ports. They must not open this one.
            await RefuseAsync(http, 403, "Other sites cannot use this port.");
            return;
        }

        http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = target;
        http.Request.Headers.Remove("Origin");
        // The account is always in the path here, whatever name this server is reached by.
        http.Request.Host = http.Request.Host.Port is { } port ? new HostString("localhost", port) : new HostString("localhost");
        if (kind == ServiceKind.File)
        {
            // Without these, "a." means the file "a". The page always means the name it shows, and its links to download a
            // file or to show a picture cannot send headers.
            http.Request.Headers["x-ms-allow-trailing-dot"] = "true";
            http.Request.Headers["x-ms-source-allow-trailing-dot"] = "true";
        }

        var isNavigation = string.Equals(http.Request.Headers["Sec-Fetch-Mode"], "navigate", StringComparison.Ordinal);
        http.Response.OnStarting(() =>
        {
            http.Response.Headers.ContentSecurityPolicy = ContentPolicy;
            if (isNavigation && http.Response.StatusCode < 300)
            {
                // Keeps a file name that was stored with the blob.
                if (!ContentDispositionHeaderValue.TryParse(http.Response.Headers.ContentDisposition.ToString(), out var disposition))
                    disposition = new ContentDispositionHeaderValue("attachment");
                disposition.DispositionType = "attachment";
                http.Response.Headers.ContentDisposition = disposition.ToString();
            }

            return Task.CompletedTask;
        });
        await dispatcher.HandleAsync(http, kind, AccountAccess);
    }

    private async Task HandleSessionAsync(HttpContext http)
    {
        var name = CookieName(http.Request);
        var token = http.Request.Cookies[name];
        switch (http.Request.Method)
        {
            case "GET":
                await http.Response.WriteAsJsonAsync(Describe(http, sessions.IsActive(token)), http.RequestAborted);
                return;
            case "DELETE":
                sessions.End(token);
                http.Response.Cookies.Delete(name, new CookieOptions { Path = CookiePath(http.Request) });
                await http.Response.WriteAsJsonAsync(Describe(http, false), http.RequestAborted);
                return;
            case "POST":
                break;
            default:
                await RefuseAsync(http, 405, "This method is not supported here.");
                return;
        }

        if (await ReadAsync<SignIn>(http) is not { } input)
            return;
        // Compared as bytes, because the same key can be written in more than one way.
        var key = new byte[input.Key?.Length ?? 0];
        var isKnown = Convert.TryFromBase64String(input.Key ?? "", key, out var length) &&
                      options.Account.Keys.Any(known => CryptographicOperations.FixedTimeEquals(known, key.AsSpan(0, length)));
        if (!isKnown || (input.Account is { Length: > 0 } wanted && !wanted.Equals(options.Account.Name, StringComparison.Ordinal)))
        {
            await RefuseAsync(http, 403, "This key does not match the server.");
            return;
        }

        http.Response.Cookies.Append(name, sessions.Start(), new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = http.Request.IsHttps, Path = CookiePath(http.Request), IsEssential = true
        });
        await http.Response.WriteAsJsonAsync(Describe(http, true), http.RequestAborted);
    }

    /// <summary>What the page shows about this server. Nothing of it is told to someone who is not signed in.</summary>
    private object Describe(HttpContext http, bool isSignedIn) => !isSignedIn
        ? new { signedIn = false }
        : new
        {
            signedIn = true,
            account = options.Account.Name,
            content = options.Storage.S3 is null ? "Disk" : "S3",
            metadata = options.Storage.Metadata switch
            {
                MetadataKind.Postgres => "PostgreSQL",
                MetadataKind.SqlServer => "SQL Server",
                MetadataKind.MySql => "MySQL",
                _ => "SQLite"
            },
            ports = new { blob = PortOf(ServiceKind.Blob), queue = PortOf(ServiceKind.Queue), table = PortOf(ServiceKind.Table), file = PortOf(ServiceKind.File) },
            // Someone who came through the gateway may not reach the ports at all.
            addresses = options.Gateway is { } gateway && http.Connection.LocalPort == gateway.Port
                ? new
                {
                    blob = gateway.EndpointOf(ServiceKind.Blob), queue = gateway.EndpointOf(ServiceKind.Queue),
                    table = gateway.EndpointOf(ServiceKind.Table), file = gateway.EndpointOf(ServiceKind.File)
                }
                : null,
            // These addresses are complete, the account does not come after them.
            goesByPath = http.Request.PathBase.HasValue,
            migration = migration.IsAvailable
        };

    private int? PortOf(ServiceKind kind) => options.Ports.Where(port => port.Value == kind).Select(port => (int?)port.Key).FirstOrDefault();

    /// <summary>Signs a link for someone without the account key. The page itself cannot, because it does not have the key.</summary>
    private async Task CreateSasAsync(HttpContext http)
    {
        if (await ReadAsync<SasInput>(http) is not { } input)
            return;
        var isBlob = !string.IsNullOrEmpty(input.Blob);
        var asked = input.Permissions ?? "";
        // In the fixed order that the protocol wants.
        var permissions = string.Concat((isBlob ? BlobPermissions : ContainerPermissions).Where(asked.Contains));
        if (string.IsNullOrEmpty(input.Container) || permissions.Length == 0 || permissions.Length != asked.Length || input.Hours is < 1 or > MaxHours)
        {
            await RefuseAsync(http, 400, "The container, the permissions or the time are not valid.");
            return;
        }

        var path = $"/{options.Account.Name}/{Uri.EscapeDataString(input.Container)}" +
                   (isBlob ? "/" + string.Join('/', input.Blob!.Split('/').Select(Uri.EscapeDataString)) : "");
        var expiry = DateTimeOffset.UtcNow.AddHours(input.Hours).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var query = $"sv={SignedVersion}&se={Uri.EscapeDataString(expiry)}&sr={(isBlob ? 'b' : 'c')}&sp={permissions}";

        // Signed over what the server will read from the finished link, so the two cannot differ.
        var link = new DefaultHttpContext();
        link.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = $"{path}?{query}";
        link.Request.Host = new HostString("localhost");
        var text = SasToken.ServiceText(StorageRequest.Parse(link, ServiceKind.Blob, options.Account.Name), options.Account.Name);
        var signature = SharedKey.Sign(options.Account.Keys[0], text);
        await http.Response.WriteAsJsonAsync(new { path, query = $"{query}&sig={Uri.EscapeDataString(signature)}" }, http.RequestAborted);
    }

    /// <summary>
    /// Tells and changes in which bucket the new content of a container is stored. The storage services have no request for
    /// that, so only this page can do it.
    /// </summary>
    private static async Task HandleBucketsAsync(HttpContext http, ContentPlaces places)
    {
        try
        {
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (await ReadAsync<BucketInput>(http) is not { } input)
                    return;
                var bucket = string.IsNullOrEmpty(input.Bucket) ? null : input.Bucket;
                if (bucket is not null && !ContentPlaces.IsBucketName(bucket))
                {
                    await RefuseAsync(http, 400, "This is not a valid name for a bucket.");
                    return;
                }

                if (!await places.ChooseAsync(string.IsNullOrEmpty(input.Container) ? null : input.Container, bucket))
                {
                    await RefuseAsync(http, 404, "The container does not exist.");
                    return;
                }
            }
            else if (!HttpMethods.IsGet(http.Request.Method))
            {
                await RefuseAsync(http, 405, "This method is not supported here.");
                return;
            }

            await http.Response.WriteAsJsonAsync(await places.DescribeAsync(), http.RequestAborted);
        }
        catch (StoreException ex)
        {
            await RefuseAsync(http, 409, ex.Message);
        }
        catch (StorageUnavailableException ex)
        {
            await RefuseAsync(http, 503, ex.Message);
        }
    }

    /// <summary>Copies another storage service to this one, tells how far that is, and stops it.</summary>
    private async Task HandleMigrationAsync(HttpContext http)
    {
        switch (http.Request.Method)
        {
            case "GET":
                break;
            case "DELETE":
                migration.Stop();
                break;
            case "POST":
                if (await ReadAsync<MigrationInput>(http, MaxMigrationSize) is not { } input)
                    return;
                try
                {
                    if (await migration.StartAsync(input) is { } reason)
                    {
                        await RefuseAsync(http, 409, reason);
                        return;
                    }
                }
                catch (Exception ex) when (ex is StoreException or StorageUnavailableException)
                {
                    await RefuseAsync(http, 409, ex.Message);
                    return;
                }

                break;
            default:
                await RefuseAsync(http, 405, "This method is not supported here.");
                return;
        }

        await http.Response.WriteAsJsonAsync(migration.Current?.Describe() ?? new { state = "none" }, http.RequestAborted);
    }

    private async Task SendProblemsAsync(HttpContext http)
    {
        http.Response.ContentType = "text/plain; charset=utf-8";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"not-copied.txt\"";
        await http.Response.WriteAsync(migration.Current?.ProblemList() ?? "", http.RequestAborted);
    }

    /// <summary>
    /// The cookie alone does not prove that the page sent a request. For a browser, all ports of one host are the same site,
    /// so a page on another port could use the session.
    /// </summary>
    private static bool IsFromThisPage(HttpRequest request, string route)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && !IsOwnOrigin(origin, request.Host))
            return false;
        // A link that was opened, such as a download. Reading a queue can take messages out of it, so that is not a plain read.
        var isPlainRead = (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
                          !route.StartsWith("queue/", StringComparison.Ordinal);
        return request.Headers["Sec-Fetch-Site"].ToString() switch
        {
            "same-origin" => true,
            // Browsers leave the header out on plain HTTP, except for localhost. They still send Origin with every change, and
            // a page elsewhere cannot add a header of its own without asking this port first, which never agrees.
            "" => isPlainRead || origin.Length > 0 || request.Headers.ContainsKey("x-ms-version"),
            // The address was typed in or opened from another program.
            "none" => isPlainRead,
            _ => false
        };
    }

    private static bool IsOwnOrigin(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Host.Equals(host.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == (host.Port ?? (uri.Scheme.Equals("https", StringComparison.Ordinal) ? 443 : 80));

    // Cookies are shared by all ports of a host. The port as the browser sees it keeps servers on one machine apart.
    private static string CookieName(HttpRequest request) =>
        "storage-ui-" + (request.Host.Port ?? (request.IsHttps ? 443 : 80)).ToString(CultureInfo.InvariantCulture);

    private static string CookiePath(HttpRequest request) => request.PathBase.HasValue ? request.PathBase.Value! : "/";

    /// <summary>Returns null after it has answered a body that cannot be read.</summary>
    private static async Task<T?> ReadAsync<T>(HttpContext http, long maxSize = MaxBodySize) where T : class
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

    private static Task RefuseAsync(HttpContext http, int status, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error = message }, http.RequestAborted);
    }

    private sealed record SignIn(string? Key, string? Account);

    /// <param name="Container">Missing to find out whether the bucket can be used.</param>
    /// <param name="Bucket">Missing for the bucket of the settings.</param>
    private sealed record BucketInput(string? Container, string? Bucket);

    private sealed record SasInput(string? Container, string? Blob, string? Permissions, int Hours);
}
