using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Blob;

/// <summary>Headers that only operations of Data Lake have.</summary>
internal static class PathHeaders
{
    public const string Owner = "x-ms-owner";
    public const string Group = "x-ms-group";
    public const string Permissions = "x-ms-permissions";
    public const string Umask = "x-ms-umask";
    public const string Acl = "x-ms-acl";
    public const string Properties = "x-ms-properties";
    public const string RenameSource = "x-ms-rename-source";
    public const string Continuation = "x-ms-continuation";

    /// <summary>Headers that describe the content of a file. The service returns them on every read.</summary>
    public static readonly string[] Content =
    [
        "x-ms-content-type", "x-ms-content-encoding", "x-ms-content-language", "x-ms-content-disposition", "x-ms-cache-control", "x-ms-content-md5"
    ];
}

/// <summary>
/// Owner and access control list of a file or directory of Data Lake. The server stores and returns them, but does not
/// apply them: who may do what is decided by the account key, the SAS or the token.
/// </summary>
public sealed record PathAccess(string Owner, string Group, string Acl, bool Sticky = false)
{
    private const string SuperUser = "$superuser";

    // What the service takes when a request says nothing: rwxrwxrwx for directories, rw-rw-rw- for files, without 0027.
    private const int DirectoryMode = 0b111_111_111;
    private const int FileMode = 0b110_110_110;
    private const int DefaultUmask = 0b000_010_111;

    public static readonly PathAccess OfDirectory = new(SuperUser, SuperUser, "user::rwx,group::r-x,other::---");
    public static readonly PathAccess OfFile = new(SuperUser, SuperUser, "user::rw-,group::r--,other::---");

    /// <summary>The short form, such as rwxr-x---. A plus sign says that the list has more than that.</summary>
    public string Permissions()
    {
        var acl = AccessList.Parse(Acl);
        var text = AccessList.Symbolic(acl.Mode >> 6) + AccessList.Symbolic(acl.Mode >> 3) + AccessList.Symbolic(acl.Mode);
        if (Sticky)
            text = text[..8] + (text[8] is 'x' ? 't' : 'T');
        return acl.IsExtended ? text + "+" : text;
    }

    /// <summary>Access of a new path, from the headers of the request and what the parent directory hands down.</summary>
    public static PathAccess ForNew(StorageRequest request, Grant grant, PathAccess parent, bool directory)
    {
        var (owner, group) = (request.Header(PathHeaders.Owner), request.Header(PathHeaders.Group));
        var given = ModeOf(request);
        if (request.Header(PathHeaders.Acl) is { } text)
            return Inherited(grant, parent, directory).Owned(owner, group) with { Acl = AccessList.Parse(text).Checked(directory, text).ToString() };
        var umask = request.Header(PathHeaders.Umask) is { } mask ? Octal(PathHeaders.Umask, mask).Mode : DefaultUmask;
        return Inherited(grant, parent, directory, given?.Mode, umask).Owned(owner, group) with { Sticky = given?.Sticky ?? false };
    }

    /// <summary>Access of a path about which a request says nothing, such as a directory that is created on the way.</summary>
    public static PathAccess Inherited(Grant grant, PathAccess parent, bool directory, int? wanted = null, int umask = DefaultUmask)
    {
        var mode = wanted ?? (directory ? DirectoryMode : FileMode);
        // Default entries of the directory take the place of the umask.
        var acl = AccessList.Parse(parent.Acl).HandedDown(directory) is { } inherited
            ? inherited.WithMode(inherited.Mode & mode)
            : AccessList.Parse(OfDirectory.Acl).WithMode(mode & ~umask);
        return new PathAccess(grant.Bearer?.ObjectId ?? SuperUser, parent.Group, acl.ToString());
    }

    private PathAccess Owned(string? owner, string? group) => this with { Owner = owner ?? Owner, Group = group ?? Group };

    /// <summary>Applies the headers of Set Access Control. What they do not mention stays.</summary>
    public PathAccess With(StorageRequest request, bool directory)
    {
        var changed = Owned(request.Header(PathHeaders.Owner), request.Header(PathHeaders.Group));
        var given = ModeOf(request);
        if (request.Header(PathHeaders.Acl) is { } text)
            return changed with { Acl = AccessList.Parse(text).Checked(directory, text).ToString() };
        return given is { } mode ? changed with { Acl = AccessList.Parse(Acl).WithMode(mode.Mode).ToString(), Sticky = mode.Sticky } : changed;
    }

