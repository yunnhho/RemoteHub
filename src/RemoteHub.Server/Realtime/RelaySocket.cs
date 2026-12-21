using System.Net.WebSockets;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Realtime;

/// <summary>
/// /ws/relay?session_id= : console side (Bearer, must own the session) or agent side (one-time Session token).
/// Each side's handler pumps its own inbound messages to the peer; either side closing ends the session.
/// </summary>
public static class RelaySocket
{
    /// <summary>How long an ended session waits for the peer to answer the server's close frame.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);
    private static long _bytesRelayed;
    public static long BytesRelayed => Interlocked.Read(ref _bytesRelayed);

    public static async Task HandleAsync(HttpContext ctx, SessionManager sessions, AdminTokenStore tokens, Audit audit, FileJobs jobs, ILoggerFactory lf)
    {
        if (!ctx.WebSockets.IsWebSocketRequest || !Guid.TryParse(ctx.Request.Query["session_id"], out var sessionId))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var (session, agentSide, failure) = await AuthenticateAsync(ctx, sessions, sessionId);
        if (session is null)
        {
            ctx.Response.StatusCode = failure;
            return;
        }
        if (!session.Claim(agentSide))
        {
            ctx.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var conn = new WsConn(ws);
        session.Attach(agentSide, conn);
        var reason = agentSide ? "peer_disconnected" : "closed";
        try
        {
            await PumpAsync(ctx, session, agentSide, conn, tokens, audit, sessions, jobs);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            lf.CreateLogger("RemoteHub.Relay").LogDebug(ex, "Relay {Side} of {SessionId} dropped", agentSide ? "agent" : "console", sessionId);
            reason = "peer_disconnected";
        }
        finally
        {
            await sessions.EndAsync(session, reason);
        }
    }

    /// <summary>
    /// Failure: 401 = bad token (the Console logs out on it); 404 = valid admin token, but not its session or already over
    /// (the agent can end a session, e.g. no_user_session, before the Console attaches).
    /// </summary>
    private static async Task<(RelaySession? Session, bool AgentSide, int Failure)> AuthenticateAsync(HttpContext ctx, SessionManager sessions, Guid sessionId)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        var agentToken = Tokens.FromHeader(header, "Session");
        if (agentToken is not null)
        {
            var s = sessions.TakeAgentToken(agentToken);
            return (s?.Id == sessionId ? s : null, true, StatusCodes.Status401Unauthorized);
        }
        if (await CurrentAdmin.AuthenticateAsync(ctx) is not { } me) return (null, false, StatusCodes.Status401Unauthorized);
        // Only the token that started the session may attach: logout/expiry of that token ends the session.
        var owned = sessions.Get(sessionId) is { } session && session.UserId == me.Id
            && session.TokenHash == Tokens.Hash(me.Token) ? session : null;
        return (owned, false, StatusCodes.Status404NotFound);
    }

    private static async Task PumpAsync(
        HttpContext ctx, RelaySession s, bool agentSide, WsConn conn, AdminTokenStore tokens, Audit audit, SessionManager sessions, FileJobs jobs)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(s.Ended.Token, ctx.RequestAborted);
        // Ending the session must not cancel a pending receive: that aborts the socket (TCP reset) before EndAsync's close
        // frame goes out, and the agent logs every normal close as a failure. Let the peer answer the close instead, capped.
        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        using var closeGrace = s.Ended.Token.Register(() => receiveCts.CancelAfter(CloseGrace));
        await s.Paired.Task.WaitAsync(cts.Token);
        var peer = s.PeerOf(agentSide)!;
        while (await conn.ReceiveAsync(receiveCts.Token) is { } message)
        {
            if (cts.IsCancellationRequested) continue; // session over: drain until the peer's close frame

            // Console activity in a session keeps its admin token alive (idle timeout); expiry is enforced by Housekeeping.
            if (!agentSide) tokens.ValidateHash(s.TokenHash, touch: true);
            var (forward, entry) = RelayFilter.Inspect(s, agentSide, message);
            if (!forward && !agentSide && s.Kind == SessionKind.Stream && RelayFilter.IsControlRequest(message))
            {
                await sessions.RegainControlAsync(s);
                continue;
            }
            if (entry is not null && jobs.Covers(s, entry)) entry = null; // the job's start row was written before
            if (entry is { Refusal: { } refusal })
            {
                if (!await audit.TryWriteAsync(s.Login, entry.Action, s.DeviceId, entry.Detail))
                {
                    await conn.SendAsync(s.Kind == SessionKind.Terminal ? Channel.Terminal : Channel.File, refusal.Type, refusal.Message, s.Id.ToString(), cts.Token);
                    continue;
                }
            }
            else if (entry is not null) await audit.WriteAsync(s.Login, entry.Action, s.DeviceId, entry.Detail);
            if (!forward) continue;
            await peer.SendRawAsync(message, cts.Token);
            Interlocked.Add(ref _bytesRelayed, message.Length);
        }
    }
}
