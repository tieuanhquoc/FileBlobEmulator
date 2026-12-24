using System.Globalization;
using System.Text;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Table;

/// <summary>
/// The $filter language of the table service: comparisons joined by and, or, not and parentheses. A comparison with a
/// property that is missing or has another type is false.
/// </summary>
internal sealed class TableFilter
{
    /// <summary>Looks up a property of an entity.</summary>
    public delegate EdmValue? Lookup(string property);

    private const string PartitionKey = "PartitionKey";
    private const string RowKey = "RowKey";

    private readonly string _text;
    private readonly List<Token> _tokens = [];
    private readonly Node? _root;
    private int _position;

    private TableFilter(string text)
    {
        _text = text;
        if (string.IsNullOrWhiteSpace(text))
            return;
        Tokenize();
        _root = ParseOr();
        if (_position < _tokens.Count)
            throw Invalid();
        (StartPartition, EndPartition) = Bounds(_root, PartitionKey);
        if (StartPartition is not null && string.Equals(StartPartition, EndPartition, StringComparison.Ordinal))
            (StartRow, EndRow) = Bounds(_root, RowKey);
    }

    /// <summary>Key bounds that every match lies in. They let a query start and stop at the right place.</summary>
    public string? StartPartition { get; }
    public string? EndPartition { get; }
    public string? StartRow { get; }
    public string? EndRow { get; }

    public static TableFilter Parse(string? text) => new(text ?? "");

    public bool Matches(Lookup lookup) => _root is null || _root.Evaluate(lookup);

    private static (string? Start, string? End) Bounds(Node node, string key)
    {
        if (node is Both { IsAnd: true } both)
        {
            var (left, right) = (Bounds(both.Left, key), Bounds(both.Right, key));
            return (Pick(left.Start, right.Start, 1), Pick(left.End, right.End, -1));
        }

        if (node is not Comparison { Left.Property: { } property, Right.Value: { Type: EdmType.String } value } comparison ||
            !property.Equals(key, StringComparison.Ordinal))
            return (null, null);
        return comparison.Operator switch
        {
            "eq" => (value.Text, value.Text),
            "gt" or "ge" => (value.Text, null),
            "lt" or "le" => (null, value.Text),
            _ => (null, null)
        };

        static string? Pick(string? left, string? right, int sign) =>
            left is null ? right : right is null || Storage.Metadata.Utf8Order.Instance.Compare(left, right) * sign >= 0 ? left : right;
    }

    private Node ParseOr()
    {
        var left = ParseAnd();
        while (Take("or"))
            left = new Both(left, ParseAnd(), IsAnd: false);
        return left;
    }

    private Node ParseAnd()
    {
        var left = ParseUnary();
        while (Take("and"))
            left = new Both(left, ParseUnary(), IsAnd: true);
        return left;
    }

    private Node ParseUnary()
    {
        if (Take("not"))
            return new Not(ParseUnary());
        if (Take("("))
        {
            var inner = ParseOr();
            return Take(")") ? inner : throw Invalid();
        }

        var left = ParseOperand();
        if (_position < _tokens.Count && _tokens[_position] is { Value: null, Text: "eq" or "ne" or "gt" or "ge" or "lt" or "le" } operation)
        {
            _position++;
            var right = ParseOperand();
            // Written the other way round, the comparison is mirrored so that bounds only have to look at one form.
            return left.Property is null && right.Property is not null
                ? new Comparison(right, Mirror(operation.Text), left)
                : new Comparison(left, operation.Text, right);
        }

        // A boolean property stands for itself.
        return new Comparison(left, "eq", new Token("true", new EdmValue(EdmType.Boolean, "true")));
    }

    private Token ParseOperand()
    {
        if (_position >= _tokens.Count || _tokens[_position] is { Value: null, Text: "(" or ")" or "and" or "or" or "not" })
            throw Invalid();
        return _tokens[_position++];
    }

    private bool Take(string text)
    {
        if (_position >= _tokens.Count || _tokens[_position].Value is not null || !_tokens[_position].Text.Equals(text, StringComparison.Ordinal))
            return false;
        _position++;
        return true;
    }

