using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace StorageMigrator;

/// <summary>
/// Copies what belongs to a container, queue, table, share or directory besides its content, such as metadata, stored
/// policies and access control lists. The journal tells whether what the target has came from here. Anything else is only
/// replaced when that was asked for.
/// </summary>
internal sealed class Settings(Journal journal, MigrationOptions options)
{
    /// <summary>Has to be called for what was just created, so that its first settings do not count as those of somebody else.</summary>
    /// <param name="key">Identifies the settings, with the source and the place in the target.</param>
    /// <param name="read">Describes what the target has.</param>
    public async Task OwnAsync(string key, Func<Task<string>> read) => journal.Finish(Key(key), "", Hash(await read()));

    /// <summary>Returns whether something was written. Fails when the target has other settings that are to be kept.</summary>
    /// <param name="key">Identifies the settings, with the source and the place in the target.</param>
    /// <param name="wanted">Describes what the source has.</param>
    /// <param name="read">Describes what the target has.</param>
    /// <param name="write">Changes the target.</param>
    public async Task<bool> CopyAsync(string key, string wanted, Func<Task<string>> read, Func<Task> write)
    {
        var (signature, stored) = (Hash(wanted), Hash(await read()));
        var decision = journal.Decide(Key(key), signature, stored);
        if (decision == Decision.Unchanged)
            return false;
        if (signature.Equals(stored, StringComparison.Ordinal))
        {
            journal.Finish(Key(key), signature, stored);
            return false;
        }

        if (decision == Decision.Compare && !options.Overwrite)
            throw new InvalidDataException($"the target has something different, {options.Advice.Replace}");
        await write();
        // Read again, because a server may store it in another form.
        journal.Finish(Key(key), signature, Hash(await read()));
        return true;
    }

    public static string Describe(IDictionary<string, string> metadata) =>
        string.Join('\n', metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key.Length}:{pair.Key}={pair.Value.Length}:{pair.Value}"));

    /// <summary>For stored access policies. The order of the letters means nothing.</summary>
    public static string Describe(IEnumerable<(string Id, DateTimeOffset? Start, DateTimeOffset? End, string? Permissions)> policies) =>
        string.Join('\n', policies.OrderBy(policy => policy.Id, StringComparer.Ordinal).Select(policy => string.Create(CultureInfo.InvariantCulture,
            $"{policy.Id.Length}:{policy.Id}|{policy.Start?.UtcTicks}|{policy.End?.UtcTicks}|{string.Concat((policy.Permissions ?? "").Order())}")));

    // Not the text itself, because the journal is a file that only has names.
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Key(string key) => "settings " + key;
}
