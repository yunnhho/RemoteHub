using System;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Helper
{
    /// <summary>Top-down 32bpp BGRX pixels owned by someone else (capturer surface or test buffer).</summary>
    public struct RawImage
    {
        public readonly IntPtr Scan0;
        public readonly int Width;
        public readonly int Height;
        public readonly int Stride;

        public RawImage(IntPtr scan0, int width, int height, int stride)
        {
            Scan0 = scan0;
            Width = width;
            Height = height;
            Stride = stride;
        }
    }

    /// <summary>Captures one monitor. Image stays valid until the next call or Dispose. Throws when capture is lost.</summary>
    public interface IScreenCapturer : IDisposable
    {
        string Name { get; }
        int DefaultFps { get; }
        /// <summary>True when a new image is available; false = unchanged (image still holds the last capture, if any).</summary>
        bool TryCapture(int timeoutMs, out RawImage image);
    }

    public interface IInputSink
    {
        void Mouse(MouseEvent e, MonitorInfo monitor);
        void Key(KeyEvent e);
    }
}