    /// <summary>One step of a recursive change: replaces the list, or adds, changes or removes single entries.</summary>
    public PathAccess With(AccessList change, string mode, bool directory)
    {
        // Files hand nothing down, so entries for that are meant only for the directories.
        if (!directory)
            change = change.WithoutDefaults();
        var acl = AccessList.Parse(Acl);
        var next = mode switch { "set" => change, "modify" => acl.Merge(change), _ => acl.Without(change) };
        return this with { Acl = next.Completed().ToString() };
    }

    private static (int Mode, bool Sticky)? ModeOf(StorageRequest request)
    {
        if (request.Header(PathHeaders.Permissions) is not { } text)
            return null;
        if (request.Header(PathHeaders.Acl) is not null)
            throw new StorageException(400, "InvalidInput", $"{PathHeaders.Acl} and {PathHeaders.Permissions} can't be used together.");
        if (text.Length is 3 or 4)
            return Octal(PathHeaders.Permissions, text);
        if (text.Length != 9)
            throw StorageException.InvalidHeader(PathHeaders.Permissions, text);
        var sticky = text[8] is 't' or 'T';
        var plain = sticky ? text[..8] + (text[8] is 't' ? 'x' : '-') : text;
        var mode = 0;
        for (var index = 0; index < plain.Length; index += 3)
            mode = (mode << 3) | (AccessList.Bits(plain[index..(index + 3)]) ?? throw StorageException.InvalidHeader(PathHeaders.Permissions, text));
        return (mode, sticky);
    }

    private static (int Mode, bool Sticky) Octal(string header, string text)
    {
        if (text.Length is not (3 or 4) || !text.All(digit => digit is >= '0' and <= '7'))
            throw StorageException.InvalidHeader(header, text);
        var value = text.Aggregate(0, (sum, digit) => (sum << 3) | (digit - '0'));
        return (value & 0b111_111_111, (value & 0b001_000_000_000) != 0);
    }
}

/// <summary>An access control list in the text form of the protocol: [default:]type:id:rwx, separated by commas.</summary>
public sealed class AccessList
{
    private const string Mask = "mask", User = "user", Group = "group", Other = "other";
    private static readonly string[] Types = [User, Group, Mask, Other];
    private static readonly string[] BasicTypes = [User, Group, Other];

    private readonly List<Entry> _entries;

    private AccessList(IEnumerable<Entry> entries) =>
        _entries = [.. entries.OrderBy(entry => entry.Default).ThenBy(entry => Array.IndexOf(Types, entry.Type)).ThenBy(entry => entry.Id, StringComparer.Ordinal)];

    /// <summary>One entry. The bits mean nothing in a list of entries to remove.</summary>
    private sealed record Entry(bool Default, string Type, string Id, int Bits)
    {
        public bool IsBasic(string type) => Id.Length == 0 && Type.Equals(type, StringComparison.Ordinal);

        public bool Names(Entry other) => Default == other.Default && Type.Equals(other.Type, StringComparison.Ordinal) && Id.Equals(other.Id, StringComparison.Ordinal);

        public override string ToString() => $"{(Default ? "default:" : "")}{Type}:{Id}:{Symbolic(Bits)}";
    }

    public bool IsExtended => _entries.Exists(entry => entry.Default || entry.Id.Length > 0 || entry.IsBasic(Mask));

    /// <summary>Bits of owner, group and others. A mask takes the place of the group.</summary>
    public int Mode => (BitsOf(User) << 6) | (BitsOf(HasMask ? Mask : Group) << 3) | BitsOf(Other);

    private bool HasMask => _entries.Exists(entry => !entry.Default && entry.IsBasic(Mask));

    /// <param name="text">The list.</param>
    /// <param name="toRemove">Entries to remove have no permissions.</param>
    public static AccessList Parse(string text, bool toRemove = false)
    {
        var entries = new List<Entry>();
        foreach (var item in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseEntry(item, toRemove) is not { } entry || entries.Exists(entry.Names))
                throw StorageException.InvalidHeader(PathHeaders.Acl, text);
            entries.Add(entry);
        }

