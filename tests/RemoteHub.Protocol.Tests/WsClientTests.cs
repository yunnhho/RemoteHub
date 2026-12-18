using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Protocol.Tests;

public class CertPinningTests
{
    [Fact]
    public void Fingerprint_IsUppercaseSha256OfDer()
    {
        using var cert = KestrelServer.CreateCertificate();
        CertPinning.Fingerprint(cert).Should().Be(Convert.ToHexString(SHA256.HashData(cert.RawData)));
    }

    [Fact]
    public void Matches_IgnoresCaseColonsAndWhitespace()
    {
        using var cert = KestrelServer.CreateCertificate();
        var hex = CertPinning.Fingerprint(cert);
        var colons = string.Join(":", Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2))).ToLowerInvariant();
        CertPinning.Matches(cert, " " + colons + " ").Should().BeTrue();
        CertPinning.Matches(cert, new string('0', 64)).Should().BeFalse();
        CertPinning.Matches(cert, "").Should().BeFalse();
        CertPinning.Matches(null!, hex).Should().BeFalse();
    }

    [Fact]
    public void Validate_PinOverridesChainErrors_NoPinRequiresCleanChain()
    {
        using var cert = KestrelServer.CreateCertificate();
        var pin = CertPinning.Fingerprint(cert);
        CertPinning.Validate(cert, SslPolicyErrors.RemoteCertificateChainErrors, pin).Should().BeTrue();
        CertPinning.Validate(cert, SslPolicyErrors.None, new string('A', 64)).Should().BeFalse();
        CertPinning.Validate(cert, SslPolicyErrors.None, null!).Should().BeTrue();
        CertPinning.Validate(cert, SslPolicyErrors.RemoteCertificateChainErrors, "").Should().BeFalse();
    }
}

public class WsClientKestrelTests : IAsyncLifetime
{
    private KestrelServer _server = null!;
    private static readonly Dictionary<string, string> Auth = new() { ["Authorization"] = "Device good" };

    public async Task InitializeAsync() => _server = await KestrelServer.StartAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Task<WsClient> ConnectAsync(string path = "/echo", string? pin = null) =>
        WsClient.ConnectAsync(_server.Uri(path), Auth, pin ?? _server.Pin, CancellationToken.None);

    [Fact]
    public async Task PinnedSelfSignedCert_IsAccepted_AndHeadersAreSent()
    {
        using var ws = await ConnectAsync();
        await ws.SendAsync([1, 2, 3], default);
        (await ws.ReceiveAsync(default)).Should().Equal(1, 2, 3);
        _server.LastAuthorization.Should().Be("Device good");
    }

