using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteHub.Agent.Service
{
    [ExcludeFromCodeCoverage]
    public static class Program
    {
        public const string ServiceName = "RemoteHubAgent";

        /// <summary>
        /// (no args)                  run as Windows service
        /// --console                  run in the foreground for debugging (Ctrl+C to stop)
        /// --watchdog                 run as the RemoteHubAgentWatchdog service (see <see cref="WatchdogService"/>)
        /// --secure-data-dir          MSI (deferred, SYSTEM): lock %ProgramData%\RemoteHub (see <see cref="DataDir"/>); exit 1 on failure
        /// --secure-new-data-dir      same on a fresh install: a dir owned by somebody else or never locked is moved aside first
        /// --write-config url pin code proxy   MSI: write agent.json (empty url keeps existing; non-https url → exit 1)
        /// --verify-password "&lt;upgrading product code&gt;" "&lt;pw&gt;"   MSI uninstall CA: exit 0 if allowed (see <see cref="UninstallGuard"/>), else 1
        /// </summary>
        public static int Main(string[] args)
        {
            var paths = AgentPaths.Default;
            if (args.Length > 0 && (args[0] == "--secure-data-dir" || args[0] == "--secure-new-data-dir"))
            {
                string error;
                if (args[0] == "--secure-data-dir" ? DataDir.EnsureSecure(paths.BaseDir, out error) : DataDir.EnsureSecureNew(paths.BaseDir, out error)) return 0;
                Console.Error.WriteLine(error);
                return 1;
            }
            if (args.Length > 0 && args[0] == "--write-config")
            {
                string A(int i) { return args.Length > i ? args[i] : ""; }
                try { AgentSettings.WriteConfig(paths.AgentJson, A(1), A(2), A(3), A(4)); }
                catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return 1; }
                return 0;
            }
            if (args.Length > 0 && args[0] == "--verify-password")
            {
                // Raw command line, not argv: the password may contain quotes or end with a backslash (L4).
                string upgrading, password;
                if (!UninstallGuard.TryParseCommandLine(Environment.CommandLine, out upgrading, out password)) return 1;
                return UninstallGuard.Allow(paths, upgrading, password, DateTime.UtcNow) ? 0 : 1;
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("unhandled", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error("unobserved task", e.Exception); e.SetObserved(); };

            if (args.Length > 0 && args[0] == "--watchdog")
            {
                ServiceBase.Run(new WatchdogService(paths));
                return 0;
            }
            if (args.Length > 0 && args[0] == "--console")
            {
                Log.EchoToConsole = true;
                using (var cts = new CancellationTokenSource())
                {
                    Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };
                    Log.Info("RemoteHub Agent " + HeartbeatCollector.AgentVersion + " (console mode)");
                    RunAgentAsync(paths, msg => { }, cts.Token).GetAwaiter().GetResult();
                }
                return 0;
            }
            ServiceBase.Run(new AgentService(paths));
            return 0;
        }

        /// <summary>
        /// H3: secure the data dir before anything reads or writes it (logs, agent.json, device.dat, protect.dat, updates).
        /// While it cannot be made safe the agent does not connect at all (so no enrollment, config writes or updates) and retries every 60s.
        /// </summary>
        public static async Task RunAgentAsync(AgentPaths paths, Action<string> reportError, CancellationToken ct)
        {
            string error;
            while (!DataDir.EnsureSecure(paths.BaseDir, out error))
            {
                Log.Error(error + " - agent disabled until it can be secured (retry in 60s)");
                Liveness.Touch(paths); // waiting on purpose, not hung
                reportError(error);
                try { await Task.Delay(Backoff.Max, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            Log.Init(paths.LogDir);
            var interrupted = InterruptedUpdate(paths, HeartbeatCollector.AgentVersion);
            if (interrupted == null && WatchdogService.MsiInstalling()) _ = Task.Run(() => DeleteMarkerAfterInstallAsync(paths, ct));
            else if (File.Exists(paths.UpgradeMarker)) File.Delete(paths.UpgradeMarker); // a finished (or abandoned) upgrade must not keep exempting uninstall
            Updater.TryDeleteDir(paths.UpdateDir); // packages left behind when an upgrade stopped us mid-wait
            await new AgentHost(paths, interrupted).RunAsync(ct).ConfigureAwait(false);
        }

        /// <summary>The installer that started this version can still roll it back: the old version then needs the marker to know.</summary>
        private static async Task DeleteMarkerAfterInstallAsync(AgentPaths paths, CancellationToken ct)
        {
            try
            {
                var written = File.GetLastWriteTimeUtc(paths.UpgradeMarker);
                while (WatchdogService.MsiInstalling()) await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (File.GetLastWriteTimeUtc(paths.UpgradeMarker) == written) File.Delete(paths.UpgradeMarker); // else: of the next update
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Warn("cannot delete " + paths.UpgradeMarker, ex); } // it expires after 30 minutes
        }

        /// <summary>
        /// The version whose installation stopped the last run of this service although the old version is running again (rolled back,
        /// or the PC went down meanwhile). Null = there was none, or it worked.
        /// </summary>
        internal static string InterruptedUpdate(AgentPaths paths, string currentVersion)
        {
            if (!File.Exists(paths.UpgradeMarker)) return null;
            var version = File.ReadAllText(paths.UpgradeMarker).Trim(); // a time stamp in 1.0.8 and older: not newer
            return Updater.IsNewer(version, currentVersion) ? version : null;
        }
    }

    [ExcludeFromCodeCoverage]
    public sealed class AgentService : ServiceBase
    {
        private readonly AgentPaths _paths;
        private CancellationTokenSource _cts;
        private Task _run;

        public AgentService(AgentPaths paths)
        {
            _paths = paths;
            ServiceName = Program.ServiceName;
            CanStop = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            Log.Info("RemoteHub Agent " + HeartbeatCollector.AgentVersion + " starting");
            try { SystemControl.HardenServiceDacl(ServiceName); }
            catch (Exception ex) { Log.Warn("service DACL hardening failed", ex); }
            _cts = new CancellationTokenSource();
            _run = Task.Run(() => Program.RunAgentAsync(_paths, msg => EventLog.WriteEntry(msg, EventLogEntryType.Error), _cts.Token));
        }

        protected override void OnStop() { Shutdown(); }

        protected override void OnShutdown() { Shutdown(); }

        private void Shutdown()
        {
            Log.Info("RemoteHub Agent stopping");
            if (_cts == null) return;
            _cts.Cancel();
            if (_run != null && !_run.Wait(TimeSpan.FromSeconds(10))) Log.Warn("agent host did not stop within 10s");
        }
    }
}