    private static string Mirror(string operation) => operation switch
    {
        "gt" => "lt", "ge" => "le", "lt" => "gt", "le" => "ge", _ => operation
    };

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
            else if (c is '(' or ')')
            {
                _tokens.Add(new Token(c.ToString(), null));
                index++;
            }
            else if (c == '\'')
            {
                _tokens.Add(new Token("", new EdmValue(EdmType.String, ReadQuoted(ref index))));
            }
            else
            {
                var start = index;
                while (index < _text.Length && !char.IsWhiteSpace(_text[index]) && _text[index] is not ('(' or ')' or '\''))
                    index++;
                var word = _text[start..index];
                _tokens.Add(index < _text.Length && _text[index] == '\'' ? Typed(word, ReadQuoted(ref index)) : Bare(word));
            }
        }
    }

    // A doubled quote stands for the quote itself.
    private string ReadQuoted(ref int index)
    {
        var value = new StringBuilder();
        while (true)
        {
            var end = _text.IndexOf('\'', index + 1);
            if (end < 0)
                throw Invalid();
            value.Append(_text, index + 1, end - index - 1);
            index = end + 1;
            if (index >= _text.Length || _text[index] != '\'')
                return value.ToString();
            value.Append('\'');
        }
    }

    private Token Typed(string prefix, string text)
    {
        try
        {
            return new Token("", prefix switch
            {
                "datetime" => EdmValue.FromText("$filter", EdmType.DateTime, text),
                "guid" => EdmValue.FromText("$filter", EdmType.Guid, text),
                "X" or "binary" => new EdmValue(EdmType.Binary, Convert.ToBase64String(Convert.FromHexString(text))),
                _ => throw Invalid()
            });
        }
        catch (FormatException)
        {
            throw Invalid();
        }
    }

    private Token Bare(string word)
    {
        if (word is "true" or "false")
            return new Token(word, new EdmValue(EdmType.Boolean, word));
        if (!char.IsAsciiDigit(word[0]) && word[0] is not ('-' or '+' or '.'))
            return new Token(word, null);
        if (word[^1] is 'L' or 'l' && long.TryParse(word[..^1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ||
            long.TryParse(word, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number))
            return new Token(word, new EdmValue(EdmType.Int64, number.ToString(CultureInfo.InvariantCulture)));
        return double.TryParse(word.TrimEnd('d', 'D'), NumberStyles.Float, CultureInfo.InvariantCulture, out _)
            ? new Token(word, EdmValue.FromText("$filter", EdmType.Double, word.TrimEnd('d', 'D')))
            : throw Invalid();
    }

    private StorageException Invalid() =>
        new(400, "InvalidInput", $"One of the request inputs is not valid. The filter '{_text}' cannot be read.");

    private sealed record Token(string Text, EdmValue? Value)
    {
        public string? Property => Value is null ? Text : null;
        public EdmValue? Resolve(Lookup lookup) => Value ?? lookup(Text);
    }

    private abstract record Node
    {
        public abstract bool Evaluate(Lookup lookup);
    }

    private sealed record Both(Node Left, Node Right, bool IsAnd) : Node
    {
        public override bool Evaluate(Lookup lookup) =>
            IsAnd ? Left.Evaluate(lookup) && Right.Evaluate(lookup) : Left.Evaluate(lookup) || Right.Evaluate(lookup);
    }

    private sealed record Not(Node Inner) : Node
    {
        public override bool Evaluate(Lookup lookup) => !Inner.Evaluate(lookup);
    }

    private sealed record Comparison(Token Left, string Operator, Token Right) : Node
    {
        public override bool Evaluate(Lookup lookup)
        {
            if (Left.Resolve(lookup) is not { } left || Right.Resolve(lookup) is not { } right || EdmValue.Compare(left, right) is not { } order)
                return false;
            return Operator switch
            {
                "eq" => order == 0,
                "ne" => order != 0,
                "gt" => order > 0,
                "ge" => order >= 0,
                "lt" => order < 0,
                _ => order <= 0
            };
        }
    }
}
