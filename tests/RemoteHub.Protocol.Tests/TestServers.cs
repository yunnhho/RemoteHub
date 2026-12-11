using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RemoteHub.Protocol.Tests;

/// <summary>Real Kestrel HTTPS server with WebSocket endpoints and an in-test self-signed certificate.</summary>
public sealed class KestrelServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public X509Certificate2 Certificate { get; }
    public string Pin { get; }
    public int Port { get; }
    public TaskCompletionSource ClientClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? LastAuthorization { get; private set; }

    private KestrelServer(WebApplication app, X509Certificate2 cert, int port)
    {
        _app = app;
        Certificate = cert;
        Pin = Convert.ToHexString(SHA256.HashData(cert.RawData));
        Port = port;
    }

    public Uri Uri(string path) => new($"wss://localhost:{Port}{path}");

    public static async Task<KestrelServer> StartAsync(WebSocketOptions? webSockets = null)
    {
        var cert = CreateCertificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.IPv6Any, 0, o => o.UseHttps(cert))); // dual-stack: "localhost" resolves to ::1 first
        var app = builder.Build();
        app.UseWebSockets(webSockets ?? new WebSocketOptions());
        KestrelServer? self = null;
        app.Map("/echo", async ctx =>
        {
            self!.LastAuthorization = ctx.Request.Headers.Authorization;
            if (ctx.Request.Headers.Authorization == "Device bad") { ctx.Response.StatusCode = 401; return; }
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await EchoAsync(ws, self);
        });
        app.Map("/fragments", async ctx =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            // one logical message in three frames
            await ws.SendAsync(Encoding.ASCII.GetBytes("abc"), WebSocketMessageType.Binary, false, default);
            await ws.SendAsync(Encoding.ASCII.GetBytes("def"), WebSocketMessageType.Binary, false, default);
            await ws.SendAsync(Encoding.ASCII.GetBytes("ghi"), WebSocketMessageType.Binary, true, default);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new KestrelServer(app, cert, new Uri(address).Port);
        return self;
    }

    private static async Task EchoAsync(WebSocket ws, KestrelServer self)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, default);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    self.ClientClosed.TrySetResult();
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
                    return;
                }
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            var data = message.ToArray();
            if (Encoding.ASCII.GetString(data) == "close-me")
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "server closing", default);
                return;
            }
            await ws.SendAsync(data, WebSocketMessageType.Binary, true, default);
        }
    }

    public static X509Certificate2 CreateCertificate(string cn = "localhost")
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(cn);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Certificate.Dispose();
    }
}

/// <summary>Plain-TCP WebSocket server speaking raw frames, for cases Kestrel cannot produce (pings, odd opcodes, bad handshakes).</summary>
public sealed class RawWsServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public Task Completion { get; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Uri Uri => new($"ws://127.0.0.1:{Port}/raw");

    /// <param name="script">runs after the handshake (or instead of it when <paramref name="handshakeResponse"/> is given)</param>
    public RawWsServer(Func<NetworkStream, Task> script, string? handshakeResponse = null)
    {
        _listener.Start();
        Completion = Task.Run(async () =>
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var head = await ReadHeadAsync(stream);
            var response = handshakeResponse ?? "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + AcceptFor(head) + "\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            await script(stream);
        });
    }

    public static string AcceptFor(string head)
    {
        var key = head.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
        return Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
    }

    public static async Task<string> ReadHeadAsync(Stream stream)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n"))
        {
            if (await stream.ReadAsync(one) == 0) throw new IOException("eof");
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    /// <summary>Unmasked server frame (optionally masked to test the client's unmasking).</summary>
    public static async Task WriteFrameAsync(Stream s, int opcode, byte[] payload, bool fin = true, bool mask = false)
    {
        var header = new List<byte> { (byte)((fin ? 0x80 : 0) | opcode) };
        byte maskBit = (byte)(mask ? 0x80 : 0);
        if (payload.Length < 126) header.Add((byte)(maskBit | payload.Length));
        else if (payload.Length <= ushort.MaxValue) { header.Add((byte)(maskBit | 126)); header.Add((byte)(payload.Length >> 8)); header.Add((byte)payload.Length); }
        else { header.Add((byte)(maskBit | 127)); for (int i = 7; i >= 0; i--) header.Add((byte)((long)payload.Length >> (8 * i))); }
        var body = payload;
        if (mask)
        {
            var key = new byte[] { 1, 2, 3, 4 };
            header.AddRange(key);
            body = payload.Select((b, i) => (byte)(b ^ key[i & 3])).ToArray();
        }
        await s.WriteAsync(header.ToArray());
        await s.WriteAsync(body);
    }

    /// <summary>Reads one client frame; asserts it is masked and returns (opcode, unmasked payload).</summary>
    public static async Task<(int Opcode, byte[] Payload)> ReadFrameAsync(Stream s)
    {
        var h = await ReadExactAsync(s, 2);
        int opcode = h[0] & 0x0F;
        if ((h[1] & 0x80) == 0) throw new InvalidOperationException("client frame not masked");
        long len = h[1] & 0x7F;
        if (len == 126) { var e = await ReadExactAsync(s, 2); len = (e[0] << 8) | e[1]; }
        else if (len == 127) { var e = await ReadExactAsync(s, 8); len = 0; foreach (var b in e) len = (len << 8) | b; }
        var key = await ReadExactAsync(s, 4);
        var payload = await ReadExactAsync(s, (int)len);
        for (int i = 0; i < payload.Length; i++) payload[i] ^= key[i & 3];
        return (opcode, payload);
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int count)
    {
        var buf = new byte[count];
        await s.ReadExactlyAsync(buf);
        return buf;
    }

    public void Dispose() => _listener.Stop();
}
