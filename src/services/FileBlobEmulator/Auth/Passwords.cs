using System.Globalization;
using System.Security.Cryptography;

namespace FileBlobEmulator.Auth;

/// <summary>Hashes the passwords of the web page.</summary>
internal static class Passwords
{
    public const int MinLength = 10;

    // A longer one adds no safety, and hashing takes time that anybody could ask for.
    public const int MaxLength = 200;

    // The recommendation of OWASP for PBKDF2 with SHA-256. It is stored with every hash, so it can be raised.
    private const int Iterations = 600_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // For names that do not exist. Without it, the time of an answer would tell which names do.
    private static readonly string Decoy = Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(SaltBytes)));

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return string.Create(CultureInfo.InvariantCulture,
            $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Derive(password, salt, Iterations))}");
    }

    /// <param name="stored">Null when there is no such user or it has no password. Takes as long as a wrong password.</param>
    /// <param name="password">What was typed in.</param>
    public static bool Matches(string? stored, string password)
    {
        var parts = (stored ?? Decoy).Split('$');
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Derive(password, Convert.FromBase64String(parts[2]), int.Parse(parts[1], CultureInfo.InvariantCulture));
        return CryptographicOperations.FixedTimeEquals(expected, actual) && stored is not null;
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
}
