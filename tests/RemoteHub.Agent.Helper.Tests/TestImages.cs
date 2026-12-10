using System;
using System.Drawing;
using System.Runtime.InteropServices;
using RemoteHub.Agent.Helper;

namespace RemoteHub.Agent.Helper.Tests
{
    /// <summary>Managed BGRA buffer pinned for the lifetime of the test, exposed as a RawImage.</summary>
    internal sealed class PinnedImage : IDisposable
    {
        private GCHandle _handle;
        public readonly byte[] Pixels;
        public readonly int Width, Height;

        public PinnedImage(int width, int height, Color fill)
        {
            Width = width;
            Height = height;
            Pixels = new byte[width * height * 4];
            _handle = GCHandle.Alloc(Pixels, GCHandleType.Pinned);
            Fill(new Rectangle(0, 0, width, height), fill);
        }

        public RawImage Image { get { return new RawImage(_handle.AddrOfPinnedObject(), Width, Height, Width * 4); } }

        public void Fill(Rectangle r, Color c)
        {
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                {
                    int i = (y * Width + x) * 4;
                    Pixels[i] = c.B; Pixels[i + 1] = c.G; Pixels[i + 2] = c.R; Pixels[i + 3] = 255;
                }
        }

        public void Dispose() { _handle.Free(); }
    }

    internal static class TestImages
    {
        public static Bitmap Decode(byte[] jpeg)
        {
            return new Bitmap(new System.IO.MemoryStream(jpeg));
        }

        /// <summary>JPEG is lossy: allow a small per-channel error on flat colors.</summary>
        public static bool Near(Color a, Color b, int tolerance = 12)
        {
            return Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;
        }
    }
}