        return entries.Count > 0 ? new AccessList(entries) : throw StorageException.InvalidHeader(PathHeaders.Acl, text);
    }

    private static Entry? ParseEntry(string text, bool toRemove)
    {
        var parts = text.Split(':');
        var isDefault = parts[0] is "default";
        if (isDefault)
            parts = parts[1..];
        if (parts.Length is 0 or > 3 || !Types.Contains(parts[0], StringComparer.Ordinal))
            return null;
        var id = parts.Length > 1 ? parts[1] : "";
        if (id.Length > 0 && parts[0] is not (User or Group))
            return null;
        // Owner, group and others always have an entry.
        if (toRemove)
            return (parts.Length < 3 || parts[2].Length == 0) && (isDefault || id.Length > 0 || parts[0] is Mask) ? new Entry(isDefault, parts[0], id, 0) : null;
        return parts.Length == 3 && Bits(parts[2]) is { } bits ? new Entry(isDefault, parts[0], id, bits) : null;
    }

    /// <summary>A whole list needs entries for owner, group and others, and only directories hand something down.</summary>
    public AccessList Checked(bool directory, string text)
    {
        var complete = Array.TrueForAll(BasicTypes, type => _entries.Exists(entry => !entry.Default && entry.IsBasic(type)));
        if (!complete || (!directory && _entries.Exists(entry => entry.Default)))
            throw StorageException.InvalidHeader(PathHeaders.Acl, text);
        return Completed();
    }

    /// <summary>Adds what a list can't be without: the basic entries, and a mask as soon as single users or groups are named.</summary>
    public AccessList Completed()
    {
        var entries = new List<Entry>();
        foreach (var part in _entries.GroupBy(entry => entry.Default))
        {
            var own = part.ToList();
            foreach (var type in BasicTypes)
            {
                if (!own.Exists(entry => entry.IsBasic(type)))
                    own.Add(new Entry(part.Key, type, "", BitsOf(type)));
            }

            if (own.Exists(entry => entry.Id.Length > 0) && !own.Exists(entry => entry.IsBasic(Mask)))
                own.Add(new Entry(part.Key, Mask, "", own.Where(entry => entry.Type is Group || entry.Id.Length > 0).Aggregate(0, (sum, entry) => sum | entry.Bits)));
            entries.AddRange(own);
        }

        return new AccessList(entries);
    }

    public AccessList WithMode(int mode)
    {
        var group = HasMask ? Mask : Group;
        return new AccessList(_entries.Select(entry => entry switch
        {
            { Default: true } => entry,
            _ when entry.IsBasic(User) => entry with { Bits = (mode >> 6) & 7 },
            _ when entry.IsBasic(group) => entry with { Bits = (mode >> 3) & 7 },
            _ when entry.IsBasic(Other) => entry with { Bits = mode & 7 },
            _ => entry
        }));
    }

    /// <summary>What a new child gets from the default entries of its directory, or null when there are none.</summary>
    public AccessList? HandedDown(bool toDirectory)
    {
        var defaults = _entries.FindAll(entry => entry.Default);
        return defaults.Count == 0 ? null : new AccessList([.. defaults.Select(entry => entry with { Default = false }), .. toDirectory ? defaults : []]);
    }

    public AccessList WithoutDefaults() => new(_entries.Where(entry => !entry.Default));
    public AccessList Merge(AccessList change) => new([.. Without(change)._entries, .. change._entries]);
    public AccessList Without(AccessList other) => new(_entries.Where(entry => !other._entries.Exists(entry.Names)));

    public static int? Bits(string text) =>
        text.Length == 3 && text[0] is 'r' or '-' && text[1] is 'w' or '-' && text[2] is 'x' or '-'
            ? (text[0] is 'r' ? 4 : 0) | (text[1] is 'w' ? 2 : 0) | (text[2] is 'x' ? 1 : 0)
            : null;

    public static string Symbolic(int bits) =>
        string.Concat((bits & 4) != 0 ? "r" : "-", (bits & 2) != 0 ? "w" : "-", (bits & 1) != 0 ? "x" : "-");

    public override string ToString() => string.Join(',', _entries);

    private int BitsOf(string type) => _entries.Find(entry => !entry.Default && entry.IsBasic(type))?.Bits ?? 0;
}
