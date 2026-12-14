using System.Net.WebSockets;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Realtime;

/// <summary>/ws/console (Bearer): initial DeviceStatus snapshot, then session/power/SAS/thumbnail requests.</summary>
public sealed class ConsoleSocket(
    AppDb db, Presence presence, ConsoleRegistry consoles, SessionManager sessions, ThumbnailBroker thumbnails,
    AdminTokenStore tokens, Audit audit, ILogger<ConsoleSocket> log)
{
    public static Task HandleAsync(HttpContext ctx, ConsoleSocket handler) => handler.RunAsync(ctx);

    private async Task RunAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var me = await CurrentAdmin.AuthenticateAsync(ctx);
        if (me is null || me.MustChangePassword)
        {
            ctx.Response.StatusCode = me is null ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var client = new ConsoleClient(me.Id, me.Login, me.IsAdmin, me.Grants, Tokens.Hash(me.Token), new WsConn(ws));
        consoles.Add(client);
        try
        {
            await SendSnapshotAsync(client);
            while (await client.Conn.ReceiveAsync(ctx.RequestAborted) is { } bytes)
            {
                if (tokens.ValidateHash(client.TokenHash, touch: true) is null)
                {
                    await client.Conn.CloseAsync(WebSocketCloseStatus.PolicyViolation, "token_expired");
                    break;
                }
                await DispatchAsync(client, bytes);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            log.LogDebug(ex, "Console socket of {Login} dropped", me.Login);
        }
        finally
        {
            consoles.Remove(client);
        }
    }

    private async Task SendSnapshotAsync(ConsoleClient client)
    {
        var devices = await db.Devices.AsNoTracking()
            .Select(d => new { d.Id, d.SiteId, d.Site!.CustomerId, d.LastSeen }).ToListAsync();
        foreach (var d in devices.Where(d => client.LevelFor(d.SiteId, d.CustomerId) != AccessLevel.None))
        {
            var state = presence.Get(d.Id);
            var status = state is not null ? presence.StatusOf(state, d.LastSeen)
                : new DeviceStatus { DeviceId = d.Id.ToString(), LastSeenUnixMs = d.LastSeen?.ToUnixTimeMilliseconds() ?? 0 };
            await client.Conn.SendAsync(Channel.Control, MsgType.DeviceStatus, status);
        }
    }

    private async Task DispatchAsync(ConsoleClient client, byte[] bytes)
    {
        try
        {
            var env = Envelope.Parser.ParseFrom(bytes);
            switch (env.Type)
            {
                case MsgType.SessionRequest: await OnSessionRequestAsync(client, env.Unpack(SessionRequest.Parser)); break;
                case MsgType.SessionEnd: await OnSessionEndAsync(client, env.Unpack(SessionEnd.Parser)); break;
                case MsgType.PowerCommand: await OnPowerAsync(client, env.Unpack(PowerCommand.Parser)); break;
                case MsgType.SasRequest: await OnSasAsync(client, env.Unpack(SasRequest.Parser)); break;
                case MsgType.ThumbnailRequest: await OnThumbnailAsync(client, env.Unpack(ThumbnailRequest.Parser)); break;
                default: await SendErrorAsync(client, "unsupported", $"지원하지 않는 메시지: {env.Type}", ""); break;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            await SendErrorAsync(client, "invalid_message", "메시지 형식 오류", "");
        }
        catch (Exception ex) when (ex is not (WebSocketException or OperationCanceledException))
        {
            // e.g. a DB blip in ResolveAsync: one failed request must not drop the console.
            log.LogError(ex, "Console {Login}: message handling failed", client.Login);
            await SendErrorAsync(client, "internal", "요청을 처리할 수 없습니다.", "");
        }
    }

    private static Task SendErrorAsync(ConsoleClient c, string code, string message, string requestId) =>
        c.Conn.TrySendAsync(Channel.Control, MsgType.Error, new Error { Code = code, Message = message, RequestId = requestId });

    /// <summary>
    /// Device id + caller's access level + why it is unusable. Unknown device and no access both read as "not_found";
    /// a revoked device reads as "revoked" only to callers with access to it, so the state does not leak to others.
    /// </summary>
    private async Task<(Guid Id, AccessLevel Level, string? Denied)> ResolveAsync(ConsoleClient c, string deviceId)
    {
        if (!Guid.TryParse(deviceId, out var id)) return (Guid.Empty, AccessLevel.None, "not_found");
        var d = await db.Devices.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new { x.SiteId, x.Site!.CustomerId, x.Revoked }).FirstOrDefaultAsync();
        var level = d is null ? AccessLevel.None : c.LevelFor(d.SiteId, d.CustomerId);
        if (level == AccessLevel.None) return (id, level, "not_found");
        return d!.Revoked ? (id, AccessLevel.None, "revoked") : (id, level, null);
    }

    private static Error Err(string code) => new()
    {
        Code = code,
        Message = code switch
        {
            "busy" => "다른 관리자가 이미 제어 중이거나 동시 세션 수 제한에 도달했습니다.",
            "offline" => "장비가 오프라인입니다.",
            "forbidden" => "권한이 없습니다.",
            "not_found" => "장비를 찾을 수 없습니다.",
            "revoked" => "폐기된 장비입니다. 다시 사용하려면 새 등록 코드로 Agent를 등록하세요.",
            "audit_unavailable" => "감사 기록을 남길 수 없어 실행하지 않았습니다.",
            _ => "요청을 처리할 수 없습니다.",
        },
    };

    private async Task OnSessionRequestAsync(ConsoleClient c, SessionRequest req)
    {
        var (id, level, denied) = await ResolveAsync(c, req.DeviceId);
        var error = denied ?? SessionPolicy.Check(req.Kind, req.Mode, level, c.IsAdmin);
        if (error is null && req.Monitor < 0) error = "invalid_request";
        string sessionId = "";
        if (error is null)
        {
            var (session, startError) = await sessions.StartAsync(c, id, req.Kind, req.Mode, req.Monitor, req.Takeover && c.IsAdmin);
            error = startError;
            sessionId = session?.Id.ToString() ?? "";
        }
        var resp = new SessionResponse { RequestId = req.RequestId, Ok = error is null, SessionId = sessionId };
        if (error is not null) resp.Error = Err(error);
        if (error == "busy" && req.Kind == SessionKind.Stream && req.Mode == SessionMode.Control && sessions.ControlHolder(id) is { } holder)
            resp.Error.Message = $"{holder} 님이 제어 중입니다.";
        await c.Conn.TrySendAsync(Channel.Control, MsgType.SessionResponse, resp);
    }

    private async Task OnSessionEndAsync(ConsoleClient c, SessionEnd end)
    {
        if (Guid.TryParse(end.SessionId, out var sid) && sessions.Get(sid) is { } s && s.UserId == c.UserId)
            await sessions.EndAsync(s, "closed");
    }

    /// <summary>Checks control access + online, audits, forwards to the agent. Returns an error code or null.</summary>
    private async Task<string?> ForwardControlAsync(ConsoleClient c, string deviceId, AccessLevel required, string action, object detail, MsgType type, IMessage msg)
    {
        var (id, level, denied) = await ResolveAsync(c, deviceId);
        if (denied is not null) return denied;
        if (level < required) return "forbidden";
        var agent = presence.Get(id)?.Agent;
        if (agent is null) return "offline";
        if (action.Length > 0 && !await audit.TryWriteAsync(c.Login, action, id, detail)) return "audit_unavailable";
        return await agent.TrySendAsync(Channel.Control, type, msg) ? null : "offline";
    }

    private async Task OnPowerAsync(ConsoleClient c, PowerCommand cmd)
    {
        var error = cmd.Action is PowerAction.Reboot or PowerAction.Logoff
            ? await ForwardControlAsync(c, cmd.DeviceId, AccessLevel.Control, "device.power", new { action = cmd.Action.ToString() }, MsgType.PowerCommand, cmd)
            : "invalid_request";
        await SendResultAsync(c, cmd.RequestId, error);
    }

    private async Task OnSasAsync(ConsoleClient c, SasRequest req)
    {
        var error = await ForwardControlAsync(c, req.DeviceId, AccessLevel.Control, "device.sas", new { }, MsgType.SasRequest, req);
        await SendResultAsync(c, req.RequestId, error);
    }

    private static Task SendResultAsync(ConsoleClient c, string requestId, string? error)
    {
        var result = new CommandResult { RequestId = requestId, Ok = error is null };
        if (error is not null) result.Error = Err(error);
        return c.Conn.TrySendAsync(Channel.Control, MsgType.CommandResult, result);
    }

    private async Task OnThumbnailAsync(ConsoleClient c, ThumbnailRequest req)
    {
        var (id, _, denied) = await ResolveAsync(c, req.DeviceId);
        var agent = presence.Get(id)?.Agent;
        var error = denied ?? (agent is null ? "offline" : null);
        if (error is not null)
        {
            await c.Conn.TrySendAsync(Channel.Control, MsgType.ThumbnailResult,
                new ThumbnailResult { RequestId = req.RequestId, DeviceId = id.ToString(), Error = Err(error) });
            return;
        }
        var (pending, uploadToken) = thumbnails.Join(id, req.RequestId, c);
        if (uploadToken is null) return; // a request for this device is in flight: this one gets the same answer
        var forward = new ThumbnailRequest
        {
            RequestId = req.RequestId, DeviceId = req.DeviceId, UploadToken = uploadToken,
            MaxWidth = req.MaxWidth <= 0 ? 320 : Math.Clamp(req.MaxWidth, 64, 1920),
        };
        if (!await agent!.TrySendAsync(Channel.Control, MsgType.ThumbnailRequest, forward))
            await thumbnails.DeliverAsync(pending, new ThumbnailResult { Error = Err("offline") });
    }
}
