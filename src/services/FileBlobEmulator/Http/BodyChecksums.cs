using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Http;

/// <summary>Compares content with the checksums the client sent along.</summary>
internal static class BodyChecksums
{
    public const string Crc64Header = "x-ms-content-crc64";
    public const string Md5Header = "Content-MD5";

    /// <summary>Returns a well-formed MD5 header value, or null when it was not sent.</summary>
    public static string? Md5(StorageRequest request, string name)
    {
        var value = request.Header(name);
        if (string.IsNullOrEmpty(value))
            return null;
        return Convert.TryFromBase64String(value, new byte[value.Length], out var length) && length == 16
            ? value
            : throw new StorageException(400, "InvalidMd5", "The MD5 value specified in the request is invalid. MD5 value must be 128 bits and base64-encoded.");
    }

    /// <summary>Checks a control body, for example a block list.</summary>
    public static void Verify(StorageRequest request, ReadOnlySpan<byte> body)
    {
        if (request.Header(Md5Header) is null && request.Header(Crc64Header) is null)
            return;
        using var digest = new BodyDigest(withCrc64: true);
        digest.Append(body);
        Verify(request, digest.Md5(), digest.Crc64(), Crc64Header, Md5Header);
    }

    public static void Verify(StorageRequest request, byte[] md5, byte[]? crc64, string crc64Header, params ReadOnlySpan<string> md5Headers)
    {
        var actualMd5 = Convert.ToBase64String(md5);
        foreach (var name in md5Headers)
        {
            if (Md5(request, name) is { } expected && !expected.Equals(actualMd5, StringComparison.Ordinal))
                throw new StorageException(400, "Md5Mismatch", "The MD5 value specified in the request did not match with the MD5 value calculated by the server.");
        }

        if (crc64 is not null && request.Header(crc64Header) is { } crc && !crc.Equals(Convert.ToBase64String(crc64), StringComparison.Ordinal))
            throw new StorageException(400, "Crc64Mismatch", "The CRC64 value specified in the request did not match with the CRC64 value calculated by the server.");
    }
}
