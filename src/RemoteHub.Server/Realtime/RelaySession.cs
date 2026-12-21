using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

/// <summary>An active remote session. Each side (console, agent) attaches once over /ws/relay.</summary>
public sealed class RelaySession(Guid id, Guid deviceId, int userId, string login, SessionKind kind, SessionMode mode, int monitor, DateTimeOffset createdAt)
{
    private readonly Lock _lock = new();
    private bool _consoleClaimed, _agentClaimed;
    private int _ended;
    private long _lastInputTicks = createdAt.UtcTicks;
    private int _mode = (int)mode;

    public Guid Id { get; } = id;
    public Guid DeviceId { get; } = deviceId;
    public int UserId { get; } = userId;
    public string Login { get; } = login;
    public SessionKind Kind { get; } = kind;
    /// <summary>Changes only from control to view (idle) and back (regained), under the session manager's start lock.</summary>
    public SessionMode Mode
    {
        get => (SessionMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }
    public int Monitor { get; set; } = monitor;
    public DateTimeOffset CreatedAt { get; } = createdAt;
    /// <summary>Hash of the admin token that started the session; the session lives only as long as that token.</summary>
    public string TokenHash { get; init; } = "";
    public WsConn? ConsoleConn { get; private set; }
    public WsConn? AgentConn { get; private set; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public TaskCompletionSource Paired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationTokenSource Ended { get; } = new();
    public bool IsEnded => Volatile.Read(ref _ended) == 1;
    /// <summary>Taken over and about to end: no longer counts for the busy check (set under the start lock).</summary>
    public bool Superseded { get; set; }

    /// <summary>Files under way whose begin was covered by a <see cref="FileJob"/>: their completion is too.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, byte> JobTransfers { get; } = new();

    public string Label => (Mode == SessionMode.Control ? "control:" : "view:") + Login;

    /// <summary>Reserves a side before the WebSocket upgrade. False when already taken.</summary>
    public bool Claim(bool agentSide)
    {
        lock (_lock)
        {
            if (IsEnded || (agentSide ? _agentClaimed : _consoleClaimed)) return false;
            if (agentSide) _agentClaimed = true; else _consoleClaimed = true;
            return true;
        }
    }

    public void Attach(bool agentSide, WsConn conn)
    {
        lock (_lock)
        {
            if (agentSide) AgentConn = conn; else ConsoleConn = conn;
            if (AgentConn is not null && ConsoleConn is not null) Paired.TrySetResult();
        }
    }

    public WsConn? PeerOf(bool agentSide) => agentSide ? ConsoleConn : AgentConn;

    /// <summary>Console keyboard/mouse/clipboard input (not pings): keeps a control session from going idle.</summary>
    public void MarkInput() => Interlocked.Exchange(ref _lastInputTicks, Clock.GetUtcNow().UtcTicks);

    /// <summary>
    /// A STREAM control session without console input for <see cref="SessionManager.ControlIdleTimeout"/>: it only
    /// blocks others from taking control, so it is switched to view. View and file sessions never go idle.
    /// </summary>
    public bool IsControlIdle(DateTimeOffset now) =>
        Kind == SessionKind.Stream && Mode == SessionMode.Control
        && now.UtcTicks - Interlocked.Read(ref _lastInputTicks) >= SessionManager.ControlIdleTimeout.Ticks;

    /// <summary>True exactly once.</summary>
    public bool MarkEnded() => Interlocked.Exchange(ref _ended, 1) == 0;
}

public static class SessionPolicy
{
    /// <summary>Each view session is a capture/encode helper process on the field PC: keep the CPU cost bounded.</summary>
    public const int MaxViewSessionsPerDevice = 3;
    public const int MaxViewSessionsPerUserPerDevice = 2;

    /// <summary>
    /// One STREAM control session per device; STREAM view sessions are capped per device and per user on the device
    /// (each one is a helper process on the agent). File sessions need control rights and are not capped.
    /// </summary>
    public static bool IsBusy(IEnumerable<RelaySession> activeOnDevice, int userId, SessionKind kind, SessionMode mode)
    {
        if (kind != SessionKind.Stream) return false;
        var same = activeOnDevice.Where(s => !s.IsEnded && !s.Superseded && s.Kind == SessionKind.Stream && s.Mode == mode).ToList();
        if (mode == SessionMode.Control) return same.Count > 0;
        return same.Count >= MaxViewSessionsPerDevice || same.Count(s => s.UserId == userId) >= MaxViewSessionsPerUserPerDevice;
    }

    /// <summary>Null when the request is allowed for <paramref name="level"/>, else an error code.</summary>
    /// <param name="isAdmin">Terminal sessions (a SYSTEM shell) are for the Admin role only.</param>
    public static string? Check(SessionKind kind, SessionMode mode, Security.AccessLevel level, bool isAdmin)
    {
        if (kind is not (SessionKind.Stream or SessionKind.File or SessionKind.Terminal) || mode is not (SessionMode.Control or SessionMode.View))
            return "invalid_request";
        if (level == Security.AccessLevel.None) return "forbidden";
        if (kind is SessionKind.File or SessionKind.Terminal && mode != SessionMode.Control) return "invalid_request";
        if (kind == SessionKind.Terminal && !isAdmin) return "forbidden";
        return mode == SessionMode.Control && level != Security.AccessLevel.Control ? "forbidden" : null;
    }
}
