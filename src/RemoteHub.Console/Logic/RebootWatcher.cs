namespace RemoteHub.Console.Logic;

public enum RebootStep { None, WaitingForDevice, WaitingForLogon, Reconnect }

/// <summary>
/// After a reboot command, waits for: session ended + device seen offline, then online again (max 10 minutes); the
/// logon screen can be shown, so nobody has to be logged on. A reconnect answered with no_user_session (no console
/// session yet, or an agent before the logon-screen support) waits for a logged-on user; the watcher is done once the
/// new stream starts.
/// A session lost because the device dropped off (network cut, agent restart) arms it too, with the same wait.
/// Pure state machine; feed it events with timestamps.
/// </summary>
public sealed class RebootWatcher
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);
    public const string NoUserSession = "no_user_session", AgentOffline = "agent_offline", PeerDisconnected = "peer_disconnected";
    /// <summary>A lost relay counts as a lost device only if the device goes offline this soon after; else it was e.g. a logoff.</summary>
    private static readonly TimeSpan LossWindow = TimeSpan.FromMinutes(1);

    private DateTimeOffset _armedAt;
    private DateTimeOffset? _lastOfflineAt;
    private bool _sessionEnded, _sawOffline, _reconnecting, _offlineNow, _needsUser;

    public bool IsArmed { get; private set; }
    /// <summary>Armed by a lost device, not by a reboot command.</summary>
    public bool IsConnectionLoss { get; private set; }
    public bool IsWaiting => IsArmed && _sessionEnded;

    public void Arm(DateTimeOffset now)
    {
        IsArmed = true; _armedAt = now; _sessionEnded = false; _sawOffline = false; _reconnecting = false; _needsUser = false;
        IsConnectionLoss = false;
    }

    public void Disarm() => IsArmed = false;

    /// <summary>
    /// <paramref name="reason"/>: the SessionEnd reason, null when unknown (relay closed). Returns true while the
    /// watcher waits for the device; false when there is nothing to wait for (yet: a lost relay is decided by the
    /// next device status) or the reconnect failed for good.
    /// </summary>
    public bool OnSessionEnded(string? reason = null, DateTimeOffset now = default)
    {
        if (IsArmed)
        {
            if (reason == NoUserSession) _needsUser = true;
            if (!_reconnecting) { _sessionEnded = true; return !IsConnectionLoss || _sawOffline; }
            if (reason is null) return true;                          // the SessionEnd notice with the reason follows
            if (reason == NoUserSession) { _reconnecting = false; return true; } // retry on the next status with a user
            IsArmed = false;
        }
        if (reason is not (AgentOffline or PeerDisconnected)) return false;
        Arm(now);
        IsConnectionLoss = true;
        _sessionEnded = true;
        _sawOffline = reason == AgentOffline || _offlineNow || IsDeviceBack(now);
        return _sawOffline;
    }

    /// <summary>
    /// Offline a moment ago and online again: a quick agent restart can beat the SessionEnd notice, so no further status
    /// may follow. Online without a recent offline proves nothing (the offline push may still be on its way).
    /// </summary>
    public bool IsDeviceBack(DateTimeOffset now) => !_offlineNow && _lastOfflineAt is { } at && now - at <= LossWindow;

    /// <summary>A session was opened. After a lost one, by hand: nothing left to wait for. (A reboot may still lack a logon.)</summary>
    public void OnConnected()
    {
        if (IsConnectionLoss && !_reconnecting) IsArmed = false;
    }

    /// <summary>The reconnected stream delivered its monitor list: done.</summary>
    public void OnStreamStarted()
    {
        if (_reconnecting) IsArmed = false;
    }

    /// <summary><see cref="RebootStep.Reconnect"/> once per attempt, when the viewer should re-request the session.</summary>
    public RebootStep OnDeviceStatus(bool online, bool userLoggedOn, DateTimeOffset now)
    {
        _offlineNow = !online;
        if (!online) _lastOfflineAt = now;
        if (!IsArmed || _reconnecting || IsExpired(now)) return RebootStep.None;
        if (!online)
        {
            if (!IsConnectionLoss || _sawOffline) { _sawOffline = true; return RebootStep.None; }
            if (now - _armedAt > LossWindow) { IsArmed = false; return RebootStep.None; }
            _sawOffline = true;
            return RebootStep.WaitingForDevice;
        }
        if (!_sessionEnded || !_sawOffline) return RebootStep.None;
        if (_needsUser && !userLoggedOn) return RebootStep.WaitingForLogon;
        _reconnecting = true;
        return RebootStep.Reconnect;
    }

    public bool IsExpired(DateTimeOffset now) => IsArmed && (!IsConnectionLoss || _sawOffline) && now - _armedAt > MaxWait;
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
