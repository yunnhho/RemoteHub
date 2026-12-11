using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Services;

/// <summary>One /ws/relay stream session: decodes frames into <see cref="Buffer"/>, tracks stats, sends input (control mode only).</summary>
public sealed class ViewerSession : IDisposable
{
    public const string SupportedCodec = "jpeg-tiles";
    /// <summary>Largest accepted frame side; a hostile size must not allocate gigabytes or overflow.</summary>
    public const int MaxFrameSide = 16384;
    private readonly EnvelopeConnection _conn;
    private readonly ITileDecoder _decoder;
    private readonly Func<long> _nowMs;

    /// <summary>Switches when the server changes the session's mode (idle → view, control regained).</summary>
    public bool IsControl { get; private set; }
    public FrameBuffer Buffer { get; } = new();
    public StreamStats Stats { get; } = new();

    public event Action<PixelRect, bool>? FrameApplied;          // dirty rect, resized
    public event Action<MonitorList>? MonitorsReceived;
    public event Action<string>? ClipboardReceived;
    public event Action<string>? Closed;                          // Korean reason text
    public event Action<SessionModeChanged>? ModeChanged;

    public ViewerSession(EnvelopeConnection conn, bool isControl, ITileDecoder decoder, Func<long>? nowMs = null)
    {
        _conn = conn;
        IsControl = isControl;
        _decoder = decoder;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Receive loop; returns when the peer closes. Always raises <see cref="Closed"/> once.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        string reason = "원격 연결이 종료되었습니다.";
        try
        {
            while (true)
            {
                var env = await _conn.ReceiveAsync(ct);
                if (env == null) break;
                Handle(env);
            }
        }
        catch (OperationCanceledException) { reason = "연결을 닫았습니다."; }
        catch (Exception ex) when (ex is IOException or InvalidProtocolBufferException or ObjectDisposedException)
        {
            reason = "연결이 끊어졌습니다. (" + ex.Message + ")";
        }
        catch (Exception ex) { reason = "스트림 처리 중 오류가 발생했습니다. (" + ex.Message + ")"; }
        Closed?.Invoke(reason);
    }

    private void Handle(Envelope env)
    {
        switch (env.Type)
        {
            case MsgType.Frame: OnFrame(env); break;
            case MsgType.MonitorList: MonitorsReceived?.Invoke(env.Unpack(MonitorList.Parser)); break;
            case MsgType.Clipboard: ClipboardReceived?.Invoke(env.Unpack(RemoteHub.Protocol.Clipboard.Parser).Text); break;
            case MsgType.Pong: Stats.OnPong((long)env.Unpack(Ping.Parser).TimestampMs, _nowMs()); break;
            case MsgType.SessionMode: OnMode(env.Unpack(SessionModeChanged.Parser)); break;
        }
    }

    private void OnMode(SessionModeChanged m)
    {
        IsControl = m.Mode == SessionMode.Control;
        ModeChanged?.Invoke(m);
    }

    private void OnFrame(Envelope env)
    {
        var frame = env.Unpack(Frame.Parser);
        Stats.OnMessage(_nowMs(), env.Payload.Length, true, frame.Codec, frame.Width, frame.Height, frame.Quality);
        if (frame.Codec != SupportedCodec || frame.Width is <= 0 or > MaxFrameSide || frame.Height is <= 0 or > MaxFrameSide) return;

        bool resized = Buffer.Resize(frame.Width, frame.Height);
        PixelRect dirty = resized ? new PixelRect(0, 0, frame.Width, frame.Height) : default;
        var decoded = frame.Tiles.AsParallel().AsOrdered().Select(t => SafeDecode(t)).ToList();
        foreach (var tile in decoded)
            if (tile != null) dirty = dirty.Union(Buffer.Blit(tile));
        if (resized || !dirty.IsEmpty) FrameApplied?.Invoke(dirty, resized);
    }

    private DecodedTile? SafeDecode(Tile t)
    {
        try { return _decoder.Decode(t); }
        catch (Exception ex) when (ex is not OperationCanceledException) // WPF throws FileFormatException, COMException, ...
        {
            return null; // a corrupt tile must not kill the stream; the next key frame repairs it
        }
    }

    // ---- sending ----
    private async Task<bool> TrySend(MsgType type, IMessage msg, bool isInput, CancellationToken ct = default)
    {
        if (isInput && !IsControl) return false;
        try { await _conn.SendAsync(type, msg, ct); return true; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { return false; }
    }

    public Task<bool> SendMouseAsync(MouseEvent e) => TrySend(MsgType.MouseEvent, e, true);
    public Task<bool> SendKeyAsync(KeyEvent e) => TrySend(MsgType.KeyEvent, e, true);
    public Task<bool> SendClipboardAsync(string text) => TrySend(MsgType.Clipboard, new RemoteHub.Protocol.Clipboard { Text = text }, true);

    public async Task<bool> SendKeysAsync(IEnumerable<KeyEvent> keys)
    {
        foreach (var k in keys)
            if (!await SendKeyAsync(k)) return false;
        return true;
    }

    public Task<bool> SendSettingsAsync(int monitor, StreamQuality quality, bool requestKeyFrame) =>
        TrySend(MsgType.StreamSettings, new StreamSettings { Monitor = monitor, Quality = quality, RequestKeyFrame = requestKeyFrame }, false);

    /// <summary>"제어 다시 얻기" after the server switched an idle session to view; the answer comes as <see cref="ModeChanged"/>.</summary>
    public Task<bool> SendControlRequestAsync() => TrySend(MsgType.ControlRequest, new ControlRequest(), false);

    public Task<bool> SendPingAsync() =>
        TrySend(MsgType.Ping, new Ping { TimestampMs = (ulong)_nowMs() }, false);

    public async Task PingLoopAsync(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await SendPingAsync();
                await Task.Delay(interval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task CloseAsync() => _conn.CloseAsync(CancellationToken.None);
    public void Dispose() => _conn.Dispose();
}
