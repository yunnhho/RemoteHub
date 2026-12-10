using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

/// <summary>An active remote session. Each side (console, agent) attaches once over /ws/relay.</summary>
public sealed class RelaySession(Guid id, Guid deviceId, int userId, string login, SessionKind kind, SessionMode mode, int monitor, DateTimeOffset createdAt)
{
    private readonly Lock _lock = new();
    private bool _consoleClaimed, _agentClaimed;
    private int _ended;

    public Guid Id { get; } = id;
    public Guid DeviceId { get; } = deviceId;
    public int UserId { get; } = userId;
    public string Login { get; } = login;
    public SessionKind Kind { get; } = kind;
    public SessionMode Mode { get; } = mode;
    public int Monitor { get; set; } = monitor;
    public DateTimeOffset CreatedAt { get; } = createdAt;
    public WsConn? ConsoleConn { get; private set; }
    public WsConn? AgentConn { get; private set; }
    public TaskCompletionSource Paired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationTokenSource Ended { get; } = new();
    public bool IsEnded => Volatile.Read(ref _ended) == 1;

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

    /// <summary>True exactly once.</summary>
    public bool MarkEnded() => Interlocked.Exchange(ref _ended, 1) == 0;
}

public static class SessionPolicy
{
    /// <summary>One STREAM control session per device; view and file sessions are unlimited.</summary>
    public static bool IsBusy(IEnumerable<RelaySession> activeOnDevice, SessionKind kind, SessionMode mode) =>
        kind == SessionKind.Stream && mode == SessionMode.Control &&
        activeOnDevice.Any(s => !s.IsEnded && s.Kind == SessionKind.Stream && s.Mode == SessionMode.Control);

    /// <summary>Null when the request is allowed for <paramref name="level"/>, else an error code.</summary>
    public static string? Check(SessionKind kind, SessionMode mode, Security.AccessLevel level)
    {
        if (kind is not (SessionKind.Stream or SessionKind.File) || mode is not (SessionMode.Control or SessionMode.View))
            return "invalid_request";
        if (level == Security.AccessLevel.None) return "forbidden";
        if (kind == SessionKind.File && mode != SessionMode.Control) return "invalid_request";
        return mode == SessionMode.Control && level != Security.AccessLevel.Control ? "forbidden" : null;
    }
}
