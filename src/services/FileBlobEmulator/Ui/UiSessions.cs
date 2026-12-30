using System.Collections.Concurrent;
using System.Security.Cryptography;
using FileBlobEmulator.Auth;

namespace FileBlobEmulator.Ui;

/// <summary>Who uses the web page.</summary>
/// <param name="User">Null for somebody who has signed in with the account key.</param>
internal sealed record Visitor(User? User)
{
    public bool IsAdmin => User is null or { IsAdmin: true };

    /// <summary>The password was chosen by an admin. Nothing is open until there is another one.</summary>
    public bool MustChangePassword => User is { MustChange: true };

    public Rights RightsIn(AccountDirectory directory) => User is null ? Rights.All : directory.RightsOf(User, null);
}

/// <summary>Who is signed in to the web page. Kept in memory only, so a restart signs everyone out.</summary>
internal sealed class UiSessions : IDisposable
{
    private static readonly TimeSpan IdleTime = TimeSpan.FromHours(12);

    private readonly Accounts _accounts;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    public UiSessions(Accounts accounts)
    {
        _accounts = accounts;
        accounts.Changed += EndInvalid;
    }

    public void Dispose() => _accounts.Changed -= EndInvalid;

    /// <summary>Returns the token of a new session.</summary>
    /// <param name="user">Null for the account key.</param>
    public string Start(User? user)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (old, session) in _sessions)
        {
            if (now - session.LastUsed > IdleTime)
                _sessions.TryRemove(old, out _);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = new Session(user?.Name, user?.Password, now);
        return token;
    }

    /// <summary>
    /// The person of a session, as they are now. Null when it has ended, which also happens when the user is turned off,
    /// deleted or gets another password. Asking keeps it alive.
    /// </summary>
    public Visitor? Find(string? token)
    {
        if (token is null || !_sessions.TryGetValue(token, out var session))
            return null;
        var now = DateTimeOffset.UtcNow;
        if (now - session.LastUsed > IdleTime)
            return null;
        // The update fails when the session was used or ended at the same moment. Only the second case counts.
        if (!_sessions.TryUpdate(token, session with { LastUsed = now }, session) && !_sessions.ContainsKey(token))
            return null;
        if (session.User is null)
            return new Visitor(null);
        if (UserOf(session) is not { } user)
            return null;
        _accounts.MarkUsed(user);
        return new Visitor(user);
    }

    private User? UserOf(Session session) =>
        // The hash has a random part, so a user who was deleted and created again has another one too.
        _accounts.Current.FindUser(session.User!) is { IsDisabled: false, Password: { } password } user &&
        (session.IsChangingPassword || password.Equals(session.Password, StringComparison.Ordinal))
            ? user
            : null;

    /// <summary>
    /// Ends the sessions of whoever was turned off or got another password, at once and not with their next request. A
    /// cookie would otherwise work again when the user is turned on, and nobody would expect that.
    /// </summary>
    private void EndInvalid(object? sender, EventArgs e)
    {
        foreach (var (token, session) in _sessions)
        {
            if (session.User is not null && UserOf(session) is null)
                _sessions.TryRemove(token, out _);
        }
    }

    /// <summary>
    /// Lets somebody change their password without being signed out where they do it. Uploads can be running there, and
    /// their next request must not find the session ended. All other sessions of the user end.
    /// </summary>
    /// <param name="token">The session that stays.</param>
    /// <param name="change">Saves the new password and returns its hash.</param>
    public async Task KeepAsync(string? token, Func<Task<string>> change)
    {
        Update(token, session => session with { IsChangingPassword = true });
        string? password = null;
        try
        {
            password = await change();
        }
        finally
        {
            Update(token, session => session with { IsChangingPassword = false, Password = password ?? session.Password });
        }
    }

    private void Update(string? token, Func<Session, Session> change)
    {
        // Tried again when a request has used the session at the same moment.
        while (token is not null && _sessions.TryGetValue(token, out var session) && !_sessions.TryUpdate(token, change(session), session))
        {
        }
    }

    public void End(string? token)
    {
        if (token is not null)
            _sessions.TryRemove(token, out _);
    }

    private sealed record Session(string? User, string? Password, DateTimeOffset LastUsed, bool IsChangingPassword = false);
}
