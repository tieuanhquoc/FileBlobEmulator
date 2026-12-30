using System.Data.Common;
using System.Globalization;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <param name="Containers">Number of containers.</param>
/// <param name="Shares">Number of file shares.</param>
/// <param name="Queues">Number of queues.</param>
/// <param name="Tables">Number of tables.</param>
/// <param name="Bytes">Length of all blobs and files, also of snapshots and older versions. They can share content.</param>
internal sealed record StoreUsage(int Containers, int Shares, int Queues, int Tables, long Bytes);

/// <summary>SQL for stores, users, keys and permissions. Names are checked before they get here.</summary>
internal static class AccountRepository
{
    public static List<StoreEntry> Stores(this Db db) => db.Query("SELECT name, created FROM stores",
        row => new StoreEntry(new StoreScope(row.GetString(0)), Time(row, 1)));

    public static List<User> Users(this Db db) => db.Query("SELECT name, password, must_change, is_admin, disabled, created, last_used FROM users",
        row => new User(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetInt64(2) != 0, row.GetInt64(3) != 0, row.GetInt64(4) != 0, Time(row, 5),
            row.IsDBNull(6) ? null : Time(row, 6)));

    /// <param name="db">Any connection.</param>
    /// <param name="open">Decrypts the secret of a key, given its name and the stored value.</param>
    public static List<AccessKey> AccessKeys(this Db db, Func<string, string, byte[]?> open) => db.Query(
        "SELECT name, store, user_name, secret, created, last_used FROM access_keys",
        row => new AccessKey(row.GetString(0), new StoreScope(row.GetString(1)), row.IsDBNull(2) ? null : row.GetString(2),
            open(row.GetString(0), row.GetString(3)), Time(row, 4), row.IsDBNull(5) ? null : Time(row, 5)));

    public static List<(string Name, string Secret)> StoredSecrets(this Db db) =>
        db.Query("SELECT name, secret FROM access_keys", row => (row.GetString(0), row.GetString(1)));

    public static List<RoleAssignment> Permissions(this Db db) => db.Query(
        "SELECT id, user_name, store, service, name, role FROM permissions ORDER BY id",
        row => new RoleAssignment(row.GetInt64(0), row.GetString(1), new StoreScope(row.GetString(2)),
            row.GetString(3) is { Length: > 0 } service ? Enum.Parse<ServiceKind>(service) : null, row.GetString(4), Enum.Parse<Role>(row.GetString(5))));

    /// <summary>
    /// Refuses to add something to a store that was deleted after the request had begun. It would be there again as soon as
    /// somebody creates a store of the same name.
    /// </summary>
    public static void RequireStore(this Db db, StoreScope store)
    {
        if (db.CreationOf(store) is null)
            throw new StorageException(404, "ResourceNotFound", $"The storage account '{store.Name}' does not exist on this server.");
    }

    /// <summary>
    /// Tells a store from a deleted one of the same name. Null when there is none, and 0 for the main store, which is
    /// always there.
    /// </summary>
    public static long? CreationOf(this Db db, StoreScope store) =>
        store.IsMain ? 0 : db.First("SELECT created FROM stores WHERE name = ?1", row => new StoreEntry(store, Time(row, 0)), store.Name)?.Created.Ticks;

    public static void InsertStore(this WriteDb db, string name, DateTimeOffset now) =>
        db.Execute("INSERT INTO stores(name, created) VALUES(?1, ?2)", name, now.Ticks);

    /// <summary>Whether a store still has anything in it. A deleted container that can be restored counts.</summary>
    public static bool HasContent(this Db db, StoreScope store)
    {
        // The character after the separator ends the range of names that start with the prefix.
        var (from, to) = (db.Key(store.Prefix), db.Key(store.Name + (char)(StoreScope.Separator + 1)));
        return db.Scalar<long>("SELECT COUNT(*) FROM containers WHERE name >= ?1 AND name < ?2", from, to) > 0 ||
               db.Scalar<long>("SELECT COUNT(*) FROM queues WHERE name >= ?1 AND name < ?2", from, to) > 0 ||
               db.Scalar<long>("SELECT COUNT(*) FROM tables WHERE name >= ?1 AND name < ?2", from, to) > 0 ||
               db.Scalar<long>("SELECT COUNT(*) FROM shares WHERE name >= ?1 AND name < ?2", from, to) > 0;
    }

    public static void DeleteStore(this WriteDb db, StoreScope store)
    {
        db.Execute("DELETE FROM permissions WHERE store = ?1", store.Name);
        db.Execute("DELETE FROM access_keys WHERE store = ?1", store.Name);
        ServiceProperties.Delete(db, store);
        db.Execute("DELETE FROM stores WHERE name = ?1", store.Name);
    }

