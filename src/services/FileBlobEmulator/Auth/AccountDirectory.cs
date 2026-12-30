using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <summary>The storage account of the settings. Its keys open everything on this server.</summary>
public sealed record StorageAccount(string Name, IReadOnlyList<byte[]> Keys);

/// <summary>Another store than the one of the settings.</summary>
public sealed record StoreEntry(StoreScope Scope, DateTimeOffset Created);

/// <summary>Someone, or an app, with permissions of its own.</summary>
/// <param name="Name">Name for signing in to the web page.</param>
/// <param name="Password">Hash of the password. An app has none, so it cannot sign in and only uses keys.</param>
/// <param name="MustChange">The password was chosen by an admin and opens nothing until it is changed.</param>
/// <param name="IsAdmin">Has every permission, and manages stores and users.</param>
/// <param name="IsDisabled">Neither the password nor the keys work.</param>
/// <param name="Created">When it was added.</param>
/// <param name="LastUsed">When the web page was last used. Null when it never was.</param>
public sealed record User(string Name, string? Password, bool MustChange, bool IsAdmin, bool IsDisabled, DateTimeOffset Created, DateTimeOffset? LastUsed = null);

/// <summary>A key for the connection string of a client.</summary>
/// <param name="Name">The client gives it as the name of the account.</param>
/// <param name="Store">The only store it opens.</param>
/// <param name="User">Whose permissions it has. Null for a key that can do everything in its store.</param>
/// <param name="Secret">Null when it was encrypted with an account key that this server does not have.</param>
/// <param name="Created">When it was made.</param>
/// <param name="LastUsed">Null when it was never used.</param>
public sealed record AccessKey(string Name, StoreScope Store, string? User, byte[]? Secret, DateTimeOffset Created, DateTimeOffset? LastUsed);

/// <summary>A key that a request can be signed with, and what it allows.</summary>
/// <param name="Names">The names of the account that can be part of the signature. The first one is that of the key.</param>
/// <param name="Keys">Every key that is valid for them.</param>
/// <param name="Rights">What whoever has the key may do.</param>
/// <param name="AccessKey">Null for the account keys of the settings, and for links that a user has made on the web page.</param>
public sealed record Signer(IReadOnlyList<string> Names, IReadOnlyList<byte[]> Keys, Rights Rights, AccessKey? AccessKey);

/// <summary>
/// All stores, users, keys and permissions at one moment. It never changes and is only replaced as a whole, so a request
/// cannot see a half of a change.
/// </summary>
public sealed class AccountDirectory
{
    private readonly StorageAccount _main;
    private readonly Dictionary<string, StoreEntry> _stores;
    private readonly Dictionary<string, User> _users;
    private readonly Dictionary<string, AccessKey> _keys;
    private readonly ILookup<StoreScope, AccessKey> _keysByStore;
    private readonly ILookup<string, RoleAssignment> _permissions;
    private readonly Dictionary<string, byte[][]> _linkKeys;

