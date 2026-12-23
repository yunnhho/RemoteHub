using System.Text;
using FluentAssertions;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Protocol.Tests;

/// <summary>Frame-level behaviour against a hand-written server (ws://, no TLS).</summary>
public class WsClientRawTests
{
    private const int OpCont = 0, OpText = 1, OpBinary = 2, OpClose = 8, OpPing = 9, OpPong = 10;
    private static readonly Dictionary<string, string> NoHeaders = new();

    [Fact]
    public async Task Ping_IsAnsweredWithPong_EvenInsideAFragmentedMessage()
    {
        (int, byte[]) pong = default;
        using var server = new RawWsServer(async s =>
        {
            await RawWsServer.WriteFrameAsync(s, OpBinary, [1, 2], fin: false);
            await RawWsServer.WriteFrameAsync(s, OpPing, Encoding.ASCII.GetBytes("hb"));
            await RawWsServer.WriteFrameAsync(s, OpPong, [7]); // unsolicited pong: ignored
            await RawWsServer.WriteFrameAsync(s, OpCont, [3], fin: true);
            pong = await RawWsServer.ReadFrameAsync(s);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        (await ws.ReceiveAsync(default)).Should().Equal(1, 2, 3);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        pong.Item1.Should().Be(OpPong);
        Encoding.ASCII.GetString(pong.Item2!).Should().Be("hb");
    }

    [Fact]
    public async Task MaskedServerFrames_AndTextFrames_AreDecodedAsBinary()
    {
        using var server = new RawWsServer(async s =>
        {
            await RawWsServer.WriteFrameAsync(s, OpBinary, [10, 20, 30, 40, 50], mask: true);
            await RawWsServer.WriteFrameAsync(s, OpText, Encoding.UTF8.GetBytes("hi"));
            await Task.Delay(500);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        (await ws.ReceiveAsync(default)).Should().Equal(10, 20, 30, 40, 50);
        Encoding.UTF8.GetString((await ws.ReceiveAsync(default))!).Should().Be("hi");
    }

    [Fact]
    public async Task CancellingASendInProgress_DoesNotCutTheFrame()
    {
        var big = new byte[30 * 1024 * 1024];
        var startReading = new TaskCompletionSource();
        (int, byte[]?) second = default, third = default;
        using var server = new RawWsServer(async s =>
        {
            await startReading.Task;
            await RawWsServer.ReadFrameAsync(s);
            second = await RawWsServer.ReadFrameAsync(s);
            third = await RawWsServer.ReadFrameAsync(s);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        using var cts = new CancellationTokenSource();

        var filler = ws.SendAsync(big, default); // Windows may buffer one send of any size; the next one blocks until the server reads
        await Task.Delay(200);
        var sending = ws.SendAsync(big, cts.Token);
        await Task.Delay(200);
        filler.IsCompletedSuccessfully.Should().BeTrue("the cancelled send must be the one writing");
        sending.IsCompleted.Should().BeFalse("the cancel must hit a send in progress");
        cts.Cancel();
        startReading.SetResult();
        try { await sending; } catch (OperationCanceledException) { }
        await ws.SendAsync([1, 2, 3], default);

        await server.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        second.Item2!.Length.Should().Be(big.Length);
        third.Item2.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task CloseFrame_IsEchoed_AndReceiveReturnsNull()
    {
        (int, byte[]) reply = default;
        using var server = new RawWsServer(async s =>
        {
            await RawWsServer.WriteFrameAsync(s, OpClose, [0x03, 0xE8]);
            reply = await RawWsServer.ReadFrameAsync(s);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        (await ws.ReceiveAsync(default)).Should().BeNull();
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        reply.Item1.Should().Be(OpClose);
    }

    [Theory]
    [InlineData(new byte[0], "")]
    [InlineData(new byte[] { 0x03 }, "")]
    [InlineData(new byte[] { 0x03, 0xE8 }, "")]
    [InlineData(new byte[] { 0x03, 0xE8, (byte)'t', (byte)'a', (byte)'k', (byte)'e', (byte)'n' }, "taken")]
    public async Task CloseFrame_ReasonIsKept(byte[] body, string expected)
    {
        using var server = new RawWsServer(async s =>
        {
            await RawWsServer.WriteFrameAsync(s, OpClose, body);
            await RawWsServer.ReadFrameAsync(s);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        ws.CloseReason.Should().BeNull();
        (await ws.ReceiveAsync(default)).Should().BeNull();
        ws.CloseReason.Should().Be(expected);
    }

    [Fact]
    public async Task ConnectionDroppedMidFrame_ReturnsNull()
    {
        using var server = new RawWsServer(async s =>
        {
            await s.WriteAsync(new byte[] { 0x82, 126, 0x10 }); // header promises more than is sent
            s.Close();
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        (await ws.ReceiveAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task UnknownOpcode_Throws()
    {
        using var server = new RawWsServer(s => RawWsServer.WriteFrameAsync(s, 0x3, [1]));
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        await ws.Invoking(w => w.ReceiveAsync(default)).Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task MessageOverLimit_Throws_IncludingAcrossFragments()
    {
        using var server = new RawWsServer(async s =>
        {
            await RawWsServer.WriteFrameAsync(s, OpBinary, new byte[60], fin: false);
            await RawWsServer.WriteFrameAsync(s, OpCont, new byte[60], fin: true);
        });
        using var ws = await WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default, maxMessageSize: 100);
        await ws.Invoking(w => w.ReceiveAsync(default)).Should().ThrowAsync<IOException>().WithMessage("*limit*");
    }

    [Fact]
    public async Task WrongAcceptKey_ThrowsHandshakeException()
    {
        using var server = new RawWsServer(_ => Task.CompletedTask,
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: bogus\r\n\r\n");
        var act = () => WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        (await act.Should().ThrowAsync<WsHandshakeException>()).Which.StatusCode.Should().Be(101);
    }

    [Theory]
    [InlineData("garbage\r\n\r\n")]
    [InlineData("HTTP/1.1 abc OK\r\n\r\n")]
    public async Task MalformedStatusLine_ThrowsIOException(string response)
    {
        using var server = new RawWsServer(_ => Task.CompletedTask, response);
        var act = () => WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task EofDuringHandshake_ThrowsIOException()
    {
        using var server = new RawWsServer(_ => Task.CompletedTask, "HTTP/1.1 101 Swi");
        var act = () => WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task OversizedResponseHead_ThrowsIOException()
    {
        using var server = new RawWsServer(_ => Task.CompletedTask, "HTTP/1.1 101 OK\r\nX: " + new string('a', 20_000) + "\r\n\r\n");
        var act = () => WsClient.ConnectAsync(server.Uri, NoHeaders, null!, default);
        await act.Should().ThrowAsync<IOException>().WithMessage("*too large*");
    }

    [Theory]
    [InlineData("Bad\r\nHeader", "v")]
    [InlineData("X-Ok", "v\r\nInjected: 1")]
    [InlineData("Colon:Name", "v")]
    public async Task HeaderInjection_IsRejected(string name, string value)
    {
        using var server = new RawWsServer(_ => Task.CompletedTask);
        var act = () => WsClient.ConnectAsync(server.Uri, new Dictionary<string, string> { [name] = value }, null!, default);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RequestLine_UsesPathAndQuery_AndHostHeader()
    {
        string? head = null;
        var recorder = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        recorder.Start();
        var port = ((System.Net.IPEndPoint)recorder.LocalEndpoint).Port;
        var capture = Task.Run(async () =>
        {
            using var c = await recorder.AcceptTcpClientAsync();
            head = await RawWsServer.ReadHeadAsync(c.GetStream());
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\n\r\n"));
        });
        var act = () => WsClient.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/relay?session_id=a%20b"), new Dictionary<string, string> { ["Authorization"] = "Session t" }, null!, default);
        (await act.Should().ThrowAsync<WsHandshakeException>()).Which.StatusCode.Should().Be(401);
        await capture;
        recorder.Stop();
        head.Should().StartWith("GET /ws/relay?session_id=a%20b HTTP/1.1\r\n");
        head.Should().Contain($"Host: 127.0.0.1:{port}\r\n").And.Contain("Authorization: Session t\r\n").And.Contain("Sec-WebSocket-Version: 13\r\n");
    }
}
