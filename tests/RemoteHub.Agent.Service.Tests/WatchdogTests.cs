using System;
using System.IO;
using System.ServiceProcess;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class WatchdogTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        private static WatchdogAction Decide(ServiceControllerStatus status, double startedMinAgo = 60, double? aliveMinAgo = 0,
            bool installing = false, double? markerMinAgo = null) =>
            WatchdogPolicy.Decide(status, Now, Now.AddMinutes(-startedMinAgo), aliveMinAgo == null ? (DateTime?)null : Now.AddMinutes(-aliveMinAgo.Value),
                installing, markerMinAgo == null ? (DateTime?)null : Now.AddMinutes(-markerMinAgo.Value));

        [Fact]
        public void Stopped_IsStarted() => Assert.Equal(WatchdogAction.Start, Decide(ServiceControllerStatus.Stopped));

        [Fact]
        public void Alive_IsLeftAlone() => Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.Running, aliveMinAgo: 1));

        [Fact]
        public void StaleAliveFile_IsRestarted() => Assert.Equal(WatchdogAction.Restart, Decide(ServiceControllerStatus.Running, aliveMinAgo: 6));

        [Fact]
        public void NoAliveFile_CountsFromProcessStart()
        {
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.Running, startedMinAgo: 2, aliveMinAgo: null));
            Assert.Equal(WatchdogAction.Restart, Decide(ServiceControllerStatus.Running, startedMinAgo: 6, aliveMinAgo: null));
        }

        [Fact]
        public void JustRestarted_GetsTheFullWindow_EvenWithAnOldAliveFile() =>
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.Running, startedMinAgo: 1, aliveMinAgo: 30));

        [Fact]
        public void StuckPendingStates_AreRestartedWhenStale()
        {
            Assert.Equal(WatchdogAction.Restart, Decide(ServiceControllerStatus.StopPending, aliveMinAgo: 30));
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.StopPending, aliveMinAgo: 1));
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.StartPending, startedMinAgo: 1, aliveMinAgo: null));
        }

        [Fact]
        public void NoProcess_IsLeftToTheScm() =>
            Assert.Equal(WatchdogAction.None, WatchdogPolicy.Decide(ServiceControllerStatus.StartPending, Now, null, null, false, null));

        [Fact]
        public void InstallOrRecentUpgrade_SuspendsTheWatchdog()
        {
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.Stopped, installing: true));
            Assert.Equal(WatchdogAction.None, Decide(ServiceControllerStatus.Stopped, markerMinAgo: 5));
            Assert.Equal(WatchdogAction.Start, Decide(ServiceControllerStatus.Stopped, markerMinAgo: 40)); // an abandoned marker no longer blocks
        }

        [Fact]
        public void Touch_WritesTheAliveFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rh-alive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var paths = new AgentPaths(dir);
                Assert.Null(Liveness.LastTouchUtc(paths));
                Liveness.Touch(paths);
                Assert.True(DateTime.UtcNow - Liveness.LastTouchUtc(paths).Value < TimeSpan.FromMinutes(1));
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
