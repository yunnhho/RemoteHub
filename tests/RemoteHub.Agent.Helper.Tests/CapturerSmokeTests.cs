using System.Linq;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    /// <summary>Real-screen smoke checks (need an interactive desktop, as the Helper itself does).</summary>
    public class CapturerSmokeTests
    {
        [Fact]
        public void GdiCapturesPrimaryMonitorWithNonBlankPixels()
        {
            var primary = Monitors.Enumerate()[0];
            using (var cap = new GdiCapturer(primary))
            {
                RawImage img;
                Assert.True(cap.TryCapture(0, out img));
                Assert.Equal(primary.Width, img.Width);
                Assert.Equal(primary.Height, img.Height);
                var row = new byte[img.Stride];
                System.Runtime.InteropServices.Marshal.Copy(img.Scan0, row, 0, row.Length);
                Assert.Contains(row, b => b != 0);
            }
        }

        [Fact]
        public void DxgiCapturesPrimaryMonitorOrFactoryFallsBackToGdi()
        {
            var primary = Monitors.Enumerate()[0];
            using (var cap = CapturerFactory.Create(primary, 0))
            {
                Assert.Contains(cap.Name, new[] { "dxgi", "gdi" });
                RawImage img;
                bool got = Enumerable.Range(0, 20).Any(_ => cap.TryCapture(100, out img)); // DXGI first frame is immediate
                Assert.True(got);
            }
            using (var gdi = CapturerFactory.Create(primary, CapturerFactory.FailuresBeforeGdi))
                Assert.Equal("gdi", gdi.Name);
        }
    }
}
