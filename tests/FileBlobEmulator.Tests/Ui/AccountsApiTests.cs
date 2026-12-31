using System.Globalization;
using System.Net;
using System.Text.Json;
using Azure.Storage.Blobs;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Ui;

/// <summary>Signing in as a user, and what admins and everybody else can do about users, keys and stores.</summary>
public sealed class AccountsApiTests(AccountsApiTests.Server fixture) : IClassFixture<AccountsApiTests.Server>
{
    private const string First = "the first password";
    private readonly EmulatorProcess _server = fixture.Process;
    private readonly Browser _admin = fixture.Admin;

    [Fact]
    public async Task Nothing_is_open_until_the_first_password_is_changed()
    {
        var name = NewName();
        await _admin.DoAsync(HttpMethod.Post, "users", new { name, password = First, isAdmin = true });
        using var browser = await Browser.SignedInAsync(_server, name, First);
        var session = await browser.DoAsync(HttpMethod.Get, "session");
        Assert.True(session.GetProperty("mustChangePassword").GetBoolean());
        Assert.False(session.TryGetProperty("stores", out _));
        foreach (var path in new[] { "/api/me", "/api/users", "/api/stores", "/api/migration", $"/api/blob/{TestAccount.Name}/?comp=list" })
            Assert.Equal(HttpStatusCode.Forbidden, await browser.StatusAsync(HttpMethod.Get, path));

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.CallAsync(HttpMethod.Post, "me/password", new { current = "something else", password = People.Password })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.CallAsync(HttpMethod.Post, "me/password", new { current = First, password = First })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.CallAsync(HttpMethod.Post, "me/password", new { current = First, password = "short" })).Status);
        using var elsewhere = await Browser.SignedInAsync(_server, name, First);
        await browser.DoAsync(HttpMethod.Post, "me/password", new { current = First, password = People.Password });
        // Goes on where the password was changed, where uploads can be running, and nowhere else.
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Get, "/api/users"));
        Assert.Equal(HttpStatusCode.Unauthorized, await elsewhere.StatusAsync(HttpMethod.Get, "/api/users"));
        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInUserAsync(name, First));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInUserAsync(name, People.Password));
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Get, "/api/users"));
    }

    [Fact]
    public async Task Open_sessions_follow_every_change()
    {
        var name = NewName();
        await _admin.AddUserAsync(_server, name);
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        var list = $"/api/blob/{TestAccount.Name}/{name}?restype=container&comp=list";
        Assert.Equal(HttpStatusCode.Created, await _admin.StatusAsync(HttpMethod.Put, $"/api/blob/{TestAccount.Name}/{name}?restype=container"));
        Assert.Empty((await browser.DoAsync(HttpMethod.Get, "session")).GetProperty("stores").EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, await browser.StatusAsync(HttpMethod.Get, list));

        await _admin.AllowAsync(name, "Reader", name, "blob");
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Get, list));
        var session = await browser.DoAsync(HttpMethod.Get, "session");
        Assert.Equal(TestAccount.Name, Assert.Single(session.GetProperty("stores").EnumerateArray()).GetProperty("name").GetString());
        var permission = Assert.Single(session.GetProperty("permissions").EnumerateArray());
        Assert.Equal(("blob", name, "Reader"), (permission.GetProperty("service").GetString(), permission.GetProperty("name").GetString(), permission.GetProperty("role").GetString()));

        var id = Assert.Single((await FindAsync(name)).GetProperty("permissions").EnumerateArray()).GetProperty("id").GetInt64();
        await _admin.DoAsync(HttpMethod.Delete, string.Create(CultureInfo.InvariantCulture, $"users/{name}/permissions/{id}"));
        Assert.Equal(HttpStatusCode.Forbidden, await browser.StatusAsync(HttpMethod.Get, list));

        // Without a request in between, which would be the only other moment to notice it.
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = true });
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = false });
        Assert.False((await browser.DoAsync(HttpMethod.Get, "session")).GetProperty("signedIn").GetBoolean());
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInUserAsync(name, People.Password));
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = false });
        Assert.Equal(HttpStatusCode.OK, await browser.SignInUserAsync(name, People.Password));

        // A new password from an admin ends what was opened with the old one.
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/password", new { password = First });
        Assert.False((await browser.DoAsync(HttpMethod.Get, "session")).GetProperty("signedIn").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, await browser.SignInUserAsync(name, First));
        // Another user of the same name and password is not the same person.
        await _admin.DoAsync(HttpMethod.Delete, "users/" + name);
        await _admin.DoAsync(HttpMethod.Post, "users", new { name, password = First });
        Assert.False((await browser.DoAsync(HttpMethod.Get, "session")).GetProperty("signedIn").GetBoolean());
    }

    /// <summary>All windows of a browser share the cookie, and one can still show whoever was signed in before.</summary>
    [Fact]
    public async Task A_window_that_shows_somebody_else_cannot_act_for_whoever_is_signed_in_now()
    {
        var name = NewName();
        await _admin.AddUserAsync(_server, name);
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/api/me", name));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(TestAccount.Key));
        foreach (var path in new[] { "/api/me", $"/api/blob/{TestAccount.Name}/?comp=list" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(path, name));
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(path, "account-key"));
        }

        // Links and pictures cannot say whom the page shows.
        Assert.Equal(HttpStatusCode.OK, await browser.StatusAsync(HttpMethod.Get, "/api/me"));

        Task<HttpStatusCode> StatusAsync(string path, string shown) => browser.StatusAsync(HttpMethod.Get, path, ("Sec-Fetch-Site", "same-origin"), ("X-Page-User", shown));
    }

    [Fact]
    public async Task Guessing_passwords_makes_wait_and_does_not_tell_which_names_exist()
    {
        // The wait belongs to a name, so others can still sign in.
        var (name, unknown) = (NewName(), NewName());
        await _admin.AddUserAsync(_server, name);
        using var browser = new Browser(_server);
        foreach (var guessed in new[] { name, unknown })
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                var (status, answer) = await browser.CallAsync(HttpMethod.Post, "session", new { user = guessed, password = "wrong password" });
                Assert.Equal(HttpStatusCode.Forbidden, status);
                Assert.Equal("The name or the password is wrong." + (attempt < 5 ? "" : " Try again in 1 s."), answer.GetProperty("error").GetString());
            }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1 << attempt) + TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            await browser.SignInUserAsync(name, "wrong password");
        }

        Assert.Equal(HttpStatusCode.Forbidden, await browser.SignInUserAsync(name, People.Password));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(TestAccount.Key));
    }

    [Fact]
    public async Task Only_admins_reach_what_belongs_to_the_server()
    {
        var name = NewName();
        await _admin.AddUserAsync(_server, name);
        await _admin.AllowAsync(name, "Manager", "*");
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        foreach (var (method, route, input) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, "users", null), (HttpMethod.Post, "users", new { name = "more", isApp = true }), (HttpMethod.Delete, "users/" + name, null),
                     (HttpMethod.Post, $"users/{name}/permissions", new { store = TestAccount.Name, name = "*", role = "Manager" }), (HttpMethod.Post, $"users/{name}/state", new { isDisabled = false }),
                     (HttpMethod.Get, "stores", null), (HttpMethod.Post, "stores", new { name = "more" }), (HttpMethod.Get, "migration", null), (HttpMethod.Get, "migration/problems", null),
                     // An address written in another way is the same address.
                     (HttpMethod.Get, "%75sers", null)
                 })
            Assert.Equal((route, HttpStatusCode.Forbidden), (route, (await browser.CallAsync(method, route, input)).Status));
        using var nobody = new Browser(_server);
        foreach (var route in new[] { "users", "stores", "me", "me/keys", "sas" })
            Assert.Equal(HttpStatusCode.Unauthorized, await nobody.StatusAsync(HttpMethod.Get, "/api/" + route));

        // An admin has both, but cannot lock themselves out.
        var other = NewName();
        await _admin.AddUserAsync(_server, other, isAdmin: true);
        using var second = await Browser.SignedInAsync(_server, other, People.Password);
        await second.DoAsync(HttpMethod.Get, "users");
        Assert.Equal(HttpStatusCode.OK, await second.StatusAsync(HttpMethod.Get, $"/api/blob/{TestAccount.Name}/?comp=list"));
        foreach (var (method, route, input) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Delete, "users/" + other, null), (HttpMethod.Post, $"users/{other}/state", new { isDisabled = true }), (HttpMethod.Post, $"users/{other}/password", new { password = First })
                 })
            Assert.Equal(HttpStatusCode.Conflict, (await second.CallAsync(method, route, input)).Status);
    }

    [Fact]
    public async Task Users_make_keys_for_their_apps_with_their_own_access()
    {
        var (name, stranger, key) = (NewName(), NewName(), NewName());
        await _admin.AddUserAsync(_server, name);
        await _admin.AddUserAsync(_server, stranger);
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.CallAsync(HttpMethod.Post, "me/keys", new { name = key, store = TestAccount.Name })).Status);
        await _admin.AllowAsync(name, "Manager", name);
        var secret = (await browser.DoAsync(HttpMethod.Post, "me/keys", new { name = key, store = TestAccount.Name })).GetProperty("key").GetString()!;
        var blobs = new BlobServiceClient(_server.ConnectionStringFor(TestAccount.Name, key, secret), ClientDefaults.Apply(new BlobClientOptions()));
        await blobs.CreateBlobContainerAsync(name);
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => blobs.CreateBlobContainerAsync(name + "x"));
        // Names of keys and stores stand in the same place of an address.
        foreach (var taken in new[] { key, TestAccount.Name })
            Assert.Equal(HttpStatusCode.Conflict, (await browser.CallAsync(HttpMethod.Post, "me/keys", new { name = taken, store = TestAccount.Name })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.CallAsync(HttpMethod.Post, "stores", new { name = key })).Status);

        // The secret is told once.
        Assert.DoesNotContain(secret, (await browser.DoAsync(HttpMethod.Get, "me")).GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, (await _admin.DoAsync(HttpMethod.Get, "users")).GetRawText(), StringComparison.Ordinal);
        using var other = await Browser.SignedInAsync(_server, stranger, People.Password);
        Assert.Equal(HttpStatusCode.NotFound, (await other.CallAsync(HttpMethod.Delete, "me/keys/" + key)).Status);
        Assert.Single(await blobs.GetBlobContainersAsync().ToListAsync());
        await browser.DoAsync(HttpMethod.Delete, "me/keys/" + key);
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await blobs.GetBlobContainersAsync().ToListAsync());
    }

    [Fact]
    public async Task A_link_has_the_access_of_the_person_who_made_it_as_long_as_they_have_it()
    {
        var (name, other) = (NewName(), NewName());
        var root = new BlobServiceClient(_server.ConnectionString, ClientDefaults.Apply(new BlobClientOptions()));
        foreach (var container in new[] { name, other })
        {
            await root.CreateBlobContainerAsync(container);
            await root.GetBlobContainerClient(container).GetBlobClient("item").UploadAsync(BinaryData.FromString(container));
        }

        await _admin.AddUserAsync(_server, name);
        await _admin.AllowAsync(name, "Reader", name);
        using var browser = await Browser.SignedInAsync(_server, name, People.Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.CallAsync(HttpMethod.Post, "sas", new { store = TestAccount.Name, container = name, blob = "item", permissions = "w", hours = 1 })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.CallAsync(HttpMethod.Post, "sas", new { store = TestAccount.Name, container = other, blob = "item", permissions = "r", hours = 1 })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.CallAsync(HttpMethod.Post, "sas", new { store = "nosuchstore", container = name, blob = "item", permissions = "r", hours = 1 })).Status);

        var link = await LinkAsync(browser, name);
        Assert.Equal(name, (await link.DownloadContentAsync()).Value.Content.ToString());
        // A signature is for one blob, whatever is put in front of it.
        var forged = new BlobClient(new Uri(link.Uri.ToString().Replace("/" + name + "/", "/" + other + "/", StringComparison.Ordinal)), ClientDefaults.Apply(new BlobClientOptions()));
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => forged.DownloadContentAsync());
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = true });
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => link.DownloadContentAsync());
        await _admin.DoAsync(HttpMethod.Post, $"users/{name}/state", new { isDisabled = false });
        await link.DownloadContentAsync();
        await _admin.DoAsync(HttpMethod.Delete, "users/" + name);
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => link.DownloadContentAsync());
        // Not even for somebody who gets the name and the role again.
        await _admin.AddUserAsync(_server, name);
        await _admin.AllowAsync(name, "Reader", name);
        await Expect.ErrorAsync(403, "AuthenticationFailed", () => link.DownloadContentAsync());
        Assert.Equal(name, (await (await LinkAsync(_admin, name)).DownloadContentAsync()).Value.Content.ToString());
    }

    [Theory]
    [InlineData("users", """{"name":"Upper","isApp":true}""", 400)]
    [InlineData("users", """{"name":"1first","isApp":true}""", 400)]
    [InlineData("users", """{"name":"with-dash","isApp":true}""", 400)]
    [InlineData("users", """{"name":"ab","isApp":true}""", 400)]
    [InlineData("users", """{"isApp":true}""", 400)]
    [InlineData("users", """{"name":"nopassword"}""", 400)]
    [InlineData("users", """{"name":"shortone","password":"123456789"}""", 400)]
    [InlineData("users", """{"name":"adminapp","isApp":true,"isAdmin":true}""", 400)]
    [InlineData("users", """{"name":"known","isApp":true}""", 409)]
    [InlineData("stores", """{"name":"testaccount-file"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"nosuch","name":"*","role":"Reader"}""", 404)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"","role":"Reader"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"a*b","role":"Reader"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"a/b","role":"Reader"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"*","role":"3"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"*","role":"None"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"*"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","service":"disk","name":"*","role":"Reader"}""", 400)]
    [InlineData("users/known/permissions", """{"store":"STORE","name":"known*","role":"Reader"}""", 409)]
    [InlineData("users/unknown/permissions", """{"store":"STORE","name":"*","role":"Reader"}""", 404)]
    [InlineData("users/known/password", """{"password":"long enough to pass"}""", 409)]
    [InlineData("users/unknown/state", """{"isDisabled":true}""", 404)]
    [InlineData("users/known/keys", """{"name":"nostore"}""", 404)]
    [InlineData("users", "not json", 400)]
    public async Task Wrong_input_is_refused_and_changes_nothing(string route, string input, int expected)
    {
        await fixture.AddKnownAsync();
        var before = (await _admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() is "known").GetProperty("permissions").GetRawText();
        using var body = new StringContent(input.Replace("STORE", TestAccount.Name, StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
        using var response = await _admin.SendAsync(HttpMethod.Post, "/api/" + route, body);
        var answer = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == expected, $"{(int)response.StatusCode} {answer}");
        Assert.NotEmpty(JsonDocument.Parse(answer).RootElement.GetProperty("error").GetString()!);
        Assert.Equal(before, (await FindAsync("known")).GetProperty("permissions").GetRawText());
    }

    /// <summary>Keys are encrypted with the account key of the settings. Passwords and permissions do not depend on it.</summary>
    [Fact]
    public async Task Another_account_key_in_the_settings_ends_the_other_keys_and_nothing_else()
    {
        await using var server = await EmulatorProcess.StartAsync();
        string connection;
        using (var admin = await Browser.SignedInAsync(server))
        {
            await admin.AddUserAsync(server, "person");
            connection = await admin.AddAppAsync(server, "robot", "Manager", "*");
            await admin.DoAsync(HttpMethod.Post, "stores", new { name = "secondstore" });
        }

        var blobs = new BlobServiceClient(connection, ClientDefaults.Apply(new BlobClientOptions()));
        await blobs.CreateBlobContainerAsync("box");
        await server.StopAsync();
        var secret = connection.Split("AccountKey=")[1].Split(';')[0];
        Assert.DoesNotContain(secret, Assert.Single(server.Database.Column("SELECT secret FROM access_keys")), StringComparison.Ordinal);
        // The write-ahead log of SQLite can have it as well.
        foreach (var path in TestDatabase.IsLocal ? Directory.GetFiles(server.DataRoot, "*", SearchOption.AllDirectories) : [])
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(path, System.Text.Encoding.Latin1), StringComparison.Ordinal);
        await server.StartAgainAsync();
        await blobs.GetPropertiesAsync();
        using (var admin = await Browser.SignedInAsync(server))
        {
            var app = (await admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() is "robot");
            // Was saved when the server stopped.
            Assert.NotEqual(JsonValueKind.Null, app.GetProperty("keys")[0].GetProperty("lastUsed").ValueKind);
        }

        await server.StopAsync();
        var newKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
        server.Settings["BLOB_ACCOUNT_KEY"] = newKey;
        await server.StartAgainAsync();
        await Expect.ErrorAsync(403, "AuthenticationFailed", async () => await blobs.GetPropertiesAsync());
        using var person = await Browser.SignedInAsync(server, "person", People.Password);
        using var again = new Browser(server);
        Assert.Equal(HttpStatusCode.OK, await again.SignInAsync(newKey));
        var robot = (await again.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() is "robot");
        Assert.False(robot.GetProperty("keys")[0].GetProperty("isUsable").GetBoolean());
        await again.DoAsync(HttpMethod.Delete, "users/robot/keys/robotkey");
        var renewed = new BlobServiceClient(await again.AddKeyAsync(server, "robot", "robotkey"), ClientDefaults.Apply(new BlobClientOptions()));
        Assert.Equal("box", Assert.Single(await renewed.GetBlobContainersAsync().ToListAsync()).Name);
        Assert.Equal(2, (await again.DoAsync(HttpMethod.Get, "stores")).GetArrayLength());
    }

    private async Task<BlobClient> LinkAsync(Browser browser, string container)
    {
        var link = await browser.DoAsync(HttpMethod.Post, "sas", new { store = TestAccount.Name, container, blob = "item", permissions = "r", hours = 1 });
        return new BlobClient(new Uri($"http://127.0.0.1:{_server.BlobPort}{link.GetProperty("path").GetString()}?{link.GetProperty("query").GetString()}"), ClientDefaults.Apply(new BlobClientOptions()));
    }

    private async Task<JsonElement> FindAsync(string name) =>
        (await _admin.DoAsync(HttpMethod.Get, "users")).EnumerateArray().Single(user => user.GetProperty("name").GetString() == name);

    private static string NewName() => "u" + Guid.NewGuid().ToString("N")[..16];

    public sealed class Server : IAsyncLifetime
    {
        private bool _hasKnown;

        public EmulatorProcess Process { get; private set; } = null!;
        internal Browser Admin { get; private set; } = null!;

        /// <summary>An app with one role, for tests that must not change it.</summary>
        internal async Task AddKnownAsync()
        {
            if (_hasKnown)
                return;
            await Admin.DoAsync(HttpMethod.Post, "users", new { name = "known", isApp = true });
            await Admin.AllowAsync("known", "Reader", "known*");
            _hasKnown = true;
        }

        public async ValueTask InitializeAsync()
        {
            Process = await EmulatorProcess.StartAsync();
            Admin = await Browser.SignedInAsync(Process);
        }

        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Process.DisposeAsync();
        }
    }
}
