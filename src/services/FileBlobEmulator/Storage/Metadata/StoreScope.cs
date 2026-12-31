using FileBlobEmulator.Http;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// One of the stores that share a database. The main one is the account of the settings. Its name is not in the
/// database, so it can be changed there without losing anything.
/// </summary>
/// <param name="Name">Empty for the main store.</param>
public readonly record struct StoreScope(string Name)
{
    // Not allowed in the name of a container, queue, table, share or store, so names of two stores never meet.
    internal const char Separator = '/';

    public static readonly StoreScope Main = new("");

    public bool IsMain => string.IsNullOrEmpty(Name);

    /// <summary>What every name of this store starts with in the database.</summary>
    internal string Prefix => IsMain ? "" : Name + Separator;

    /// <summary>A container, queue, table or share of this store.</summary>
    public ResourceKey Resource(string? name) => new(this, name ?? "");

    /// <summary>Whether a name from the database belongs to this store.</summary>
    internal bool Owns(string stored) => IsMain
        ? !stored.Contains(Separator, StringComparison.Ordinal)
        : stored.StartsWith(Prefix, StringComparison.Ordinal);
}

/// <summary>
/// The name of a container, queue, table or share together with its store. Every query by name takes one of these and
/// not a text, so that code that forgets the store does not compile.
/// </summary>
public readonly record struct ResourceKey
{
    /// <param name="store">The store.</param>
    /// <param name="name">What clients call it. Clients choose this freely, also with an encoded slash in the address.</param>
    public ResourceKey(StoreScope store, string name)
    {
        if (name.Contains(StoreScope.Separator, StringComparison.Ordinal))
            throw new StorageException(400, "InvalidResourceName", "The specified resource name contains invalid characters.");
        (Store, Name) = (store, name);
    }

    public StoreScope Store { get; }

    /// <summary>What clients call it.</summary>
    public string Name { get; }

    /// <summary>The name in the database.</summary>
    internal string Stored => Store.Prefix + Name;

    /// <summary>Reads a name from the database.</summary>
    internal static ResourceKey Load(string stored)
    {
        var separator = stored.IndexOf(StoreScope.Separator, StringComparison.Ordinal);
        return separator < 0 ? new ResourceKey(StoreScope.Main, stored) : new ResourceKey(new StoreScope(stored[..separator]), stored[(separator + 1)..]);
    }
}
