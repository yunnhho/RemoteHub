using System;
using System.Diagnostics.CodeAnalysis;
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
        /// --write-config url pin code proxy   MSI: write agent.json (empty url keeps existing)
        /// --verify-password &lt;pw&gt;   exit 0 if pw matches protect.dat (or no protection set), else 1 (MSI uninstall custom action)
        /// </summary>
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--write-config")
            {
                string A(int i) { return args.Length > i ? args[i] : ""; }
                AgentSettings.WriteConfig(AgentPaths.Default.AgentJson, A(1), A(2), A(3), A(4));
                return 0;
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var paths = AgentPaths.Default;
            if (args.Length > 0 && args[0] == "--verify-password")
                return ProtectionStore.Verify(paths.ProtectDat, args.Length > 1 ? args[1] : "") ? 0 : 1;

            Log.Init(paths.LogDir);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("unhandled", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error("unobserved task", e.Exception); e.SetObserved(); };

            if (args.Length > 0 && args[0] == "--console")
            {
                Log.EchoToConsole = true;
                using (var cts = new CancellationTokenSource())
                {
                    Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };
                    Log.Info("RemoteHub Agent " + HeartbeatCollector.AgentVersion + " (console mode)");
                    new AgentHost(paths).RunAsync(cts.Token).GetAwaiter().GetResult();
                }
                return 0;
            }
            ServiceBase.Run(new AgentService(paths));
            return 0;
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
            _run = Task.Run(() => new AgentHost(_paths).RunAsync(_cts.Token));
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
