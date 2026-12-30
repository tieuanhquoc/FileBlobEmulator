using System.Collections.Concurrent;
using System.Security.Cryptography;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <summary>A change of stores, users, keys or permissions that is not possible. The message is for the person who asked.</summary>
public sealed class AccountException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Stores, users, keys and permissions. Every request needs them, so they are kept in memory. This is the only server that
/// writes to the database, and it replaces them after each change, so what was taken away stops working at once.
/// </summary>
public sealed class Accounts : IDisposable
{
    private const int SecretBytes = 64;
    private const int MinNameLength = 3;
    private const int MaxNameLength = 24;

    // The longest name of a container or share has 63 characters. One more for the star.
    private const int MaxPatternLength = 64;

    private readonly StorageEngine _storage;
    private readonly StorageAccount _main;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _uses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _visits = new(StringComparer.Ordinal);
    private volatile AccountDirectory _current;

    private Accounts(StorageEngine storage, StorageAccount main, AccountDirectory current) => (_storage, _main, _current) = (storage, main, current);

    /// <summary>Raised after each change and before the next one, so that nobody misses a state in between.</summary>
    public event EventHandler? Changed;

    public AccountDirectory Current => _current;

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _changes.Dispose();
    }

    /// <summary>
    /// The main store answers to the name in the settings. With the same name on another store or key, one of them could not
    /// be reached any more.
    /// </summary>
    internal static void RequireOwnName(string mainName, IEnumerable<string> others)
    {
        if (others.Contains(mainName, StringComparer.OrdinalIgnoreCase))
            throw new ConfigurationException($"BLOB_ACCOUNT_NAME '{mainName}' is already the name of another store or key. Nothing was changed. Use the name from before.");
    }

    public static async Task<Accounts> LoadAsync(StorageEngine storage, StorageAccount main, ILogger logger)
    {
        await RenewSecretsAsync(storage, main);
        var directory = await storage.Database.ReadAsync(db => Load(db, main));
        RequireOwnName(main.Name, [.. directory.OtherStores.Select(store => store.Scope.Name), .. directory.Keys.Select(key => key.Name)]);
        foreach (var key in directory.Keys.Where(key => key.Secret is null))
        {
            logger.LogWarning(
                "The key {Name} cannot be used, because it was made with another BLOB_ACCOUNT_KEY. Set that one as BLOB_ACCOUNT_KEY2 and start again, or replace the key",
                key.Name);
        }

        return new Accounts(storage, main, directory);
    }

    // ---- Stores ----

    public Task CreateStoreAsync(string name) => ChangeAsync(db =>
    {
        RequireFreeAccountName(name);
        db.InsertStore(name, DateTimeOffset.UtcNow);
    });

    public Task DeleteStoreAsync(string name) => ChangeAsync(db =>
    {
        var store = Current.FindStore(name) ?? throw new AccountException(404, "This store does not exist.");
        if (store.IsMain)
            throw new AccountException(409, "The main store comes from the settings of the server and cannot be deleted.");
        if (db.HasContent(store))
            throw new AccountException(409, "The store is not empty. Delete its containers, file shares, queues and tables first. A deleted container counts until it can no longer be restored.");
        db.DeleteStore(store);
    });

    // ---- Users ----

    /// <param name="name">Name of the user.</param>
    /// <param name="password">Null for an app.</param>
    /// <param name="isAdmin">Gives every permission.</param>
    public Task CreateUserAsync(string name, string? password, bool isAdmin)
    {
        var hash = password is null ? null : HashNew(password);
        return ChangeAsync(db =>
        {
            RequireValidName(name);
            if (Current.FindUser(name) is not null)
                throw new AccountException(409, "There is already a user or app of this name.");
            if (isAdmin && hash is null)
                throw new AccountException(400, "An app cannot be a server admin.");
            db.InsertUser(new User(name, hash, hash is not null, isAdmin, false, DateTimeOffset.UtcNow));
        });
    }

    public Task DeleteUserAsync(string name) => ChangeAsync(db => db.DeleteUser(GetUser(name).Name));

    public Task SetDisabledAsync(string name, bool isDisabled) => ChangeAsync(db => db.SaveUser(GetUser(name) with { IsDisabled = isDisabled }));

    /// <summary>Returns the hash of the new password.</summary>
    /// <param name="name">Name of the user.</param>
    /// <param name="password">The new one.</param>
    /// <param name="mustChange">Whether somebody else has chosen it.</param>
    public async Task<string> SetPasswordAsync(string name, string password, bool mustChange)
    {
        var hash = HashNew(password);
        await ChangeAsync(db =>
        {
            var user = GetUser(name);
            if (user.Password is null)
                throw new AccountException(409, "An app has no password. It uses keys.");
            db.SaveUser(user with { Password = hash, MustChange = mustChange });
        });
        return hash;
    }

    // ---- Keys ----

    /// <summary>Creates a key and returns it. This is the only time that it can be read.</summary>
    /// <param name="name">Name of the key.</param>
    /// <param name="store">The store it opens.</param>
    /// <param name="user">Whose permissions it has, null for a key that can do everything in the store.</param>
    public async Task<string> CreateKeyAsync(string name, StoreScope store, string? user)
    {
        var secret = RandomNumberGenerator.GetBytes(SecretBytes);
        await ChangeAsync(db =>
        {
            RequireFreeAccountName(name);
            db.RequireStore(store);
            if (user is not null && !Current.RightsOf(GetUser(user) with { IsDisabled = false }, store).ReachesAny(store))
                throw new AccountException(409, "Without access to anything in this store, the key would be of no use.");
            db.InsertAccessKey(name, store, user, SecretBox.Close(_main.Keys[0], name, secret), DateTimeOffset.UtcNow);
        });
        return Convert.ToBase64String(secret);
    }

    /// <param name="name">Name of the key.</param>
    /// <param name="user">Whose key it has to be, null for one that belongs to nobody.</param>
    public Task DeleteKeyAsync(string name, string? user) => ChangeAsync(db =>
    {
        if (Current.FindKey(name) is not { } key || !string.Equals(key.User, user, StringComparison.Ordinal))
            throw new AccountException(404, "This key does not exist.");
        db.DeleteAccessKey(name);
    });

    // ---- Permissions ----

    public Task AddPermissionAsync(string user, StoreScope store, ServiceKind? service, string name, Role role) => ChangeAsync(db =>
    {
        GetUser(user);
        RequireRole(role);
        var pattern = name.EndsWith('*') ? name[..^1] : name;
        if (name.Length is 0 or > MaxPatternLength || !pattern.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '$'))
            throw new AccountException(400, "This is not a valid name, or beginning of a name with a star.");
        db.RequireStore(store);
        if (Current.PermissionsOf(user).Any(existing => existing.Store == store && existing.Service == service &&
                                                       existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new AccountException(409, "There is already a role for this. Change it instead.");
        db.InsertPermission(new RoleAssignment(0, user, store, service, name, role));
    });

    public Task ChangePermissionAsync(string user, long id, Role role) => ChangeAsync(db =>
    {
        RequireRole(role);
        db.SaveRole(GetPermission(user, id).Id, role);
    });

    public Task DeletePermissionAsync(string user, long id) => ChangeAsync(db => db.DeletePermission(GetPermission(user, id).Id));

    // ---- Last use ----

    /// <summary>Remembers that a key was used. It is written later, because this happens with every request.</summary>
    internal void MarkUsed(AccessKey? key)
    {
        if (key is not null)
            _uses[key.Name] = DateTimeOffset.UtcNow;
    }

    /// <summary>Remembers that somebody has used the web page.</summary>
    internal void MarkUsed(User user) => _visits[user.Name] = DateTimeOffset.UtcNow;

    /// <summary>When a key was last used, also when that is not in the database yet.</summary>
    public DateTimeOffset? LastUse(AccessKey key) => LastUse(_uses, key.Name, key.Created) ?? key.LastUsed;

    /// <summary>When the user was last on the web page. Keys count for themselves.</summary>
    public DateTimeOffset? LastUse(User user) => LastUse(_visits, user.Name, user.Created) ?? user.LastUsed;

    internal async Task SaveUsesAsync()
    {
        var (uses, visits) = (_uses.ToArray(), _visits.ToArray());
        if (uses.Length + visits.Length == 0)
            return;
        await ChangeAsync(db =>
        {
            foreach (var (name, time) in uses)
            {
                if (Current.FindKey(name) is { } key && time >= key.Created)
                    db.SaveLastUse(key, time);
            }

            foreach (var (name, time) in visits)
            {
                if (Current.FindUser(name) is { } user && time >= user.Created)
                    db.SaveLastUse(user, time);
            }
        });
        // One that was used again in the meantime stays for the next time.
        foreach (var use in uses)
            _uses.TryRemove(use);
        foreach (var visit in visits)
            _visits.TryRemove(visit);
    }

    // What was deleted can leave its time behind for something new of the same name.
    private static DateTimeOffset? LastUse(ConcurrentDictionary<string, DateTimeOffset> uses, string name, DateTimeOffset created) =>
        uses.TryGetValue(name, out var time) && time >= created ? time : null;

    // ---- Helpers ----

    /// <summary>
    /// Runs one change after the other, so that what it checks in <see cref="Current"/> is still true when it is saved. The
    /// change can run twice, see <see cref="MetadataDatabase.WriteAsync{T}"/>.
    /// </summary>
    private async Task ChangeAsync(Action<WriteDb> change)
    {
        await _changes.WaitAsync();
        try
        {
            Replace(await _storage.Database.WriteAsync(db =>
            {
                change(db);
                return Load(db, _main);
            }));
        }
        catch (CommitUnknownException)
        {
            // Only the database knows what is true now. While it cannot be asked, whoever has just lost their access would
            // keep it, so this does not end before there is an answer.
            await ReloadAsync();
            throw;
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task ReloadAsync()
    {
        while (true)
        {
            try
            {
                Replace(await _storage.Database.ReadAsync(db => Load(db, _main)));
                return;
            }
            catch (StorageUnavailableException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stopping.Token);
            }
        }
    }

    private void Replace(AccountDirectory directory)
    {
        _current = directory;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static AccountDirectory Load(Db db, StorageAccount main) => new(main, db.Stores(), db.Users(),
        db.AccessKeys((name, stored) => main.Keys.Select(key => SecretBox.Open(key, name, stored)).FirstOrDefault(secret => secret is not null)),
        db.Permissions());

    /// <summary>
    /// Encrypts the keys again after the account key has changed. While the old one is the second key, they can still be read.
    /// </summary>
    private static async Task RenewSecretsAsync(StorageEngine storage, StorageAccount main)
    {
        var old = (await storage.Database.ReadAsync(db => db.StoredSecrets()))
            .Where(key => SecretBox.Open(main.Keys[0], key.Name, key.Secret) is null)
            .Select(key => (key.Name, Secret: main.Keys.Skip(1).Select(other => SecretBox.Open(other, key.Name, key.Secret)).FirstOrDefault(secret => secret is not null)))
            .Where(key => key.Secret is not null).ToList();
        if (old.Count == 0)
            return;
        await storage.Database.WriteAsync(db =>
        {
            foreach (var (name, secret) in old)
                db.SaveSecret(name, SecretBox.Close(main.Keys[0], name, secret!));
        });
    }

    private User GetUser(string name) => Current.FindUser(name) ?? throw new AccountException(404, "This user or app does not exist.");

    // By user as well, so that a wrong id cannot change somebody else.
    private RoleAssignment GetPermission(string user, long id) => Current.PermissionsOf(user).FirstOrDefault(permission => permission.Id == id) ??
        throw new AccountException(404, "This role was removed in the meantime.");

    private static void RequireRole(Role role)
    {
        if (role is not (Role.Reader or Role.Writer or Role.Manager))
            throw new AccountException(400, "This role does not exist.");
    }

    /// <summary>Stores and keys share their names, because a client gives either of them as the name of the account.</summary>
    private void RequireFreeAccountName(string name)
    {
        RequireValidName(name);
        if (name.Equals(_main.Name, StringComparison.OrdinalIgnoreCase) || Current.FindStore(name) is not null || Current.FindKey(name) is not null)
            throw new AccountException(409, "There is already a store or key of this name.");
    }

    private static void RequireValidName(string name)
    {
        // The first part of 127.0.0.1 would be a store if a name could start with a digit. Other characters are not allowed
        // because the name becomes a part of host names, and a dash separates the service in a signature.
        if (name.Length is < MinNameLength or > MaxNameLength || !char.IsAsciiLetterLower(name[0]) || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)))
            throw new AccountException(400, $"A name has {MinNameLength} to {MaxNameLength} lower-case letters and digits and starts with a letter.");
    }

    private static string HashNew(string password) => password.Length is >= Passwords.MinLength and <= Passwords.MaxLength
        ? Passwords.Hash(password)
        : throw new AccountException(400, $"A password has {Passwords.MinLength} to {Passwords.MaxLength} characters.");
}
