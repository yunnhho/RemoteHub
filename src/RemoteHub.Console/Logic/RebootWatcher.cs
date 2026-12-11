namespace RemoteHub.Console.Logic;

public enum RebootStep { None, WaitingForLogon, Reconnect }

/// <summary>
/// After a reboot command, waits for: session ended + device seen offline, then online again with a logged-on user
/// (max 10 minutes). The agent is usually back before auto-logon finishes, so a reconnect answered with
/// no_user_session goes back to waiting; the watcher is done once the new stream starts.
/// Pure state machine; feed it events with timestamps.
/// </summary>
public sealed class RebootWatcher
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);
    public const string NoUserSession = "no_user_session";

    private DateTimeOffset _armedAt;
    private bool _sessionEnded, _sawOffline, _reconnecting;

    public bool IsArmed { get; private set; }
    public bool IsWaiting => IsArmed && _sessionEnded;

    public void Arm(DateTimeOffset now)
    {
        IsArmed = true; _armedAt = now; _sessionEnded = false; _sawOffline = false; _reconnecting = false;
    }

    public void Disarm() => IsArmed = false;

    /// <summary>
    /// <paramref name="reason"/>: the SessionEnd reason, null when unknown (relay closed). Returns true while the
    /// watcher keeps waiting for the device; false when not armed or the reconnect failed for good (it disarms).
    /// </summary>
    public bool OnSessionEnded(string? reason = null)
    {
        if (!IsArmed) return false;
        if (!_reconnecting) { _sessionEnded = true; return true; }
        if (reason is null) return true;                          // the SessionEnd notice with the reason follows
        if (reason == NoUserSession) { _reconnecting = false; return true; } // retry on the next status with a user
        IsArmed = false;
        return false;
    }

    /// <summary>The reconnected stream delivered its monitor list: done.</summary>
    public void OnStreamStarted()
    {
        if (_reconnecting) IsArmed = false;
    }

    /// <summary><see cref="RebootStep.Reconnect"/> once per attempt, when the viewer should re-request the session.</summary>
    public RebootStep OnDeviceStatus(bool online, bool userLoggedOn, DateTimeOffset now)
    {
        if (!IsArmed || _reconnecting || IsExpired(now)) return RebootStep.None;
        if (!online) { _sawOffline = true; return RebootStep.None; }
        if (!_sessionEnded || !_sawOffline) return RebootStep.None;
        if (!userLoggedOn) return RebootStep.WaitingForLogon;
        _reconnecting = true;
        return RebootStep.Reconnect;
    }

    public bool IsExpired(DateTimeOffset now) => IsArmed && now - _armedAt > MaxWait;
}

/// <summary>Text clipboard sync with echo suppression.</summary>
public sealed class ClipboardSync
{
    private string? _last;

    /// <summary>Local or remote clipboard text seen; returns it when it should be forwarded (to the other side), or null when unchanged / echo.</summary>
    public string? OnText(string? text)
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
