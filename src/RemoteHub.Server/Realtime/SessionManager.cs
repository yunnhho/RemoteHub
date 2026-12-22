using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Realtime;

/// <summary>Session lifecycle (SV-05): start (busy policy, one-time agent token), pairing timeout, end propagation.</summary>
public sealed class SessionManager(
    IDbContextFactory<AppDb> dbFactory, Audit audit, Presence presence, Notifier notifier,
    ConsoleRegistry consoles, AgentPush push, TimeProvider clock, ILogger<SessionManager> log)
{
    public static readonly TimeSpan PairTimeout = TimeSpan.FromSeconds(60);
    /// <summary>A control session without console input for this long is switched to view ("idle") so others can take control.</summary>
    public static readonly TimeSpan ControlIdleTimeout = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<Guid, RelaySession> _active = new();
    private readonly OneTimeTokens<RelaySession> _agentTokens = new(clock, PairTimeout);
    private readonly Lock _startLock = new();

    public int ActiveCount => _active.Count;
    public RelaySession? Get(Guid id) => _active.GetValueOrDefault(id);
    public IEnumerable<RelaySession> ForDevice(Guid deviceId) => _active.Values.Where(s => s.DeviceId == deviceId);

    /// <summary>Consumes a one-time agent token (valid 60 s).</summary>
    public RelaySession? TakeAgentToken(string? token)
    {
        var s = _agentTokens.Take(token);
        return s is { IsEnded: false } ? s : null;
    }

    /// <param name="takeover">Admin only (caller checks): end the device's current control session ("taken_over") first.</param>
    public async Task<(RelaySession? Session, string? Error)> StartAsync(
        ConsoleClient console, Guid deviceId, SessionKind kind, SessionMode mode, int monitor, bool takeover = false)
    {
        var state = presence.Get(deviceId);
        var agent = state?.Agent;
        if (state is null || agent is null || !state.Online) return (null, "offline");
        RelaySession s;
        List<RelaySession> takenOver = [];
        lock (_startLock)
        {
            // Takeover is decided under the same lock as the busy check: the held sessions stop counting (Superseded)
            // and the new session is reserved in one step, so no other request can slip in between.
            if (takeover && kind == SessionKind.Stream && mode == SessionMode.Control) takenOver = SupersedeControl(deviceId);
            if (SessionPolicy.IsBusy(ForDevice(deviceId), console.UserId, kind, mode)) return (null, "busy");
            s = new RelaySession(Guid.NewGuid(), deviceId, console.UserId, console.Login, kind, mode, monitor, clock.GetUtcNow())
            {
                TokenHash = console.TokenHash, Clock = clock,
            };
            // Label first: an EndAsync that finds the session in _active must also find its label to remove.
            lock (state) state.ActiveSessions.Add(s.Label);
            _active[s.Id] = s;
        }
        if (takenOver.Count > 0) await EndTakenOverAsync(console, deviceId, takenOver);

        if (!await InsertRowAsync(s))
        {
            await EndAsync(s, "error");
            return (null, "internal");
        }
        if (!await audit.TryWriteAsync(console.Login, "session.start", deviceId,
                new { sessionId = s.Id, kind = kind.ToString(), mode = mode.ToString(), monitor }))
        {
            await EndAsync(s, "audit_unavailable");
            return (null, "audit_unavailable");
        }

        var start = new SessionStart
        {
            SessionId = s.Id.ToString(), Kind = kind, Mode = mode, Monitor = monitor,
            AgentToken = _agentTokens.Issue(s), AdminLogin = console.Login,
        };
        if (!await agent.TrySendAsync(Channel.Control, MsgType.SessionStart, start))
        {
            await EndAsync(s, "offline");
            return (null, "offline");
        }
        notifier.DeviceChanged(deviceId);
        return (s, null);
    }

    /// <summary>The device's control session holder, for the "busy" message.</summary>
    public string? ControlHolder(Guid deviceId) =>
        ForDevice(deviceId).FirstOrDefault(s => !s.IsEnded && s.Kind == SessionKind.Stream && s.Mode == SessionMode.Control)?.Login;

    /// <summary>
    /// Under <see cref="_startLock"/>: marks the device's control session(s) and the same users' file sessions on the
    /// device superseded (they no longer count as busy). Control moves to the new holder whole: an old file transfer
    /// does not keep writing on the PC (a partial upload resumes later from its .rhpart).
    /// </summary>
    private List<RelaySession> SupersedeControl(Guid deviceId)
    {
        var onDevice = ForDevice(deviceId).Where(s => !s.IsEnded && !s.Superseded).ToList();
        var holders = onDevice.Where(s => s.Kind == SessionKind.Stream && s.Mode == SessionMode.Control).ToList();
        var holderIds = holders.Select(s => s.UserId).ToHashSet();
        var taken = holders.Concat(onDevice.Where(s => s.Kind == SessionKind.File && holderIds.Contains(s.UserId))).ToList();
        foreach (var s in taken) s.Superseded = true;
        return taken;
    }

    private async Task EndTakenOverAsync(ConsoleClient console, Guid deviceId, List<RelaySession> taken)
    {
        foreach (var s in taken.Where(s => s.Kind == SessionKind.Stream))
            await audit.WriteAsync(console.Login, "session.takeover", deviceId, new { sessionId = s.Id, from = s.Login });
        await Task.WhenAll(taken.Select(s => EndAsync(s, "taken_over")));
    }

    private async Task<bool> InsertRowAsync(RelaySession s)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.Sessions.Add(new Session
            {
                Id = s.Id, DeviceId = s.DeviceId, AdminUserId = s.UserId, Kind = s.Kind.ToString(),
                Mode = s.Mode.ToString(), Monitor = s.Monitor, StartedAt = s.CreatedAt,
            });
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not persist session {SessionId}", s.Id);
            return false;
        }
    }

    /// <summary>Idempotent: closes both relay sides, records the end, notifies console and agent.</summary>
    public async Task EndAsync(RelaySession s, string reason)
    {
        if (!s.MarkEnded()) return;
        _active.TryRemove(s.Id, out _);
        _agentTokens.RemoveWhere(x => ReferenceEquals(x, s));
        var state = presence.Get(s.DeviceId);
        var idle = false;
        if (state is not null) lock (state) idle = state.ActiveSessions.Remove(s.Label) && state.ActiveSessions.Count == 0;

        // Cancel first: a pump stalled in a send holds the peer's send lock, which CloseAsync would wait on for 5 s.
        s.Ended.Cancel();
        await Task.WhenAll(
            s.ConsoleConn?.CloseAsync(WebSocketCloseStatus.NormalClosure, reason) ?? Task.CompletedTask,
            s.AgentConn?.CloseAsync(WebSocketCloseStatus.NormalClosure, reason) ?? Task.CompletedTask);

        await MarkRowEndedAsync(s, reason);
        await audit.WriteAsync(s.Login, "session.end", s.DeviceId, new { sessionId = s.Id, reason });

        var end = new SessionEnd { SessionId = s.Id.ToString(), Reason = reason };
        var sends = consoles.ForUser(s.UserId).Select(c => c.Conn.TrySendAsync(Channel.Control, MsgType.SessionEnd, end)).ToList();
        if (state?.Agent is { } agent) sends.Add(agent.TrySendAsync(Channel.Control, MsgType.SessionEnd, end));
        await Task.WhenAll(sends);
        notifier.DeviceChanged(s.DeviceId);
        if (idle) await OfferDeferredUpdateAsync(state!);
    }

    /// <summary>After SessionEnd went to the agent, so it stops the helper before the update check (AG-06).</summary>
    private async Task OfferDeferredUpdateAsync(DeviceState state)
    {
        try
        {
            await push.OfferLatestAsync(state);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not offer a deferred update to {DeviceId}", state.Id);
        }
    }

    private async Task MarkRowEndedAsync(RelaySession s, string reason)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var now = clock.GetUtcNow();
            await db.Sessions.Where(x => x.Id == s.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.EndedAt, now).SetProperty(x => x.EndReason, reason));
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not record end of session {SessionId}", s.Id);
        }
    }

    public Task EndForDeviceAsync(Guid deviceId, string reason) =>
        Task.WhenAll(ForDevice(deviceId).ToList().Select(s => EndAsync(s, reason)));

    public Task EndForUserAsync(int userId, string reason) =>
        Task.WhenAll(_active.Values.Where(s => s.UserId == userId).ToList().Select(s => EndAsync(s, reason)));

    /// <summary>Ends sessions whose admin token is no longer valid (logout, revoke, idle/absolute expiry) with "revoked".</summary>
    public Task EndWithInvalidTokenAsync(AdminTokenStore tokens) =>
        Task.WhenAll(_active.Values.Where(s => tokens.ValidateHash(s.TokenHash, touch: false) is null).ToList()
            .Select(s => EndAsync(s, "revoked")));

    /// <summary>
    /// Re-checks every active session against the DB (user disabled/role/grants, device revoked/placement) and ends
    /// those the user may no longer hold with "revoked". Call after any permission, role or scope change.
    /// </summary>
    public async Task ReauthorizeAsync()
    {
        var active = _active.Values.ToList();
        if (active.Count == 0) return;
        var userIds = active.Select(s => s.UserId).Distinct().ToList();
        var deviceIds = active.Select(s => s.DeviceId).Distinct().ToList();
        await using var db = await dbFactory.CreateDbContextAsync();
        var users = await db.AdminUsers.AsNoTracking().Include(u => u.Permissions)
            .Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
        var devices = await db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id) && !d.Revoked)
            .Select(d => new { d.Id, CustomerId = d.CustomerId ?? Rbac.NoGroup }).ToDictionaryAsync(d => d.Id);
        var revoked = active.Where(s =>
        {
            if (!users.TryGetValue(s.UserId, out var u) || u.Disabled || !devices.TryGetValue(s.DeviceId, out var d)) return true;
            var grants = u.Permissions.Select(p => new Grant(p.Scope, p.ScopeId, p.Level));
            var level = Rbac.Resolve(u.Role == Roles.Admin, grants, d.CustomerId);
            return SessionPolicy.Check(s.Kind, s.Mode, level, u.Role == Roles.Admin) is not null;
        }).ToList();
        await Task.WhenAll(revoked.Select(s => EndAsync(s, "revoked")));
    }

    /// <summary>
    /// Ends sessions whose two sides did not both attach within 60 s and the sessions of devices offline for 30 s
    /// (agent_offline); switches idle control sessions to view.
    /// </summary>
    public Task SweepAsync()
    {
        var now = clock.GetUtcNow();
        _agentTokens.Sweep();
        var stale = _active.Values.Where(s => !s.Paired.Task.IsCompleted && now - s.CreatedAt >= PairTimeout).ToList();
        var offline = _active.Values.Where(s => !stale.Contains(s) && IsDeviceGone(s.DeviceId, now)).ToList();
        var idle = _active.Values.Where(s => s.Paired.Task.IsCompleted && s.IsControlIdle(now) && !offline.Contains(s)).ToList();
        return Task.WhenAll(stale.Select(s => EndAsync(s, "timeout"))
            .Concat(offline.Select(s => EndAsync(s, "agent_offline")))
            .Concat(idle.Select(DemoteAsync)));
    }

    /// <summary>
    /// The agent's control connection is gone and has not come back for <see cref="Presence.HeartbeatTimeout"/>
    /// (a brief reconnect keeps the sessions; an agent that stopped answering is already 30 s past its last heartbeat).
    /// </summary>
    private bool IsDeviceGone(Guid deviceId, DateTimeOffset now)
    {
        var state = presence.Get(deviceId);
        if (state is null) return true;
        lock (state) return !state.Online && (state.LastSeen is not { } seen || now - seen >= Presence.HeartbeatTimeout);
    }

    /// <summary>Idle control session → view: input stops, the screen stays; the user can ask for control again.</summary>
    public async Task DemoteAsync(RelaySession s)
    {
        lock (_startLock)
        {
            if (s.IsEnded || s.Mode != SessionMode.Control) return;
            SetMode(s, SessionMode.View);
        }
        await audit.WriteAsync(s.Login, "session.mode_change", s.DeviceId, new { sessionId = s.Id, mode = "view", reason = "idle" });
        await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.View, Reason = "idle" }, toAgent: true);
        notifier.DeviceChanged(s.DeviceId);
    }

    /// <summary>
    /// "제어 다시 얻기" in a session switched to view: control again when the user still has control rights on the device
    /// and nobody else took control meanwhile; otherwise the console is told why ("forbidden" / "busy" / "audit_unavailable").
    /// </summary>
    public async Task RegainControlAsync(RelaySession s)
    {
        if (s.IsEnded || s.Mode == SessionMode.Control) return;
        AccessLevel level;
        try { level = await LevelAsync(s.UserId, s.DeviceId); }
        catch (Exception ex) // the DB is down, so the change could not be audited either; the view goes on
        {
            log.LogError(ex, "Could not check control rights for session {SessionId}", s.Id);
            await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.View, Reason = "audit_unavailable" }, toAgent: false);
            return;
        }
        if (level != AccessLevel.Control)
        {
            await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.View, Reason = "forbidden" }, toAgent: false);
            return;
        }
        string? holder;
        lock (_startLock)
        {
            if (s.IsEnded) return;
            var others = ForDevice(s.DeviceId).Where(x => x != s);
            holder = SessionPolicy.IsBusy(others, s.UserId, SessionKind.Stream, SessionMode.Control) ? ControlHolder(s.DeviceId) ?? "" : null;
            if (holder is null)
            {
                SetMode(s, SessionMode.Control);
                s.MarkInput();
            }
        }
        if (holder is not null)
        {
            await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.View, Reason = "busy", Holder = holder }, toAgent: false);
            return;
        }
        // Fail closed like a session start. Input cannot slip through meanwhile: the relay reads the console's next message after this.
        // Not under the lock: the DB may take long to fail.
        var audited = await audit.TryWriteAsync(s.Login, "session.mode_change", s.DeviceId, new { sessionId = s.Id, mode = "control", reason = "regained" });
        lock (_startLock)
        {
            if (s.IsEnded || s.Superseded || s.Mode != SessionMode.Control) return; // whoever changed it told both sides
            if (!audited) SetMode(s, SessionMode.View);
        }
        if (!audited)
        {
            await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.View, Reason = "audit_unavailable" }, toAgent: false);
            return;
        }
        await SendModeAsync(s, new SessionModeChanged { Mode = SessionMode.Control, Reason = "regained" }, toAgent: true);
        notifier.DeviceChanged(s.DeviceId);
    }

    /// <summary>Under <see cref="_startLock"/>: mode and the device's session label move together.</summary>
    private void SetMode(RelaySession s, SessionMode mode)
    {
        var state = presence.Get(s.DeviceId);
        var oldLabel = s.Label;
        s.Mode = mode;
        if (state is null) return;
        lock (state)
        {
            if (state.ActiveSessions.Remove(oldLabel)) state.ActiveSessions.Add(s.Label);
        }
    }

    private static Task SendModeAsync(RelaySession s, SessionModeChanged msg, bool toAgent) =>
        Task.WhenAll(
            s.ConsoleConn?.TrySendAsync(Channel.Stream, MsgType.SessionMode, msg, s.Id.ToString()) ?? Task.CompletedTask,
            toAgent ? s.AgentConn?.TrySendAsync(Channel.Stream, MsgType.SessionMode, msg, s.Id.ToString()) ?? Task.CompletedTask : Task.CompletedTask);

    private async Task<AccessLevel> LevelAsync(int userId, Guid deviceId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var u = await db.AdminUsers.AsNoTracking().Include(x => x.Permissions).FirstOrDefaultAsync(x => x.Id == userId);
        var d = await db.Devices.AsNoTracking().Where(x => x.Id == deviceId && !x.Revoked)
            .Select(x => new { CustomerId = x.CustomerId ?? Rbac.NoGroup }).FirstOrDefaultAsync();
        if (u is null || u.Disabled || d is null) return AccessLevel.None;
        return Rbac.Resolve(u.Role == Roles.Admin, u.Permissions.Select(p => new Grant(p.Scope, p.ScopeId, p.Level)), d.CustomerId);
    }
}
