using System.Globalization;
using FileBlobEmulator.Auth;

namespace FileBlobEmulator.Ui;

/// <summary>
/// Compares passwords, and makes whoever guesses wait. The wait belongs to the name and not to the address of the client,
/// because behind a proxy everybody has the same one.
/// </summary>
internal sealed class PasswordCheck(Accounts accounts) : IDisposable
{
    private const int FreeAttempts = 5;
    private const int LongestWaitSeconds = 60;

    // Hashing is slow on purpose. Without a limit, a few clients could keep every processor busy with it.
    private readonly SemaphoreSlim _hashing = new(Math.Max(1, Environment.ProcessorCount / 2));

    // Names share the entries, so that made-up ones cannot fill the memory. The hash of a text differs in every process.
    private readonly (int Failures, DateTimeOffset Until)[] _entries = new (int, DateTimeOffset)[4096];
    private readonly Lock _lock = new();

    /// <summary>Returns the user when the password is right, and otherwise how long to wait before the next attempt.</summary>
    public async Task<(User? User, TimeSpan Wait)> TryAsync(string name, string password, CancellationToken cancellationToken)
    {
        var entry = (int)((uint)StringComparer.Ordinal.GetHashCode(name) % (uint)_entries.Length);
        if (BlockedFor(entry) is { Ticks: > 0 } blocked)
            return (null, blocked);
        await _hashing.WaitAsync(cancellationToken);
        try
        {
            // Many attempts can have waited here together.
            if (BlockedFor(entry) is { Ticks: > 0 } meanwhile)
                return (null, meanwhile);
            var user = accounts.Current.FindUser(name);
            // Not on a thread that other requests need.
            var isRight = await Task.Run(() => Passwords.Matches(user?.Password, password), CancellationToken.None);
            // Someone who is turned off is told the same as for a wrong password, and waits the same.
            if (!isRight || user is null or { IsDisabled: true })
                return (null, Fail(entry));
            lock (_lock)
                _entries[entry] = default;
            return (user, TimeSpan.Zero);
        }
        finally
        {
            _hashing.Release();
        }
    }

    /// <summary>What to add to an error message, starting with a space. Empty when there is nothing to wait for.</summary>
    public static string Describe(TimeSpan wait) =>
        wait > TimeSpan.Zero ? string.Create(CultureInfo.InvariantCulture, $" Try again in {Math.Ceiling(wait.TotalSeconds)} s.") : "";

    public void Dispose() => _hashing.Dispose();

    private TimeSpan BlockedFor(int entry)
    {
        lock (_lock)
            return _entries[entry].Until - DateTimeOffset.UtcNow;
    }

    private TimeSpan Fail(int entry)
    {
        lock (_lock)
        {
            var failures = _entries[entry].Failures + 1;
            // 1, 2, 4 seconds and so on.
            var wait = failures < FreeAttempts ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(LongestWaitSeconds, 1 << Math.Min(failures - FreeAttempts, 10)));
            _entries[entry] = (failures, DateTimeOffset.UtcNow + wait);
            return wait;
        }
    }
}
