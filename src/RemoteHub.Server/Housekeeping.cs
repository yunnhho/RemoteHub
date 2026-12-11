using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server;

/// <summary>
/// Periodic work in two independent loops, so slow DB work never delays timeouts:
/// fast (every 5 s, in memory) = presence timeouts, relay pairing/idle timeouts, token sweeps;
/// slow (every minute) = last_seen flush + metrics log, audit retention purge (daily).
/// </summary>
public sealed class Housekeeping(
    Presence presence, Notifier notifier, SessionManager sessions, ConsoleRegistry consoles, AdminTokenStore tokens,
    ThumbnailBroker thumbnails, UserKicker kicker, OneTimeTokens<PendingTotp> pendingTotp, IDbContextFactory<AppDb> dbFactory,
    Audit audit, IConfiguration config, ILogger<Housekeeping> log) : BackgroundService
{
    private static readonly TimeSpan FastTick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SlowTick = TimeSpan.FromMinutes(1);
    private const int SlowTicksPerDay = 60 * 24;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.WhenAll(
            LoopAsync(FastTick, _ => FastSweepAsync(), "fast", stoppingToken),
            LoopAsync(SlowTick, async tick =>
            {
                await MinuteAsync();
                if (tick % SlowTicksPerDay == 1) await audit.PurgeAsync(config.GetValue("Audit:RetentionDays", 0));
            }, "slow", stoppingToken));
        await FlushLastSeenAsync();
    }

    private async Task LoopAsync(TimeSpan period, Func<long, Task> work, string name, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(period);
        var tick = 0L;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await work(++tick);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Housekeeping {Loop} tick failed", name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public async Task FastSweepAsync()
    {
        foreach (var expired in presence.SweepTimeouts())
        {
            log.LogInformation("Agent {DeviceId} timed out (no heartbeat for 30 s)", expired.Id);
            notifier.DeviceChanged(expired.Id);
        }
        await sessions.SweepAsync();
        foreach (var c in consoles.All) tokens.ValidateHash(c.TokenHash, touch: true); // open console = token in use
        tokens.Sweep();
        thumbnails.Sweep();
        pendingTotp.Sweep();
        await kicker.DropInvalidTokensAsync(); // expired/revoked admin tokens: close consoles, end their relay sessions
    }

    private async Task MinuteAsync()
    {
        await FlushLastSeenAsync();
        log.LogInformation("Metrics: onlineAgents={OnlineAgents} activeSessions={ActiveSessions} consoles={Consoles} relayBytesTotal={RelayBytes}",
            presence.OnlineCount, sessions.ActiveCount, consoles.Count, RelaySocket.BytesRelayed);
    }

    /// <summary>
    /// Persists last_seen and heartbeat facts (os, version, monitors) of devices seen since the last flush, as one
    /// batched SaveChanges (EF groups the UPDATEs into few round trips instead of one per device).
    /// </summary>
    public async Task FlushLastSeenAsync()
    {
        var dirty = presence.TakeDirty();
        if (dirty.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync();
        foreach (var (id, lastSeen, hb) in dirty)
        {
            var d = new Device { Id = id };
            db.Devices.Attach(d);
            d.LastSeen = lastSeen;
            d.Os = Clip(hb.Os, 300);
            d.AgentVersion = Clip(hb.AgentVersion, 50);
            d.MonitorsJson = ConsoleEndpoints.MonitorsToJson(hb.Monitors);
            var entry = db.Entry(d); // mark explicitly: a value equal to the stub's default would otherwise be skipped
            entry.Property(x => x.LastSeen).IsModified = true;
            entry.Property(x => x.Os).IsModified = true;
            entry.Property(x => x.AgentVersion).IsModified = true;
            entry.Property(x => x.MonitorsJson).IsModified = true;
        }
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // A device was deleted since its heartbeat: the batch rolled back; write row by row, skipping missing ones.
            await FlushOneByOneAsync(dirty);
        }
    }

    private async Task FlushOneByOneAsync(List<(Guid Id, DateTimeOffset LastSeen, RemoteHub.Protocol.Heartbeat Heartbeat)> dirty)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        foreach (var (id, lastSeen, hb) in dirty)
        {
            var monitors = ConsoleEndpoints.MonitorsToJson(hb.Monitors);
            await db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.LastSeen, lastSeen)
                .SetProperty(d => d.Os, Clip(hb.Os, 300))
                .SetProperty(d => d.AgentVersion, Clip(hb.AgentVersion, 50))
                .SetProperty(d => d.MonitorsJson, monitors));
        }
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;
}
