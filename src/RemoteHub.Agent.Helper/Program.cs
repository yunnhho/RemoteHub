using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Windows.Forms;

namespace RemoteHub.Agent.Helper
{
    [ExcludeFromCodeCoverage] // process entry point
    internal static class Program
    {
        /// <summary>Exit codes: 0 ok, 1 runtime failure, 2 bad arguments.</summary>
        [STAThread]
        private static int Main(string[] args)
        {
            HelperOptions options;
            try { options = HelperOptions.Parse(args); }
            catch (ArgumentException ex)
            {
                Log.Warn("Bad arguments: " + ex.Message);
                return 2;
            }
            Environment.SetEnvironmentVariable(HelperOptions.TokenVariable, null); // read once; do not leave it in the process block
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Log.Error("UI thread exception", e.Exception);
            Log.Info("Helper start: " + options.Mode);
            try
            {
                switch (options.Mode)
                {
                    case HelperMode.Thumbnails:
                        return Thumbnails.RunAsync(options).GetAwaiter().GetResult();
                    case HelperMode.Bench:
                        return Bench.Run(options.BenchSeconds);
                    default:
                        var relay = new RelayContext(options);
                        Application.Run(relay);
                        return relay.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Helper failed", ex);
                return 1;
            }
        }
    }
}
