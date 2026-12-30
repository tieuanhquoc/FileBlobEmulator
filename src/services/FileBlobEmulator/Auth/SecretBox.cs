using System.Security.Cryptography;
using System.Text;

namespace FileBlobEmulator.Auth;

/// <summary>
/// Encrypts the access keys in the database. A signature can only be checked with the key itself, so a hash is not
/// enough. Whoever gets hold of the database or a backup, but not of the account key in the settings, cannot use them.
/// </summary>
internal static class SecretBox
{
    // First byte of the stored value, for a different method in the future.
    private const byte Format = 1;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeadBytes = 1 + NonceBytes + TagBytes;

    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("FileBlobEmulator access keys");

    /// <param name="accountKey">The account key of the settings.</param>
    /// <param name="name">Name of the key. The value cannot be used under another one.</param>
    /// <param name="secret">The key.</param>
    public static string Close(byte[] accountKey, string name, byte[] secret)
    {
        var box = new byte[HeadBytes + secret.Length];
        box[0] = Format;
        var nonce = box.AsSpan(1, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = Cipher(accountKey);
        cipher.Encrypt(nonce, secret, box.AsSpan(HeadBytes), box.AsSpan(1 + NonceBytes, TagBytes), Encoding.UTF8.GetBytes(name));
        return Convert.ToBase64String(box);
    }

    /// <summary>Returns null when the value was encrypted with another account key.</summary>
    public static byte[]? Open(byte[] accountKey, string name, string stored)
    {
        var box = new byte[stored.Length];
        if (!Convert.TryFromBase64String(stored, box, out var length) || length <= HeadBytes || box[0] != Format)
            return null;
        var secret = new byte[length - HeadBytes];
        using var cipher = Cipher(accountKey);
        try
        {
            cipher.Decrypt(box.AsSpan(1, NonceBytes), box.AsSpan(HeadBytes, secret.Length), box.AsSpan(1 + NonceBytes, TagBytes), secret,
                Encoding.UTF8.GetBytes(name));
            return secret;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }

    private static AesGcm Cipher(byte[] accountKey) => new(HKDF.DeriveKey(HashAlgorithmName.SHA256, accountKey, 32, info: Purpose), TagBytes);
}
