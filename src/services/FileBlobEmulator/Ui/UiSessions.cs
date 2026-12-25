using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace FileBlobEmulator.Ui;

/// <summary>Who is signed in to the web page. Kept in memory only, so a restart signs everyone out.</summary>
internal sealed class UiSessions
{
    private static readonly TimeSpan IdleTime = TimeSpan.FromHours(12);

    // Token and the time it was last used.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);

    public string Start()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (old, used) in _sessions)
        {
            if (now - used > IdleTime)
                _sessions.TryRemove(old, out _);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = now;
        return token;
    }

    /// <summary>Using a session keeps it alive.</summary>
    public bool IsActive(string? token)
    {
        if (token is null || !_sessions.TryGetValue(token, out var used))
            return false;
        var now = DateTimeOffset.UtcNow;
        // The update fails when the session was used or ended at the same moment. Only the second case counts.
        return now - used <= IdleTime && (_sessions.TryUpdate(token, now, used) || _sessions.ContainsKey(token));
    }

    public void End(string? token)
    {
        if (token is not null)
            _sessions.TryRemove(token, out _);
    }
}
