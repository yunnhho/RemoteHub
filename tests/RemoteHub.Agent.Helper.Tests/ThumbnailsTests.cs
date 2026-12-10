using System;
using System.Drawing;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class ThumbnailsTests
    {
        [Theory]
        [InlineData(1920, 1080, 320, 320, 180)]
        [InlineData(1080, 1920, 320, 320, 569)]
        [InlineData(200, 100, 320, 200, 100)]   // never upscale
        [InlineData(3000, 1, 300, 300, 1)]      // at least 1 px
        public void ScalesToMaxWidthKeepingAspect(int w, int h, int max, int ew, int eh)
        {
            Assert.Equal(new Size(ew, eh), Thumbnails.ScaleSize(w, h, max));
        }

        [Fact]
        public void BuildsResultWithScaledJpegPerMonitorAndReportsCaptureErrors()
        {
            var monitors = new[]
            {
                new MonitorInfo { Index = 0, Width = 640, Height = 480 },
                new MonitorInfo { Index = 1, Width = 800, Height = 600 },
            };
            Func<MonitorInfo, Bitmap> capture = m =>
            {
                if (m.Index == 1) throw new InvalidOperationException("boom");
                var b = new Bitmap(m.Width, m.Height);
                using (var g = Graphics.FromImage(b)) g.Clear(Color.Orange);
                return b;
            };

            var result = Thumbnails.Build("req", monitors, capture, 160);

            Assert.Equal("req", result.RequestId);
            var t = Assert.Single(result.Thumbnails);
            Assert.Equal(0, t.Index);
            Assert.Equal(640, t.Width);
            Assert.Equal(480, t.Height);
            using (var bmp = TestImages.Decode(t.Jpeg.ToByteArray()))
            {
                Assert.Equal(new Size(160, 120), bmp.Size);
                Assert.True(TestImages.Near(Color.Orange, bmp.GetPixel(80, 60)));
            }
            Assert.Equal("capture_failed", result.Error.Code);
        }

        [Fact]
        public void CapturesRealPrimaryScreen()
        {
            var primary = Monitors.Enumerate()[0];
            using (var bmp = Thumbnails.CaptureScreen(primary))
                Assert.Equal(primary.Width, bmp.Width);
        }
    }
}
