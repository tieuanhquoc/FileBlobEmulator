namespace FileBlobEmulator.Tests.Support;

/// <summary>Adds users and apps the way an admin does it on the web page.</summary>
internal static class People
{
    public const string Password = "a password for tests";

    /// <summary>Adds a user who has already changed the first password.</summary>
    public static async Task AddUserAsync(this Browser admin, EmulatorProcess server, string name, bool isAdmin = false)
    {
        const string first = "the first password";
        await admin.DoAsync(HttpMethod.Post, "users", new { name, password = first, isAdmin });
        using var browser = await Browser.SignedInAsync(server, name, first);
        await browser.DoAsync(HttpMethod.Post, "me/password", new { current = first, password = Password });
    }

    public static Task AllowAsync(this Browser admin, string user, string role, string name, string? service = null, string store = TestAccount.Name) =>
        admin.DoAsync(HttpMethod.Post, $"users/{user}/permissions", new { store, service, name, role });

    /// <summary>Adds an app with one role and one key of the same name. Returns the connection string.</summary>
    public static async Task<string> AddAppAsync(
        this Browser admin, EmulatorProcess server, string name, string role, string pattern, string? service = null, string store = TestAccount.Name)
    {
        await admin.DoAsync(HttpMethod.Post, "users", new { name, isApp = true });
        await admin.AllowAsync(name, role, pattern, service, store);
        return await admin.AddKeyAsync(server, name, name + "key", store);
    }

    public static async Task<string> AddKeyAsync(this Browser admin, EmulatorProcess server, string user, string key, string store = TestAccount.Name)
    {
        var answer = await admin.DoAsync(HttpMethod.Post, $"users/{user}/keys", new { name = key, store });
        return server.ConnectionStringFor(store, key, answer.GetProperty("key").GetString()!);
    }
}
