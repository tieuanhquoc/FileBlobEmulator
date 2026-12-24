using System.Xml.Linq;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Blob;

/// <summary>Blob index tags: the header and XML forms, and the filter language of x-ms-if-tags and Find Blobs by Tags.</summary>
internal static class BlobTags
{
    public static Dictionary<string, string> FromHeader(string? header)
    {
        var pairs = (header ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            return equals < 0
                ? throw StorageException.InvalidHeader("x-ms-tags", header)
                : (Decode(part[..equals]), Decode(part[(equals + 1)..]));
        });
        return Validate(pairs);

        static string Decode(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
    }

    public static Dictionary<string, string> FromXml(XElement? root)
    {
        var set = root?.Element("TagSet") ?? throw StorageException.InvalidXml("The body must be a Tags document with a TagSet.");
        return Validate(set.Elements("Tag").Select(tag => (tag.Element("Key")?.Value ?? "", tag.Element("Value")?.Value ?? "")));
    }

    public static XElement ToXml(Dictionary<string, string> tags) => new("Tags", new XElement("TagSet",
        tags.Select(tag => new XElement("Tag", new XElement("Key", tag.Key), new XElement("Value", tag.Value)))));

    private static Dictionary<string, string> Validate(IEnumerable<(string Key, string Value)> pairs)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            if (key.Length is 0 or > 128 || value.Length > 256 || !key.All(IsAllowed) || !value.All(IsAllowed))
                throw new StorageException(400, "InvalidTag", "Tag keys need 1 to 128 and values up to 256 allowed characters.");
            if (!tags.TryAdd(key, value))
                throw new StorageException(400, "DuplicateTagNames", "The tags specified contain duplicate names.");
        }

        return tags.Count <= 10 ? tags : throw new StorageException(400, "TagsTooLarge", "A blob can have at most 10 tags.");
    }

    private static bool IsAllowed(char c) => char.IsAsciiLetterOrDigit(c) || c is ' ' or '+' or '-' or '.' or '/' or ':' or '=' or '_';
}

/// <summary>
/// Parsed tag expression. Grammar: OR over AND over optional NOT over a comparison or parentheses. Values compare as
/// text, a missing tag matches only the not-equal operator.
/// </summary>
internal sealed class BlobTagFilter
{
    private readonly List<string> _tokens = [];
    private readonly string _text;
    private int _position;
    private readonly Func<string, Dictionary<string, string>, bool> _matches;

    private BlobTagFilter(string text)
    {
        _text = text;
        Tokenize();
        _matches = ParseOr();
        if (_position < _tokens.Count)
            throw Invalid();
    }

    public static BlobTagFilter Parse(string text) => new(text);

    public bool Matches(string container, Dictionary<string, string> tags) => _matches(container, tags);

    private void Tokenize()
    {
        var index = 0;
        while (index < _text.Length)
        {
            var c = _text[index];
            if (char.IsWhiteSpace(c))
            {
                index++;
            }
            else if (c is '\'' or '"')
            {
                var value = new System.Text.StringBuilder();
                while (true)
                {
                    var end = _text.IndexOf(c, index + 1);
                    if (end < 0)
                        throw Invalid();
                    value.Append(_text, index + 1, end - index - 1);
                    index = end + 1;
                    // A doubled quote stands for the quote itself.
                    if (index >= _text.Length || _text[index] != c)
                        break;
                    value.Append(c);
                }

                _tokens.Add(c + value.ToString());
            }
            else if (c is '(' or ')')
            {
                _tokens.Add(c.ToString());
                index++;
            }
            else if (c is '=' or '<' or '>')
            {
                var length = index + 1 < _text.Length && _text[index + 1] is '=' or '>' && c != '=' ? 2 : 1;
                _tokens.Add(_text.Substring(index, length));
                index += length;
            }
            else
            {
                var start = index;
                while (index < _text.Length && !char.IsWhiteSpace(_text[index]) && _text[index] is not ('=' or '<' or '>' or '(' or ')' or '\'' or '"'))
                    index++;
                _tokens.Add(_text[start..index]);
            }
        }
    }

    private Func<string, Dictionary<string, string>, bool> ParseOr()
    {
        var left = ParseAnd();
        while (TakeKeyword("OR"))
        {
            var (first, second) = (left, ParseAnd());
            left = (container, tags) => first(container, tags) || second(container, tags);
        }

        return left;
    }

    private Func<string, Dictionary<string, string>, bool> ParseAnd()
    {
        var left = ParseUnary();
        while (TakeKeyword("AND"))
        {
            var (first, second) = (left, ParseUnary());
            left = (container, tags) => first(container, tags) && second(container, tags);
        }

        return left;
    }

    private Func<string, Dictionary<string, string>, bool> ParseUnary()
    {
        if (TakeKeyword("NOT"))
        {
            var inner = ParseUnary();
            return (container, tags) => !inner(container, tags);
        }

        if (TakeKeyword("("))
        {
            var inner = ParseOr();
            return TakeKeyword(")") ? inner : throw Invalid();
        }

        var name = Next();
        var key = name[0] is '"' ? name[1..] : name;
        var comparison = Next();
        var literal = Next();
        if (literal[0] != '\'')
            throw Invalid();
        var expected = literal[1..];
        Func<int, bool> accepts = comparison switch
        {
            "=" => order => order == 0,
            "<>" => order => order != 0,
            ">" => order => order > 0,
            ">=" => order => order >= 0,
            "<" => order => order < 0,
            "<=" => order => order <= 0,
            _ => throw Invalid()
        };
        if (name.Equals("@container", StringComparison.OrdinalIgnoreCase))
            return (container, _) => accepts(string.CompareOrdinal(container, expected));
        return (_, tags) => tags.TryGetValue(key, out var value)
            ? accepts(string.CompareOrdinal(value, expected))
            : comparison.Equals("<>", StringComparison.Ordinal);
    }

    private bool TakeKeyword(string keyword)
    {
        if (_position >= _tokens.Count || !_tokens[_position].Equals(keyword, StringComparison.OrdinalIgnoreCase))
            return false;
        _position++;
        return true;
    }

    private string Next() => _position < _tokens.Count ? _tokens[_position++] : throw Invalid();

    private StorageException Invalid() =>
        new(400, "InvalidQueryParameterValue", $"The tag expression '{_text}' is not valid.");
}
