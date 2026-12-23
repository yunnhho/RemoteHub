using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using static RemoteHub.Agent.Helper.NativeMethods;

namespace RemoteHub.Agent.Helper
{
    /// <summary>AG-04 banner: small topmost, non-activating bar at the top center of a monitor. No close button; Alt+F4 is refused.</summary>
    [ExcludeFromCodeCoverage] // WinForms UI
    internal sealed class BannerForm : Form
    {
        private readonly System.Windows.Forms.Timer _topmost = new System.Windows.Forms.Timer { Interval = 2000 };

        public BannerForm(Screen screen, string admin, bool control)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(200, 30, 30);
            _screen = screen;
            _admin = admin;
            _label = new Label { Font = new Font("Malgun Gothic", 10f, FontStyle.Bold), ForeColor = Color.White, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
            Controls.Add(_label);
            SetMode(control);
            // other topmost windows may cover us: re-assert periodically without stealing focus
            _topmost.Tick += (s, e) => SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            _topmost.Start();
        }

        private readonly Screen _screen;
        private readonly Label _label;
        private readonly string _admin;

        public string BannerText { get { return _label.Text; } }

        /// <summary>
        /// UI thread only. Resizes and re-centres the banner on its screen. Every session has its own helper, all raising their banner
        /// to the top: 제어 takes the first row and 보기 the second, so a viewer never hides that someone is in control.
        /// </summary>
        public void SetMode(bool control)
        {
            var text = HelperOptions.BannerFor(_admin, control);
            var size = TextRenderer.MeasureText(text, _label.Font);
            ClientSize = new Size(size.Width + 24, size.Height + 8);
            Location = new Point(_screen.Bounds.X + (_screen.Bounds.Width - Width) / 2, _screen.Bounds.Y + (control ? 0 : Height));
            _label.Text = text;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _topmost.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Hidden window receiving WM_CLIPBOARDUPDATE.</summary>
    [ExcludeFromCodeCoverage] // Win32 message window
    internal sealed class ClipboardWatcher : NativeWindow, IDisposable
    {
        public event Action<string> TextChanged;

        public ClipboardWatcher()
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
            if (!AddClipboardFormatListener(Handle)) Log.Warn("AddClipboardFormatListener failed");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE) OnClipboardUpdate();
            base.WndProc(ref m);
        }

        private void OnClipboardUpdate()
        {
            try
            {
                if (!System.Windows.Forms.Clipboard.ContainsText()) return;
                var handler = TextChanged;
                if (handler != null) handler(System.Windows.Forms.Clipboard.GetText());
            }
            catch (System.Runtime.InteropServices.ExternalException ex) { Log.Warn("Clipboard read failed: " + ex.Message); }
        }

        public static void SetText(string text)
        {
            try { System.Windows.Forms.Clipboard.SetDataObject(text, true, 5, 100); }
            catch (System.Runtime.InteropServices.ExternalException ex) { Log.Warn("Clipboard write failed: " + ex.Message); }
        }

        public void Dispose()
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
        }
    }

    /// <summary>--relay: banner on every monitor + tray icon (no exit item), relay session; exits when the relay closes.</summary>
    [ExcludeFromCodeCoverage] // WinForms + network wiring; logic lives in RelaySession/StreamPump
    internal sealed class RelayContext : ApplicationContext
    {
        private readonly HelperOptions _options;
        private readonly List<BannerForm> _banners = new List<BannerForm>();
        private readonly NotifyIcon _tray;
        private readonly ClipboardWatcher _clipboard;
        private readonly NativeInputSink _input = new NativeInputSink();
        private readonly SynchronizationContext _ui;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private RelaySession _session;

        /// <summary>Process exit code: 0 = relay ran and closed normally, 1 = connect/session error.</summary>
        public int ExitCode { get; private set; }

        public RelayContext(HelperOptions options)
        {
            _options = options;
            foreach (var screen in Screen.AllScreens)
            {
                var banner = new BannerForm(screen, options.Admin, options.Control);
                banner.Show();
                _banners.Add(banner);
            }
            _ui = new WindowsFormsSynchronizationContext();
            string tip = options.BannerText;
            _tray = new NotifyIcon { Icon = SystemIcons.Shield, Text = tip.Length > 63 ? tip.Substring(0, 63) : tip, Visible = true };
            _clipboard = new ClipboardWatcher();
            _clipboard.TextChanged += OnLocalClipboard;
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            KeepDisplayOn();
            Task.Run(() => RunAsync()).ContinueWith(t => _ui.Post(_ => ExitThread(), null));
        }

        private async Task RunAsync()
        {
            try
            {
                var headers = new Dictionary<string, string> { { "Authorization", "Session " + _options.Token } };
                var transport = await WsClient.ConnectAsync(_options.RelayUri, headers, _options.Pin, _cts.Token, _options.Proxy).ConfigureAwait(false);
                using (var conn = new EnvelopeConnection(transport, Channel.Stream, _options.SessionId))
                {
                    var monitors = Monitors.Enumerate();
                    int index = _options.Monitor < monitors.Count ? _options.Monitor : 0;
                    var pump = new StreamPump(conn, monitors[index], CapturerFactory.Create, DesktopSync.SwitchToInputDesktop);
                    _session = new RelaySession(conn, _options.Control, monitors, index, pump, _input,
                        text => _ui.Post(_ => ClipboardWatcher.SetText(text), null));
                    _session.ControlChanged += control => _ui.Post(_ => ShowMode(control), null);
                    Log.Info("Relay connected: session " + _options.SessionId + ", mode " + (_options.Control ? "control" : "view"));
                    await _session.RunAsync(_cts.Token).ConfigureAwait(false);
                }
                Log.Info("Relay closed");
            }
            catch (WsHandshakeException ex)
            {
                ExitCode = 1;
                Log.Warn("Relay rejected: HTTP " + ex.StatusCode);
            }
            catch (Exception ex)
            {
                ExitCode = 1;
                Log.Error("Relay session ended with error", ex);
            }
        }

        /// <summary>
        /// A display that power-saving turned off gives DXGI no frames: the console saw "연결됨" with no picture (0x0), so it
        /// had nothing to click and nothing ever woke the PC. Turn the display on and keep it on while this session lives
        /// (this UI thread lives as long as the helper; Windows drops the request when the process exits).
        /// Also nudge the mouse, which wakes displays that ignore the execution state. In view mode too: the viewer's own input
        /// is dropped, so nothing else could wake the display.
        /// </summary>
        private void KeepDisplayOn()
        {
            if (NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS | NativeMethods.ES_DISPLAY_REQUIRED | NativeMethods.ES_SYSTEM_REQUIRED) == 0)
                Log.Warn("SetThreadExecutionState failed: display may turn off during the session");
            _input.Nudge();
        }

        private void ShowMode(bool control)
        {
            var text = HelperOptions.BannerFor(_options.Admin, control);
            foreach (var b in _banners) b.SetMode(control);
            _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        private void OnLocalClipboard(string text)
        {
            var s = _session;
            if (s == null) return;
            s.SendClipboardAsync(text, _cts.Token).ContinueWith(
                t => Log.Warn("Clipboard send failed: " + t.Exception.GetBaseException().Message), TaskContinuationOptions.OnlyOnFaulted);
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            var s = _session;
            if (s != null) s.UpdateMonitors(Monitors.Enumerate());
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _cts.Cancel();
            _tray.Visible = false;
            _tray.Dispose();
            _clipboard.Dispose();
            _input.Dispose();
            foreach (var b in _banners) b.Dispose();
            base.ExitThreadCore();
        }
    }
}
