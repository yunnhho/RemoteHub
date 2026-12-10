using System.Net.WebSockets;
using FluentAssertions;
using Google.Protobuf;
using RemoteHub.Protocol;

namespace RemoteHub.Server.Tests.Integration;

/// <summary>Test-side WebSocket speaking Envelopes.</summary>
public sealed class WsPeer(WebSocket ws) : IAsyncDisposable
{
    private ulong _seq;
    public WebSocket Socket => ws;

    public Task SendAsync(MsgType type, IMessage payload, Channel channel = Channel.Control, string sessionId = "") =>
        ws.SendAsync(Envelopes.Create(channel, type, payload, ++_seq, sessionId).ToByteArray(), WebSocketMessageType.Binary, true, CancellationToken.None);

    public Task SendRawAsync(byte[] data) => ws.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);

    /// <summary>Next envelope, or null when the server closed the socket.</summary>
    public async Task<Envelope?> ReceiveAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var buffer = new byte[1024 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try
            {
                r = await ws.ReceiveAsync(buffer, cts.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException)
            {
                return null;
            }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return Envelope.Parser.ParseFrom(ms.ToArray());
        }
    }

    /// <summary>Skips other messages until one of <paramref name="type"/> arrives.</summary>
    public async Task<Envelope> ExpectAsync(MsgType type, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            var env = await ReceiveAsync(deadline - DateTime.UtcNow);
            env.Should().NotBeNull($"expected {type} before the socket closed");
            if (env!.Type == type) return env;
        }
        throw new TimeoutException($"No {type} received");
    }

    /// <summary>True when the server closes the socket within the timeout (other messages are skipped).</summary>
    public async Task<bool> WaitClosedAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            while (DateTime.UtcNow < deadline)
                if (await ReceiveAsync(deadline - DateTime.UtcNow) is null) return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        ws.Dispose();
    }
}