    public static void InsertUser(this WriteDb db, User user) => db.Execute(
        "INSERT INTO users(name, password, must_change, is_admin, disabled, created) VALUES(?1, ?2, ?3, ?4, ?5, ?6)",
        user.Name, user.Password, Flag(user.MustChange), Flag(user.IsAdmin), Flag(user.IsDisabled), user.Created.Ticks);

    public static void SaveUser(this WriteDb db, User user) => db.Execute(
        "UPDATE users SET password = ?2, must_change = ?3, is_admin = ?4, disabled = ?5 WHERE name = ?1",
        user.Name, user.Password, Flag(user.MustChange), Flag(user.IsAdmin), Flag(user.IsDisabled));

    public static void DeleteUser(this WriteDb db, string name)
    {
        db.Execute("DELETE FROM permissions WHERE user_name = ?1", name);
        db.Execute("DELETE FROM access_keys WHERE user_name = ?1", name);
        db.Execute("DELETE FROM users WHERE name = ?1", name);
    }

    public static void InsertAccessKey(this WriteDb db, string name, StoreScope store, string? user, string secret, DateTimeOffset now) => db.Execute(
        "INSERT INTO access_keys(name, store, user_name, secret, created) VALUES(?1, ?2, ?3, ?4, ?5)",
        name, store.Name, user, secret, now.Ticks);

    public static void SaveSecret(this WriteDb db, string name, string secret) =>
        db.Execute("UPDATE access_keys SET secret = ?2 WHERE name = ?1", name, secret);

    public static void SaveLastUse(this WriteDb db, AccessKey key, DateTimeOffset time) =>
        db.Execute("UPDATE access_keys SET last_used = ?2 WHERE name = ?1", key.Name, time.Ticks);

    public static void SaveLastUse(this WriteDb db, User user, DateTimeOffset time) =>
        db.Execute("UPDATE users SET last_used = ?2 WHERE name = ?1", user.Name, time.Ticks);

    /// <summary>What is in every store, without what is deleted and can still be restored.</summary>
    public static Dictionary<StoreScope, StoreUsage> StoreUsage(this Db db)
    {
        var usage = new Dictionary<StoreScope, StoreUsage>();
        // Databases differ in the type of a sum.
        static (string Name, long Bytes) Read(DbDataReader row) => (KeyCodec.Read(row, 0), Convert.ToInt64(row.GetValue(1), CultureInfo.InvariantCulture));
        void Count(List<(string Name, long Bytes)> rows, Func<StoreUsage, long, StoreUsage> add)
        {
            foreach (var (name, bytes) in rows)
            {
                var store = ResourceKey.Load(name).Store;
                usage[store] = add(usage.GetValueOrDefault(store) ?? new StoreUsage(0, 0, 0, 0, 0), bytes);
            }
        }

        Count(db.Query("SELECT name, COALESCE((SELECT SUM(length) FROM blobs WHERE container_id = containers.id), 0) FROM containers WHERE expires IS NULL", Read),
            (sum, bytes) => sum with { Containers = sum.Containers + 1, Bytes = sum.Bytes + bytes });
        // A snapshot of a share is a row of its own.
        Count(db.Query("SELECT name, COALESCE((SELECT SUM(length) FROM share_items WHERE share_id = shares.id), 0) FROM shares WHERE snapshot = ?1", Read, db.Key(Schema.BaseBlob)),
            (sum, bytes) => sum with { Shares = sum.Shares + 1, Bytes = sum.Bytes + bytes });
        Count(db.Query("SELECT name, 0 FROM queues", Read), (sum, _) => sum with { Queues = sum.Queues + 1 });
        Count(db.Query("SELECT name, 0 FROM tables", Read), (sum, _) => sum with { Tables = sum.Tables + 1 });
        return usage;
    }

    public static void DeleteAccessKey(this WriteDb db, string name) => db.Execute("DELETE FROM access_keys WHERE name = ?1", name);

    public static void InsertPermission(this WriteDb db, RoleAssignment permission) => db.Execute(
        "INSERT INTO permissions(user_name, store, service, name, role) VALUES(?1, ?2, ?3, ?4, ?5)",
        permission.User, permission.Store.Name, permission.Service?.ToString() ?? "", permission.Name, permission.Role.ToString());

    public static void SaveRole(this WriteDb db, long id, Role role) =>
        db.Execute("UPDATE permissions SET role = ?2 WHERE id = ?1", id, role.ToString());

    public static void DeletePermission(this WriteDb db, long id) => db.Execute("DELETE FROM permissions WHERE id = ?1", id);

    private static long Flag(bool value) => value ? 1 : 0;

    private static DateTimeOffset Time(DbDataReader row, int column) => new(row.GetInt64(column), TimeSpan.Zero);
}
