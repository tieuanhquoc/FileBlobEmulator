using System.Globalization;

namespace FileBlobEmulator.Http;

/// <summary>An inclusive byte range from Range or x-ms-range.</summary>
internal readonly record struct ByteRange(long Start, long? End)
{
    public static ByteRange? FromRequest(StorageRequest request)
    {
        // The storage header wins when both are present.
        var name = request.Header("x-ms-range") is null ? "Range" : "x-ms-range";
        return Parse(name, request.Header(name));
    }

    public static ByteRange? Parse(string name, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return TryParse(text, out var range) ? range : throw StorageException.InvalidHeader(name, text);
    }

    /// <summary>Reads the one form of a range that the storage protocol knows.</summary>
    public static bool TryParse(string? text, out ByteRange range)
    {
        range = default;
        if (text?.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) != true)
            return false;
        var parts = text["bytes=".Length..].Split('-');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            return false;
        range = new ByteRange(start, null);
        if (parts[1].Length == 0)
            return true;
        if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) || end < start)
            return false;
        range = new ByteRange(start, end);
        return true;
    }

    /// <summary>First offset and length within content of the given size.</summary>
    public (long Offset, long Length) Within(long size)
    {
        if (Start >= size)
            throw new StorageException(416, "InvalidRange", "The range specified is invalid for the current size of the resource.")
                { Headers = { ["Content-Range"] = $"bytes */{size}" } };
        return (Start, Math.Min(End ?? size - 1, size - 1) - Start + 1);
    }
}
