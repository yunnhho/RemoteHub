using System;
using System.Globalization;
using System.IO;

namespace RemoteHub.Agent.Helper
{
    /// <summary>%ProgramData%\RemoteHub\logs\helper-YYYYMMDD.log. Never throws.</summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        public static string Directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub", "logs");

        public static void Info(string message) { Write("INFO", message); }
        public static void Warn(string message) { Write("WARN", message); }
        public static void Error(string message, Exception ex) { Write("ERROR", message + ": " + ex); }

        private static void Write(string level, string message)
        {
            var now = DateTime.Now;
            string line = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + level + "] [" + System.Diagnostics.Process.GetCurrentProcess().Id + "] " + message + Environment.NewLine;
            try
            {
                lock (Gate)
                {
                    System.IO.Directory.CreateDirectory(Directory);
                    File.AppendAllText(Path.Combine(Directory, "helper-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"), line);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
