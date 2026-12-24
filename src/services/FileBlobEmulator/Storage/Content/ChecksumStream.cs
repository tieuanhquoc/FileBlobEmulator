using System.Security.Cryptography;

namespace FileBlobEmulator.Storage.Content;

/// <summary>CRC-64/NVME, the polynomial Azure Storage uses for x-ms-content-crc64.</summary>
internal sealed class StorageCrc64
{
    private static readonly ulong[] Table = BuildTable();
    private ulong _state = ulong.MaxValue;

    public void Append(ReadOnlySpan<byte> data)
    {
        var state = _state;
        foreach (var value in data)
            state = Table[(byte)(state ^ value)] ^ (state >> 8);
        _state = state;
    }

    /// <summary>Little-endian bytes, as the service sends them before base64.</summary>
    public byte[] GetHash() => BitConverter.GetBytes(~_state);

    private static ulong[] BuildTable()
    {
        const ulong reflectedPolynomial = 0x9A6C9329AC4BC9B5;
        var table = new ulong[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (ulong)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ reflectedPolynomial : value >> 1;
            table[index] = value;
        }

        return table;
    }
}

/// <summary>Hashes and length of a body, computed while it is copied.</summary>
internal sealed class BodyDigest : IDisposable
{
    // MD5 is what the protocol defines for Content-MD5. It is an integrity check here, not a security control.
#pragma warning disable CA5351
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
#pragma warning restore CA5351
    private readonly StorageCrc64? _crc64;

    public BodyDigest(bool withCrc64) => _crc64 = withCrc64 ? new StorageCrc64() : null;

    public long Length { get; private set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        Length += data.Length;
        _md5.AppendData(data);
        _crc64?.Append(data);
    }

    public byte[] Md5() => _md5.GetCurrentHash();
    public byte[]? Crc64() => _crc64?.GetHash();
    public void Dispose() => _md5.Dispose();
}
