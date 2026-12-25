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
        if (!text.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            throw StorageException.InvalidHeader(name, text);
        var parts = text["bytes=".Length..].Split('-');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            throw StorageException.InvalidHeader(name, text);
        if (parts[1].Length == 0)
            return new ByteRange(start, null);
        return long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) && end >= start
            ? new ByteRange(start, end)
            : throw StorageException.InvalidHeader(name, text);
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
