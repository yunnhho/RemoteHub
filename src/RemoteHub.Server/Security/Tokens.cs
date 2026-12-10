using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHub.Server.Security;

public static class Tokens
{
    /// <summary>32 random bytes, base64url without padding.</summary>
    public static string New() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads "Authorization: &lt;scheme&gt; &lt;token&gt;". Null when absent or another scheme.</summary>
    public static string? FromHeader(string? header, string scheme)
    {
        if (string.IsNullOrEmpty(header)) return null;
        var prefix = scheme + " ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[prefix.Length..].Trim();
        return token.Length is > 0 and < 200 ? token : null;
    }
}

/// <summary>Short-lived single-use tokens held in memory as SHA-256 hashes.</summary>
public sealed class OneTimeTokens<T>(TimeProvider clock, TimeSpan ttl) where T : class
{
    private readonly ConcurrentDictionary<string, (T Value, DateTimeOffset Expires)> _items = new();

    public string Issue(T value)
    {
        var token = Tokens.New();
        _items[Tokens.Hash(token)] = (value, clock.GetUtcNow() + ttl);
        return token;
    }

    /// <summary>Consumes the token. Null when unknown, used or expired.</summary>
    public T? Take(string? token) =>
        token is not null && _items.TryRemove(Tokens.Hash(token), out var item) && item.Expires > clock.GetUtcNow()
            ? item.Value : null;

    /// <summary>Reads without consuming (for flows that allow retries, e.g. TOTP enrollment).</summary>
    public T? Peek(string? token) =>
        token is not null && _items.TryGetValue(Tokens.Hash(token), out var item) && item.Expires > clock.GetUtcNow()
            ? item.Value : null;

    public void Remove(string token) => _items.TryRemove(Tokens.Hash(token), out _);

    public void RemoveWhere(Func<T, bool> predicate)
    {
        foreach (var (key, item) in _items)
            if (predicate(item.Value)) _items.TryRemove(key, out _);
    }

    public void Sweep()
    {
        var now = clock.GetUtcNow();
        foreach (var (key, item) in _items)
            if (item.Expires <= now) _items.TryRemove(key, out _);
    }
}
