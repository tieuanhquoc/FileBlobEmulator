using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <summary>What somebody may do with a container, queue, table or share. Each role includes the ones before it.</summary>
public enum Role
{
    None,

    /// <summary>List and read.</summary>
    Reader,

    /// <summary>Change what is inside.</summary>
    Writer,

    /// <summary>Create and delete it, and change who else can reach it.</summary>
    Manager
}

/// <summary>A role that a user has. Without one there is no access.</summary>
/// <param name="Id">Id of the row.</param>
/// <param name="User">Name of the user.</param>
/// <param name="Store">The store it is for.</param>
/// <param name="Service">Null for all services.</param>
/// <param name="Name">One name, the beginning of names with a star at the end, or only the star.</param>
/// <param name="Role">The role.</param>
public sealed record RoleAssignment(long Id, string User, StoreScope Store, ServiceKind? Service, string Name, Role Role)
{
    public const string Everything = "*";

    /// <param name="service">The service of the request.</param>
    /// <param name="name">Null for the service as a whole, which only a permission for everything in it covers.</param>
    public bool Covers(ServiceKind service, string? name)
    {
        if (Service is { } only && only != service)
            return false;
        if (Name.Equals(Everything, StringComparison.Ordinal))
            return true;
        // Names of tables do not depend on case, and in all others there are no upper-case letters.
        return name is not null && (Name.EndsWith('*')
            ? name.StartsWith(Name[..^1], StringComparison.OrdinalIgnoreCase)
            : name.Equals(Name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Everything a caller may do. It belongs to whoever signed the request, or the token in it, so a token never allows
/// more than the key it was made with.
/// </summary>
public sealed class Rights
{
    /// <summary>For the account key of the settings and for server admins.</summary>
    public static readonly Rights All = new(null, null);

    /// <summary>For a request that nobody signed. It gets what is public, and nothing else.</summary>
    public static readonly Rights Nobody = new(null, []);

    private readonly StoreScope? _store;
    private readonly IReadOnlyList<RoleAssignment>? _permissions;

    private Rights(StoreScope? store, IReadOnlyList<RoleAssignment>? permissions) => (_store, _permissions) = (store, permissions);

    /// <summary>For a key that is not tied to a user.</summary>
    public static Rights WholeStore(StoreScope store) => new(store, null);

    /// <param name="permissions">Those of one user.</param>
    /// <param name="store">Leaves out the other stores, for a key. Null for the user in person.</param>
    public static Rights Of(IEnumerable<RoleAssignment> permissions, StoreScope? store) => new(store, [.. permissions]);

    /// <summary>Whether this includes the administration of the server.</summary>
    public bool IsAll => _store is null && _permissions is null;

    /// <param name="store">The store.</param>
    /// <param name="service">The service.</param>
    /// <param name="name">Name of the container, queue, table or share, null for the service as a whole.</param>
    public Role RoleFor(StoreScope store, ServiceKind service, string? name)
    {
        if (_store is { } only && only != store)
            return Role.None;
        if (_permissions is null)
            return Role.Manager;
        var role = Role.None;
        foreach (var permission in _permissions)
        {
            if (permission.Role > role && permission.Store == store && permission.Covers(service, name))
                role = permission.Role;
        }

        return role;
    }

    /// <summary>Whether anything in a service can be reached. That is enough to ask for a list, which has only those.</summary>
    public bool ReachesAny(StoreScope store, ServiceKind service) => (_store is null || _store == store) &&
        (_permissions is null || _permissions.Any(permission => permission.Store == store && (permission.Service is null || permission.Service == service)));

    /// <summary>Whether anything in a store can be reached.</summary>
    public bool ReachesAny(StoreScope store) => (_store is null || _store == store) &&
        (_permissions is null || _permissions.Any(permission => permission.Store == store));
}