    [Fact]
    public async Task WrongPin_IsRejected()
    {
        var act = () => ConnectAsync(pin: new string('0', 64));
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task NoPin_UntrustedSelfSignedCert_IsRejected()
    {
        var act = () => WsClient.ConnectAsync(_server.Uri("/echo"), Auth, null!, CancellationToken.None);
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task Unauthorized_ThrowsHandshakeExceptionWith401()
    {
        var act = () => WsClient.ConnectAsync(_server.Uri("/echo"), new Dictionary<string, string> { ["Authorization"] = "Device bad" }, _server.Pin, CancellationToken.None);
        (await act.Should().ThrowAsync<WsHandshakeException>()).Which.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task NonWebSocketEndpoint_ThrowsHandshakeException()
    {
        var act = () => ConnectAsync("/nothing-here");
        (await act.Should().ThrowAsync<WsHandshakeException>()).Which.StatusCode.Should().Be(404);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(125)]
    [InlineData(126)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(3 * 1024 * 1024)]
    public async Task Messages_RoundTrip_AcrossLengthEncodings(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        using var ws = await ConnectAsync();
        await ws.SendAsync(data, default);
        (await ws.ReceiveAsync(default)).Should().Equal(data);
    }

    [Fact]
    public async Task ConcurrentSenders_DoNotInterleaveFrames()
    {
        using var ws = await ConnectAsync();
        var payloads = Enumerable.Range(0, 20).Select(i => Enumerable.Repeat((byte)i, 70_000).ToArray()).ToArray();
        // Receive while sending: the server echoes, so with nobody reading, full buffers block both sides for good.
        var sending = Task.WhenAll(payloads.Select(p => Task.Run(() => ws.SendAsync(p, default))));
        var received = new List<byte[]>();
        for (int i = 0; i < payloads.Length; i++) received.Add((await ws.ReceiveAsync(default))!);
        await sending;
        received.Select(r => (int)r.Distinct().Single()).Order().Should().Equal(Enumerable.Range(0, 20));
        received.Should().OnlyContain(r => r.Length == 70_000);
    }

    [Fact]
    public async Task FragmentedServerMessage_IsReassembled_ThenCloseReturnsNull()
    {
        using var ws = await ConnectAsync("/fragments");
        Encoding.ASCII.GetString((await ws.ReceiveAsync(default))!).Should().Be("abcdefghi");
        (await ws.ReceiveAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task ServerInitiatedClose_ReturnsNull()
    {
        using var ws = await ConnectAsync();
        await ws.SendAsync(Encoding.ASCII.GetBytes("close-me"), default);
        (await ws.ReceiveAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task ClientClose_IsSeenByServer()
    {
        using var ws = await ConnectAsync();
        await ws.CloseAsync(default);
        await ws.CloseAsync(default); // second close is a no-op
        await _server.ClientClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await ws.ReceiveAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task EnvelopeConnection_StampsChannelSessionAndSeq()
    {
        using var conn = new EnvelopeConnection(await ConnectAsync(), Channel.File, "sess");
        conn.Transport.Should().NotBeNull();
        await conn.SendAsync(MsgType.FileOp, new FileOp { RequestId = "a", Kind = FileOpKind.Mkdir }, default);
        await conn.SendAsync(MsgType.FileOp, new FileOp { RequestId = "b" }, default);
        var first = (await conn.ReceiveAsync(default))!;
        var second = (await conn.ReceiveAsync(default))!;
        first.Version.Should().Be(ProtocolInfo.Version);
        first.Channel.Should().Be(Channel.File);
        first.SessionId.Should().Be("sess");
        first.Type.Should().Be(MsgType.FileOp);
        first.Seq.Should().Be(1);
        second.Seq.Should().Be(2);
        first.Unpack(FileOp.Parser).Kind.Should().Be(FileOpKind.Mkdir);
        await conn.CloseAsync(default);
        (await conn.ReceiveAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task Proxy_ConnectTunnel_Works()
    {
        using var proxy = new ConnectProxy(_server.Port);
        using var ws = await WsClient.ConnectAsync(_server.Uri("/echo"), Auth, _server.Pin, CancellationToken.None, new Uri($"http://127.0.0.1:{proxy.Port}"));
        await ws.SendAsync([9], default);
        (await ws.ReceiveAsync(default)).Should().Equal(9);
        proxy.ConnectLine.Should().Be($"CONNECT localhost:{_server.Port} HTTP/1.1");
    }

    [Fact]
    public async Task Proxy_Refusal_ThrowsHandshakeExceptionWithProxyStatus()
    {
        using var proxy = new ConnectProxy(_server.Port, refuseWith: 407);
        var act = () => WsClient.ConnectAsync(_server.Uri("/echo"), Auth, _server.Pin, CancellationToken.None, new Uri($"http://127.0.0.1:{proxy.Port}"));
        (await act.Should().ThrowAsync<WsHandshakeException>()).Which.StatusCode.Should().Be(407);
    }

    [Fact]
    public async Task Cancellation_DuringConnect_ThrowsOperationCanceled()
    {
        // a listener that accepts TCP but never answers TLS
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            using var cts = new CancellationTokenSource(300);
            var uri = new Uri($"wss://localhost:{((IPEndPoint)silent.LocalEndpoint).Port}/x");
            var act = () => WsClient.ConnectAsync(uri, Auth, _server.Pin, cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally { silent.Stop(); }
    }
}

/// <summary>Minimal HTTP CONNECT proxy to localhost:target.</summary>
public sealed class ConnectProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string? ConnectLine { get; private set; }

    public ConnectProxy(int targetPort, int refuseWith = 0)
    {
        _listener.Start();
        _ = Task.Run(async () =>
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var cs = client.GetStream();
            var head = await RawWsServer.ReadHeadAsync(cs);
            ConnectLine = head.Split("\r\n")[0];
            if (refuseWith != 0)
            {
                await cs.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {refuseWith} Proxy Authentication Required\r\n\r\n"));
                return;
            }
            using var upstream = new TcpClient();
            await upstream.ConnectAsync(IPAddress.Loopback, targetPort);
            await cs.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"));
            var us = upstream.GetStream();
            await Task.WhenAny(cs.CopyToAsync(us), us.CopyToAsync(cs));
        });
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>The server aborts sockets that do not answer its pings (KeepAliveTimeout); WsClient must answer while reading.</summary>
public class WsClientKeepAliveTests : IAsyncLifetime
{
    private KestrelServer _server = null!;
    private static readonly Dictionary<string, string> Auth = new() { ["Authorization"] = "Device good" };

    public async Task InitializeAsync() => _server = await KestrelServer.StartAsync(new Microsoft.AspNetCore.Builder.WebSocketOptions
    {
        KeepAliveInterval = TimeSpan.FromMilliseconds(300), KeepAliveTimeout = TimeSpan.FromMilliseconds(500),
    });

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task ReadingClient_AnswersPings_AndStaysConnected()
    {
        using var ws = await WsClient.ConnectAsync(_server.Uri("/echo"), Auth, _server.Pin, CancellationToken.None);
        using (var idle = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            var act = () => ws.ReceiveAsync(idle.Token); // nothing to receive: only pings arrive and get answered
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        await ws.SendAsync([7], default);
        (await ws.ReceiveAsync(default)).Should().Equal(7);
    }

    [Fact]
    public async Task ClientThatNeverReads_IsDropped()
    {
        using var ws = await WsClient.ConnectAsync(_server.Uri("/echo"), Auth, _server.Pin, CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(3)); // pings go unanswered
        bool dropped;
        try
        {
            await ws.SendAsync([7], default);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            dropped = await ws.ReceiveAsync(cts.Token) is null; // an echo would mean the socket survived
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            dropped = true; // connection reset by the server
        }
        dropped.Should().BeTrue("the server aborted the socket that did not answer its pings");
    }
}
