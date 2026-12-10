using System.Buffers;
using System.Net.WebSockets;
using Google.Protobuf;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Realtime;

/// <summary>Server-side WebSocket: one Envelope per binary message, serialized sends, size-capped receives.</summary>
public sealed class WsConn(WebSocket ws)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private long _seq;

    public WebSocketState State => ws.State;

    public async Task SendRawAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendAsync(Channel channel, MsgType type, IMessage payload, string sessionId = "", CancellationToken ct = default) =>
        SendRawAsync(Envelopes.Create(channel, type, payload, (ulong)Interlocked.Increment(ref _seq), sessionId).ToByteArray(), ct);

    /// <summary>Best-effort send that never throws (push notifications to possibly-dead peers).</summary>
    public async Task<bool> TrySendAsync(Channel channel, MsgType type, IMessage payload, string sessionId = "")
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SendAsync(channel, type, payload, sessionId, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Next complete message; null when the peer closed (or sent a message over the size limit).</summary>
    public async Task<byte[]?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await CloseAsync(WebSocketCloseStatus.NormalClosure, ""); // complete the close handshake
                    return null;
                }
                if (ms.Length + r.Count > ProtocolInfo.MaxMessageSize)
                {
                    await CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big");
                    return null;
                }
                ms.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return ms.ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Sends a close frame (best effort, 5 s cap). Safe to call concurrently with a pending receive.</summary>
    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _sendLock.WaitAsync(cts.Token);
            try
            {
                await ws.CloseOutputAsync(status, reason, cts.Token);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            ws.Abort();
        }
    }

    public void Abort() => ws.Abort();
}
