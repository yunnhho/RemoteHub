using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.ViewModels;

/// <summary>
/// Remote shell (TERMINAL session, Admin only): cmd/PowerShell running as SYSTEM on the field PC. Each line sent is
/// audited by the server. No PTY: full-screen programs and Ctrl+C do not work, "다시 시작" kills the shell tree.
/// </summary>
public sealed partial class TerminalViewModel : ObservableObject, IDisposable
{
    /// <summary>Older output is dropped so a chatty command cannot grow the window without bound.</summary>
    public const int MaxOutputChars = 200_000;
    private readonly AppSession _session;
    private readonly DeviceRow _device;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _history = new();
    private int _historyIndex;
    private EnvelopeConnection? _conn;
    private string? _sessionId;
    private readonly object _pendingLock = new();
    private readonly System.Text.StringBuilder _pending = new();

    public TerminalShell[] Shells { get; } = { TerminalShell.Cmd, TerminalShell.Powershell };

    [ObservableProperty] private string _output = "";
    [ObservableProperty] private string _input = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private TerminalShell _shell = TerminalShell.Cmd;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(RestartCommand))]
    private bool _isConnected;

    /// <summary>The shell ended by itself (exit): the window closes. A shell that could not start stays open to show why.</summary>
    public event Action? ShellExited;

    public string Title => _device.Name + " - 터미널 (SYSTEM)";

    public TerminalViewModel(AppSession session, DeviceRow device)
    {
        _session = session;
        _device = device;
        _session.Control.SessionEnded += OnSessionEnded;
    }

    public async Task InitAsync()
    {
        StatusText = "연결 중...";
        try
        {
            var resp = await _session.Control.RequestSessionAsync(_device.Id, SessionKind.Terminal, SessionMode.Control, 0, _cts.Token);
            if (!resp.Ok) { StatusText = ErrorText.ToKorean(resp.Error); return; }
            _sessionId = resp.SessionId;
            _conn = await _session.OpenRelayAsync(resp.SessionId, Channel.Terminal, _cts.Token);
            IsConnected = true;
            _ = ReceiveLoopAsync(_conn);
            await RestartAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText = "연결하지 못했습니다: " + ex.Message; } // an exception escaping here crashes the app
    }

    private async Task ReceiveLoopAsync(EnvelopeConnection conn)
    {
        var reason = "연결이 종료되었습니다.";
        try
        {
            while (await conn.ReceiveAsync(_cts.Token) is { } env) Handle(env);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidProtocolBufferException)
        {
            reason = "연결이 끊어졌습니다. (" + ex.Message + ")";
        }
        _session.Post(() =>
        {
            if (IsConnected) StatusText = reason; // a SessionEnd reason that came first stays
            IsConnected = false;
        });
    }

    /// <summary>Receive thread. Throws InvalidProtocolBufferException on a corrupt payload (ends the loop).</summary>
    private void Handle(Envelope env)
    {
        switch (env.Type)
        {
            case MsgType.TerminalOutput:
                Queue(env.Unpack(TerminalOutput.Parser).Text);
                break;
            case MsgType.TerminalExit:
                var exit = env.Unpack(TerminalExit.Parser);
                Queue(exit.Error is { } e ? "\r\n[" + e.Message + "]\r\n" : "\r\n[셸 종료: 코드 " + exit.ExitCode + "]\r\n");
                _session.Post(() =>
                {
                    StatusText = "셸이 종료되었습니다. '다시 시작'으로 새 셸을 여세요.";
                    if (exit.Error is null) ShellExited?.Invoke();
                });
                break;
        }
    }

    /// <summary>
    /// Output arriving while the UI thread is busy is merged into one update: a flood (dir /s) must not rebuild the
    /// text box for every 4 KB chunk.
    /// </summary>
    private void Queue(string text)
    {
        bool schedule;
        lock (_pendingLock)
        {
            schedule = _pending.Length == 0;
            _pending.Append(text);
        }
        if (schedule) _session.Post(FlushPending);
    }

    private void FlushPending()
    {
        string text;
        lock (_pendingLock)
        {
            text = _pending.ToString();
            _pending.Clear();
        }
        if (text.Length > 0) Append(text);
    }

    private void OnSessionEnded(SessionEnd end)
    {
        if (end.SessionId != _sessionId) return;
        _session.Post(() =>
        {
            StatusText = ErrorText.SessionEndReason(end.Reason);
            IsConnected = false;
        });
    }

    public void Append(string text)
    {
        var all = Output + text;
        Output = all.Length > MaxOutputChars ? all[^MaxOutputChars..] : all;
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task SendAsync()
    {
        var text = Input;
        if (text.Length > ProtocolInfo.MaxTerminalInputChars)
        {
            StatusText = "한 줄은 " + ProtocolInfo.MaxTerminalInputChars + "자까지 보낼 수 있습니다.";
            return;
        }
        Input = "";
        if (text.Length > 0 && (_history.Count == 0 || _history[^1] != text)) _history.Add(text);
        _historyIndex = _history.Count;
        await TrySendAsync(MsgType.TerminalInput, new TerminalInput { Text = text });
    }

    /// <summary>Starts the selected shell; a running one is killed with everything it started (the only way to stop a hung command).</summary>
    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task RestartAsync()
    {
        Append((Output.Length > 0 ? "\r\n" : "") + "[" + (Shell == TerminalShell.Powershell ? "PowerShell" : "cmd") + " 시작 - SYSTEM 권한, 입력은 감사 기록됨]\r\n");
        StatusText = "연결됨";
        await TrySendAsync(MsgType.TerminalOpen, new TerminalOpen { Shell = Shell });
    }

    [RelayCommand]
    private void Clear() => Output = "";

    /// <summary>Up/Down in the input box: previous commands.</summary>
    public void History(int step)
    {
        if (_history.Count == 0) return;
        _historyIndex = Math.Clamp(_historyIndex + step, 0, _history.Count);
        Input = _historyIndex < _history.Count ? _history[_historyIndex] : "";
    }

    private async Task TrySendAsync(MsgType type, IMessage msg)
    {
        if (_conn is null) return;
        try { await _conn.SendAsync(type, msg, _cts.Token); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            StatusText = "보내지 못했습니다: 연결이 끊어졌습니다.";
        }
    }

    public void Dispose()
    {
        _session.Control.SessionEnded -= OnSessionEnded;
        _cts.Cancel();
        _conn?.Dispose(); // closes the relay: the server ends the session and the agent kills the shell
    }
}
