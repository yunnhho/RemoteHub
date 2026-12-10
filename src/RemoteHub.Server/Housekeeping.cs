using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server;

/// <summary>
/// Periodic work: presence timeouts, relay pairing timeouts and token sweeps (every 5 s);
/// last_seen flush + metrics log (every minute); audit retention purge (daily).
/// </summary>
public sealed class Housekeeping(
    Presence presence, Notifier notifier, SessionManager sessions, ConsoleRegistry consoles, AdminTokenStore tokens,
    ThumbnailBroker thumbnails, OneTimeTokens<PendingTotp> pendingTotp, IDbContextFactory<AppDb> dbFactory,
    Audit audit, IConfiguration config, ILogger<Housekeeping> log) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private const int TicksPerMinute = 12;
    private const int TicksPerDay = TicksPerMinute * 60 * 24;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        var tick = 0L;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            tick++;
            try
            {
                await FastSweepAsync();
                if (tick % TicksPerMinute == 0) await MinuteAsync();
                if (tick % TicksPerDay == 1) await audit.PurgeAsync(config.GetValue("Audit:RetentionDays", 0));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Housekeeping tick failed");
            }
        }
        await FlushLastSeenAsync();
    }

    public async Task FastSweepAsync()
    {
        foreach (var expired in presence.SweepTimeouts())
        {
            log.LogInformation("Agent {DeviceId} timed out (no heartbeat for 30 s)", expired.Id);
            await notifier.DeviceChangedAsync(expired.Id);
        }
        await sessions.SweepAsync();
        tokens.Sweep();
        thumbnails.Sweep();
        pendingTotp.Sweep();
        foreach (var c in consoles.All.Where(c => tokens.ValidateHash(c.TokenHash, touch: false) is null))
            await c.Conn.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, "token_expired");
    }

    private async Task MinuteAsync()
    {
        await FlushLastSeenAsync();
        log.LogInformation("Metrics: onlineAgents={OnlineAgents} activeSessions={ActiveSessions} consoles={Consoles} relayBytesTotal={RelayBytes}",
            presence.OnlineCount, sessions.ActiveCount, consoles.Count, RelaySocket.BytesRelayed);
    }

    /// <summary>Persists last_seen and heartbeat facts (os, version, monitors) of devices seen since the last flush.</summary>
    public async Task FlushLastSeenAsync()
    {
        var dirty = presence.TakeDirty();
        if (dirty.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync();
        foreach (var (id, lastSeen, hb) in dirty)
        {
            var monitors = ConsoleEndpoints.MonitorsToJson(hb.Monitors);
            await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.LastSeen, lastSeen)
                .SetProperty(d => d.Os, hb.Os.Length > 300 ? hb.Os.Substring(0, 300) : hb.Os)
                .SetProperty(d => d.AgentVersion, hb.AgentVersion.Length > 50 ? hb.AgentVersion.Substring(0, 50) : hb.AgentVersion)
                .SetProperty(d => d.MonitorsJson, monitors));
        }
    }
}
