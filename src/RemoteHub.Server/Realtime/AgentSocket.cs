using System.Net.WebSockets;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Realtime;

/// <summary>/ws/agent (Device token): AgentConfig on connect, heartbeats → presence, UpdateAvailable, SessionEnd from agent.</summary>
public static class AgentSocket
{
    public static async Task HandleAsync(
        HttpContext ctx, AppDb db, Presence presence, Notifier notifier, AgentPush push, SessionManager sessions, ILoggerFactory lf)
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
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var conn = new WsConn(ws);
        var id = device.Id;
        var old = presence.Connect(id, device.SiteId, device.Site!.CustomerId, conn);
        if (old is not null) await old.CloseAsync(WebSocketCloseStatus.PolicyViolation, "replaced");
        log.LogInformation("Agent connected {DeviceId} ({Name})", id, device.Name);
        try
        {
            await conn.SendAsync(Channel.Control, MsgType.AgentConfig, await push.BuildConfigAsync(), ct: ctx.RequestAborted);
            await notifier.DeviceChangedAsync(id);
            await ReceiveLoopAsync(ctx, conn, id, presence, notifier, push, sessions);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            log.LogDebug(ex, "Agent socket {DeviceId} dropped", id);
        }
        finally
        {
            if (presence.Disconnect(id, conn)) await notifier.DeviceChangedAsync(id);
            log.LogInformation("Agent disconnected {DeviceId}", id);
        }
    }

    private static async Task ReceiveLoopAsync(
        HttpContext ctx, WsConn conn, Guid id, Presence presence, Notifier notifier, AgentPush push, SessionManager sessions)
    {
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
                        presence.Heartbeat(id, env.Unpack(Heartbeat.Parser));
                        if (!updateOffered && presence.Get(id) is { } state)
                        {
                            updateOffered = true;
                            await AgentPush.OfferAsync(state, await push.LoadReleasesAsync());
                        }
                        await notifier.DeviceChangedAsync(id);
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
        }
    }
}
