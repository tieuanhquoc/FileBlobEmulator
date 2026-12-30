using System.Globalization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Ui;

/// <summary>
/// Stores, users, keys and permissions for the web page. Everything below "me" is open to whoever is signed in and is only
/// about them. Everything else is for server admins.
/// </summary>
internal sealed class AccountsApi(Accounts accounts, StorageEngine storage, SessionApi session, PasswordCheck passwords)
{
    private const string Me = "me";

    /// <summary>Answers a request, or returns false when it is about something else.</summary>
    /// <param name="http">The request.</param>
    /// <param name="route">What comes after the prefix of the API.</param>
    /// <param name="visitor">Who asks.</param>
    public async Task<bool> TryHandleAsync(HttpContext http, string route, Visitor visitor)
    {
        var parts = route.Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts[0] is not (Me or "stores" or "users"))
            return false;
        if (parts[0] is not Me && (!visitor.IsAdmin || visitor.MustChangePassword))
        {
            await UiJson.RefuseAsync(http, 403, visitor.IsAdmin ? "Change your password first." : "Only a server admin can do this.");
            return true;
        }

        try
        {
            await (parts[0] switch
            {
                Me => HandleMeAsync(http, parts, visitor),
                "stores" => HandleStoresAsync(http, parts),
                _ => HandleUsersAsync(http, parts, visitor)
            });
        }
        catch (AccountException ex)
        {
            await UiJson.RefuseAsync(http, ex.Status, ex.Message);
        }
        catch (StorageException ex)
        {
            await UiJson.RefuseAsync(http, ex.Status, ex.Message);
        }
        catch (StorageUnavailableException)
        {
            await UiJson.RefuseAsync(http, 503, "The storage is not available at the moment. Nothing was changed.");
        }
        catch (CommitUnknownException)
        {
            await UiJson.RefuseAsync(http, 500, "The database did not say whether the change was saved. Load the page again to see it.");
        }

