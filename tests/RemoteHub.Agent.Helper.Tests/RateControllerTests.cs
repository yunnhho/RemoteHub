using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class RateControllerTests
    {
        [Fact]
        public void HighUsesQ85AndCapturerDefaultFps()
        {
            var r = new RateController();
            r.SetDefaultFps(30);
            r.Configure(StreamQuality.High);
            Assert.Equal(85, r.Quality);
            Assert.Equal(30, r.Fps);
            Assert.Equal(33, r.IntervalMs);
        }

        [Fact]
        public void LowUsesQ40AndCapsFpsAt10()
        {
            var r = new RateController();
            r.SetDefaultFps(30);
            r.Configure(StreamQuality.Low);
            Assert.Equal(40, r.Quality);
            Assert.Equal(10, r.Fps);
        }

        [Fact]
        public void ConfigureReportsQualityModeChange()
        {
            var r = new RateController();
            Assert.False(r.Configure(StreamQuality.Auto));
            Assert.True(r.Configure(StreamQuality.Low));
            Assert.False(r.Configure(StreamQuality.Low));
        }

        [Fact]
        public void AutoLowersQualityThenFpsUnderBackpressureAndRecoversWhenCalm()
        {
            var r = new RateController();
            r.SetDefaultFps(30);
            int q0 = r.Quality;
            r.OnFrameSent(100); // > half of 33 ms interval
            Assert.Equal(q0 - 10, r.Quality);
            Assert.Equal(30, r.Fps);
            for (int i = 0; i < 10; i++) r.OnFrameSent(100);
            Assert.Equal(RateController.AutoMinQuality, r.Quality);
            Assert.True(r.Fps < 30);
            Assert.True(r.Fps >= RateController.MinFps);

            int lowFps = r.Fps;
            for (int i = 0; i < 200; i++) r.OnFrameSent(0);
            Assert.Equal(30, r.Fps);
            Assert.Equal(RateController.AutoMaxQuality, r.Quality);
            Assert.True(lowFps < 30);
        }

        [Fact]
        public void FixedModesIgnoreBackpressure()
        {
            var r = new RateController();
            r.SetDefaultFps(30);
            r.Configure(StreamQuality.High);
            for (int i = 0; i < 20; i++) r.OnFrameSent(500);
            Assert.Equal(85, r.Quality);
            Assert.Equal(30, r.Fps);
        }
    }
}
