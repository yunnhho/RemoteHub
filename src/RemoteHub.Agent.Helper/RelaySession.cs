using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Helper
{
    /// <summary>Stops the clipboard echo loop: text we applied from the console is not sent back, nor is a repeat.</summary>
    public sealed class ClipboardGate
    {
        private readonly object _gate = new object();
        private string _applied, _sent;

        public void MarkApplied(string text) { lock (_gate) _applied = text; }

        public bool ShouldSend(string text)
        {
            lock (_gate)
            {
                if (string.IsNullOrEmpty(text) || text == _applied || text == _sent) return false;
                _sent = text;
                return true;
            }
        }
    }

    /// <summary>Agent side of a STREAM relay session: MonitorList, frames (via StreamPump), input/clipboard/settings/ping.</summary>
    public sealed class RelaySession
    {
        /// <summary>Keep clipboard text well under ProtocolInfo.MaxMessageSize (UTF-8 worst case 3 bytes/char).</summary>
        public const int MaxClipboardChars = 1024 * 1024;

        private readonly EnvelopeConnection _conn;
        private volatile bool _control;
        private readonly StreamPump _pump;
        private readonly IInputSink _input;
        private readonly Action<string> _applyClipboard;
        private readonly ClipboardGate _clipboard = new ClipboardGate();
        private readonly object _gate = new object();
        private List<MonitorInfo> _monitors;
        private int _current;

        public RelaySession(EnvelopeConnection conn, bool control, IList<MonitorInfo> monitors, int current, StreamPump pump,
            IInputSink input, Action<string> applyClipboard)
        {
            _conn = conn;
            _control = control;
            _monitors = monitors.ToList();
            _current = current >= 0 && current < monitors.Count ? current : 0;
            _pump = pump;
            _input = input;
            _applyClipboard = applyClipboard;
        }

        /// <summary>The server switched the session (idle control → view, or control regained). Raised on the receive thread.</summary>
        public event Action<bool> ControlChanged;

        public bool Control { get { return _control; } }

        /// <summary>Runs until the relay closes. Frames are produced on a dedicated capture thread.</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            await SendMonitorListAsync(ct).ConfigureAwait(false);
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var capture = new Thread(() => _pump.Run(stop.Token)) { IsBackground = true, Name = "capture" };
                capture.Start();
                try
                {
                    while (true)
                    {
                        Envelope env;
                        try { env = await _conn.ReceiveAsync(ct).ConfigureAwait(false); }
                        catch (InvalidProtocolBufferException ex) { Log.Warn("Bad envelope ignored: " + ex.Message); continue; }
                        if (env == null) break;
                        await HandleAsync(env, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    stop.Cancel();
                    capture.Join(5000);
                }
            }
        }

        /// <summary>Dispatches one message. Never throws for bad payloads.</summary>
        public async Task HandleAsync(Envelope env, CancellationToken ct)
        {
            try
            {
                switch (env.Type)
                {
                    case MsgType.MouseEvent:
                        if (_control) _input.Mouse(MouseEvent.Parser.ParseFrom(env.Payload), _pump.Monitor);
                        break;
                    case MsgType.KeyEvent:
                        if (_control) _input.Key(KeyEvent.Parser.ParseFrom(env.Payload));
                        break;
                    case MsgType.Clipboard:
                        if (_control) ApplyClipboard(Clipboard.Parser.ParseFrom(env.Payload).Text);
                        break;
                    case MsgType.StreamSettings:
                        await ApplySettingsAsync(StreamSettings.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false);
                        break;
                    case MsgType.SessionMode:
                        // The relay forwards this only from the server (it drops console-sent ones); the server also
                        // drops input in view mode, so this is defence in depth and keeps the banner truthful.
                        SetControl(SessionModeChanged.Parser.ParseFrom(env.Payload).Mode == SessionMode.Control);
                        break;
                    case MsgType.Ping:
                        await _conn.SendAsync(MsgType.Pong, Ping.Parser.ParseFrom(env.Payload), ct).ConfigureAwait(false);
                        break;
                    default:
                        Log.Warn("Ignored message type " + env.Type);
                        break;
                }
            }
            catch (InvalidProtocolBufferException ex)
            {
                Log.Warn("Bad " + env.Type + " payload ignored: " + ex.Message);
            }
        }

        private void SetControl(bool control)
        {
            if (_control == control) return;
            _control = control;
            Log.Info("session mode changed to " + (control ? "control" : "view"));
            var handler = ControlChanged;
            if (handler != null) handler(control);
        }

        /// <summary>Local clipboard changed (control mode only).</summary>
        public Task SendClipboardAsync(string text, CancellationToken ct)
        {
            if (!_control || text == null || text.Length > MaxClipboardChars || !_clipboard.ShouldSend(text))
                return Task.FromResult(0);
            return _conn.SendAsync(MsgType.Clipboard, new Clipboard { Text = text }, ct);
        }

        /// <summary>Display configuration changed: keep the same index (clamped), refresh bounds, tell the console.</summary>
        public void UpdateMonitors(IList<MonitorInfo> monitors)
        {
            if (monitors.Count == 0) return;
            lock (_gate)
            {
                _monitors = monitors.ToList();
                if (_current >= _monitors.Count) _current = 0;
                _pump.SetMonitor(_monitors[_current]);
            }
            SendMonitorListAsync(CancellationToken.None).ContinueWith(
                t => Log.Warn("MonitorList send failed: " + t.Exception.GetBaseException().Message), TaskContinuationOptions.OnlyOnFaulted);
        }

        private void ApplyClipboard(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxClipboardChars) return;
            _clipboard.MarkApplied(text);
            _applyClipboard(text);
        }

        private async Task ApplySettingsAsync(StreamSettings s, CancellationToken ct)
        {
            _pump.Configure(s.Quality, s.MaxFps);
            if (s.RequestKeyFrame) _pump.RequestKeyFrame();
            bool switched;
            lock (_gate)
            {
                switched = s.Monitor != _current && s.Monitor >= 0 && s.Monitor < _monitors.Count;
                if (switched)
                {
                    _current = s.Monitor;
                    _pump.SetMonitor(_monitors[_current]);
                }
            }
            if (switched)
            {
                Log.Info("Monitor switched to " + s.Monitor);
                await SendMonitorListAsync(ct).ConfigureAwait(false);
            }
        }

        private Task SendMonitorListAsync(CancellationToken ct)
        {
            var list = new MonitorList();
            lock (_gate)
            {
                list.Monitors.AddRange(_monitors);
                list.Current = _current;
            }
            return _conn.SendAsync(MsgType.MonitorList, list, ct);
        }
    }
}
