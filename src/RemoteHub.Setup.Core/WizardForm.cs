using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace RemoteHub.Setup.Core
{
    /// <summary>One window, one page at a time: title, content, and a single main button. Shared by both setup programs.</summary>
    public abstract class WizardForm : Form
    {
        private const int ContentWidth = 560;
        private readonly Label _title = new Label { Dock = DockStyle.Top, Height = 56, Padding = new Padding(24, 16, 24, 0) };
        private readonly FlowLayoutPanel _body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(24, 8, 24, 8) };
        private readonly Button _next = new Button { AutoSize = true, MinimumSize = new Size(130, 38) };
        private readonly Button _close = new Button { AutoSize = true, MinimumSize = new Size(90, 38), Text = "닫기" };
        private Action _nextAction;
        private bool _busy;

        protected WizardForm(string caption)
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = caption;
            // the setup exe carries the RemoteHub logo (ApplicationIcon); a Form shows a generic icon unless told
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (ArgumentException) { } // no icon resource (e.g. tests run from another host): keep the default
            Font = new Font("Malgun Gothic", 10F);
            BackColor = Color.White;
            ClientSize = new Size(640, 590);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            _title.Font = new Font("Malgun Gothic", 15F, FontStyle.Bold);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 62, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = SystemColors.Control };
            buttons.Controls.Add(_next);
            buttons.Controls.Add(_close);
            Controls.Add(_body);
            Controls.Add(_title);
            Controls.Add(buttons);
            AcceptButton = _next;
            _next.Click += (s, e) => { if (_nextAction != null) _nextAction(); };
            _close.Click += (s, e) => Close();
            ResumeLayout(false);
        }

        /// <summary>Replaces the page. A null <paramref name="nextText"/> hides the main button.</summary>
        protected void ShowPage(string title, string nextText, Action next, params Control[] content)
        {
            _title.Text = title;
            _body.SuspendLayout();
            while (_body.Controls.Count > 0) _body.Controls[0].Dispose();
            _body.Controls.AddRange(content);
            _body.ResumeLayout(true);
            _next.Visible = nextText != null;
            _next.Text = nextText ?? "";
            _nextAction = next;
            foreach (var c in content) if (c is TextBox) { c.Select(); break; }
        }

        protected Label TextLine(string text) { return TextLine(text, SystemColors.ControlText); }

        protected Label TextLine(string text, Color color)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(Scale(ContentWidth), 0), ForeColor = color, Margin = new Padding(0, 4, 0, 8) };
        }

        protected Label ErrorLine(string text) { return TextLine(text, Color.Firebrick); }

        protected TextBox Input(string text, bool password)
        {
            return new TextBox { Text = text, UseSystemPasswordChar = password, Width = Scale(ContentWidth - 40), Margin = new Padding(0, 0, 0, 10) };
        }

        private int Scale(int px) { return (int)(px * (_body.ClientSize.Width > 0 ? ClientSize.Width / 640F : 1F)); }

        /// <summary>
        /// Runs <paramref name="work"/> off the UI thread with a progress bar, then <paramref name="done"/> on the UI thread.
        /// <paramref name="work"/> gets a callback that updates the status text. The window cannot be closed meanwhile.
        /// </summary>
        protected void RunBusy<T>(string title, string status, Func<Action<string>, T> work, Action<T> done, Action<Exception> failed)
        {
            var line = TextLine(status);
            ShowPage(title, null, null, new ProgressBar { Style = ProgressBarStyle.Marquee, Width = Scale(ContentWidth - 40), Margin = new Padding(0, 12, 0, 12) }, line);
            _close.Enabled = false;
            _busy = true;
            var worker = new BackgroundWorker { WorkerReportsProgress = true };
            worker.DoWork += (s, e) => { e.Result = work(m => worker.ReportProgress(0, m)); };
            worker.ProgressChanged += (s, e) => line.Text = (string)e.UserState;
            worker.RunWorkerCompleted += (s, e) =>
            {
                _busy = false;
                _close.Enabled = true;
                worker.Dispose();
                if (e.Error != null) failed(e.Error);
                else done((T)e.Result);
            };
            worker.RunWorkerAsync();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }
    }

    /// <summary>A failure with a message meant for the person running the setup.</summary>
    public sealed class SetupException : Exception
    {
        public SetupException(string message) : base(message) { }
    }
}
