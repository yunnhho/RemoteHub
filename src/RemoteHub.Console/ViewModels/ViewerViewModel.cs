using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.ViewModels;

public sealed partial class ViewerViewModel : ObservableObject, IDisposable
{
    private readonly AppSession _session;
    private readonly DeviceRow _device;
    private readonly IDialogService _dialogs;
    private readonly IWindowService? _windows;
    private readonly ITileDecoder _decoder;
    private readonly Func<DateTimeOffset> _now;
    private readonly RebootWatcher _reboot = new();
    private readonly ClipboardSync _clipboard = new();
    private readonly MoveThrottle _throttle = new();
    private readonly CancellationTokenSource _lifetime = new();
    private ViewerSession? _viewer;
    private CancellationTokenSource? _connectionCts;
    private string? _sessionId;
    private int _monitor;
    private int _generation;                                  // bumps on every connect; stale connects back off
    private readonly HashSet<int> _heldKeys = new();
    private readonly HashSet<int> _heldButtons = new();
    private (int X, int Y) _lastPos;
    private bool _switching;
    private DeviceStatus? _lastStatus;
    private bool _disposed;

    public ObservableCollection<MonitorInfo> Monitors { get; } = new();

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title)), NotifyPropertyChangedFor(nameof(ModeButtonText)), NotifyPropertyChangedFor(nameof(BannerText))]
    private bool _isControl;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BannerText)), NotifyPropertyChangedFor(nameof(Title))] private bool _isConnected;
    /// <summary>The server switched this control session to view after 15 min without input: offer "제어 다시 얻기".</summary>
    [ObservableProperty] private bool _canRegainControl;
    [ObservableProperty] private bool _fitToWindow = true;
    [ObservableProperty] private int _qualityIndex;
    [ObservableProperty] private MonitorInfo? _selectedMonitor;

    public string Title => _device.Name + (!IsConnected ? " - 연결 안 됨" : IsControl ? " - 제어" : " - 보기");
    /// <summary>Full screen bar. While connected it must equal the Agent banner (HelperOptions.BannerFor), which it lies over.</summary>
    public string BannerText => IsConnected ? "원격 접속 중 – " + _session.Login + (IsControl ? " (제어)" : " (보기)") : _device.Name + " – 연결 안 됨";
    public bool CanSwitchToControl => _device.CanControl;
    public string ModeButtonText => IsControl ? "보기 모드로 전환" : "제어 모드로 전환";
    public FrameBuffer? Buffer => _viewer?.Buffer;
    public int RemoteWidth => _viewer?.Buffer.Width ?? 0;
    public int RemoteHeight => _viewer?.Buffer.Height ?? 0;

    /// <summary>Raised on the UI thread. Args: dirty rect, buffer resized.</summary>
    public event Action<PixelRect, bool>? FrameApplied;
    public event Action<string>? ApplyClipboardText;

    public ViewerViewModel(AppSession session, DeviceRow device, SessionMode mode, int monitor,
        IDialogService dialogs, ITileDecoder? decoder = null, Func<DateTimeOffset>? now = null, IWindowService? windows = null)
    {
        _session = session;
        _device = device;
        _dialogs = dialogs;
        _windows = windows;
        _decoder = decoder ?? new JpegTileDecoder();
        _now = now ?? (() => DateTimeOffset.Now);
        _monitor = monitor;
        _isControl = mode == SessionMode.Control;
        session.Control.DeviceStatusReceived += OnDeviceStatus;
        session.Control.SessionEnded += OnControlSessionEnded;
        _ = StatsLoopAsync();
    }

    public Task StartAsync() => ConnectAsync(IsControl ? SessionMode.Control : SessionMode.View, _monitor);

    /// <summary>False when no session was opened. One that ended right away counts as opened: its SessionEnd notice decides what follows.</summary>
    private async Task<bool> ConnectAsync(SessionMode mode, int monitor)
    {
        int gen = ++_generation;
        DisposeViewer();
        IsConnected = false;
        StatusText = "접속 요청 중…";
        _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _connectionCts.Token;
        try
        {
            var resp = await _session.Control.RequestSessionAsync(_device.Id, SessionKind.Stream, mode, monitor, ct);
            if (gen != _generation) return false;
            if (ShouldOfferTakeover(resp, mode)
                && _dialogs.Confirm(resp.Error.Message + "\n제어권을 강제로 가져오시겠습니까? 상대방의 세션은 종료됩니다.", "제어권 가져오기"))
            {
                resp = await _session.Control.RequestSessionAsync(_device.Id, SessionKind.Stream, mode, monitor, ct, takeover: true);
            }
            if (gen != _generation) return false; // also while the question was open
            if (!resp.Ok)
            {
                StatusText = mode == SessionMode.View && resp.Error?.Code == "busy" ? ErrorText.ViewLimitText : ErrorText.ToKorean(resp.Error);
                return false;
            }
            StatusText = "장비 응답 대기 중…";
            _sessionId = resp.SessionId; // before the relay: the agent may end the session while it is being opened
            var conn = await _session.OpenRelayAsync(resp.SessionId, Channel.Stream, ct);
            if (gen != _generation) { conn.Dispose(); return false; }
            if (_sessionId == null) { conn.Dispose(); return true; } // ended meanwhile, the reason is on the status line
            _monitor = monitor;
            IsControl = mode == SessionMode.Control;
            StartViewer(conn, ct);
            IsConnected = true;
            _reboot.OnConnected();
            StatusText = "연결됨";
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception) when (gen != _generation) { return false; }        // a newer connect owns the status line
        catch (ControlException ex) { StatusText = ex.Message; return false; }
        catch (WsHandshakeException ex) when (ex.StatusCode == 404) // the session is already over
        {
            if (_sessionId != null) StatusText = ErrorText.SessionEndReason("closed"); // until the notice brings the reason
            return true;
        }
        catch (Exception ex) when (ex is IOException or WsHandshakeException or System.Net.Sockets.SocketException
                                       or System.Security.Authentication.AuthenticationException)
        {
            StatusText = "중계 서버에 연결하지 못했습니다: " + ex.Message;
            return false;
        }
    }

    private bool ShouldOfferTakeover(SessionResponse resp, SessionMode mode) =>
        !resp.Ok && resp.Error?.Code == "busy" && mode == SessionMode.Control && _session.IsAdmin
        && !string.IsNullOrEmpty(resp.Error.Message) && resp.Error.Message.Contains("님이 제어 중");

    private void StartViewer(EnvelopeConnection conn, CancellationToken ct)
    {
        var viewer = new ViewerSession(conn, IsControl, _decoder);
        viewer.FrameApplied += (r, resized) => _session.Post(() =>
        {
            if (_viewer == viewer) FrameApplied?.Invoke(r, resized);
        });
        viewer.MonitorsReceived += list => _session.Post(() => OnMonitors(list));
        viewer.ClipboardReceived += text => _session.Post(() =>
        {
            var apply = IsControl ? _clipboard.OnText(text) : null;
            if (apply != null) ApplyClipboardText?.Invoke(apply);
        });
        viewer.Closed += reason => _session.Post(() => OnViewerClosed(viewer, reason));
        viewer.ModeChanged += m => _session.Post(() =>
        {
            if (_viewer == viewer) OnModeChanged(m);
        });
        _viewer = viewer;
        _ = viewer.RunAsync(ct);
        _ = viewer.PingLoopAsync(TimeSpan.FromSeconds(2), ct);
    }

    public const string IdleDemotedText = "15분 동안 입력이 없어 보기 모드로 바뀌었습니다. '제어 다시 얻기'를 누르면 다시 제어합니다.";

    private void OnModeChanged(SessionModeChanged m)
    {
        switch (m.Reason)
        {
            case "idle":
                ReleaseAllInput();
                IsControl = false;
                CanRegainControl = true;
                StatusText = IdleDemotedText;
                break;
            case "regained":
                IsControl = true;
                CanRegainControl = false;
                StatusText = "제어를 다시 얻었습니다.";
                break;
            case "busy":
                StatusText = (string.IsNullOrEmpty(m.Holder) ? "다른 관리자" : m.Holder + " 님") + "이 제어 중이라 제어를 다시 얻지 못했습니다.";
                break;
            case "forbidden":
                CanRegainControl = false;
                StatusText = "제어 권한이 없어 제어를 다시 얻을 수 없습니다.";
                break;
            case "audit_unavailable":
                StatusText = "서버가 감사 기록을 남길 수 없어 제어를 다시 얻지 못했습니다. 잠시 후 다시 시도하세요.";
                break;
        }
    }

    [RelayCommand]
    private async Task RegainControlAsync()
    {
        if (_viewer == null || !await _viewer.SendControlRequestAsync()) StatusText = "제어 요청을 보내지 못했습니다.";
        else StatusText = "제어 요청 중…";
    }

    private void OnMonitors(MonitorList list)
    {
        _reboot.OnStreamStarted(); // the helper is up: a pending post-reboot reconnect succeeded
        Monitors.Clear();
        foreach (var m in list.Monitors) Monitors.Add(m);
        SelectedMonitor = Monitors.FirstOrDefault(m => m.Index == list.Current);
    }

    partial void OnSelectedMonitorChanged(MonitorInfo? value)
    {
        if (value == null || value.Index == _monitor || _viewer == null) return;
        _monitor = value.Index;
        _ = _viewer.SendSettingsAsync(_monitor, CurrentQuality(), true);
    }

    partial void OnQualityIndexChanged(int value) => _ = _viewer?.SendSettingsAsync(_monitor, CurrentQuality(), false);

    private StreamQuality CurrentQuality() => QualityIndex switch
    {
        1 => StreamQuality.High,
        2 => StreamQuality.Low,
        _ => StreamQuality.Auto,
    };

    private void OnViewerClosed(ViewerSession viewer, string reason)
    {
        if (_viewer != viewer || _switching) return;
        IsConnected = false;
        HandleSessionEnd(reason);
    }

    private void OnControlSessionEnded(SessionEnd end)
    {
        // Compare on the UI thread only: ConnectAsync may not have stored the id of a session that ends at once yet.
        _session.Post(() =>
        {
            if (end.SessionId != _sessionId) return;
            _sessionId = null;
            IsConnected = false;
            HandleSessionEnd(ErrorText.SessionEndReason(end.Reason), end.Reason);
        });
    }

    /// <param name="code">SessionEnd reason code; null when only the relay closed</param>
    private void HandleSessionEnd(string text, string? code = null)
    {
        if (!_reboot.OnSessionEnded(code, _now())) StatusText = text;
        else StatusText = code == RebootWatcher.NoUserSession ? WaitingForLogonText : _reboot.IsConnectionLoss ? WaitingForDeviceText : "재부팅 대기 중…";
        if (_reboot.IsArmed && _reboot.IsConnectionLoss && _lastStatus != null && _reboot.IsDeviceBack(_now())) OnDeviceStatus(_lastStatus);
    }

    private const string WaitingForDeviceText = "장비 연결이 끊겼습니다. 장비가 돌아오면 자동으로 다시 접속합니다… (최대 10분)";

    private const string WaitingForLogonText = "장비가 켜졌습니다. 사용자 로그인 대기 중…";

    private void OnDeviceStatus(DeviceStatus s)
    {
        if (s.DeviceId != _device.Id) return;
        _session.Post(async () =>
        {
            try
            {
                _lastStatus = s;
                var step = _reboot.OnDeviceStatus(s.Online, !string.IsNullOrEmpty(s.LastHeartbeat?.LoggedInUser), _now());
                if (step == RebootStep.WaitingForDevice) StatusText = WaitingForDeviceText;
                if (step == RebootStep.WaitingForLogon) StatusText = WaitingForLogonText;
                if (step != RebootStep.Reconnect) return;
                StatusText = "장비가 다시 연결되었습니다. 재접속 중…";
                var mode = IsControl ? SessionMode.Control : SessionMode.View;
                if (!await ConnectAsync(mode, _monitor))
                {
                    _reboot.Disarm();
                    StatusText = "자동 재접속에 실패했습니다: " + StatusText;
                }
            }
            catch (Exception ex) // async void: never let it escape
            {
                _reboot.Disarm();
                StatusText = "자동 재접속에 실패했습니다: " + ex.Message;
            }
        });
    }

    // ---- commands ----
    /// <summary>The 제어 / 보기 segment: switches when the other side is clicked, reconnects when nothing is connected.</summary>
    [RelayCommand]
    private Task SetModeAsync(string mode) =>
        (mode == "control") != IsControl ? ToggleModeAsync() : IsConnected ? Task.CompletedTask : ReconnectAsync();

    [RelayCommand]
    private async Task ToggleModeAsync()
    {
        var target = IsControl ? SessionMode.View : SessionMode.Control;
        if (target == SessionMode.Control && !CanSwitchToControl) { _dialogs.Error("제어 권한이 없습니다."); return; }
        var wasConnected = IsConnected;
        _switching = true;
        try
        {
            var connect = ConnectAsync(target, _monitor);
            var gen = _generation;
            if (await connect || !wasConnected || _disposed || gen != _generation) return;
            await ReopenAsync(StatusText);
        }
        finally { _switching = false; }
    }

    /// <summary>The switch was refused, but the session before it is already closed: open that mode again, once, and keep the reason on screen.</summary>
    private async Task ReopenAsync(string reason)
    {
        var (mode, name) = IsControl ? (SessionMode.Control, "제어") : (SessionMode.View, "보기");
        var reopen = ConnectAsync(mode, _monitor);
        var gen = _generation;
        var opened = await reopen;
        if (_disposed || gen != _generation) return;
        if (IsConnected) StatusText = name + " 모드로 돌아왔습니다. " + reason.Replace(ErrorText.OrView, "");
        else if (!opened) StatusText = reason + " " + name + " 모드로 다시 접속하지도 못했습니다: " + StatusText;
    }

    [RelayCommand]
    private void OpenFiles()
    {
        if (!_device.CanControl) { _dialogs.Error("파일 전송에는 제어 권한이 필요합니다."); return; }
        _windows?.OpenFiles(_session, _device);
    }

    [RelayCommand]
    private Task ReconnectAsync() => ConnectAsync(IsControl ? SessionMode.Control : SessionMode.View, _monitor);

    [RelayCommand]
    private async Task RebootAsync()
    {
        if (!IsControl) { _dialogs.Error("재부팅은 제어 모드에서만 가능합니다."); return; }
        if (!_dialogs.Confirm("'" + _device.Name + "' 장비를 재부팅하시겠습니까? 재부팅 후 자동으로 다시 접속합니다.", "재부팅")) return;
        try
        {
            var r = await _session.Control.PowerAsync(_device.Id, PowerAction.Reboot);
            if (!r.Ok) { _dialogs.Error(ErrorText.ToKorean(r.Error), "재부팅 실패"); return; }
            _reboot.Arm(_now());
            StatusText = "재부팅 명령을 보냈습니다. 재부팅 대기 중…";
        }
        catch (ControlException ex) { _dialogs.Error(ex.Message, "재부팅 실패"); }
    }

    [RelayCommand]
    private async Task SendCtrlAltDelAsync()
    {
        if (!IsControl) return;
        try
        {
            var r = await _session.Control.SasAsync(_device.Id);
            if (!r.Ok) _dialogs.Error(ErrorText.ToKorean(r.Error), "Ctrl+Alt+Del");
        }
        catch (ControlException ex) { _dialogs.Error(ex.Message, "Ctrl+Alt+Del"); }
    }

    [RelayCommand]
    private Task SendWinKeyAsync() => _viewer?.SendKeysAsync(KeyMapper.WinKey()) ?? Task.CompletedTask;

    [RelayCommand]
    private Task SendAltTabAsync() => _viewer?.SendKeysAsync(KeyMapper.AltTab()) ?? Task.CompletedTask;

    // ---- input from the view ----
    public void OnMouseMove(double x, double y, double viewW, double viewH)
    {
        if (_viewer == null || !IsControl || !_throttle.ShouldSend(Environment.TickCount64)) return;
        var (rx, ry) = Map(x, y, viewW, viewH);
        _ = _viewer.SendMouseAsync(new MouseEvent { Action = MouseAction.Move, X = rx, Y = ry });
    }

    public void OnMouseButton(bool down, int wpfButton, double x, double y, double viewW, double viewH)
    {
        if (_viewer == null || !IsControl) return;
        _lastPos = Map(x, y, viewW, viewH);
        if (down) _heldButtons.Add(wpfButton); else _heldButtons.Remove(wpfButton);
        SendButton(down, wpfButton);
    }

    private void SendButton(bool down, int wpfButton) => _ = _viewer?.SendMouseAsync(new MouseEvent
    {
        Action = down ? MouseAction.Down : MouseAction.Up, X = _lastPos.X, Y = _lastPos.Y, Button = KeyMapper.ToButton(wpfButton),
    });

    public void OnWheel(int delta, double x, double y, double viewW, double viewH)
    {
        if (_viewer == null || !IsControl) return;
        var (rx, ry) = Map(x, y, viewW, viewH);
        _ = _viewer.SendMouseAsync(new MouseEvent { Action = MouseAction.Wheel, X = rx, Y = ry, Delta = delta });
    }

    public void OnKey(int virtualKey, bool down)
    {
        if (_viewer == null || !IsControl || virtualKey == 0) return;
        if (down) _heldKeys.Add(virtualKey); else _heldKeys.Remove(virtualKey);
        _ = _viewer.SendKeyAsync(KeyMapper.Make(virtualKey, down));
    }

    /// <summary>Focus lost / window closing: release everything still held so no key or button sticks on the remote.</summary>
    public void ReleaseAllInput()
    {
        if (_viewer != null && IsControl)
        {
            foreach (var b in _heldButtons) SendButton(false, b);
            foreach (var vk in _heldKeys) _ = _viewer.SendKeyAsync(KeyMapper.Make(vk, false));
        }
        _heldButtons.Clear();
        _heldKeys.Clear();
    }

    public void OnLocalClipboard(string? text)
    {
        if (_viewer == null || !IsControl) return;
        var send = _clipboard.OnText(text);
        if (send != null) _ = _viewer.SendClipboardAsync(send);
    }

    private (int, int) Map(double x, double y, double w, double h) =>
        CoordinateMapper.ToRemote(x, y, w, h, RemoteWidth, RemoteHeight, true); // view element always shows the whole remote image (uniform scale), so fit math covers 1:1 too

    // ---- stats / housekeeping ----
    private async Task StatsLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await Task.Delay(500, _lifetime.Token);
                _session.Post(UpdateStats);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal void UpdateStats()
    {
        if (_reboot.IsExpired(_now()))
        {
            _reboot.Disarm();
            StatusText = _reboot.IsConnectionLoss
                ? "장비가 10분 안에 돌아오지 않아 자동 재접속을 멈췄습니다. '다시 연결'을 누르세요."
                : "재부팅 후 재접속 대기 시간(10분)이 초과되었습니다.";
        }
        var v = _viewer;
        if (v == null) return;
        var (fps, bps) = v.Stats.Measure(Environment.TickCount64);
        var latency = v.Stats.LatencyMs is { } l ? l.ToString("0") + " ms" : "-";
        StatsText = $"{v.Stats.Codec} | {v.Stats.Width}x{v.Stats.Height} | {fps:0.0} fps | 지연 {latency} | {bps * 8 / 1_000_000:0.00} Mbps | 품질 {QualityName()}({v.Stats.Quality})";
    }

    private string QualityName() => QualityIndex switch { 1 => "높음", 2 => "낮음", _ => "자동" };

    private void DisposeViewer()
    {
        var old = _viewer;
        _viewer = null;
        _sessionId = null;
        _connectionCts?.Cancel();
        _connectionCts?.Dispose();
        _connectionCts = null;
        _heldKeys.Clear();
        _heldButtons.Clear();
        old?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Control.DeviceStatusReceived -= OnDeviceStatus;
        _session.Control.SessionEnded -= OnControlSessionEnded;
        _lifetime.Cancel();
        DisposeViewer();
    }
}
