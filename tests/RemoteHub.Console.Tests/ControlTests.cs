using Google.Protobuf;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

public class ControlConnectionTests
{
    private static async Task<(ControlConnection cc, EnvelopeConnection server, CancellationTokenSource cts, Task run)> StartAsync(
        Func<int, TimeSpan>? backoff = null, TimeSpan? timeout = null)
    {
        var (a, b) = MemoryTransport.CreatePair();
        var cc = new ControlConnection(_ => Task.FromResult<IMessageTransport>(a), backoff ?? (_ => TimeSpan.FromMilliseconds(5)), timeout);
        var connected = new TaskCompletionSource();
        cc.ConnectionChanged += up => { if (up) connected.TrySetResult(); };
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = cc.RunAsync(cts.Token);
        await connected.Task;
        return (cc, new EnvelopeConnection(b, Channel.Control), cts, run);
    }

    [Fact]
    public async Task DeviceStatus_And_SessionEnd_AreRaised()
    {
        var (cc, server, cts, run) = await StartAsync();
        var status = new TaskCompletionSource<DeviceStatus>();
        var ended = new TaskCompletionSource<SessionEnd>();
        cc.DeviceStatusReceived += s => status.TrySetResult(s);
        cc.SessionEnded += s => ended.TrySetResult(s);

        await server.SendAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = true }, cts.Token);
        await server.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = "s1", Reason = "closed" }, cts.Token);

        (await status.Task).DeviceId.Should().Be("d1");
        (await ended.Task).Reason.Should().Be("closed");
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task RequestSession_CorrelatesByRequestId()
    {
        var (cc, server, cts, run) = await StartAsync();
        var serverTask = Task.Run(async () =>
        {
            var env = await server.ReceiveAsync(cts.Token);
            var req = env!.Unpack(SessionRequest.Parser);
            await server.SendAsync(MsgType.SessionResponse, new SessionResponse { RequestId = req.RequestId, Ok = true, SessionId = "S-" + req.DeviceId + req.Monitor }, cts.Token);
        });

        var resp = await cc.RequestSessionAsync("dev", SessionKind.Stream, SessionMode.View, 2, cts.Token);

        resp.Ok.Should().BeTrue();
        resp.SessionId.Should().Be("S-dev2");
        await serverTask;
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task PowerSasThumbnail_ReturnResults()
    {
        var (cc, server, cts, run) = await StartAsync();
        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 3; i++)
            {
                var env = (await server.ReceiveAsync(cts.Token))!;
                switch (env.Type)
                {
                    case MsgType.PowerCommand:
                        var p = env.Unpack(PowerCommand.Parser);
                        await server.SendAsync(MsgType.CommandResult, new CommandResult { RequestId = p.RequestId, Ok = p.Action == PowerAction.Reboot }, cts.Token);
                        break;
                    case MsgType.SasRequest:
                        await server.SendAsync(MsgType.CommandResult, new CommandResult { RequestId = env.Unpack(SasRequest.Parser).RequestId, Ok = true }, cts.Token);
                        break;
                    case MsgType.ThumbnailRequest:
                        var t = env.Unpack(ThumbnailRequest.Parser);
                        var res = new ThumbnailResult { RequestId = t.RequestId, DeviceId = t.DeviceId };
                        res.Thumbnails.Add(new MonitorThumbnail { Index = 0, Width = t.MaxWidth });
                        await server.SendAsync(MsgType.ThumbnailResult, res, cts.Token);
                        break;
                }
            }
        });

        (await cc.PowerAsync("d", PowerAction.Reboot, cts.Token)).Ok.Should().BeTrue();
        (await cc.SasAsync("d", cts.Token)).Ok.Should().BeTrue();
        (await cc.ThumbnailsAsync("d", 123, cts.Token)).Thumbnails.Single().Width.Should().Be(123);
        await serverTask;
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task ErrorEnvelope_BecomesControlException()
    {
        var (cc, server, cts, run) = await StartAsync();
        _ = Task.Run(async () =>
        {
            var env = (await server.ReceiveAsync(cts.Token))!;
            await server.SendAsync(MsgType.Error, new Error { Code = "forbidden", RequestId = env.Unpack(SasRequest.Parser).RequestId }, cts.Token);
        });
        var ex = await Assert.ThrowsAsync<ControlException>(() => cc.SasAsync("d", cts.Token));
        ex.Code.Should().Be("forbidden");
        ex.Message.Should().Contain("권한");
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task Request_TimesOut()
    {
        var (cc, server, cts, run) = await StartAsync(timeout: TimeSpan.FromMilliseconds(50));
        var ex = await Assert.ThrowsAsync<ControlException>(() => cc.SasAsync("d", cts.Token));
        ex.Code.Should().Be("timeout");
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task Request_WhileDisconnected_Throws()
    {
        var cc = new ControlConnection(_ => throw new IOException(), _ => TimeSpan.FromMinutes(1));
        var ex = await Assert.ThrowsAsync<ControlException>(() => cc.SasAsync("d"));
        ex.Code.Should().Be("disconnected");
    }

    [Fact]
    public async Task Disconnect_FailsPending_AndReconnects()
    {
        var pairs = new Queue<(MemoryTransport a, MemoryTransport b)>(new[] { MemoryTransport.CreatePair(), MemoryTransport.CreatePair() });
        var servers = new List<EnvelopeConnection>();
        int connects = 0;
        var cc = new ControlConnection(_ =>
        {
            connects++;
            if (connects == 1) throw new IOException("first attempt fails");
            var p = pairs.Dequeue();
            servers.Add(new EnvelopeConnection(p.b, Channel.Control));
            return Task.FromResult<IMessageTransport>(p.a);
        }, _ => TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(5));
        var states = new List<bool>();
        cc.ConnectionChanged += states.Add;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = cc.RunAsync(cts.Token);

        while (servers.Count < 1) await Task.Delay(10);
        var pending = cc.SasAsync("d", cts.Token);
        await servers[0].ReceiveAsync(cts.Token);
        await servers[0].CloseAsync(cts.Token);               // server drops the connection
        var ex = await Assert.ThrowsAsync<ControlException>(() => pending);
        ex.Code.Should().Be("disconnected");

        while (servers.Count < 2) await Task.Delay(10);       // reconnected
        states.Should().Contain(true).And.Contain(false);
        cts.Cancel(); await run;
    }

    [Fact]
    public async Task Handshake401_RaisesUnauthorizedAndStops()
    {
        var cc = new ControlConnection(_ => throw new WsHandshakeException(401, "no"), _ => TimeSpan.FromMilliseconds(5));
        bool unauthorized = false;
        cc.Unauthorized += () => unauthorized = true;
        await cc.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        unauthorized.Should().BeTrue();
    }
}
