using System.Globalization;
using System.Text.Json;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Table;

/// <summary>Property types. The numbers are stored, so they must never change.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name",
    Justification = "The protocol defines these names.")]
public enum EdmType
{
    String = 0,
    Int32 = 1,
    Int64 = 2,
    Double = 3,
    Boolean = 4,
    DateTime = 5,
    Guid = 6,
    Binary = 7
}

/// <summary>How much type information a response carries.</summary>
internal enum MetadataLevel
{
    None,
    Minimal,
    Full
}

/// <summary>A property value in a canonical text form that loses nothing, for example all digits of an Int64.</summary>
public sealed record EdmValue(EdmType Type, string Text)
{
    private const string TypeSuffix = "@odata.type";

    // 64 KiB as UTF-16, for text and for binary data.
    private const int MaxTextLength = 32 * 1024;
    private const int MaxBinaryLength = 64 * 1024;

    /// <summary>Reads a property with its optional type annotation. Returns null for a null value, which is not stored.</summary>
    public static EdmValue? FromJson(string name, JsonElement value, string? typeName)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (typeName is null)
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => FromText(name, EdmType.String, value.GetString()!),
                JsonValueKind.True or JsonValueKind.False => new EdmValue(EdmType.Boolean, value.GetBoolean() ? "true" : "false"),
                JsonValueKind.Number => FromNumber(name, value),
                _ => throw Invalid(name)
            };
        }

        if (!typeName.StartsWith("Edm.", StringComparison.Ordinal) || !Enum.TryParse<EdmType>(typeName["Edm.".Length..], out var type))
            throw Invalid(name);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        return FromText(name, type, text);
    }

    public static EdmValue FromText(string name, EdmType type, string text)
    {
        var culture = CultureInfo.InvariantCulture;
        switch (type)
        {
            case EdmType.String when text.Length > MaxTextLength:
                throw TooLarge(name);
            case EdmType.String:
                return new EdmValue(type, text);
            case EdmType.Int32 when int.TryParse(text, NumberStyles.AllowLeadingSign, culture, out var number):
                return new EdmValue(type, number.ToString(culture));
            case EdmType.Int64 when long.TryParse(text, NumberStyles.AllowLeadingSign, culture, out var number):
                return new EdmValue(type, number.ToString(culture));
            case EdmType.Double when double.TryParse(text, NumberStyles.Float, culture, out var number):
                return new EdmValue(type, number.ToString("R", culture));
            case EdmType.Boolean when bool.TryParse(text, out var flag):
                return new EdmValue(type, flag ? "true" : "false");
            case EdmType.DateTime when DateTimeOffset.TryParse(text, culture, DateTimeStyles.AssumeUniversal, out var time):
                return FromTime(time);
            case EdmType.Guid when Guid.TryParse(text, out var guid):
                return new EdmValue(type, guid.ToString());
            case EdmType.Binary:
                var bytes = new byte[text.Length];
                if (!Convert.TryFromBase64String(text, bytes, out var length))
                    throw Invalid(name);
                return length <= MaxBinaryLength ? new EdmValue(type, text) : throw TooLarge(name);
            default:
                throw Invalid(name);
        }
    }

    public static EdmValue FromTime(DateTimeOffset time) =>
        new(EdmType.DateTime, time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture));

    /// <summary>Null when the two cannot be compared. Numbers compare across their types.</summary>
    public static int? Compare(EdmValue left, EdmValue right)
    {
        if (left.IsNumber && right.IsNumber)
        {
            if (left.Type != EdmType.Double && right.Type != EdmType.Double)
                return left.Integer.CompareTo(right.Integer);
            var (first, second) = (left.Number, right.Number);
            return double.IsNaN(first) || double.IsNaN(second) ? null : first.CompareTo(second);
        }

        if (left.Type != right.Type)
            return null;
        return left.Type switch
        {
            EdmType.DateTime => left.Time.CompareTo(right.Time),
            EdmType.Binary => Convert.FromBase64String(left.Text).AsSpan().SequenceCompareTo(Convert.FromBase64String(right.Text)),
            _ => Utf8Order.Instance.Compare(left.Text, right.Text)
        };
    }

    internal void Write(Utf8JsonWriter json, string name, MetadataLevel level)
    {
        // These cannot be told apart from text or from another number without a type.
        var needsType = Type is EdmType.Int64 or EdmType.DateTime or EdmType.Guid or EdmType.Binary || IsSpecialDouble;
        if (needsType && level != MetadataLevel.None)
            json.WriteString(name + TypeSuffix, "Edm." + Type);
        json.WritePropertyName(name);
        if (Type is EdmType.Boolean or EdmType.Int32 || (Type == EdmType.Double && !IsSpecialDouble))
        {
            // A whole double needs a fraction, otherwise clients read it as an integer.
            var isWhole = Type == EdmType.Double && !Text.AsSpan().ContainsAny('.', 'E');
            json.WriteRawValue(isWhole ? Text + ".0" : Text);
        }
        else
        {
            json.WriteStringValue(Text);
        }
    }

    private bool IsNumber => Type is EdmType.Int32 or EdmType.Int64 or EdmType.Double;
    private bool IsSpecialDouble => Type == EdmType.Double && !double.IsFinite(Number);
    private long Integer => long.Parse(Text, CultureInfo.InvariantCulture);
    private double Number => double.Parse(Text, CultureInfo.InvariantCulture);
    private DateTimeOffset Time => DateTimeOffset.Parse(Text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static EdmValue FromNumber(string name, JsonElement value)
    {
        if (value.TryGetInt32(out var integer))
            return new EdmValue(EdmType.Int32, integer.ToString(CultureInfo.InvariantCulture));
        // A large integer without a type would silently lose digits as a double.
        var isInteger = !value.GetRawText().AsSpan().ContainsAny('.', 'e', 'E');
        var number = value.GetDouble();
        return isInteger && Math.Abs(number) > 1L << 53 ? throw Invalid(name) : FromText(name, EdmType.Double, value.GetRawText());
    }

    private static StorageException Invalid(string name) =>
        new(400, "InvalidInput", $"An error occurred while processing this request. The value of property '{name}' is not valid for its type.");

    private static StorageException TooLarge(string name) =>
        new(400, "PropertyValueTooLarge", $"The property value of '{name}' exceeds the maximum allowed size (64KB).");
}
