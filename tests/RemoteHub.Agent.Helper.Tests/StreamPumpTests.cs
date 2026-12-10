using System.Drawing;
using System.Linq;
using System.Threading;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class StreamPumpTests
    {
        [Fact]
        public void FirstStepSendsKeyFrame()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            var f = Assert.Single(rig.Frames);
            Assert.Equal("jpeg-tiles", f.Codec);
            Assert.True(f.KeyFrame);
            Assert.Equal(1ul, f.FrameNo);
            Assert.Equal(128, f.Width);
            Assert.Equal(64, f.Height);
            Assert.Equal(rig.Pump.Rate.Quality, f.Quality);
            Assert.Equal(new Rectangle(0, 0, 128, 64), new Rectangle(f.Tiles[0].X, f.Tiles[0].Y, f.Tiles[0].Width, f.Tiles[0].Height));
        }

        [Fact]
        public void UnchangedScreenSendsOnlyOneKeepalivePerSecond()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Now = 500;
            rig.Pump.Step(CancellationToken.None);
            Assert.Single(rig.Frames);
            rig.Now = 1000;
            rig.Pump.Step(CancellationToken.None);
            var keepalive = rig.Frames[1];
            Assert.Empty(keepalive.Tiles);
            Assert.False(keepalive.KeyFrame);
            Assert.Equal(2ul, keepalive.FrameNo);
            Assert.Equal(128, keepalive.Width);
        }

        [Fact]
        public void ChangedRegionSendsDeltaTiles()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Last.Image.Fill(new Rectangle(100, 10, 5, 5), Color.Red);
            rig.Last.Changed = true;
            rig.Pump.Step(CancellationToken.None);
            var f = rig.Frames[1];
            Assert.False(f.KeyFrame);
            var t = Assert.Single(f.Tiles);
            Assert.Equal(64, t.X);
            Assert.Equal(64, t.Width);
        }

        [Fact]
        public void RequestKeyFrameResendsWholeScreenEvenIfUnchanged()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Pump.RequestKeyFrame();
            rig.Pump.Step(CancellationToken.None);
            Assert.True(rig.Frames[1].KeyFrame);
            Assert.Single(rig.Frames[1].Tiles);
        }

        [Fact]
        public void CaptureFailureSwitchesDesktopAndRecreatesCapturer()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            int switches = rig.DesktopSwitches;
            rig.Last.ThrowNext = true;
            rig.Pump.Step(CancellationToken.None);
            Assert.True(rig.Capturers[0].Disposed);
            Assert.Equal(switches + 1, rig.DesktopSwitches);
            rig.Pump.Step(CancellationToken.None);
            Assert.Equal(new[] { 0, 1 }, rig.FactoryFailureArgs);
            Assert.True(rig.Frames.Last().KeyFrame);
        }

        [Fact]
        public void FactoryFailureIsRetriedWithoutCrashing()
        {
            var rig = new Rig { FactoryThrows = true };
            int wait = rig.Pump.Step(CancellationToken.None);
            Assert.True(wait > 0);
            Assert.Empty(rig.Frames);
            rig.FactoryThrows = false;
            rig.Pump.Step(CancellationToken.None);
            Assert.Equal(new[] { 0, 1 }, rig.FactoryFailureArgs);
            Assert.Single(rig.Frames);
        }

        [Fact]
        public void MonitorSwitchRecreatesCapturerForNewMonitorWithKeyFrame()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Pump.SetMonitor(rig.Monitors[1]);
            Assert.Equal("S", rig.Pump.Monitor.Name);
            rig.Pump.Step(CancellationToken.None);
            Assert.True(rig.Capturers[0].Disposed);
            Assert.Equal("S", rig.Last.Monitor.Name);
            Assert.True(rig.Frames[1].KeyFrame);
            Assert.Equal(64, rig.Frames[1].Width);
        }

        [Fact]
        public void QualityChangeForcesKeyFrameAtNewQuality()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Pump.Configure(StreamQuality.Low, 0);
            rig.Pump.Step(CancellationToken.None);
            Assert.True(rig.Frames[1].KeyFrame);
            Assert.Equal(40, rig.Frames[1].Quality);
        }

        [Fact]
        public void RunStopsOnCancellation()
        {
            var rig = new Rig();
            using (var cts = new CancellationTokenSource())
            {
                var t = new Thread(() => rig.Pump.Run(cts.Token));
                t.Start();
                SpinWait.SpinUntil(() => rig.Frames.Count > 0, 5000);
                cts.Cancel();
                Assert.True(t.Join(5000));
            }
            Assert.NotEmpty(rig.Frames);
        }

        [Fact]
        public void EncodeFailureEndsRunAndClosesConnectionInsteadOfCrashing()
        {
            var rig = new Rig();
            rig.Pump.Step(CancellationToken.None);
            rig.Last.ZeroSize = true;
            rig.Last.Changed = true;
            rig.Pump.Run(CancellationToken.None); // must return, not throw
            Assert.True(rig.Capturers[0].Disposed);
            Assert.True(rig.Transport.Disposed);
        }
    }
}
