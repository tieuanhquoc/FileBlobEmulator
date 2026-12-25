using System.Text;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// The order SQLite sorts text in. It differs from .NET's ordinal order for characters outside the basic plane, and
/// rows that are compared in memory have to agree with rows that are found through an index.
/// </summary>
internal sealed class Utf8Order : IComparer<string>
{
    public static readonly Utf8Order Instance = new();

    public int Compare(string? x, string? y)
    {
        // Without surrogates both orders are the same, which is nearly always the case.
        if (!HasSurrogates(x) && !HasSurrogates(y))
            return string.CompareOrdinal(x, y);
        return Encoding.UTF8.GetBytes(x ?? "").AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y ?? ""));
    }

    private static bool HasSurrogates(string? text) => text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF');
}
