using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace RemoteHub.Agent.Helper
{
    /// <summary>
    /// --bench: PoC numbers for the PRD. Shows an animated 900x600 window (moving box + scrolling text, ~60 Hz) on the
    /// primary monitor, then for GDI and DXGI captures the primary monitor for N seconds, capped (capturer default fps) and
    /// uncapped, encoding jpeg-tiles at q65 without network. Prints fps, process CPU, bytes/frame and Mbps.
    /// </summary>
    [ExcludeFromCodeCoverage] // manual measurement tool
    internal static class Bench
    {
        private const int Quality = RateController.AutoStartQuality;

        public static int Run(int seconds)
        {
            NativeMethods.AttachConsole(-1);
            var form = new BenchForm();
            var worker = new Thread(() =>
            {
                Thread.Sleep(1000); // let the window appear
                try { Measure(seconds); }
                catch (Exception ex) { Report("bench failed: " + ex); }
                form.BeginInvoke(new Action(form.Close));
            }) { IsBackground = true };
            worker.Start();
            Application.Run(form);
            return 0;
        }

        private static void Measure(int seconds)
        {
            var primary = Monitors.Enumerate()[0];
            Report(string.Format("monitor {0} {1}x{2}, {3} logical CPUs, {4}s per run, q{5}",
                primary.Name, primary.Width, primary.Height, Environment.ProcessorCount, seconds, Quality));
            foreach (bool dxgi in new[] { false, true })
                foreach (bool capped in new[] { true, false })
                {
                    IScreenCapturer cap;
                    try { cap = dxgi ? (IScreenCapturer)new DxgiCapturer(primary) : new GdiCapturer(primary); }
                    catch (Exception ex) { Report((dxgi ? "dxgi" : "gdi") + ": unavailable: " + ex.Message); continue; }
                    using (cap) RunOne(cap, capped, seconds);
                }
        }

        private static void RunOne(IScreenCapturer cap, bool capped, int seconds)
        {
            var enc = new TileEncoder();
            int interval = capped ? 1000 / cap.DefaultFps : 0;
            var proc = Process.GetCurrentProcess();
            var cpu0 = proc.TotalProcessorTime;
            var sw = Stopwatch.StartNew();
            long bytes = 0, keyBytes = 0;
            int captures = 0, sent = 0;
            bool first = true;
            long deadline = 0;
            while (sw.ElapsedMilliseconds < seconds * 1000L)
            {
                long t0 = sw.ElapsedMilliseconds;
                RawImage img;
                bool changed = cap.TryCapture(capped ? Math.Min(interval, 100) : 0, out img);
                if (changed)
                {
                    captures++;
                    bool key;
                    var tiles = enc.Encode(img, first, Quality, out key);
                    long size = 0;
                    foreach (var t in tiles) size += t.Data.Length;
                    if (first) keyBytes = size;
                    else if (tiles.Count > 0) { sent++; bytes += size; }
                    first = false;
                }
                deadline = Math.Max(deadline + interval, t0);
                int wait = (int)(deadline - sw.ElapsedMilliseconds);
                if (wait > 0) Thread.Sleep(wait);
            }
            double secs = sw.Elapsed.TotalSeconds;
            proc.Refresh();
            double cpuPct = (proc.TotalProcessorTime - cpu0).TotalMilliseconds / (secs * 1000) * 100;
            Report(string.Format(
                "{0,-4} {1,-8} capture {2,5:F1} fps | delta frames {3,5:F1} fps | CPU {4,5:F1}% of 1 core ({5:F1}% total) | avg {6,7:N0} B/frame | {7,5:F2} Mbps | key frame {8:N0} B",
                cap.Name, capped ? "capped" + cap.DefaultFps : "uncapped", captures / secs, sent / secs, cpuPct,
                cpuPct / Environment.ProcessorCount, sent == 0 ? 0 : bytes / sent, bytes * 8 / secs / 1e6, keyBytes));
        }

        private static void Report(string line)
        {
            Console.WriteLine(line);
            Log.Info("bench: " + line);
        }
    }

    [ExcludeFromCodeCoverage]
    internal sealed class BenchForm : Form
    {
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 15 };
        private int _tick;

        public BenchForm()
        {
            Text = "RemoteHub bench";
            StartPosition = FormStartPosition.Manual;
            Location = new Point(Screen.PrimaryScreen.Bounds.X + 100, Screen.PrimaryScreen.Bounds.Y + 100);
            ClientSize = new Size(900, 600);
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Color.White;
            _timer.Tick += (s, e) => { _tick++; Invalidate(); };
            _timer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int x = (_tick * 7) % (ClientSize.Width - 120), y = 40 + (int)(Math.Sin(_tick / 20.0) * 30 + 30);
            g.FillRectangle(Brushes.SteelBlue, x, y, 120, 120);
            for (int line = 0; line < 20; line++)
                g.DrawString("line " + (_tick / 4 + line) + " The quick brown fox jumps over the lazy dog 0123456789",
                    Font, Brushes.Black, 10, 200 + line * 18);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
