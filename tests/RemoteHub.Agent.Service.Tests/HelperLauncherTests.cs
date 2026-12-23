using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>A script stands in for the Helper: it runs until the file "stop" exists, then writes "clean" and ends by itself.</summary>
    public sealed class HelperLauncherTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        private readonly HelperLauncher _launcher;

        public HelperLauncherTests()
        {
            var script = _dir.Combine("helper.cmd");
            File.WriteAllText(script, "@echo off\r\ncd /d \"%~dp0\"\r\n"
                + "(for /l %%i in (0,0,1) do @if exist stop (echo done>clean& exit)) > running\r\n");
            _launcher = new HelperLauncher(script);
        }

        public void Dispose()
        {
            _launcher.StopAll();
            _dir.Dispose();
        }

        private void Start(string id)
        {
            Assert.True(_launcher.StartStream("https://hub", "", "", new SessionStart { SessionId = id, AgentToken = "t" }));
            Assert.True(Until(() => File.Exists(_dir.Combine("running")), 10000), "the helper must start");
        }

        private static bool Until(Func<bool> condition, int timeoutMs)
        {
            var waited = Stopwatch.StartNew();
            while (!condition())
            {
                if (waited.ElapsedMilliseconds > timeoutMs) return false;
                Thread.Sleep(20);
            }
            return true;
        }

        /// <summary>The script holds this file open for as long as it runs.</summary>
        private bool Gone()
        {
            try { new FileStream(_dir.Combine("running"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); return true; }
            catch (IOException) { return false; }
        }

        [Fact]
        public void Stop_LetsTheHelperEndByItself_WithoutWaitingForIt()
        {
            Start("s");
            _launcher.Stop("s");
            Assert.False(Gone(), "Stop must return while the helper still releases keys");
            Assert.False(_launcher.HasRunningStreams);
            File.WriteAllText(_dir.Combine("stop"), ""); // the relay connection closed
            Assert.True(Until(() => File.Exists(_dir.Combine("clean")), 5000), "the helper must not be killed");
        }

        /// <summary>Process raises Exited under its own lock, and the handler then wants the launcher's: asking must not take them the other way round.</summary>
        [Fact]
        public void HasRunningStreams_DoesNotWaitForAProcessThatIsRaisingExited()
        {
            Start("s");
            var field = typeof(HelperLauncher).GetField("_bySession", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var process = ((System.Collections.Generic.Dictionary<string, Process>)field.GetValue(_launcher))["s"];
            Assert.True(_launcher.HasRunningStreams);
            lock (process)
            {
                File.WriteAllText(_dir.Combine("stop"), "");
                Assert.True(Until(Gone, 5000));
                Thread.Sleep(200); // the file is closed just before the process ends
                var asking = new Thread(() => { var unused = _launcher.HasRunningStreams; }) { IsBackground = true };
                asking.Start();
                Assert.True(asking.Join(2000), "deadlock");
            }
            Assert.True(Until(() => !_launcher.HasRunningStreams, 5000));
        }

        [Fact]
        public void Stop_KillsAHelperThatDoesNotEnd()
        {
            Start("s");
            _launcher.Stop("s");
            Assert.True(Until(Gone, 5000), "the helper must be killed");
            Assert.False(File.Exists(_dir.Combine("clean")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // its session ended just before the service stops
        public void StopAll_ReturnsOnlyWhenNoHelperIsLeft(bool alreadyStopping)
        {
            Start("s");
            if (alreadyStopping) _launcher.Stop("s");
            _launcher.StopAll();
            Assert.True(Gone());
        }
    }
}
