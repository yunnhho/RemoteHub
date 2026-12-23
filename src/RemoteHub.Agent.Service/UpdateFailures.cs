using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// The last failed update, sent to the server with every heartbeat. Kept in a file: an installation that fails half-way is rolled
    /// back by Windows Installer, which restarts this service, and without the file the server's next offer would start it again at once.
    /// </summary>
    internal sealed class UpdateFailures
    {
        /// <summary>Values of <see cref="UpdateFailure.Stage"/>.</summary>
        public const string Download = "download", Verify = "verify", Install = "install";

        /// <summary>Failures of one version before giving up on it until a later connection or a newer release.</summary>
        public const int Limit = 5;
        /// <summary>Time between two tries, e.g. for msiexec 1618 (another installation is running).</summary>
        public static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);

        private readonly object _sync = new object();
        private readonly string _path;
        private UpdateFailure _last; // never changed in place: heartbeats share it
        private int _sinceNewChance;

        /// <param name="retryDelay">Shorter in tests; default <see cref="RetryDelay"/>.</param>
        public UpdateFailures(string path, string currentVersion, TimeSpan? retryDelay = null)
        {
            _path = path;
            Delay = retryDelay ?? RetryDelay;
            _last = Load();
            // Updated in the meantime. The file stays: this version may still be rolled back, and the old one has to go on counting.
            if (_last != null && !Updater.IsNewer(_last.Version, currentVersion)) _last = null;
        }

        public TimeSpan Delay { get; private set; }

        /// <summary>For the heartbeat; null = no failure.</summary>
        public UpdateFailure Last { get { lock (_sync) return _last; } }

        public bool GaveUp(string version) { lock (_sync) return IsLast(version) && _last.GaveUp; }

        /// <summary>Zero unless this version failed less than <see cref="RetryDelay"/> ago, even before a restart.</summary>
        public TimeSpan WaitBeforeRetry(string version, DateTime nowUtc)
        {
            lock (_sync)
            {
                if (!IsLast(version)) return TimeSpan.Zero;
                var wait = Delay - Age(nowUtc);
                return wait > TimeSpan.Zero && wait <= Delay ? wait : TimeSpan.Zero; // longer: the clock was set back
            }
        }

        /// <param name="code">Exit code of msiexec, 0 = none or unknown.</param>
        public void Record(string version, string stage, int code, DateTime nowUtc)
        {
            lock (_sync)
            {
                var same = IsLast(version);
                _sinceNewChance = same ? _sinceNewChance + 1 : 1;
                _last = new UpdateFailure
                {
                    Version = version, Stage = stage, Code = code, Attempts = same ? _last.Attempts + 1 : 1,
                    GaveUp = _sinceNewChance >= Limit, AtUnixMs = new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds(),
                };
                Save();
            }
        }

        /// <summary>Adds the exit code found after <see cref="Record"/>, unless another failure was recorded since.</summary>
        public void SetCode(string version, int code)
        {
            lock (_sync)
            {
                if (!IsLast(version) || _last.Code != 0 || code == 0) return;
                var next = _last.Clone();
                next.Code = code;
                _last = next;
                Save();
            }
        }

        /// <summary>
        /// A new connection gives a version that was given up another <see cref="Limit"/> tries, but not right after a failure:
        /// a rolled back installation reconnects by itself, and an unstable line would download the package again and again.
        /// </summary>
        public void NewChance(DateTime nowUtc)
        {
            lock (_sync)
            {
                if (_last == null || Age(nowUtc) < Delay) return;
                _sinceNewChance = 0;
                if (!_last.GaveUp) return;
                var next = _last.Clone();
                next.GaveUp = false;
                _last = next;
                Save();
            }
        }

        /// <summary>Exit code at the end of a verbose msiexec log; 0 when it is not there (yet).</summary>
        public static int ExitCodeFromLog(string path)
        {
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f, Encoding.Unicode, true))
                {
                    var m = Regex.Match(r.ReadToEnd(), @"MainEngineThread is returning (\d{1,9})", RegexOptions.RightToLeft);
                    return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return 0; }
        }

        private bool IsLast(string version) { return _last != null && _last.Version == version; }

        private TimeSpan Age(DateTime nowUtc) { return nowUtc - DateTimeOffset.FromUnixTimeMilliseconds(_last.AtUnixMs).UtcDateTime; }

        private UpdateFailure Load()
        {
            try
            {
                if (!File.Exists(_path)) return null;
                var d = Json.Parse(File.ReadAllText(_path));
                var f = new UpdateFailure
                {
                    Version = Json.GetString(d, "version") ?? "", Stage = Json.GetString(d, "stage") ?? "",
                    Code = Convert.ToInt32(d["code"], CultureInfo.InvariantCulture), Attempts = Convert.ToInt32(d["attempts"], CultureInfo.InvariantCulture),
                    GaveUp = Convert.ToBoolean(d["gaveUp"], CultureInfo.InvariantCulture), AtUnixMs = Convert.ToInt64(d["at"], CultureInfo.InvariantCulture),
                };
                _sinceNewChance = Convert.ToInt32(d["sinceNewChance"], CultureInfo.InvariantCulture);
                return f;
            }
            catch (Exception ex) // damaged file: only the count is lost
            {
                Log.Warn("cannot read " + _path, ex);
                return null;
            }
        }

        private void Save()
        {
            try
            {
                AgentSettings.AtomicWrite(_path, Encoding.UTF8.GetBytes(Json.Serialize(new Dictionary<string, object>
                {
                    { "version", _last.Version }, { "stage", _last.Stage }, { "code", _last.Code }, { "attempts", _last.Attempts },
                    { "gaveUp", _last.GaveUp }, { "at", _last.AtUnixMs }, { "sinceNewChance", _sinceNewChance },
                })));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Error("cannot save " + _path, ex); }
        }
    }
}
