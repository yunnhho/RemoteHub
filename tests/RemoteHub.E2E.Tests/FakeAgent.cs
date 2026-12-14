using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using ProtoChannel = RemoteHub.Protocol.Channel;

namespace RemoteHub.E2E.Tests;

/// <summary>
/// Speaks exactly what Agent.Service / Agent.Helper put on the wire: same HTTP paths, headers, JSON field names,
/// content types, envelope channels and message order (see ServerApi.cs, AgentHost.cs, ControlSession.cs,
/// FileSessionHandler.cs, Helper RelaySession.cs / Thumbnails.cs / HelperOptions.cs).
/// </summary>
public sealed class FakeAgent : IAsyncDisposable
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly string _serverUrl; // agent.json serverUrl, TrimEnd('/')
    private readonly string _pin;
    private EnvelopeConnection? _control;
    private Task? _pump;
    private readonly CancellationTokenSource _cts = new();

    public string DeviceId { get; private set; } = "";
    public string DeviceToken { get; private set; } = "";
    public Channel<Envelope> Inbox { get; } = System.Threading.Channels.Channel.CreateUnbounded<Envelope>();
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeAgent(string serverUrl, string pin)
    {
        _serverUrl = serverUrl.TrimEnd('/');
        _pin = pin;
    }

    /// <summary>An agent that enrolled earlier (tools/DevSim keeps identities between runs).</summary>
    public FakeAgent(string serverUrl, string pin, string deviceId, string deviceToken) : this(serverUrl, pin)
    {
        DeviceId = deviceId;
        DeviceToken = deviceToken;
    }

    /// <summary>ServerApi.CreateClient: BaseAddress = serverUrl + "/", pin callback.</summary>
    private HttpClient Http() => new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (m, cert, chain, errors) => CertPinning.Validate(cert, errors, _pin),
    }) { BaseAddress = new Uri(_serverUrl + "/"), Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>AgentSettings.WsUri: serverUrl + path, scheme https→wss.</summary>
    private Uri WsUri(string pathAndQuery)
    {
        var b = new UriBuilder(_serverUrl + pathAndQuery);
        b.Scheme = b.Scheme == "http" ? "ws" : "wss";
        return b.Uri;
    }

    /// <summary>ServerApi.EnrollAsync: POST api/agent/enroll, JavaScriptSerializer-style dictionary body, reads deviceId/deviceToken.</summary>
    public async Task EnrollAsync(string code, string machineName, string os)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { { "code", code }, { "machineName", machineName }, { "os", os } });
        using var http = Http();
        using var resp = await http.PostAsync("api/agent/enroll", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException("enroll failed: HTTP " + (int)resp.StatusCode + " " + text);
        using var doc = JsonDocument.Parse(text);
        DeviceId = doc.RootElement.TryGetProperty("deviceId", out var id) ? id.ToString() : "";
        DeviceToken = doc.RootElement.TryGetProperty("deviceToken", out var t) ? t.ToString() : "";
        if (DeviceId.Length == 0 || DeviceToken.Length == 0) throw new HttpRequestException("enroll response missing deviceId/deviceToken: " + text);
    }

    /// <summary>AgentHost.RunOnceAsync: /ws/agent with "Device token", Control channel.</summary>
    public async Task ConnectAsync()
    {
        var headers = new Dictionary<string, string> { { "Authorization", "Device " + DeviceToken } };
        var transport = await WsClient.ConnectAsync(WsUri("/ws/agent"), headers, _pin, _cts.Token);
        _control = new EnvelopeConnection(transport, ProtoChannel.Control);
        _pump = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                var env = await _control!.ReceiveAsync(_cts.Token);
                if (env == null) break;
                Inbox.Writer.TryWrite(env);
            }
        }
        catch (Exception) { /* closed / aborted */ }
        Closed.TrySetResult();
    }

    public Task SendControlAsync(MsgType type, IMessage msg) => _control!.SendAsync(type, msg, _cts.Token);

    public static Heartbeat SampleHeartbeat(double cpu = 42.5) => new()
    {
        CpuPercent = cpu, MemTotalBytes = 16UL << 30, MemUsedBytes = 8UL << 30,
        Disks = { new DiskInfo { Name = "C:\\", TotalBytes = 500UL << 30, FreeBytes = 200UL << 30 } },
        LoggedInUser = "FACTORY\\operator",
        Monitors = { new MonitorInfo { Index = 0, Name = "\\\\.\\DISPLAY1", Width = 64, Height = 32, Primary = true } },
        IpAddresses = { "192.168.0.10" },
        Os = "Windows 10 Pro 22H2 (10.0.19045) x64",
        AgentVersion = "1.0.0",
        MachineName = "PC-E2E",
    };

    public Task HeartbeatAsync(Heartbeat? hb = null) => SendControlAsync(MsgType.Heartbeat, hb ?? SampleHeartbeat());

    /// <summary>Next control message of <paramref name="type"/>; other types are skipped.</summary>
    public async Task<T> ExpectAsync<T>(MsgType type, MessageParser<T> parser) where T : IMessage<T>
    {
        using var cts = new CancellationTokenSource(Wait);
        while (true)
        {
            var env = await Inbox.Reader.ReadAsync(cts.Token);
            if (env.Type == type) return env.Unpack(parser);
        }
    }

    /// <summary>Helper --relay: /ws/relay?session_id= with "Session token", Stream channel (HelperOptions.BuildRelayUri).</summary>
    public async Task<EnvelopeConnection> ConnectRelayAsync(SessionStart start, ProtoChannel channel)
    {
        Uri uri;
        if (channel == ProtoChannel.Stream)
        {
            var server = new Uri(_serverUrl);
            var b = new UriBuilder(server) { Scheme = server.Scheme == Uri.UriSchemeHttp ? "ws" : "wss" };
            b.Path = b.Path.TrimEnd('/') + "/ws/relay";
            b.Query = "session_id=" + Uri.EscapeDataString(start.SessionId);
            uri = b.Uri;
        }
        else uri = WsUri("/ws/relay?session_id=" + Uri.EscapeDataString(start.SessionId)); // AgentRuntime.RunFileSessionAsync
        var headers = new Dictionary<string, string> { { "Authorization", "Session " + start.AgentToken } };
        var transport = await WsClient.ConnectAsync(uri, headers, _pin, CancellationToken.None);
        return new EnvelopeConnection(transport, channel, start.SessionId);
    }

    /// <summary>Thumbnails.RunAsync: POST new Uri(server, "api/agent/thumbnails"), Session auth, application/x-protobuf.</summary>
    public async Task<int> PostThumbnailsAsync(ThumbnailRequest req, byte[] jpeg, int width = 64, int height = 32)
    {
        var result = new ThumbnailResult { RequestId = req.RequestId };
        result.Thumbnails.Add(new MonitorThumbnail { Index = 0, Width = width, Height = height, Jpeg = ByteString.CopyFrom(jpeg) });
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (m, cert, chain, errors) => CertPinning.Validate(cert, errors, _pin),
        }) { Timeout = TimeSpan.FromSeconds(15) };
        using var body = new ByteArrayContent(result.ToByteArray());
        body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Session", req.UploadToken);
        using var resp = await http.PostAsync(new Uri(new Uri(_serverUrl), "api/agent/thumbnails"), body);
        return (int)resp.StatusCode;
    }

    /// <summary>ServerApi.DownloadAsync: GET relative path (TrimStart '/'), "Device token".</summary>
    public async Task<byte[]> DownloadAsync(string relativePath)
    {
        using var http = Http();
        using var req = new HttpRequestMessage(HttpMethod.Get, relativePath.TrimStart('/'));
        req.Headers.Authorization = new AuthenticationHeaderValue("Device", DeviceToken);
        using var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }

    /// <summary>WsClient handshake status for /ws/agent with the current token (101 = accepted).</summary>
    public async Task<int> TryReconnectAsync()
    {
        try
        {
            var headers = new Dictionary<string, string> { { "Authorization", "Device " + DeviceToken } };
            using var t = await WsClient.ConnectAsync(WsUri("/ws/agent"), headers, _pin, CancellationToken.None);
            return 101;
        }
        catch (WsHandshakeException ex) { return ex.StatusCode; }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _control?.Dispose();
        if (_pump != null) await _pump;
        _cts.Dispose();
    }

    public static string Sha256Upper(byte[] data) => Convert.ToHexString(SHA256.HashData(data)); // BitConverter.ToString(..).Replace("-","")
}

