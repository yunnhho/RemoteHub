using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using static RemoteHub.Agent.Helper.NativeMethods;

namespace RemoteHub.Agent.Helper
{
    /// <summary>Top-down 32bpp DIB section with its own memory DC: capture target + cursor overlay.</summary>
    [ExcludeFromCodeCoverage] // GDI interop; exercised by the capturer smoke test / --bench
    internal sealed class DibSurface : IDisposable
    {
        public readonly IntPtr Dc;
        public readonly IntPtr Bits;
        public readonly int Width, Height;
        private readonly IntPtr _bitmap, _old;
        private IntPtr _cursor;
        private int _hotX, _hotY;

        public DibSurface(int width, int height)
        {
            Width = width;
            Height = height;
            var screen = GetDC(IntPtr.Zero);
            Dc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32,
            };
            IntPtr bits;
            _bitmap = CreateDIBSection(Dc, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero)
            {
                DeleteDC(Dc);
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDIBSection failed");
            }
            Bits = bits;
            _old = SelectObject(Dc, _bitmap);
        }

        public RawImage Image { get { return new RawImage(Bits, Width, Height, Width * 4); } }

        /// <summary>Draws the current cursor; (originX, originY) = monitor top-left in virtual-desktop pixels.</summary>
        public void DrawCursor(int originX, int originY)
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero)
            {
                if (ci.hCursor != _cursor) LoadHotspot(ci.hCursor);
                DrawIconEx(Dc, ci.ptScreenPos.x - originX - _hotX, ci.ptScreenPos.y - originY - _hotY, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
            }
            GdiFlush();
        }

        private void LoadHotspot(IntPtr cursor)
        {
            ICONINFO ii;
            _cursor = cursor;
            _hotX = _hotY = 0;
            if (!GetIconInfo(cursor, out ii)) return;
            _hotX = ii.xHotspot;
            _hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }

        public void Dispose()
        {
            SelectObject(Dc, _old);
            DeleteObject(_bitmap);
            DeleteDC(Dc);
        }
    }
}
