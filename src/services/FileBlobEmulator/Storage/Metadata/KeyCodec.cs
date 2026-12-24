using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// Turns names into values that a database can index. SQLite compares text by UTF-8 bytes and has no length limit, so
/// it keeps the text. The other databases differ in case, accents, trailing spaces and index size, so they get the
/// UTF-8 bytes. Those compare the same everywhere, and names that are too long are cut and end in a hash.
/// </summary>
public sealed class KeyCodec
{
    /// <summary>A key column has to hold this many bytes more than the limit of the codec.</summary>
    public const int HashBytes = 32;

    /// <summary>Names stay as they are.</summary>
    public static readonly KeyCodec Text = new(0);

    private readonly int _maxBytes;

    private KeyCodec(int maxBytes) => _maxBytes = maxBytes;

    /// <summary>Names become bytes. Only the first <paramref name="maxBytes"/> of a longer name are indexed.</summary>
    public static KeyCodec Bytes(int maxBytes) => new(maxBytes);

    /// <summary>The value to store and to look up. Different names always have different keys.</summary>
    public object Key(string name)
    {
        if (_maxBytes == 0)
            return name;
        var bytes = Encode(name);
        return bytes.Length <= _maxBytes ? bytes : [.. bytes.AsSpan(0, _maxBytes), .. SHA256.HashData(bytes)];
    }

    /// <summary>The whole name when the key had to cut it, otherwise an empty value.</summary>
    public object Full(string name)
    {
        if (_maxBytes == 0)
            return "";
        var bytes = Encode(name);
        return bytes.Length <= _maxBytes ? [] : bytes;
    }

    /// <summary>
    /// True when the key was cut. Keys sort like the names, except among cut names that begin with the same bytes.
    /// <see cref="KeyOrder"/> puts those in order.
    /// </summary>
    public bool IsCut(string name) => _maxBytes != 0 && name.Length > _maxBytes / 3 && Encode(name).Length > _maxBytes;

    /// <summary>A key that sorts before every cut name with the same beginning. For other names, the key itself.</summary>
    public object Floor(string name) => IsCut(name) ? Encode(name)[.._maxBytes] : Key(name);

    /// <summary>A key that sorts after every cut name with the same beginning. For other names, the key itself.</summary>
    public object Ceiling(string name)
    {
        if (!IsCut(name))
            return Key(name);
        // UTF-8 never contains 0xFF, so no longer beginning can sort before this.
        byte[] end = [.. Encode(name).AsSpan(0, _maxBytes), .. Enumerable.Repeat(byte.MaxValue, HashBytes)];
        return end;
    }

    public bool SameBeginning(string left, string right) =>
        IsCut(left) && IsCut(right) && Encode(left).AsSpan(0, _maxBytes).SequenceEqual(Encode(right).AsSpan(0, _maxBytes));

    /// <summary>Reads a name back from its key column and the column with the value of <see cref="Full"/>.</summary>
    public static string Read(DbDataReader row, int key, int full) =>
        row.GetValue(full) is byte[] { Length: > 0 } bytes ? Decode(bytes) : Read(row, key);

    /// <summary>Reads a name whose length limit is far below the point where keys are cut.</summary>
    public static string Read(DbDataReader row, int key) => row.GetValue(key) is byte[] bytes ? Decode(bytes) : row.GetString(key);

    // SQL Server treats 0x61 and 0x6100 as equal. A zero byte is therefore followed by a one, which keeps the order and
    // makes sure that no key ends in zero.
    private static byte[] Encode(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (!bytes.AsSpan().Contains((byte)0))
            return bytes;
        var escaped = new List<byte>(bytes.Length + 8);
        foreach (var value in bytes)
        {
            escaped.Add(value);
            if (value == 0)
                escaped.Add(1);
        }

        return [.. escaped];
    }

    private static string Decode(byte[] bytes)
    {
        if (!bytes.AsSpan().Contains((byte)0))
            return Encoding.UTF8.GetString(bytes);
        var plain = new List<byte>(bytes.Length);
        for (var index = 0; index < bytes.Length; index++)
        {
            plain.Add(bytes[index]);
            if (bytes[index] == 0)
                index++;
        }

        return Encoding.UTF8.GetString([.. plain]);
    }
}
