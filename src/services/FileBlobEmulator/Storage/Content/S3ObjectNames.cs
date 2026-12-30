using System.Buffers;
using System.Text;
using System.Xml;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Keys of new objects: container/path~id for a whole blob, container/path~parts/id for a piece of one, and
/// container/path/~id for a directory. Other stores than the main one have a folder each. The id makes a key unique, so
/// nothing is ever written over another object, and the rest is only for people who look into the bucket. Nothing reads the name of a blob from it, so it may be
/// shortened and cleaned.
/// </summary>
internal static class S3ObjectNames
{
    private const string WholeMark = "~";
    private const string PartsMark = "~parts/";

    // Inside the folder. An object with only the name of the folder could not have an id, and a folder that is deleted
    // and created again would lose the new object together with the old one.
    private const string FolderMark = "/~";

    // Not valid names for a container, so they never meet one.
    private const string SharesFolder = "_shares/";
    private const string StoresFolder = "_stores/";

    // How every object was named before schema version 4. A container can be called chunks too, but its objects always
    // have one of the marks.
    private const string OldFolder = "chunks/";

    private static readonly SearchValues<char> IdCharacters = SearchValues.Create("0123456789abcdef");

    private const int IdLength = 32;
    private const int MaxKeyBytes = 1024;

    // Several compatible services keep each object as a file.
    private const int MaxSegmentBytes = 255;

    /// <summary>The key below the prefix of the store.</summary>
    public static string Create(string prefix, ContentOwner owner, string id)
    {
        var mark = owner.IsFolder ? FolderMark : owner.IsWhole ? WholeMark : PartsMark;
        var store = owner.Root.Store;
        var folder = (store.IsMain ? "" : StoresFolder + Clean(store.Name, MaxSegmentBytes) + "/") +
                     (owner.IsShare ? SharesFolder : "") + Clean(owner.Root.Name, MaxSegmentBytes) + "/";
        var room = MaxKeyBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(folder) - mark.Length - IdLength;
        var path = Shorten(string.Join('/', owner.Path.Split('/').Select(segment => Clean(segment, MaxSegmentBytes))), room);
        // What comes before the next slash becomes a part of the last segment. Which one that is, is only known after the
        // path was shortened.
        var slash = mark.IndexOf('/', StringComparison.Ordinal);
        var added = slash < 0 ? mark.Length + IdLength : slash;
        var last = path.LastIndexOf('/') + 1;
        return folder + path[..last] + Shorten(path[last..], MaxSegmentBytes - added) + mark + id;
    }

    /// <summary>Key of an object from before schema version 4.</summary>
    public static string Old(string id) => OldFolder + id;

    /// <summary>The id in a key, and the key as it is stored with a chunk. Null when no server has written it.</summary>
    public static (string Id, string? Key)? Parse(string key)
    {
        if (key.Length <= IdLength || key.AsSpan(key.Length - IdLength).ContainsAnyExcept(IdCharacters))
            return null;
        var id = key[^IdLength..];
        var rest = key.AsSpan(0, key.Length - IdLength);
        if (rest.SequenceEqual(OldFolder))
            return (id, null);
        return rest.EndsWith(WholeMark, StringComparison.Ordinal) || rest.EndsWith(PartsMark, StringComparison.Ordinal) ? (id, key) : null;
    }

    /// <summary>
    /// Replaces what a service or a tool for S3 may treat in its own way. Characters that XML does not allow would even
    /// make the listing of the whole bucket unreadable.
    /// </summary>
    private static string Clean(string segment, int maxBytes)
    {
        if (segment is "" or "." or "..")
            return "_";
        var cleaned = new StringBuilder(segment.Length);
        // A half of a surrogate pair comes out as the replacement character.
        foreach (var rune in segment.EnumerateRunes())
        {
            var isTrouble = rune.Value is '%' or '\\' || Rune.IsControl(rune) || (rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value));
            cleaned.Append(isTrouble ? "_" : rune.ToString());
        }

        return Shorten(cleaned.ToString(), maxBytes);
    }

    private static string Shorten(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        var (length, bytes) = (0, 0);
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
                break;
            length += rune.Utf16SequenceLength;
        }

        return text[..length];
    }
}