        return true;
    }

    // ---- Whoever is signed in ----

    private Task HandleMeAsync(HttpContext http, string[] parts, Visitor visitor) => (http.Request.Method, parts) switch
    {
        // Until there is a password that only this person knows, nothing else is open.
        ("POST", [_, "password"]) => ChangeOwnPasswordAsync(http, visitor),
        _ when visitor.MustChangePassword => UiJson.RefuseAsync(http, 403, "Change your password first."),
        ("GET", [_]) => UiJson.WriteAsync(http, visitor.User is { } user ? Describe(user) : DescribeAccountKey()),
        ("POST", [_, "keys"]) => CreateKeyAsync(http, visitor.User?.Name),
        ("DELETE", [_, "keys", var key]) => DoneAsync(http, accounts.DeleteKeyAsync(key, visitor.User?.Name)),
        _ => NotFoundAsync(http)
    };

    private async Task ChangeOwnPasswordAsync(HttpContext http, Visitor visitor)
    {
        if (await UiJson.ReadAsync<PasswordInput>(http) is not { } input)
            return;
        if (visitor.User is not { } user)
            throw new AccountException(409, "The account key is in the settings of the server and cannot be changed here.");

        // A session that somebody left open must not be enough to take over the user.
        var (found, wait) = await passwords.TryAsync(user.Name, input.Current ?? "", http.RequestAborted);
        if (found is null)
            throw new AccountException(403, "The current password is wrong." + PasswordCheck.Describe(wait));
        if (string.Equals(input.Current, input.Password, StringComparison.Ordinal))
            throw new AccountException(400, "This is the password you already have.");
        await DoneAsync(http, session.KeepAsync(http.Request, () => accounts.SetPasswordAsync(user.Name, input.Password ?? "", mustChange: false)));
    }

    // ---- Stores ----

    private async Task HandleStoresAsync(HttpContext http, string[] parts)
    {
        switch (http.Request.Method, parts)
        {
            case ("GET", [_]):
                await UiJson.WriteAsync(http, await DescribeStoresAsync());
                return;
            case ("POST", [_]):
                if (await UiJson.ReadAsync<NameInput>(http) is { } input)
                    await DoneAsync(http, accounts.CreateStoreAsync(input.Name ?? ""));
                return;
            case ("DELETE", [_, var name]):
                await DoneAsync(http, accounts.DeleteStoreAsync(name));
                return;
            default:
                await NotFoundAsync(http);
                return;
        }
    }

    private async Task<object> DescribeStoresAsync()
    {
        var usage = await storage.Database.ReadAsync(db => db.StoreUsage());
        var directory = accounts.Current;
        var created = directory.OtherStores.ToDictionary(store => store.Scope, store => (DateTimeOffset?)store.Created);
        return directory.Stores.Select(store =>
        {
            var used = usage.GetValueOrDefault(store) ?? new StoreUsage(0, 0, 0, 0, 0);
            return new
            {
                name = directory.NameOf(store), isMain = store.IsMain, created = created.GetValueOrDefault(store),
                containers = used.Containers, shares = used.Shares, queues = used.Queues, tables = used.Tables, bytes = used.Bytes
            };
        }).OrderByDescending(store => store.isMain).ThenBy(store => store.name, StringComparer.Ordinal).ToArray();
    }

    // ---- Users and apps ----

    private Task HandleUsersAsync(HttpContext http, string[] parts, Visitor visitor)
    {
        // An admin who locks themselves out needs the account key to get in again. Another admin can still do it.
        if (parts is [_, _] or [_, _, "state" or "password"] && string.Equals(visitor.User?.Name, parts[1], StringComparison.Ordinal))
            throw new AccountException(409, "You cannot do this to yourself.");
        return (http.Request.Method, parts) switch
        {
            ("GET", [_]) => UiJson.WriteAsync(http, accounts.Current.Users.OrderBy(user => user.Name, StringComparer.Ordinal).Select(Describe).ToArray()),
            ("POST", [_]) => CreateUserAsync(http),
            ("DELETE", [_, var name]) => DoneAsync(http, accounts.DeleteUserAsync(name)),
            ("POST", [_, var name, "state"]) => SetStateAsync(http, name),
            ("POST", [_, var name, "password"]) => ResetPasswordAsync(http, name),
            ("POST", [_, var name, "permissions"]) => AddPermissionAsync(http, name),
            ("PUT", [_, var name, "permissions", var id]) => ChangePermissionAsync(http, name, IdOf(id)),
            ("DELETE", [_, var name, "permissions", var id]) => DoneAsync(http, accounts.DeletePermissionAsync(name, IdOf(id))),
            ("POST", [_, var name, "keys"]) => CreateKeyAsync(http, name),
            ("DELETE", [_, var name, "keys", var key]) => DoneAsync(http, accounts.DeleteKeyAsync(key, name)),
            _ => NotFoundAsync(http)
        };
    }

    private async Task CreateUserAsync(HttpContext http)
    {
        if (await UiJson.ReadAsync<UserInput>(http) is not { } input)
            return;
        if (!input.IsApp && string.IsNullOrEmpty(input.Password))
            throw new AccountException(400, "A user needs a first password.");
        await DoneAsync(http, accounts.CreateUserAsync(input.Name ?? "", input.IsApp ? null : input.Password, input.IsAdmin));
    }

    private async Task SetStateAsync(HttpContext http, string name)
    {
        if (await UiJson.ReadAsync<StateInput>(http) is { } input)
            await DoneAsync(http, accounts.SetDisabledAsync(name, input.IsDisabled));
    }

    private async Task ResetPasswordAsync(HttpContext http, string name)
    {
        if (await UiJson.ReadAsync<PasswordInput>(http) is { } input)
            await DoneAsync(http, accounts.SetPasswordAsync(name, input.Password ?? "", mustChange: true));
    }

    private async Task AddPermissionAsync(HttpContext http, string user)
    {
        if (await UiJson.ReadAsync<PermissionInput>(http) is { } input)
            await DoneAsync(http, accounts.AddPermissionAsync(user, StoreOf(input.Store), ServiceOf(input.Service), input.Name ?? "", RoleOf(input.Role)));
    }

    private async Task ChangePermissionAsync(HttpContext http, string user, long id)
    {
        if (await UiJson.ReadAsync<PermissionInput>(http) is { } input)
            await DoneAsync(http, accounts.ChangePermissionAsync(user, id, RoleOf(input.Role)));
    }

    // ---- Shared ----

    /// <param name="http">The request.</param>
    /// <param name="user">Whose permissions the key has. Null for a key that can do everything in its store.</param>
    private async Task CreateKeyAsync(HttpContext http, string? user)
    {
        if (await UiJson.ReadAsync<KeyInput>(http) is not { } input)
            return;
        var name = input.Name ?? "";
        var key = await accounts.CreateKeyAsync(name, StoreOf(input.Store), user);
        http.Response.Headers.CacheControl = "no-store";
        await UiJson.WriteAsync(http, new { name, store = input.Store, key });
    }

    private object Describe(User user)
    {
        var directory = accounts.Current;
        return new
        {
            name = user.Name, isApp = user.Password is null, isAdmin = user.IsAdmin, isDisabled = user.IsDisabled, mustChangePassword = user.MustChange,
            created = user.Created, lastUsed = accounts.LastUse(user),
            permissions = directory.PermissionsOf(user.Name).Select(permission => new
            {
                id = permission.Id, store = directory.NameOf(permission.Store), service = permission.Service?.ToString().ToLowerInvariant(),
                name = permission.Name, role = permission.Role.ToString()
            }).ToArray(),
            keys = KeysOf(user.Name)
        };
    }

    private object DescribeAccountKey() =>
        new { name = (string?)null, isApp = false, isAdmin = true, isDisabled = false, mustChangePassword = false, permissions = Array.Empty<object>(), keys = KeysOf(null) };

    private object[] KeysOf(string? user)
    {
        var directory = accounts.Current;
        return directory.Keys.Where(key => string.Equals(key.User, user, StringComparison.Ordinal)).OrderBy(key => key.Name, StringComparer.Ordinal)
            .Select(key => (object)new
            {
                name = key.Name, store = directory.NameOf(key.Store), created = key.Created, lastUsed = accounts.LastUse(key),
                // Not after the account key of the settings was replaced, because it was encrypted with that.
                isUsable = key.Secret is not null
            }).ToArray();
    }

    private StoreScope StoreOf(string? name) => accounts.Current.FindStore(name ?? "") ?? throw new AccountException(404, "This store does not exist.");

    private static ServiceKind? ServiceOf(string? name) => name switch
    {
        null => null,
        "blob" => ServiceKind.Blob,
        "queue" => ServiceKind.Queue,
        "table" => ServiceKind.Table,
        "file" => ServiceKind.File,
        _ => throw new AccountException(400, "This service does not exist.")
    };

    // Not with Enum.Parse, which also takes numbers.
    private static Role RoleOf(string? name) => name switch
    {
        nameof(Role.Reader) => Role.Reader,
        nameof(Role.Writer) => Role.Writer,
        nameof(Role.Manager) => Role.Manager,
        _ => throw new AccountException(400, "This role does not exist.")
    };

    private static long IdOf(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        ? id
        : throw new AccountException(404, "There is no permission with this id.");

    private static async Task DoneAsync(HttpContext http, Task change)
    {
        await change;
        await UiJson.WriteAsync(http, new { done = true });
    }

    private static Task NotFoundAsync(HttpContext http) => UiJson.RefuseAsync(http, 404, "There is nothing at this address.");

    private sealed record NameInput(string? Name);

    /// <param name="Name">Name of the user or app.</param>
    /// <param name="IsApp">Has only keys. Said in words, so that a password that got lost does not make an app of a user.</param>
    /// <param name="Password">The first one, which has to be changed.</param>
    /// <param name="IsAdmin">Server admin.</param>
    private sealed record UserInput(string? Name, bool IsApp, string? Password, bool IsAdmin);

    private sealed record StateInput(bool IsDisabled);

    private sealed record PasswordInput(string? Current, string? Password);

    private sealed record KeyInput(string? Name, string? Store);

    /// <param name="Store">Name of the store.</param>
    /// <param name="Service">Missing for all services.</param>
    /// <param name="Name">One name, the beginning of names with a star at the end, or only the star.</param>
    /// <param name="Role">The role.</param>
    private sealed record PermissionInput(string? Store, string? Service, string? Name, string? Role);
}
