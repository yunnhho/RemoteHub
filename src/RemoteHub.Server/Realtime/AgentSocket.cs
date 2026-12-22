using System.Net.WebSockets;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Realtime;

/// <summary>/ws/agent (Device token): AgentConfig on connect, heartbeats → presence, UpdateAvailable, SessionEnd from agent.</summary>
public static class AgentSocket
{
    public static async Task HandleAsync(
        HttpContext ctx, AppDb db, Presence presence, Notifier notifier, AgentPush push, SessionManager sessions, Audit audit, ILoggerFactory lf)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var device = await DeviceAuth.FindAsync(db, ctx);
        if (device is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var log = lf.CreateLogger("RemoteHub.AgentSocket");
        var hardwareId = HardwareIds.FromHeader(ctx);
        if (hardwareId is not null && !await HardwareIds.PinOrMatchAsync(db, device, hardwareId))
        {
            // Refused before Connect: the pinned PC keeps its connection; the clone gets 409 and retries slowly.
            log.LogWarning("Agent {DeviceId} ({Name}): hardware id mismatch, connection refused (cloned PC?)", device.Id, device.Name);
            ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            if (presence.MarkHardwareConflict(device.Id))
            {
                try
                {
                    await audit.WriteAsync("agent:" + device.Name, "device.conflict", device.Id,
                        new { device.Name, pinned = device.HardwareId, offered = hardwareId });
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    log.LogError(ex, "Audit device.conflict failed for {DeviceId}", device.Id);
                }
            }
            notifier.DeviceChanged(device.Id);
            return;
        }
        // Pinned but no id sent: older agent or firmware not readable right now. Allowed (a WMI hiccup after boot must
        // not lock out the real PC), but the console shows it and it is audited, since a clone could hide this way.
        if (presence.SetHardwareIdMissing(device.Id, hardwareId is null && device.HardwareId is not null))
        {
            log.LogWarning("Agent {DeviceId} ({Name}) connected without a hardware id although one is pinned", device.Id, device.Name);
            await audit.WriteAsync("agent:" + device.Name, "device.hwid_missing", device.Id, new { device.Name, pinned = device.HardwareId });
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var conn = new WsConn(ws);
        var id = device.Id;
        var old = presence.Connect(id, conn);
        if (old is not null) await old.CloseAsync(WebSocketCloseStatus.PolicyViolation, "replaced");
        // A revoke/delete between the token check and Connect would otherwise leave a revoked device online.
        if (!await db.Devices.AnyAsync(d => d.Id == id && !d.Revoked))
        {
            presence.Disconnect(id, conn);
            if (!await db.Devices.AnyAsync(d => d.Id == id)) presence.Forget(id);
            await conn.CloseAsync(WebSocketCloseStatus.PolicyViolation, "revoked");
            conn.Abort();
            return;
        }
        log.LogInformation("Agent connected {DeviceId} ({Name})", id, device.Name);
        try
        {
            await conn.SendAsync(Channel.Control, MsgType.AgentConfig, await push.BuildConfigAsync(), ct: ctx.RequestAborted);
            notifier.DeviceChanged(id);
            await ReceiveLoopAsync(ctx, conn, device, presence, notifier, push, sessions, audit, log);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            log.LogDebug(ex, "Agent socket {DeviceId} dropped", id);
        }
        finally
        {
            if (presence.Disconnect(id, conn)) notifier.DeviceChanged(id);
            log.LogInformation("Agent disconnected {DeviceId}", id);
        }
    }

    /// <summary>One row per failed try: the agent repeats its last failure in every heartbeat, also to a restarted server.</summary>
    private static async Task AuditUpdateFailureAsync(Audit audit, Presence presence, Device device, UpdateFailure f)
    {
        if (presence.Get(device.Id) is not { } state || !presence.ShouldAuditUpdateFailure(state, f.AtUnixMs)) return;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(f.AtUnixMs, 0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()));
        if (await audit.ExistsAsync(device.Id, "device.update_failed", $"\"at\":{f.AtUnixMs},")
            || await audit.TryWriteAsync("agent:" + device.Name, "device.update_failed", device.Id,
                new { at = f.AtUnixMs, time = at, version = Clip(f.Version, 50), stage = Clip(f.Stage, 20), f.Code, f.Attempts, f.GaveUp }))
            lock (state) state.AuditedUpdateFailure = f.AtUnixMs;
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    private static async Task ReceiveLoopAsync(
        HttpContext ctx, WsConn conn, Device device, Presence presence, Notifier notifier, AgentPush push, SessionManager sessions, Audit audit, ILogger log)
    {
        var id = device.Id;
        var updateOffered = false;
        while (await conn.ReceiveAsync(ctx.RequestAborted) is { } bytes)
        {
            Envelope env;
            try
            {
                env = Envelope.Parser.ParseFrom(bytes);
                switch (env.Type)
                {
                    case MsgType.Heartbeat:
                        var heartbeat = env.Unpack(Heartbeat.Parser);
                        var pushNow = presence.Heartbeat(id, heartbeat);
                        if (!updateOffered && presence.Get(id) is { } state)
                        {
                            updateOffered = true;
                            await push.OfferLatestAsync(state);
                        }
                        if (pushNow) notifier.DeviceChanged(id);
                        if (heartbeat.UpdateFailure is { } failure) await AuditUpdateFailureAsync(audit, presence, device, failure);
                        break;
                    case MsgType.SessionEnd:
                        var end = env.Unpack(SessionEnd.Parser);
                        if (Guid.TryParse(end.SessionId, out var sid) && sessions.Get(sid) is { } s && s.DeviceId == id)
                            await sessions.EndAsync(s, string.IsNullOrEmpty(end.Reason) ? "closed" : end.Reason[..Math.Min(end.Reason.Length, 50)]);
                        break;
                }
            }
            catch (InvalidProtocolBufferException)
            {
                // Malformed message from the agent: ignore it, keep the connection.
            }
            catch (Exception ex) when (ex is not (WebSocketException or OperationCanceledException))
            {
                // e.g. a DB blip while loading releases: one failed message must not drop the agent.
                log.LogError(ex, "Agent {DeviceId}: message handling failed", id);
            }
        }
    }
}
