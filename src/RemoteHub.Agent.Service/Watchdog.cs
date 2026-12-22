using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Management;
using System.Security.AccessControl;
using System.ServiceProcess;
using System.Threading;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// The agent's proof of life: it touches <see cref="AgentPaths.AliveFile"/> on every heartbeat (10 s) and on every
    /// reconnect attempt (at most 60 s apart), so a stale file means its loop is stuck, not that the network is down.
    /// </summary>
    public static class Liveness
    {
        public static void Touch(AgentPaths paths)
        {
            try { File.WriteAllText(paths.AliveFile, ""); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static DateTime? LastTouchUtc(AgentPaths paths) =>
            File.Exists(paths.AliveFile) ? File.GetLastWriteTimeUtc(paths.AliveFile) : (DateTime?)null;
    }

    public enum WatchdogAction { None, Start, Restart }

    /// <summary>What the watchdog service does about RemoteHubAgent on each check.</summary>
    public static class WatchdogPolicy
    {
        public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
        /// <summary>No proof of life for this long = hung. Far above the 60 s reconnect backoff plus connect timeouts.</summary>
        public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
        /// <summary>A service-initiated upgrade stops the agent before msiexec takes the install mutex: leave it alone meanwhile.</summary>
        public static readonly TimeSpan UpgradeGrace = TimeSpan.FromMinutes(30);

        public static WatchdogAction Decide(ServiceControllerStatus status, DateTime nowUtc, DateTime? processStartUtc, DateTime? aliveUtc,
            bool installing, DateTime? upgradeMarkerUtc)
        {
            if (installing || (upgradeMarkerUtc is DateTime m && nowUtc - m < UpgradeGrace)) return WatchdogAction.None;
            if (status == ServiceControllerStatus.Stopped) return WatchdogAction.Start;
            // Running, or stuck in StartPending/StopPending (a hung OnStop): the same staleness test. No process = SCM is between states.
            if (processStartUtc == null || status == ServiceControllerStatus.Paused || status == ServiceControllerStatus.PausePending
                || status == ServiceControllerStatus.ContinuePending) return WatchdogAction.None;
            // Judge from the later of process start and last touch: a just-restarted agent gets the full window to prove itself.
            var since = aliveUtc is DateTime a && a > processStartUtc.Value ? a : processStartUtc.Value;
            return nowUtc - since > StaleAfter ? WatchdogAction.Restart : WatchdogAction.None;
        }
    }

    /// <summary>Second service (same exe, --watchdog): starts RemoteHubAgent when stopped and kills/restarts it when hung.</summary>
    [ExcludeFromCodeCoverage]
    public sealed class WatchdogService : ServiceBase
    {
        public const string Name = "RemoteHubAgentWatchdog";
        private readonly AgentPaths _paths;
        private Timer _timer;
        private int _busy;
        /// <summary>A restart needs two stale checks in a row: right after sleep/resume the agent has not had its first heartbeat yet.</summary>
        private bool _staleLastCheck;

        public WatchdogService(AgentPaths paths)
        {
            _paths = paths;
            ServiceName = Name;
            CanStop = true;
        }

        protected override void OnStart(string[] args)
        {
            try { SystemControl.HardenServiceDacl(ServiceName); }
            catch (Exception ex) { SafeLog("service DACL hardening failed: " + ex.Message, EventLogEntryType.Warning); }
            _timer = new Timer(_ => Check(), null, WatchdogPolicy.CheckInterval, WatchdogPolicy.CheckInterval);
        }

        protected override void OnStop() { _timer?.Dispose(); }

        private void Check()
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1) return; // a restart can outlast one interval
            try
            {
                using (var sc = new ServiceController(Program.ServiceName))
                using (var proc = AgentProcess())
                {
                    var action = WatchdogPolicy.Decide(sc.Status, DateTime.UtcNow, StartTimeUtc(proc), Liveness.LastTouchUtc(_paths),
                        MsiInstalling(), File.Exists(_paths.UpgradeMarker) ? File.GetLastWriteTimeUtc(_paths.UpgradeMarker) : (DateTime?)null);
                    var stale = action == WatchdogAction.Restart;
                    var confirmed = stale && _staleLastCheck;
                    _staleLastCheck = stale && !confirmed;
                    if (action == WatchdogAction.None || (stale && !confirmed)) return;
                    if (stale)
                    {
                        SafeLog("RemoteHubAgent has shown no sign of life for " + WatchdogPolicy.StaleAfter.TotalMinutes
                            + " minutes: killing process " + proc.Id + " and starting it again.", EventLogEntryType.Warning);
                        proc.Kill(); // the same Process object whose start time was judged: no PID reuse
                        proc.WaitForExit(10000);
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                    }
                    else SafeLog("RemoteHubAgent was stopped: starting it.", EventLogEntryType.Warning);
                    sc.Start();
                }
            }
            catch (Exception ex) { SafeLog("watchdog check failed: " + ex.Message, EventLogEntryType.Error); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        /// <summary>An event log that is full or unavailable must not crash the timer thread.</summary>
        private void SafeLog(string message, EventLogEntryType type)
        {
            try { EventLog.WriteEntry(message, type); }
            catch (Exception) { }
        }

        private static Process AgentProcess()
        {
            using (var s = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Service WHERE Name='" + Program.ServiceName + "'"))
                foreach (ManagementObject o in s.Get())
                {
                    var pid = Convert.ToInt32(o["ProcessId"]);
                    if (pid <= 0) return null;
                    try { return Process.GetProcessById(pid); }
                    catch (ArgumentException) { return null; } // exited meanwhile
                }
            return null;
        }

        private static DateTime? StartTimeUtc(Process p)
        {
            if (p == null) return null;
            try { return p.StartTime.ToUniversalTime(); }
            catch (InvalidOperationException) { return null; } // exited meanwhile
        }

        /// <summary>Windows Installer holds this mutex while any install runs (also our own upgrade/uninstall stopping the agent).</summary>
        internal static bool MsiInstalling()
        {
            Mutex m;
            // Synchronize only: asking for more (the default) could be denied and silently read as "not installing".
            if (!Mutex.TryOpenExisting(@"Global\_MSIExecute", MutexRights.Synchronize, out m)) return false;
            m.Dispose();
            return true;
        }
    }
}
