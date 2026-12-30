using System.Globalization;
using System.Security.Cryptography;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Ui;

/// <summary>Signs people in and out of the web page, and tells the page who they are and what this server has.</summary>
internal sealed class SessionApi(ServerOptions options, Accounts accounts, UiSessions sessions, PasswordCheck passwords, MigrationRunner migration)
{
    // Every window of a browser has the same cookie. One that still shows somebody else must not act for this person.
    private const string PersonHeader = "X-Page-User";

    // Not a valid name of a user.
    private const string AccountKeyPerson = "account-key";

    /// <summary>
    /// Returns a function that tells who sent a request, as they are at that moment. It returns null when nobody is signed
    /// in, or not the person that the page shows. Links and pictures cannot say whom it shows.
    /// </summary>
    public Func<Visitor?> Watch(HttpRequest request)
    {
        var token = request.Cookies[CookieName(request)];
        var shown = request.Headers[PersonHeader].ToString();
        return () => sessions.Find(token) is { } visitor && (shown.Length == 0 || shown.Equals(visitor.User?.Name ?? AccountKeyPerson, StringComparison.Ordinal))
            ? visitor
            : null;
    }

    /// <inheritdoc cref="UiSessions.KeepAsync"/>
    public Task KeepAsync(HttpRequest request, Func<Task<string>> change) => sessions.KeepAsync(request.Cookies[CookieName(request)], change);

    public async Task HandleAsync(HttpContext http)
    {
        var cookie = CookieName(http.Request);
        switch (http.Request.Method)
        {
            case "GET":
                await UiJson.WriteAsync(http, Describe(http, sessions.Find(http.Request.Cookies[cookie])));
                return;
            case "DELETE":
                sessions.End(http.Request.Cookies[cookie]);
                http.Response.Cookies.Delete(cookie, new CookieOptions { Path = CookiePath(http.Request) });
                await UiJson.WriteAsync(http, Describe(http, null));
                return;
            case "POST":
                break;
            default:
                await UiJson.RefuseMethodAsync(http);
                return;
        }

        if (await UiJson.ReadAsync<SignIn>(http) is not { } input || await CheckAsync(http, input) is not { } visitor)
            return;
        http.Response.Cookies.Append(cookie, sessions.Start(visitor.User), new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = http.Request.IsHttps, Path = CookiePath(http.Request), IsEssential = true
        });
        await UiJson.WriteAsync(http, Describe(http, visitor));
    }

    /// <summary>Returns null after it has answered a wrong key or password.</summary>
    private async Task<Visitor?> CheckAsync(HttpContext http, SignIn input)
    {
        if (input.User is null)
        {
            if (IsAccountKey(input.Key ?? "") && (string.IsNullOrEmpty(input.Account) || input.Account.Equals(options.Account.Name, StringComparison.Ordinal)))
                return new Visitor(null);
            await UiJson.RefuseAsync(http, 403, "This key does not match the server.");
            return null;
        }

        var (user, wait) = await passwords.TryAsync(input.User, input.Password ?? "", http.RequestAborted);
        if (user is not null)
            return new Visitor(user);
        // The same for a name that does not exist and for a user who is turned off.
        await UiJson.RefuseAsync(http, 403, "The name or the password is wrong." + PasswordCheck.Describe(wait));
        return null;
    }

    // Compared as bytes, because the same key can be written in more than one way.
    private bool IsAccountKey(string text)
    {
        var key = new byte[text.Length];
        return Convert.TryFromBase64String(text, key, out var length) &&
               options.Account.Keys.Any(known => CryptographicOperations.FixedTimeEquals(known, key.AsSpan(0, length)));
    }

    /// <summary>What the page shows about this server. Nothing of it is told to someone who is not signed in.</summary>
    private object Describe(HttpContext http, Visitor? visitor)
    {
        if (visitor is null)
            return new { signedIn = false };
        if (visitor.MustChangePassword)
            return new { signedIn = true, user = visitor.User!.Name, mustChangePassword = true };
        var directory = accounts.Current;
        var rights = visitor.RightsIn(directory);
        return new
        {
            signedIn = true,
            user = visitor.User?.Name,
            isAdmin = visitor.IsAdmin,
            mustChangePassword = false,
            account = options.Account.Name,
            stores = directory.Stores.Where(rights.ReachesAny).Select(store => DescribeStore(http, directory.NameOf(store), store.IsMain)).ToArray(),
            // An admin may do everything, so the page does not need a list.
            permissions = visitor.User is { IsAdmin: false } user
                ? directory.PermissionsOf(user.Name).Select(permission => new
                {
                    store = directory.NameOf(permission.Store), service = permission.Service?.ToString().ToLowerInvariant(), name = permission.Name, role = permission.Role.ToString()
                }).ToArray()
                : null,
            content = options.Storage.S3 is null ? "Disk" : "S3",
            metadata = options.Storage.Metadata switch
            {
                MetadataKind.Postgres => "PostgreSQL",
                MetadataKind.SqlServer => "SQL Server",
                MetadataKind.MySql => "MySQL",
                _ => "SQLite"
            },
            ports = new { blob = PortOf(ServiceKind.Blob), queue = PortOf(ServiceKind.Queue), table = PortOf(ServiceKind.Table), file = PortOf(ServiceKind.File) },
            // These addresses are complete, the account does not come after them.
            goesByPath = http.Request.PathBase.HasValue,
            migration = visitor.IsAdmin && migration.IsAvailable
        };
    }

    private object DescribeStore(HttpContext http, string name, bool isMain) => new
    {
        name,
        isMain,
        // Someone who came through the gateway may not reach the ports at all.
        addresses = options.Gateway is { } gateway && http.Connection.LocalPort == gateway.Port
            ? new
            {
                blob = gateway.EndpointOf(ServiceKind.Blob, name), queue = gateway.EndpointOf(ServiceKind.Queue, name),
                table = gateway.EndpointOf(ServiceKind.Table, name), file = gateway.EndpointOf(ServiceKind.File, name)
            }
            : null
    };

    private int? PortOf(ServiceKind kind) => options.Ports.Where(port => port.Value == kind).Select(port => (int?)port.Key).FirstOrDefault();

    // Cookies are shared by all ports of a host. The port as the browser sees it keeps servers on one machine apart.
    private static string CookieName(HttpRequest request) =>
        "storage-ui-" + (request.Host.Port ?? (request.IsHttps ? 443 : 80)).ToString(CultureInfo.InvariantCulture);

    private static string CookiePath(HttpRequest request) => request.PathBase.HasValue ? request.PathBase.Value! : "/";

    /// <param name="Key">The account key of the settings.</param>
    /// <param name="Account">Name of the main store. Can be missing.</param>
    /// <param name="User">Name of a user, who signs in with a password instead of the key.</param>
    /// <param name="Password">The password.</param>
    private sealed record SignIn(string? Key, string? Account, string? User, string? Password);
}
