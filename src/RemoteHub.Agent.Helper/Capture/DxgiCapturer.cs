using System;
using System.Diagnostics.CodeAnalysis;
using RemoteHub.Protocol;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using Resource = SharpDX.DXGI.Resource;

namespace RemoteHub.Agent.Helper
{
    /// <summary>
    /// DXGI Desktop Duplication (Win8+) via SharpDX 4.2. Frame is copied into a DIB so the cursor can be drawn with GDI.
    /// Access lost (mode change, desktop switch, fullscreen app) throws; the pump re-creates the capturer.
    /// Rotated outputs are refused, so the factory uses GDI: DXGI delivers the unrotated image, and at 90/270 degrees its size
    /// differs from the desktop's, so that CopyResource copies nothing and reports no error (a black screen).
    /// ponytail: DXGI dirty rects are ignored (block diff does the work); add them if field PCs need them.
    /// </summary>
    [ExcludeFromCodeCoverage] // GPU interop; verified by --bench on real hardware
    internal sealed class DxgiCapturer : IScreenCapturer
    {
        private readonly MonitorInfo _monitor;
        private Device _device;
        private OutputDuplication _duplication;
        private Texture2D _staging;
        private DibSurface _surface;
        private int _width, _height;
        private bool _hasFrame;

        public DxgiCapturer(MonitorInfo monitor)
        {
            _monitor = monitor;
            try { Init(); }
            catch { Dispose(); throw; }
        }

        public string Name { get { return "dxgi"; } }
        public int DefaultFps { get { return 30; } }

        private void Init()
        {
            using (var factory = new Factory1())
            {
                for (int a = 0; a < factory.GetAdapterCount1(); a++)
                    using (var adapter = factory.GetAdapter1(a))
                        for (int o = 0; o < adapter.GetOutputCount(); o++)
                            using (var output = adapter.GetOutput(o))
                            {
                                if (!string.Equals(output.Description.DeviceName, _monitor.Name, StringComparison.OrdinalIgnoreCase)) continue;
                                Open(adapter, output);
                                return;
                            }
            }
            throw new InvalidOperationException("DXGI output not found for " + _monitor.Name);
        }

        private void Open(Adapter1 adapter, Output output)
        {
            var rotation = output.Description.Rotation; // checked before anything is opened
            if (rotation != DisplayModeRotation.Identity && rotation != DisplayModeRotation.Unspecified)
                throw new InvalidOperationException(_monitor.Name + " is rotated (" + rotation + ")");
            var b = output.Description.DesktopBounds;
            _width = b.Right - b.Left;
            _height = b.Bottom - b.Top;
            _device = new Device(adapter);
            using (var output1 = output.QueryInterface<Output1>())
                _duplication = output1.DuplicateOutput(_device);
            _staging = new Texture2D(_device, new Texture2DDescription
            {
                Width = _width, Height = _height, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None, CpuAccessFlags = CpuAccessFlags.Read, OptionFlags = ResourceOptionFlags.None,
            });
            _surface = new DibSurface(_width, _height);
        }

        public bool TryCapture(int timeoutMs, out RawImage image)
        {
            image = _surface.Image;
            OutputDuplicateFrameInformation info;
            Resource resource;
            var result = _duplication.TryAcquireNextFrame(timeoutMs, out info, out resource);
            if (result.Code == SharpDX.DXGI.ResultCode.WaitTimeout.Result.Code) return false;
            result.CheckError(); // AccessLost etc. -> SharpDXException -> pump re-creates us
            try
            {
                // LastPresentTime == 0: pointer-only update, the desktop texture is not valid (the very first frame is
                // black). Keep the last real frame in _staging and just redraw the cursor.
                if (info.LastPresentTime != 0)
                {
                    using (var texture = resource.QueryInterface<Texture2D>())
                        _device.ImmediateContext.CopyResource(texture, _staging);
                    _hasFrame = true;
                }
            }
            finally
            {
                resource.Dispose();
                _duplication.ReleaseFrame();
            }
            if (!_hasFrame) return false;
            CopyStagingToSurface();
            _surface.DrawCursor(_monitor.X, _monitor.Y);
            return true;
        }

        private unsafe void CopyStagingToSurface()
        {
            var box = _device.ImmediateContext.MapSubresource(_staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                int rowBytes = _width * 4;
                byte* src = (byte*)box.DataPointer, dst = (byte*)_surface.Bits;
                for (int y = 0; y < _height; y++)
                    System.Buffer.MemoryCopy(src + (long)y * box.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
            }
            finally { _device.ImmediateContext.UnmapSubresource(_staging, 0); }
        }

        public void Dispose()
        {
            Utilities.Dispose(ref _duplication);
            Utilities.Dispose(ref _staging);
            Utilities.Dispose(ref _device);
            if (_surface != null) { _surface.Dispose(); _surface = null; }
        }
    }

    /// <summary>DXGI on Win8+, GDI on Win7 or after repeated failures (e.g. no GPU duplication, secure desktop issues).</summary>
    [ExcludeFromCodeCoverage] // chooses between native capturers
    internal static class CapturerFactory
    {
        public const int FailuresBeforeGdi = 3;

        public static bool DxgiSupported
        {
            get { return Environment.OSVersion.Version >= new Version(6, 2); }
        }

        public static IScreenCapturer Create(MonitorInfo monitor, int consecutiveFailures)
        {
            if (DxgiSupported && consecutiveFailures < FailuresBeforeGdi)
            {
                try { return new DxgiCapturer(monitor); }
                catch (Exception ex) when (ex is SharpDXException || ex is InvalidOperationException || ex is DllNotFoundException)
                {
                    Log.Warn("DXGI unavailable, using GDI: " + ex.Message);
                }
            }
            return new GdiCapturer(monitor);
        }
    }
}
