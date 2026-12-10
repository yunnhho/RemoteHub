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
    ConsoleRegistry consoles, TimeProvider clock, ILogger<SessionManager> log)
{
    public static readonly TimeSpan PairTimeout = TimeSpan.FromSeconds(60);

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

    public async Task<(RelaySession? Session, string? Error)> StartAsync(
        ConsoleClient console, Guid deviceId, SessionKind kind, SessionMode mode, int monitor)
    {
        var state = presence.Get(deviceId);
        var agent = state?.Agent;
        if (state is null || agent is null || !state.Online) return (null, "offline");

        RelaySession s;
        lock (_startLock)
        {
            if (SessionPolicy.IsBusy(ForDevice(deviceId), kind, mode)) return (null, "busy");
            s = new RelaySession(Guid.NewGuid(), deviceId, console.UserId, console.Login, kind, mode, monitor, clock.GetUtcNow());
            _active[s.Id] = s;
        }
        lock (state) state.ActiveSessions.Add(s.Label);

        if (!await InsertRowAsync(s))
        {
            await EndAsync(s, "error");
            return (null, "internal");
        }
        await audit.WriteAsync(console.Login, "session.start", deviceId,
            new { sessionId = s.Id, kind = kind.ToString(), mode = mode.ToString(), monitor });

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
        await notifier.DeviceChangedAsync(deviceId);
        return (s, null);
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
        if (state is not null) lock (state) state.ActiveSessions.Remove(s.Label);

        await Task.WhenAll(
            s.ConsoleConn?.CloseAsync(WebSocketCloseStatus.NormalClosure, reason) ?? Task.CompletedTask,
            s.AgentConn?.CloseAsync(WebSocketCloseStatus.NormalClosure, reason) ?? Task.CompletedTask);
        s.Ended.Cancel();

        await MarkRowEndedAsync(s, reason);
        await audit.WriteAsync(s.Login, "session.end", s.DeviceId, new { sessionId = s.Id, reason });

        var end = new SessionEnd { SessionId = s.Id.ToString(), Reason = reason };
        var sends = consoles.ForUser(s.UserId).Select(c => c.Conn.TrySendAsync(Channel.Control, MsgType.SessionEnd, end)).ToList();
        if (state?.Agent is { } agent) sends.Add(agent.TrySendAsync(Channel.Control, MsgType.SessionEnd, end));
        await Task.WhenAll(sends);
        await notifier.DeviceChangedAsync(s.DeviceId);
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

    /// <summary>Ends sessions whose two sides did not both attach within 60 s.</summary>
    public Task SweepAsync()
    {
        var now = clock.GetUtcNow();
        _agentTokens.Sweep();
        var stale = _active.Values.Where(s => !s.Paired.Task.IsCompleted && now - s.CreatedAt >= PairTimeout).ToList();
        return Task.WhenAll(stale.Select(s => EndAsync(s, "timeout")));
    }
}
