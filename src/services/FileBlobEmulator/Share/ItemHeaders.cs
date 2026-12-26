using System.Globalization;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Share;

/// <summary>Reads and writes the x-ms-file-* headers: attributes, times and permission of a file or directory.</summary>
internal static class ItemHeaders
{
    private const string AttributesHeader = "x-ms-file-attributes";
    private const string CreatedHeader = "x-ms-file-creation-time";
    private const string LastWrittenHeader = "x-ms-file-last-write-time";
    private const string ChangedHeader = "x-ms-file-change-time";
    private const string PermissionHeader = "x-ms-file-permission";
    private const string PermissionKeyHeader = "x-ms-file-permission-key";
    private const string Preserve = "Preserve";
    private const string Source = "Source";
    private const string ReadOnly = "ReadOnly";
    private const string Archive = "Archive";
    private const int MaxPermissionHeader = 8 * 1024;

    private static readonly string[] KnownAttributes =
    [
        ReadOnly, "Hidden", "System", ItemRow.DirectoryType, Archive, "Temporary", "Offline", "NotContentIndexed", "NoScrubData"
    ];

    private static readonly string[] ContentHeaderNames =
    [
        "x-ms-content-type", "x-ms-content-encoding", "x-ms-content-language", "x-ms-content-disposition", "x-ms-cache-control",
        "x-ms-content-md5"
    ];

    /// <summary>State of a new item. What is not given gets the default of the service.</summary>
    public static ItemState ForNew(WriteDb db, StorageRequest request, ItemRow parent, bool isDirectory) => new()
    {
        Attributes = Attributes(request, isDirectory, null, null, isDirectory ? ItemRow.DirectoryType : Archive),
        Created = Time(request, CreatedHeader, null, default, request.Now),
        LastWritten = Time(request, LastWrittenHeader, null, default, request.Now),
        Changed = Time(request, ChangedHeader, null, default, request.Now),
        Permission = Permission(db, parent.ShareId, request, "Inherit", parent.State.Permission),
        Headers = isDirectory ? new ItemState().Headers : ContentHeaders(request),
        Metadata = request.Metadata()
    };

    /// <summary>Changes only what is given.</summary>
    public static ItemState ForChange(WriteDb db, StorageRequest request, ItemRow item) => item.State with
    {
        Attributes = Attributes(request, item.IsDirectory, Preserve, item.State.Attributes, item.State.Attributes),
        Created = Time(request, CreatedHeader, Preserve, item.State.Created, item.State.Created),
        LastWritten = Time(request, LastWrittenHeader, Preserve, item.State.LastWritten, item.State.LastWritten),
        Changed = Time(request, ChangedHeader, Preserve, item.State.Changed, request.Now),
        Permission = Permission(db, item.ShareId, request, Preserve, item.State.Permission)
    };

    /// <summary>State of a copy. The word "source" takes a value over, except for the permission, which has a header for that.</summary>
    /// <param name="db">Transaction of the change.</param>
    /// <param name="request">The request that copies.</param>
    /// <param name="parent">Directory that gets the copy.</param>
    /// <param name="source">State of the copied file, null when it is a blob, which has no such properties.</param>
    /// <param name="sourcePermission">Security descriptor of the copied file.</param>
    public static ItemState ForCopy(WriteDb db, StorageRequest request, ItemRow parent, ItemState? source, string? sourcePermission)
    {
        var mode = request.Header("x-ms-file-permission-copy-mode");
        var copyPermission = string.Equals(mode, Source, StringComparison.OrdinalIgnoreCase);
        var hasPermission = Has(request, PermissionHeader) || Has(request, PermissionKeyHeader);
        if (!string.IsNullOrEmpty(mode) && !copyPermission && !mode.Equals("override", StringComparison.OrdinalIgnoreCase))
            throw StorageException.InvalidHeader("x-ms-file-permission-copy-mode", mode);
        if (copyPermission && (hasPermission || sourcePermission is null))
            throw StorageException.InvalidHeader("x-ms-file-permission-copy-mode", mode);
        // From a blob nothing can be taken over, so the word is refused there.
        var word = source is null ? null : Source;
        var state = new ItemState
        {
            Attributes = Attributes(request, false, word, source?.Attributes, Archive),
            Created = Time(request, CreatedHeader, word, source?.Created ?? default, request.Now),
            LastWritten = Time(request, LastWrittenHeader, word, source?.LastWritten ?? default, request.Now),
            Changed = Time(request, ChangedHeader, word, source?.Changed ?? default, request.Now),
            Permission = copyPermission
                ? db.SavePermission(parent.ShareId, sourcePermission!)
                : Permission(db, parent.ShareId, request, "Inherit", parent.State.Permission)
        };
        return ProtocolParts.IsTrue(request, "x-ms-file-copy-set-archive") && !state.Attributes.Contains(Archive, StringComparison.Ordinal)
            ? state with { Attributes = Canonical(state.Attributes + "|" + Archive, false) ?? state.Attributes }
            : state;
    }

