namespace RemoteHub.Console.Logic;

/// <summary>
/// After a reboot command, waits for: session ended + device seen offline, then online again (max 10 minutes).
/// Pure state machine; feed it events with timestamps.
/// </summary>
public sealed class RebootWatcher
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    private DateTimeOffset _armedAt;
    private bool _sessionEnded, _sawOffline;

    public bool IsArmed { get; private set; }
    public bool IsWaiting => IsArmed && _sessionEnded;

    public void Arm(DateTimeOffset now)
    {
        IsArmed = true; _armedAt = now; _sessionEnded = false; _sawOffline = false;
    }

    public void Disarm() => IsArmed = false;

    public void OnSessionEnded()
    {
        if (IsArmed) _sessionEnded = true;
    }

    /// <summary>Returns true exactly once, when the viewer should re-request the session.</summary>
    public bool OnDeviceStatus(bool online, DateTimeOffset now)
    {
        if (!IsArmed || IsExpired(now)) return false;
        if (!online) { _sawOffline = true; return false; }
        if (!_sessionEnded || !_sawOffline) return false;
        IsArmed = false;
        return true;
    }

    public bool IsExpired(DateTimeOffset now) => IsArmed && now - _armedAt > MaxWait;
}

/// <summary>Text clipboard sync with echo suppression.</summary>
public sealed class ClipboardSync
{
    private string? _last;

    /// <summary>Local clipboard changed; returns text to send, or null when unchanged / echo.</summary>
    public string? OnLocalText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == _last) return null;
        _last = text;
        return text;
    }

    /// <summary>Remote text arrived; returns text to apply locally (and remembers it so it is not echoed back).</summary>
    public string? OnRemoteText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == _last) return null;
        _last = text;
        return text;
    }
}

public static class OtpAuth
{
    /// <summary>Extracts the base32 secret from an otpauth:// URI, or null.</summary>
    public static string? GetSecret(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        var q = uri.IndexOf('?');
        if (q < 0) return null;
        foreach (var part in uri[(q + 1)..].Split('&'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("secret", StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(kv[1]);
        }
        return null;
    }
}
