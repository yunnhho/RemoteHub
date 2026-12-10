using System;
using System.Globalization;
using System.IO;

namespace RemoteHub.Agent.Service
{
    /// <summary>Tiny daily-file logger: &lt;dir&gt;\yyyy-MM-dd.log, files older than <see cref="KeepDays"/> are deleted.</summary>
    public static class Log
    {
        public const int KeepDays = 7;
        private static readonly object Sync = new object();
        private static string _dir;
        private static string _currentDay;

        public static bool EchoToConsole { get; set; }

        public static void Init(string directory)
        {
            lock (Sync)
            {
                _dir = directory;
                _currentDay = null;
            }
        }

        public static void Info(string message) { Write("INFO", message, null); }
        public static void Warn(string message, Exception ex = null) { Write("WARN", message, ex); }
        public static void Error(string message, Exception ex = null) { Write("ERROR", message, ex); }

        private static void Write(string level, string message, Exception ex)
        {
            var now = DateTime.Now;
            var line = now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + level + " " + message
                + (ex == null ? "" : " | " + ex.GetType().Name + ": " + ex.Message);
            lock (Sync)
            {
                if (EchoToConsole) Console.WriteLine(line);
                if (_dir == null) return;
                try
                {
                    var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (day != _currentDay)
                    {
                        Directory.CreateDirectory(_dir);
                        DeleteOld(_dir, now);
                        _currentDay = day;
                    }
                    File.AppendAllText(Path.Combine(_dir, day + ".log"), line + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Deletes *.log files whose date name is older than KeepDays before <paramref name="now"/>.</summary>
        public static void DeleteOld(string dir, DateTime now)
        {
            foreach (var file in Directory.GetFiles(dir, "*.log"))
            {
                DateTime day;
                if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
                    continue;
                if (day < now.Date.AddDays(-KeepDays + 1))
                {
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
