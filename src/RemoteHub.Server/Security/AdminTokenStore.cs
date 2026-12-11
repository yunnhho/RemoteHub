using System.Collections.Concurrent;

namespace RemoteHub.Server.Security;

/// <summary>
/// In-memory admin bearer tokens, valid until logout/revocation or until no console uses them for
/// <see cref="UnusedTimeout"/> (program closed or crashed). Housekeeping touches the tokens of open consoles.
/// Only hashes are kept.
/// </summary>
public sealed class AdminTokenStore(TimeProvider clock)
{
    public static readonly TimeSpan UnusedTimeout = TimeSpan.FromMinutes(10);

    private sealed class Entry(int userId, DateTimeOffset created)
    {
        public int UserId { get; } = userId;
        public DateTimeOffset LastUsed { get; set; } = created;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public string Issue(int userId)
    {
        var token = Tokens.New();
        _entries[Tokens.Hash(token)] = new Entry(userId, clock.GetUtcNow());
        return token;
    }

    /// <summary>User id when the token is valid. <paramref name="touch"/> marks it as in use.</summary>
    public int? Validate(string? token, bool touch = true) =>
        token is null ? null : ValidateHash(Tokens.Hash(token), touch);

    public int? ValidateHash(string hash, bool touch)
    {
        if (!_entries.TryGetValue(hash, out var e)) return null;
        var now = clock.GetUtcNow();
        if (now - e.LastUsed >= UnusedTimeout)
        {
            _entries.TryRemove(hash, out _);
            return null;
        }
        if (touch) e.LastUsed = now;
        return e.UserId;
    }

    public void Revoke(string token) => _entries.TryRemove(Tokens.Hash(token), out _);

    /// <summary>Revokes every token of the user except <paramref name="exceptHash"/> (the caller's own, on password change).</summary>
    public void RevokeUser(int userId, string? exceptHash = null)
    {
        foreach (var (hash, e) in _entries)
            if (e.UserId == userId && hash != exceptHash) _entries.TryRemove(hash, out _);
    }

    public void Sweep()
    {
        foreach (var hash in _entries.Keys) ValidateHash(hash, touch: false);
    }
}
