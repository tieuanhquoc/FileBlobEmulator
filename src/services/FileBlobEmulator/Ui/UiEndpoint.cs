using System.Globalization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using Microsoft.AspNetCore.Http.Features;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;

namespace FileBlobEmulator.Ui;

/// <summary>
/// The port of the web page. It serves the page and passes the requests of whoever is signed in on to the storage services.
/// Data takes the same way as on the other ports, only the proof of access is a session instead of a signature.
/// </summary>
internal sealed class UiEndpoint(
    StorageDispatcher dispatcher, StorageEngine storage, Accounts accounts, SessionApi session, AccountsApi administration, MigrationRunner migration)
{
    private const string ApiPrefix = "/api/";
    private const string SignedVersion = "2025-11-05";
    private const string BlobPermissions = "racwd";
    private const string ContainerPermissions = "racwdl";
    private const string ReadingPermissions = "rl";
    private const int MaxHours = 24 * 365;

    // With a line for everything that is copied.
    private const long MaxMigrationSize = 8 * 1024 * 1024;

    // Everything the page needs comes from this server.
    private const string PagePolicy =
        "default-src 'none'; script-src {0}; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; " +
        "connect-src 'self'; media-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    // Stored content belongs to someone else. Opened as a page it must not run with the session of the person who looks at it.
    private const string ContentPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";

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
            await UiJson.RefuseAsync(http, 403, "This request does not come from the storage page.");
            return;
        }

        if (route is "session")
        {
            await session.HandleAsync(http);
            return;
        }

        // Asked with every request, so that a change of the rights counts at once.
        var find = session.Watch(http.Request);
        if (find() is not { } visitor)
        {
            await UiJson.RefuseAsync(http, 401, "Sign in first.");
            return;
        }

        RecheckedBody.Attach(http, () => find() is { } now && now.IsAdmin == visitor.IsAdmin && now.MustChangePassword == visitor.MustChangePassword
            ? Task.CompletedTask
            : throw new StorageException(401, "NoAuthenticationInformation", "Your access has changed in the meantime. Nothing was changed."));
        try
        {
            await HandleSignedInAsync(http, route, visitor, find);
        }
        catch (StorageException ex)
        {
            await UiJson.RefuseAsync(http, ex.Status, ex.Message);
        }
    }

    private async Task HandleSignedInAsync(HttpContext http, string route, Visitor visitor, Func<Visitor?> find)
    {
        var (path, _) = StorageRequest.SplitTarget(route);
        if (await administration.TryHandleAsync(http, path, visitor))
            return;
        if (visitor.MustChangePassword)
        {
            await UiJson.RefuseAsync(http, 403, "Change your password first.");
            return;
        }

        foreach (var (prefix, kind) in Services)
        {
            if (!route.StartsWith(prefix + "/", StringComparison.Ordinal))
                continue;
            await ForwardAsync(http, kind, route[prefix.Length..], () => find() is { MustChangePassword: false } now
                ? new Grant(now.RightsIn(accounts.Current), HasAccountKey: true)
                : throw new StorageException(401, "NoAuthenticationInformation", "Sign in first."));
            return;
        }

        if (path is "sas" && HttpMethods.IsPost(http.Request.Method))
        {
            await CreateSasAsync(http, visitor);
            return;
        }

        var handle = path switch
        {
            "buckets" when storage.Places is { } places => _ => HandleBucketsAsync(http, places),
            "migration" when migration.IsAvailable => HandleMigrationAsync,
            "migration/problems" when migration.IsAvailable && HttpMethods.IsGet(http.Request.Method) => SendProblemsAsync,
            _ => (Func<HttpContext, Task>?)null
        };
        if (handle is null)
            await UiJson.RefuseAsync(http, 404, "There is nothing at this address.");
        // They reach the content of every store, and addresses that only this server may reach.
        else if (!visitor.IsAdmin)
            await UiJson.RefuseAsync(http, 403, "Only a server admin can do this.");
        else
            await handle(http);
    }

    private async Task ForwardAsync(HttpContext http, ServiceKind kind, string target, Func<Grant> grant)
    {
        if (HttpMethods.IsOptions(http.Request.Method))
        {
            // The rules of the storage services say who may call their ports. They must not open this one.
            await UiJson.RefuseAsync(http, 403, "Other sites cannot use this port.");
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
        await dispatcher.HandleAsync(http, kind, grant);
    }

    /// <summary>Signs a link for someone without the account key. The page itself cannot, because it does not have the key.</summary>
    private async Task CreateSasAsync(HttpContext http, Visitor visitor)
    {
        if (await UiJson.ReadAsync<SasInput>(http) is not { } input)
            return;
        var isBlob = !string.IsNullOrEmpty(input.Blob);
        var asked = input.Permissions ?? "";
        // In the fixed order that the protocol wants.
        var permissions = string.Concat((isBlob ? BlobPermissions : ContainerPermissions).Where(asked.Contains));
        if (string.IsNullOrEmpty(input.Container) || permissions.Length == 0 || permissions.Length != asked.Length || input.Hours is < 1 or > MaxHours)
        {
            await UiJson.RefuseAsync(http, 400, "The container, the permissions or the time are not valid.");
            return;
        }

        var directory = accounts.Current;
        // Every use of the link asks for the rights again. This only tells the person now instead of whoever gets the link.
        var needed = permissions.All(ReadingPermissions.Contains) ? Role.Reader : Role.Writer;
        var signer = FindStore(input.Store) is not { } store || visitor.RightsIn(directory).RoleFor(store, ServiceKind.Blob, input.Container) < needed ? null
            : visitor.User is { } user ? directory.LinkSignerOf(user, store)
            : directory.SignersOf(store).First();
        if (signer is null)
        {
            await UiJson.RefuseAsync(http, 403, "Your role does not cover such a link.");
            return;
        }

        var account = signer.Names[0];
        var path = $"/{account}/{Uri.EscapeDataString(input.Container)}" +
                   (isBlob ? "/" + string.Join('/', input.Blob!.Split('/').Select(Uri.EscapeDataString)) : "");
        var expiry = DateTimeOffset.UtcNow.AddHours(input.Hours).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var query = $"sv={SignedVersion}&se={Uri.EscapeDataString(expiry)}&sr={(isBlob ? 'b' : 'c')}&sp={permissions}";

        // Signed over what the server will read from the finished link, so the two cannot differ.
        var link = new DefaultHttpContext();
        link.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = $"{path}?{query}";
        link.Request.Host = new HostString("localhost");
        var signature = SharedKey.Sign(signer.Keys[0], SasToken.ServiceText(StorageRequest.Parse(link, ServiceKind.Blob, directory), account));
        await UiJson.WriteAsync(http, new { path, query = $"{query}&sig={Uri.EscapeDataString(signature)}" });
    }

    /// <summary>
    /// Tells and changes in which bucket the new content of a container is stored. The storage services have no request for
    /// that, so only this page can do it.
    /// </summary>
    private async Task HandleBucketsAsync(HttpContext http, ContentPlaces places)
    {
        try
        {
            StoreScope? store;
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (await UiJson.ReadAsync<BucketInput>(http) is not { } input)
                    return;
                var bucket = string.IsNullOrEmpty(input.Bucket) ? null : input.Bucket;
                if (bucket is not null && !ContentPlaces.IsBucketName(bucket))
                {
                    await UiJson.RefuseAsync(http, 400, "This is not a valid name for a bucket.");
                    return;
                }

                store = FindStore(input.Store);
                if (store is null || !await places.ChooseAsync(string.IsNullOrEmpty(input.Container) ? null : store.Value.Resource(input.Container), bucket))
                {
                    await UiJson.RefuseAsync(http, 404, "The container does not exist.");
                    return;
                }
            }
            else if (HttpMethods.IsGet(http.Request.Method))
            {
                store = FindStore(http.Request.Query["store"]);
            }
            else
            {
                await UiJson.RefuseMethodAsync(http);
                return;
            }

            if (store is null)
                await UiJson.RefuseAsync(http, 404, "This store does not exist.");
            else
                await UiJson.WriteAsync(http, await places.DescribeAsync(store.Value));
        }
        catch (StoreException ex)
        {
            await UiJson.RefuseAsync(http, 409, ex.Message);
        }
        catch (StorageException ex)
        {
            await UiJson.RefuseAsync(http, ex.Status, ex.Message);
        }
        catch (StorageUnavailableException ex)
        {
            await UiJson.RefuseAsync(http, 503, ex.Message);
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
                if (await UiJson.ReadAsync<MigrationInput>(http, MaxMigrationSize) is not { } input)
                    return;
                try
                {
                    var reason = FindStore(input.Store) is { } store ? await migration.StartAsync(input, store) : "This store does not exist.";
                    if (reason is not null)
                    {
                        await UiJson.RefuseAsync(http, 409, reason);
                        return;
                    }
                }
                catch (Exception ex) when (ex is StoreException or StorageUnavailableException)
                {
                    await UiJson.RefuseAsync(http, 409, ex.Message);
                    return;
                }

                break;
            default:
                await UiJson.RefuseMethodAsync(http);
                return;
        }

        await UiJson.WriteAsync(http, migration.Current?.Describe() ?? new { state = "none" });
    }

    private async Task SendProblemsAsync(HttpContext http)
    {
        http.Response.ContentType = "text/plain; charset=utf-8";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"not-copied.txt\"";
        await http.Response.WriteAsync(migration.Current?.ProblemList() ?? "", http.RequestAborted);
    }

    /// <param name="name">Missing for the main store.</param>
    private StoreScope? FindStore(string? name) => string.IsNullOrEmpty(name) ? StoreScope.Main : accounts.Current.FindStore(name);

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

    /// <param name="Store">Missing for the main store.</param>
    /// <param name="Container">Missing to find out whether the bucket can be used.</param>
    /// <param name="Bucket">Missing for the bucket of the settings.</param>
    private sealed record BucketInput(string? Store, string? Container, string? Bucket);

    /// <param name="Store">Missing for the main store.</param>
    /// <param name="Container">Name of the container.</param>
    /// <param name="Blob">Missing for the whole container.</param>
    /// <param name="Permissions">Letters of the protocol.</param>
    /// <param name="Hours">How long the link works.</param>
    private sealed record SasInput(string? Store, string? Container, string? Blob, string? Permissions, int Hours);
}
