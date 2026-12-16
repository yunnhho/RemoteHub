using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class RelaySessionTests
    {
        private static Envelope Env(MsgType type, Google.Protobuf.IMessage payload)
        {
            return Envelopes.Create(Channel.Stream, type, payload, 1, "s");
        }

        [Fact]
        public async Task ViewModeIgnoresAllInput()
        {
            var rig = new Rig();
            var s = rig.Session(false);
            await s.HandleAsync(Env(MsgType.MouseEvent, new MouseEvent { Action = MouseAction.Move }), CancellationToken.None);
            await s.HandleAsync(Env(MsgType.KeyEvent, new KeyEvent { VirtualKey = 65, Down = true }), CancellationToken.None);
            await s.HandleAsync(Env(MsgType.Clipboard, new Clipboard { Text = "x" }), CancellationToken.None);
            Assert.Empty(rig.Input.Mice);
            Assert.Empty(rig.Input.Keys);
            Assert.Empty(rig.Applied);
            await s.SendClipboardAsync("local", CancellationToken.None);
            Assert.Empty(rig.Transport.SentOf(MsgType.Clipboard, Clipboard.Parser));
        }

        [Fact]
        public async Task ControlModeInjectsInputOnCurrentMonitor()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            await s.HandleAsync(Env(MsgType.MouseEvent, new MouseEvent { Action = MouseAction.Move, X = 3, Y = 4 }), CancellationToken.None);
            await s.HandleAsync(Env(MsgType.KeyEvent, new KeyEvent { VirtualKey = 65, Down = true }), CancellationToken.None);
            var mouse = Assert.Single(rig.Input.Mice);
            Assert.Equal(3, mouse.Item1.X);
            Assert.Equal("P", mouse.Item2.Name);
            Assert.Equal(65, Assert.Single(rig.Input.Keys).VirtualKey);
        }

        [Fact]
        public async Task ClipboardIsAppliedAndNotEchoedBack()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            await s.HandleAsync(Env(MsgType.Clipboard, new Clipboard { Text = "remote" }), CancellationToken.None);
            Assert.Equal(new[] { "remote" }, rig.Applied);
            await s.SendClipboardAsync("remote", CancellationToken.None);
            await s.SendClipboardAsync("local", CancellationToken.None);
            Assert.Equal(new[] { "local" }, rig.Transport.SentOf(MsgType.Clipboard, Clipboard.Parser).Select(c => c.Text));
        }

        [Fact]
        public async Task PingIsEchoedAsPong()
        {
            var rig = new Rig();
            await rig.Session(false).HandleAsync(Env(MsgType.Ping, new Ping { TimestampMs = 42 }), CancellationToken.None);
            var env = Assert.Single(rig.Transport.Sent);
            Assert.Equal(MsgType.Pong, env.Type);
            Assert.Equal("s", env.SessionId);
            Assert.Equal(Channel.Stream, env.Channel);
            Assert.Equal(42ul, Ping.Parser.ParseFrom(env.Payload).TimestampMs);
        }

        [Fact]
        public async Task MonitorSwitchUpdatesPumpAndResendsMonitorList()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            await s.HandleAsync(Env(MsgType.StreamSettings, new StreamSettings { Monitor = 1, Quality = StreamQuality.Auto }), CancellationToken.None);
            Assert.Equal("S", rig.Pump.Monitor.Name);
            var list = Assert.Single(rig.Transport.SentOf(MsgType.MonitorList, MonitorList.Parser));
            Assert.Equal(1, list.Current);
            Assert.Equal(2, list.Monitors.Count);

            await s.HandleAsync(Env(MsgType.MouseEvent, new MouseEvent { Action = MouseAction.Move }), CancellationToken.None);
            Assert.Equal("S", rig.Input.Mice[0].Item2.Name);
        }

        [Fact]
        public async Task OutOfRangeMonitorIsIgnoredAndSettingsApplied()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            await s.HandleAsync(Env(MsgType.StreamSettings, new StreamSettings { Monitor = 7, Quality = StreamQuality.Low }), CancellationToken.None);
            Assert.Equal("P", rig.Pump.Monitor.Name);
            Assert.Equal(40, rig.Pump.Rate.Quality);
            Assert.Equal(RateController.LowFpsCap, rig.Pump.Rate.Fps);
            Assert.Empty(rig.Transport.SentOf(MsgType.MonitorList, MonitorList.Parser));
        }

        [Fact]
        public async Task SettingsRequestKeyFrameTriggersKeyFrame()
        {
            var rig = new Rig();
            var s = rig.Session(false);
            rig.Pump.Step(CancellationToken.None);
            await s.HandleAsync(Env(MsgType.StreamSettings, new StreamSettings { RequestKeyFrame = true }), CancellationToken.None);
            rig.Pump.Step(CancellationToken.None);
            Assert.True(rig.Frames[1].KeyFrame);
        }

        [Fact]
        public async Task MalformedPayloadAndUnknownTypesDoNotThrow()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            var bad = new Envelope { Type = MsgType.MouseEvent, Payload = Google.Protobuf.ByteString.CopyFrom(0xFF, 0xFF, 0xFF) };
            await s.HandleAsync(bad, CancellationToken.None);
            await s.HandleAsync(Env(MsgType.FileChunk, new FileChunk()), CancellationToken.None);
            Assert.Empty(rig.Input.Mice);
        }

        [Fact]
        public async Task RunSendsMonitorListThenStreamsUntilPeerCloses()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            rig.Transport.EnqueueRaw(new byte[] { 0xFF, 0x01 }); // garbage envelope must be skipped
            rig.Transport.Enqueue(MsgType.Ping, new Ping { TimestampMs = 7 });
            var run = s.RunAsync(CancellationToken.None);
            SpinWait.SpinUntil(() => rig.Frames.Count > 0 && rig.Transport.Sent.Any(e => e.Type == MsgType.Pong), 5000);
            rig.Transport.CompleteIncoming();
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(5000)));
            await run;
            var first = rig.Transport.Sent.First();
            Assert.Equal(MsgType.MonitorList, first.Type);
            Assert.Equal(0, MonitorList.Parser.ParseFrom(first.Payload).Current);
            Assert.True(rig.Frames.Count > 0);
        }

        [Fact]
        public void DisplayChangeResendsMonitorListAndKeepsIndex()
        {
            var rig = new Rig();
            var s = rig.Session(true);
            var bigger = rig.Monitors.Select(m => new MonitorInfo(m) { Width = m.Width * 2 }).ToList();
            s.UpdateMonitors(bigger);
            Assert.Equal(256, rig.Pump.Monitor.Width);
            Assert.Equal(256, Assert.Single(rig.Transport.SentOf(MsgType.MonitorList, MonitorList.Parser)).Monitors[0].Width);
        }
    }
}
