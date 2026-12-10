using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using RemoteHub.Protocol;
using static RemoteHub.Agent.Helper.NativeMethods;

namespace RemoteHub.Agent.Helper
{
    /// <summary>BitBlt from the screen DC (Win7 path and DXGI fallback). Always reports "changed"; the block diff finds what changed.</summary>
    [ExcludeFromCodeCoverage] // GDI interop; verified by --bench and the thumbnail smoke test
    internal sealed class GdiCapturer : IScreenCapturer
    {
        private readonly MonitorInfo _monitor;
        private readonly DibSurface _surface;

        public GdiCapturer(MonitorInfo monitor)
        {
            _monitor = monitor;
            _surface = new DibSurface(monitor.Width, monitor.Height);
        }

        public string Name { get { return "gdi"; } }
        public int DefaultFps { get { return 15; } }

        public bool TryCapture(int timeoutMs, out RawImage image)
        {
            image = _surface.Image;
            var screen = GetDC(IntPtr.Zero); // per call: survives desktop switches
            if (screen == IntPtr.Zero) throw new Win32Exception("GetDC(screen) failed");
            try
            {
                if (!BitBlt(_surface.Dc, 0, 0, _monitor.Width, _monitor.Height, screen, _monitor.X, _monitor.Y, SRCCOPY))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt failed");
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
            _surface.DrawCursor(_monitor.X, _monitor.Y);
            return true;
        }

        public void Dispose() { _surface.Dispose(); }
    }
}