    public AccountDirectory(
        StorageAccount main, IReadOnlyList<StoreEntry> stores, IReadOnlyList<User> users, IReadOnlyList<AccessKey> keys, IReadOnlyList<RoleAssignment> permissions)
    {
        _main = main;
        _stores = stores.ToDictionary(store => store.Scope.Name, StringComparer.Ordinal);
        _users = users.ToDictionary(user => user.Name, StringComparer.Ordinal);
        _keys = keys.ToDictionary(key => key.Name, StringComparer.Ordinal);
        _keysByStore = keys.ToLookup(key => key.Store);
        _permissions = permissions.ToLookup(permission => permission.User, StringComparer.Ordinal);
        _linkKeys = users.Where(user => user is { Password: not null, IsDisabled: false })
            .ToDictionary(user => user.Name, user => main.Keys.Select(key => LinkKeyOf(key, user)).ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Whether anybody has less than full access to the server.</summary>
    public bool HasLimitedAccess => _users.Count > 0 || _keys.Count > 0 || _stores.Count > 0;

    /// <summary>Without the main store.</summary>
    public IReadOnlyCollection<StoreEntry> OtherStores => _stores.Values;
    public IEnumerable<StoreScope> Stores => _stores.Values.Select(store => store.Scope).Prepend(StoreScope.Main);
    public IReadOnlyCollection<User> Users => _users.Values;
    public IReadOnlyCollection<AccessKey> Keys => _keys.Values;

    public User? FindUser(string name) => _users.GetValueOrDefault(name);
    public AccessKey? FindKey(string name) => _keys.GetValueOrDefault(name);
    public IEnumerable<RoleAssignment> PermissionsOf(string user) => _permissions[user];

    /// <summary>What clients call a store.</summary>
    public string NameOf(StoreScope store) => store.IsMain ? _main.Name : store.Name;

    public StoreScope? FindStore(string name) =>
        name.Equals(_main.Name, StringComparison.Ordinal) ? StoreScope.Main : _stores.GetValueOrDefault(name)?.Scope;

    /// <inheritdoc cref="AccountRepository.CreationOf"/>
    public long? CreationOf(StoreScope store) => store.IsMain ? 0 : _stores.GetValueOrDefault(store.Name)?.Created.Ticks;

    /// <summary>The store in the first part of a host name, which has no upper and lower case.</summary>
    public StoreScope? FindStoreOfHost(string label) =>
        label.Equals(_main.Name, StringComparison.OrdinalIgnoreCase) ? StoreScope.Main : _stores.GetValueOrDefault(label.ToLowerInvariant())?.Scope;

    /// <summary>
    /// Reads the name a client has signed with, where that is all it says about the store. Nothing is proven by it.
    /// </summary>
    public (string Name, StoreScope Store, ServiceKind? Service)? ReadSigningName(string name)
    {
        if (StoreOfName(name) is { } store)
            return (name, store, null);
        foreach (var kind in Enum.GetValues<ServiceKind>())
        {
            var suffix = Mount.SigningName("", kind);
            if (name.EndsWith(suffix, StringComparison.Ordinal) && StoreOfName(name[..^suffix.Length]) is { } named)
                return (name[..^suffix.Length], named, kind);
        }

        return null;
    }

    /// <summary>Everyone whose signature is valid in a store. The account key of the settings comes first.</summary>
    public IEnumerable<Signer> SignersOf(StoreScope store)
    {
        yield return new Signer([NameOf(store)], _main.Keys, Rights.All, null);
        foreach (var key in _keysByStore[store])
        {
            if (SignerOf(key) is { } signer)
                yield return signer;
        }

        foreach (var name in _linkKeys.Keys)
        {
            if (LinkSignerOf(_users[name], store) is { } signer)
                yield return signer;
        }
    }

    /// <summary>
    /// Signs the links that a user makes on the web page. They stop working when the user loses the access or is deleted,
    /// which a link signed with the account key would not. Null when the user cannot sign in or reaches nothing there.
    /// </summary>
    public Signer? LinkSignerOf(User user, StoreScope store) =>
        _linkKeys.TryGetValue(user.Name, out var keys) && RightsOf(user, store) is var rights && rights.ReachesAny(store)
            ? new Signer([NameOf(store)], keys, rights, null)
            : null;

    /// <summary>
    /// Everyone who can have signed with a name. The name of the store can come with any key: some clients, such as the
    /// Data Lake commands of the Azure CLI, take it from the address and not from the connection string.
    /// </summary>
    public IEnumerable<Signer> SignersNamed(StoreScope store, string name)
    {
        if (name.Equals(NameOf(store), StringComparison.Ordinal))
            return SignersOf(store);
        return _keys.GetValueOrDefault(name) is { } key && key.Store == store && SignerOf(key) is { } signer ? [signer] : [];
    }

    /// <param name="user">The user.</param>
    /// <param name="store">For a key, which opens only one store. Null for the user in person.</param>
    public Rights RightsOf(User user, StoreScope? store) => user switch
    {
        { IsDisabled: true } => Rights.Nobody,
        { IsAdmin: true } => store is { } only ? Rights.WholeStore(only) : Rights.All,
        _ => Rights.Of(_permissions[user.Name], store)
    };

    // With the time, so that a new user of the same name does not bring old links back.
    private static byte[] LinkKeyOf(byte[] accountKey, User user) => HKDF.DeriveKey(HashAlgorithmName.SHA256, accountKey, 32,
        info: Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"FileBlobEmulator links {user.Name} {user.Created.Ticks}")));

    private StoreScope? StoreOfName(string name) => FindStore(name) ?? _keys.GetValueOrDefault(name)?.Store;

    // A token is often made with the name of the store in the address and the key of an app. The key is what counts.
    private Signer? SignerOf(AccessKey key)
    {
        if (key.Secret is not { } secret)
            return null;
        if (key.User is null)
            return new Signer([key.Name, NameOf(key.Store)], [secret], Rights.WholeStore(key.Store), key);
        return _users.GetValueOrDefault(key.User) is { IsDisabled: false } user
            ? new Signer([key.Name, NameOf(key.Store)], [secret], RightsOf(user, key.Store), key)
            : null;
    }
}