    /// <summary>Time of the last write after a change of content: now, or the old one when the client asks to keep it.</summary>
    public static DateTimeOffset LastWritten(StorageRequest request, ItemRow item) =>
        request.Header(LastWrittenHeader) is { Length: > 0 } text && !text.Equals("Now", StringComparison.OrdinalIgnoreCase)
            ? text.Equals(Preserve, StringComparison.OrdinalIgnoreCase)
                ? item.State.LastWritten
                : throw StorageException.InvalidHeader(LastWrittenHeader, text)
            : request.Now;

    public static BlobHeaders ContentHeaders(StorageRequest request) => new(
        request.Header("x-ms-content-type"), request.Header("x-ms-content-encoding"), request.Header("x-ms-content-language"),
        request.Header("x-ms-content-disposition"), request.Header("x-ms-cache-control"), BodyChecksums.Md5(request, "x-ms-content-md5"));

    public static bool HasContentHeaders(StorageRequest request) => Array.Exists(ContentHeaderNames, name => request.SentHeader(name) is not null);

    /// <summary>Attributes, times and ids, which every operation on an item returns.</summary>
    public static void Write(StorageRequest request, ItemRow item)
    {
        var headers = request.Http.Response.Headers;
        headers[AttributesHeader] = AttributesText(item.State.Attributes);
        headers[CreatedHeader] = XmlBody.Iso8601(item.State.Created);
        headers[LastWrittenHeader] = XmlBody.Iso8601(item.State.LastWritten);
        headers[ChangedHeader] = XmlBody.Iso8601(item.State.Changed);
        headers[PermissionKeyHeader] = item.State.Permission;
        headers["x-ms-file-id"] = ProtocolParts.Text(item.Id);
        headers["x-ms-file-parent-id"] = ProtocolParts.Text(Math.Max(item.Parent, ItemRow.RootId));
    }

    /// <summary>Attributes the way clients expect them, for example "ReadOnly | Archive".</summary>
    public static string AttributesText(string attributes) => attributes.Replace("|", " | ", StringComparison.Ordinal);

    /// <summary>Checks that a text looks like a security descriptor. What it allows has no meaning on this server.</summary>
    public static string CheckDescriptor(string sddl)
    {
        var known = false;
        foreach (var part in (ReadOnlySpan<string>)["O:", "G:", "D:", "S:"])
            known |= sddl.StartsWith(part, StringComparison.OrdinalIgnoreCase);
        return known ? sddl : throw new StorageException(400, "InvalidFilePermission", "The file permission is not a valid security descriptor.");
    }

    public static void RequireTextFormat(string? format)
    {
        if (!string.IsNullOrEmpty(format) && !format.Equals("Sddl", StringComparison.OrdinalIgnoreCase))
            throw StorageException.NotImplemented($"The file permission format '{format}'");
    }

    private static string Permission(WriteDb db, long shareId, StorageRequest request, string keepWord, string kept)
    {
        RequireTextFormat(request.Header("x-ms-file-permission-format"));
        var (text, key) = (request.Header(PermissionHeader), request.Header(PermissionKeyHeader));
        if (!string.IsNullOrEmpty(key))
        {
            return string.IsNullOrEmpty(text) && db.FindPermission(shareId, key) is not null
                ? key
                : throw StorageException.InvalidHeader(PermissionKeyHeader, key);
        }

        if (string.IsNullOrEmpty(text) || text.Equals(keepWord, StringComparison.OrdinalIgnoreCase))
            return kept;
        if (text.Length > MaxPermissionHeader)
            throw new StorageException(400, "FilePermissionTooLarge", "A longer file permission has to be created first and then named by its key.");
        return db.SavePermission(shareId, CheckDescriptor(text));
    }

    private static DateTimeOffset Time(StorageRequest request, string name, string? keepWord, DateTimeOffset kept, DateTimeOffset missing)
    {
        var text = request.Header(name);
        if (string.IsNullOrEmpty(text))
            return missing;
        if (text.Equals("Now", StringComparison.OrdinalIgnoreCase))
            return request.Now;
        if (keepWord is not null && text.Equals(keepWord, StringComparison.OrdinalIgnoreCase))
            return kept;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUniversalTime()
            : throw StorageException.InvalidHeader(name, text);
    }

    private static string Attributes(StorageRequest request, bool isDirectory, string? keepWord, string? kept, string missing)
    {
        var text = request.Header(AttributesHeader);
        if (string.IsNullOrEmpty(text))
            return missing;
        if (keepWord is not null && kept is not null && text.Equals(keepWord, StringComparison.OrdinalIgnoreCase))
            return kept;
        return Canonical(text, isDirectory) ?? throw StorageException.InvalidHeader(AttributesHeader, text);
    }

    /// <summary>Known attributes in a fixed order, or null when the text holds something else.</summary>
    private static string? Canonical(string text, bool isDirectory)
    {
        var given = text.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(name => !name.Equals("None", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (isDirectory)
            given.Add(ItemRow.DirectoryType);
        else if (given.Contains(ItemRow.DirectoryType))
            return null;
        var found = KnownAttributes.Where(given.Contains).ToList();
        if (found.Count != given.Count)
            return null;
        return found.Count == 0 ? "None" : string.Join('|', found);
    }

    private static bool Has(StorageRequest request, string name) => !string.IsNullOrEmpty(request.Header(name));
}
