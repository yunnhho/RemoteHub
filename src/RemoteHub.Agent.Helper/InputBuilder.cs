using System;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RemoteHub.Protocol;
using static RemoteHub.Agent.Helper.NativeMethods;

namespace RemoteHub.Agent.Helper
{
    /// <summary>Protocol input events to SendInput structures (pure, testable).</summary>
    internal static class InputBuilder
    {
        /// <summary>Virtual-desktop pixel to the 0..65535 range used by MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK.</summary>
        public static Point ToAbsolute(int px, int py, Rectangle virtualScreen)
        {
            return new Point(Normalize(px - virtualScreen.X, virtualScreen.Width), Normalize(py - virtualScreen.Y, virtualScreen.Height));
        }

        private static int Normalize(int offset, int size)
        {
            return (int)((long)offset * 65535 / Math.Max(1, size - 1));
        }

        public static INPUT Mouse(MouseEvent e, Rectangle monitor, Rectangle virtualScreen)
        {
            int px = monitor.X + Clamp(e.X, monitor.Width), py = monitor.Y + Clamp(e.Y, monitor.Height);
            var abs = ToAbsolute(px, py, virtualScreen);
            var mi = new MOUSEINPUT { dx = abs.X, dy = abs.Y, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK };
            switch (e.Action)
            {
                case MouseAction.Down: mi.dwFlags |= ButtonFlag(e.Button, true); mi.mouseData = XData(e.Button); break;
                case MouseAction.Up: mi.dwFlags |= ButtonFlag(e.Button, false); mi.mouseData = XData(e.Button); break;
                case MouseAction.Wheel: mi.dwFlags |= MOUSEEVENTF_WHEEL; mi.mouseData = e.Delta; break;
                case MouseAction.Hwheel: mi.dwFlags |= MOUSEEVENTF_HWHEEL; mi.mouseData = e.Delta; break;
            }
            return new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = mi } };
        }

        public static INPUT Key(KeyEvent e)
        {
            uint flags = (e.Extended ? KEYEVENTF_EXTENDEDKEY : 0) | (e.Down ? 0 : KEYEVENTF_KEYUP);
            if (e.VirtualKey == 0) flags |= KEYEVENTF_SCANCODE;
            var ki = new KEYBDINPUT { wVk = (ushort)e.VirtualKey, wScan = (ushort)e.ScanCode, dwFlags = flags };
            return new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = ki } };
        }

        private static int Clamp(int v, int size) { return Math.Max(0, Math.Min(size - 1, v)); }

        private static uint ButtonFlag(MouseButton b, bool down)
        {
            switch (b)
            {
                case MouseButton.Left: return down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                case MouseButton.Right: return down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                case MouseButton.Middle: return down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                case MouseButton.X1:
                case MouseButton.X2: return down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                default: return 0;
            }
        }

        private static int XData(MouseButton b)
        {
            return b == MouseButton.X1 ? XBUTTON1 : b == MouseButton.X2 ? XBUTTON2 : 0;
        }
    }

    /// <summary>
    /// SendInput on a dedicated thread that follows the input desktop (Winlogon/UAC secure desktop vs Default),
    /// because SendInput fails when the calling thread is not on the input desktop.
    /// Remembers what is held down so Dispose (session end) can release it; key/button releases are never dropped.
    /// </summary>
    [ExcludeFromCodeCoverage] // native SendInput; mapping logic is covered via InputBuilder
    internal sealed class NativeInputSink : IInputSink, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<INPUT> _queue =
            new System.Collections.Concurrent.BlockingCollection<INPUT>(1000);
        private readonly System.Collections.Generic.Dictionary<int, INPUT> _held = new System.Collections.Generic.Dictionary<int, INPUT>();
        private readonly System.Threading.Thread _thread;

        public NativeInputSink()
        {
            _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "input" };
            _thread.Start();
        }

        public void Mouse(MouseEvent e, MonitorInfo m)
        {
            var monitor = new Rectangle(m.X, m.Y, m.Width, m.Height);
            var screen = SystemInformation.VirtualScreen;
            bool up = e.Action == MouseAction.Up;
            if (up || e.Action == MouseAction.Down)
            {
                var release = e.Clone();
                release.Action = MouseAction.Up;
                Track(0x20000 | (int)e.Button, !up, InputBuilder.Mouse(release, monitor, screen));
            }
            Enqueue(InputBuilder.Mouse(e, monitor, screen), up);
        }

        public void Key(KeyEvent e)
        {
            var release = e.Clone();
            release.Down = false;
            Track(e.VirtualKey != 0 ? e.VirtualKey : 0x10000 | e.ScanCode, e.Down, InputBuilder.Key(release));
            Enqueue(InputBuilder.Key(e), !e.Down);
        }

        /// <summary>A 1 px relative move and back: real input to Windows, so a display that turned itself off comes back on.</summary>
        public void Nudge()
        {
            foreach (var dx in new[] { 1, -1 })
                Enqueue(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dwFlags = MOUSEEVENTF_MOVE } } }, false);
        }

        private void Track(int id, bool down, INPUT release)
        {
            lock (_held)
            {
                if (down) _held[id] = release;
                else _held.Remove(id);
            }
        }

        /// <summary>Moves/presses are dropped when the queue is full; releases wait for room so nothing stays stuck down.</summary>
        private void Enqueue(INPUT input, bool release)
        {
            try
            {
                if (release) _queue.Add(input);
                else _queue.TryAdd(input);
            }
            catch (InvalidOperationException) { } // disposed
        }

        private void Loop()
        {
            DesktopSync.SwitchToInputDesktop();
            int size = Marshal.SizeOf(typeof(INPUT));
            foreach (var input in _queue.GetConsumingEnumerable())
            {
                var batch = new[] { input };
                if (SendInput(1, batch, size) != 0) continue;
                DesktopSync.SwitchToInputDesktop();
                if (SendInput(1, batch, size) == 0) Log.Warn("SendInput failed: " + Marshal.GetLastWin32Error());
            }
        }

        public void Dispose()
        {
            lock (_held)
            {
                foreach (var release in _held.Values) Enqueue(release, true);
                _held.Clear();
            }
            _queue.CompleteAdding();
            _thread.Join(1000); // let the releases go out before the process exits
        }
    }
}