/// <summary>Minimal agent FILE handler following FileSessionHandler semantics on the real disk.</summary>
public sealed class FakeFileHandler(EnvelopeConnection conn)
{
    private const string Part = ".rhpart";
    private readonly Dictionary<string, (string Path, ulong Size, string Sha)> _uploads = new();
    private readonly Dictionary<string, (string Path, ulong Size)> _downloads = new();
    public int ChunksAfterInfo { get; private set; }

    public async Task RunAsync()
    {
        try
        {
            while (await conn.ReceiveAsync(CancellationToken.None) is { } env) await HandleAsync(env);
        }
        catch (Exception) { /* relay closed */ }
    }

    private Task Send(MsgType t, IMessage m) => conn.SendAsync(t, m, CancellationToken.None);

    private async Task HandleAsync(Envelope env)
    {
        switch (env.Type)
        {
            case MsgType.FileUploadBegin:
            {
                var req = env.Unpack(FileUploadBegin.Parser);
                Directory.CreateDirectory(Path.GetDirectoryName(req.RemotePath)!);
                var part = req.RemotePath + Part;
                ulong have = File.Exists(part) ? (ulong)new FileInfo(part).Length : 0;
                _uploads[req.TransferId] = (req.RemotePath, req.Size, req.Sha256Hex);
                await Send(MsgType.FileUploadReady, new FileUploadReady { TransferId = req.TransferId, ResumeOffset = have });
                if (have == req.Size) await FinishAsync(req.TransferId);
                break;
            }
            case MsgType.FileChunk:
            {
                var c = env.Unpack(FileChunk.Parser);
                var up = _uploads[c.TransferId];
                ulong next;
                using (var fs = new FileStream(up.Path + Part, FileMode.OpenOrCreate, FileAccess.Write))
                {
                    fs.Seek(0, SeekOrigin.End);
                    c.Data.WriteTo(fs);
                    next = (ulong)fs.Length;
                }
                await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = c.TransferId, NextOffset = next });
                if (next == up.Size) await FinishAsync(c.TransferId);
                break;
            }
            case MsgType.FileDownloadBegin:
            {
                var req = env.Unpack(FileDownloadBegin.Parser);
                var bytes = await File.ReadAllBytesAsync(req.RemotePath);
                var info = new FileDownloadInfo
                {
                    TransferId = req.TransferId, RemotePath = req.RemotePath, Size = (ulong)bytes.Length, Sha256Hex = FakeAgent.Sha256Upper(bytes),
                };
                await Send(MsgType.FileDownloadInfo, info);
                _downloads[req.TransferId] = (req.RemotePath, info.Size);
                await SendChunkAsync(req.TransferId, req.Offset); // immediate first chunk
                break;
            }
            case MsgType.FileChunkAck:
            {
                var ack = env.Unpack(FileChunkAck.Parser);
                if (_downloads.ContainsKey(ack.TransferId)) await SendChunkAsync(ack.TransferId, ack.NextOffset);
                break;
            }
            case MsgType.FileComplete:
                _downloads.Remove(env.Unpack(FileComplete.Parser).TransferId);
                break;
            case MsgType.FileOp:
            {
                var op = env.Unpack(FileOp.Parser);
                if (op.Kind == FileOpKind.Mkdir) Directory.CreateDirectory(op.Path);
                await Send(MsgType.FileOpResult, new FileOpResult { RequestId = op.RequestId, Ok = true });
                break;
            }
            case MsgType.FileListRequest:
            {
                var req = env.Unpack(FileListRequest.Parser);
                var resp = new FileListResponse { RequestId = req.RequestId, Path = req.Path };
                foreach (var f in Directory.EnumerateFileSystemEntries(req.Path))
                    resp.Entries.Add(new FileEntry { Name = Path.GetFileName(f), FullPath = f, IsDirectory = Directory.Exists(f), Size = File.Exists(f) ? (ulong)new FileInfo(f).Length : 0 });
                await Send(MsgType.FileListResponse, resp);
                break;
            }
        }
    }

    private async Task SendChunkAsync(string id, ulong offset)
    {
        var dl = _downloads[id];
        if (offset >= dl.Size) return; // console verifies and sends FileComplete
        await using var fs = new FileStream(dl.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek((long)offset, SeekOrigin.Begin);
        var buf = new byte[(int)Math.Min((ulong)ProtocolInfo.FileChunkSize, dl.Size - offset)];
        await fs.ReadExactlyAsync(buf);
        ChunksAfterInfo++;
        await Send(MsgType.FileChunk, new FileChunk { TransferId = id, Offset = offset, Data = ByteString.CopyFrom(buf) });
    }

    private async Task FinishAsync(string id)
    {
        var up = _uploads[id];
        _uploads.Remove(id);
        var part = up.Path + Part;
        if (!File.Exists(part)) await using (File.Create(part)) { }
        var sha = FakeAgent.Sha256Upper(await File.ReadAllBytesAsync(part));
        var done = new FileComplete { TransferId = id, Sha256Hex = sha };
        if (string.Equals(sha, up.Sha, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(part, up.Path, true);
            done.Ok = true;
        }
        else
        {
            File.Delete(part);
            done.Error = new Error { Code = "hash_mismatch", Message = "SHA-256 불일치" };
        }
        await Send(MsgType.FileComplete, done);
    }
}
