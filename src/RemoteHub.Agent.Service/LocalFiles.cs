using System;
using RemoteHub.Protocol.Transport;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace RemoteHub.Agent.Service
{
    /// <summary>Paths under %ProgramData%\RemoteHub (DESIGN "Agent 로컬 파일"). Base dir is injectable for tests.</summary>
    public sealed class AgentPaths
    {
        public AgentPaths(string baseDir) { BaseDir = baseDir; }

        public static AgentPaths Default
        {
            get { return new AgentPaths(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub")); }
        }

        public string BaseDir { get; private set; }
        public string AgentJson { get { return Path.Combine(BaseDir, "agent.json"); } }
        public string DeviceDat { get { return Path.Combine(BaseDir, "device.dat"); } }
        public string ProtectDat { get { return Path.Combine(BaseDir, "protect.dat"); } }
        /// <summary>Result of the last connection attempt, see <see cref="AgentStatus"/>.</summary>
        public string StatusJson { get { return Path.Combine(BaseDir, "status.json"); } }
        /// <summary>Touched while the agent loop runs; watched by <see cref="WatchdogService"/>.</summary>
        public string AliveFile { get { return Path.Combine(BaseDir, "alive"); } }
        public string LogDir { get { return Path.Combine(BaseDir, "logs"); } }
        public string UpdateDir { get { return Path.Combine(BaseDir, "updates"); } }
        /// <summary>Unfinished upload parts, see <see cref="PartRegistry"/>.</summary>
        public string PartsList { get { return Path.Combine(BaseDir, "parts.txt"); } }
        /// <summary>See <see cref="UpdateFailures"/>.</summary>
        public string UpdateFailureJson { get { return Path.Combine(BaseDir, "update-failure.json"); } }
        /// <summary>The offered version, written by <see cref="Updater.Install"/> right before msiexec; lets the old package's uninstall password check pass during a service-initiated upgrade.</summary>
        public string UpgradeMarker { get { return Path.Combine(BaseDir, "upgrade.pending"); } }
    }

    internal static class Json
    {
        public static string Serialize(object value) { return new JavaScriptSerializer().Serialize(value); }

        public static Dictionary<string, object> Parse(string json)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json) ?? new Dictionary<string, object>();
        }

        public static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return null;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }
    }

    /// <summary>agent.json: {serverUrl, certPin, enrollCode?, proxy?}. Written by the MSI.</summary>
    public sealed class AgentSettings
    {
        public string ServerUrl { get; set; }
        public string CertPin { get; set; }
        public string EnrollCode { get; set; }
        public string Proxy { get; set; }

        public Uri ProxyUri { get { return string.IsNullOrEmpty(Proxy) ? null : new Uri(Proxy); } }

        /// <summary>Tests only: lets <see cref="Load"/> accept http:// so loopback HttpListener servers work. Production never sets it.</summary>
        internal static bool AllowInsecureForTests;

        /// <summary>Absolute https URL (http only when <paramref name="allowHttp"/>): device/session tokens are sent to it.</summary>
        public static bool IsAllowedServerUrl(string url, bool allowHttp)
        {
            Uri uri;
            return url != null && Uri.TryCreate(url, UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp));
        }

        /// <exception cref="InvalidDataException">missing file / bad JSON / bad serverUrl</exception>
        public static AgentSettings Load(string path)
        {
            if (!File.Exists(path)) throw new InvalidDataException("agent.json not found: " + path);
            Dictionary<string, object> d;
            try { d = Json.Parse(File.ReadAllText(path)); }
            catch (ArgumentException ex) { throw new InvalidDataException("agent.json is not valid JSON", ex); }
            var s = new AgentSettings
            {
                ServerUrl = Json.GetString(d, "serverUrl"),
                CertPin = Json.GetString(d, "certPin"),
                EnrollCode = Json.GetString(d, "enrollCode"),
                Proxy = Json.GetString(d, "proxy"),
            };
            if (!IsAllowedServerUrl(s.ServerUrl, AllowInsecureForTests))
                throw new InvalidDataException("agent.json serverUrl missing or not https");
            s.ServerUrl = s.ServerUrl.TrimEnd('/');
            Uri proxy;
            if (s.Proxy != null && !Uri.TryCreate(s.Proxy, UriKind.Absolute, out proxy))
                throw new InvalidDataException("agent.json proxy is not an absolute URL");
            return s;
        }

        public void Save(string path)
        {
            var d = new Dictionary<string, object> { { "serverUrl", ServerUrl }, { "certPin", CertPin ?? "" } };
            if (!string.IsNullOrEmpty(EnrollCode)) d["enrollCode"] = EnrollCode;
            if (!string.IsNullOrEmpty(Proxy)) d["proxy"] = Proxy;
            AtomicWrite(path, Encoding.UTF8.GetBytes(Json.Serialize(d)));
        }

        /// <summary>MSI helper: writes agent.json from installer properties. Empty serverUrl keeps an existing file (upgrade). Returns false when nothing was written.</summary>
        /// <exception cref="InvalidDataException">serverUrl is not https, or no certificate pin (fresh install)</exception>
        public static bool WriteConfig(string path, string serverUrl, string certPin, string enrollCode, string proxy)
        {
            if (string.IsNullOrWhiteSpace(serverUrl)) return false;
            if (!IsAllowedServerUrl(serverUrl.Trim(), false)) throw new InvalidDataException("SERVER_URL must be an absolute https URL");
            // Windows 7 PCs often lack current root CAs, so system validation is not a fallback to rely on.
            if (CertPinning.ParsePins(certPin).Length == 0) throw new InvalidDataException("CERT_PIN is required (SHA-256 of the server certificate)");
            new AgentSettings { ServerUrl = serverUrl.Trim(), CertPin = certPin, EnrollCode = enrollCode, Proxy = proxy }.Save(path);
            return true;
        }

        /// <summary>https://host:port + "/ws/agent" → wss://host:port/ws/agent</summary>
        public Uri WsUri(string pathAndQuery)
        {
            var b = new UriBuilder(ServerUrl + pathAndQuery);
            b.Scheme = b.Scheme == "http" ? "ws" : "wss";
            return b.Uri;
        }

        /// <summary>Writes to an unpredictable temp file in the same dir (CreateNew: never reuses a planted object), then swaps it in.</summary>
        internal static void AtomicWrite(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    f.Write(data, 0, data.Length);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
    }

    public sealed class DeviceCredentials
    {
        public DeviceCredentials(string deviceId, string deviceToken)
        {
            DeviceId = deviceId;
            DeviceToken = deviceToken;
        }

        public string DeviceId { get; private set; }
        public string DeviceToken { get; private set; }
    }

    /// <summary>device.dat: DPAPI (LocalMachine) encrypted {deviceId, deviceToken}.</summary>
    public static class DeviceStore
    {
        private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("RemoteHub.Agent.device");

        /// <summary>Null when missing or unreadable (e.g. copied from another machine).</summary>
        public static DeviceCredentials Load(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.LocalMachine);
                var d = Json.Parse(Encoding.UTF8.GetString(plain));
                var id = Json.GetString(d, "deviceId");
                var token = Json.GetString(d, "deviceToken");
                return id == null || token == null ? null : new DeviceCredentials(id, token);
            }
            catch (CryptographicException ex) { Log.Warn("device.dat unreadable", ex); }
            catch (ArgumentException ex) { Log.Warn("device.dat corrupt", ex); }
            return null;
        }

        public static void Save(string path, DeviceCredentials creds)
        {
            var json = Json.Serialize(new Dictionary<string, object> { { "deviceId", creds.DeviceId }, { "deviceToken", creds.DeviceToken } });
            AgentSettings.AtomicWrite(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.LocalMachine));
        }
    }

    /// <summary>
    /// protect.dat: the uninstall protection hash pushed by AgentConfig, or <see cref="NoProtection"/> when the server sent none.
    /// Always written on AgentConfig, so a missing file on an enrolled device (device.dat present) means tampering → fail closed.
    /// </summary>
    public static class ProtectionStore
    {
        public const string NoProtection = "none";

        public static void Save(string path, string hash)
        {
            AgentSettings.AtomicWrite(path, Encoding.ASCII.GetBytes(string.IsNullOrEmpty(hash) ? NoProtection : hash));
        }

        /// <summary>True when the password matches, protection is explicitly off, or the device was never enrolled (no device.dat).</summary>
        public static bool Verify(string protectPath, string deviceDatPath, string password)
        {
            if (!File.Exists(protectPath)) return !File.Exists(deviceDatPath);
            var hash = File.ReadAllText(protectPath).Trim();
            return hash == NoProtection || Pbkdf2.Verify(password ?? "", hash);
        }
    }

    /// <summary>
    /// MSI uninstall check (AG-07). CA command line: <c>--verify-password "[UPGRADINGPRODUCTCODE]" "[UNINSTALL_PASSWORD]"</c>.
    /// UPGRADINGPRODUCTCODE is a public property (anyone can pass it to msiexec /x), so it only exempts the password when the
    /// service itself started the upgrade moments ago (<see cref="AgentPaths.UpgradeMarker"/>, SYSTEM/Administrators-only dir).
    /// </summary>
    public static class UninstallGuard
    {
        public static readonly TimeSpan MarkerLifetime = TimeSpan.FromMinutes(30);
        private const string Prefix = "--verify-password \"";

        /// <summary>
        /// The check runs with the caller's token. When that token may not read the data dir (window opened without elevation), File.Exists
        /// says false for everything and the PC looks never enrolled, so the dir is read first: unreadable → refuse.
        /// </summary>
        public static bool Allow(AgentPaths paths, string upgradingProductCode, string password, DateTime utcNow)
        {
            try { Directory.GetFileSystemEntries(paths.BaseDir); }
            catch (DirectoryNotFoundException) { } // never installed, or removed by an administrator
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return false; }
            Guid pc;
            if (!string.IsNullOrEmpty(upgradingProductCode) && Guid.TryParse(upgradingProductCode, out pc) && File.Exists(paths.UpgradeMarker))
            {
                var age = utcNow - File.GetLastWriteTimeUtc(paths.UpgradeMarker);
                if (age >= TimeSpan.Zero && age < MarkerLifetime) return true;
            }
            return ProtectionStore.Verify(paths.ProtectDat, paths.DeviceDat, password);
        }

        /// <summary>
        /// Reads the two quoted values from the raw command line instead of argv: the password is the last argument and is taken
        /// verbatim up to the final quote, so quotes and trailing backslashes (which break CommandLineToArgvW) survive.
        /// </summary>
        public static bool TryParseCommandLine(string commandLine, out string upgradingProductCode, out string password)
        {
            upgradingProductCode = password = null;
            int start = (commandLine ?? "").IndexOf(Prefix, StringComparison.Ordinal);
            if (start < 0) return false;
            var rest = commandLine.Substring(start + Prefix.Length).TrimEnd();
            int sep = rest.IndexOf("\" \"", StringComparison.Ordinal);
            if (sep < 0 || !rest.EndsWith("\"", StringComparison.Ordinal) || rest.Length < sep + 4) return false;
            upgradingProductCode = rest.Substring(0, sep);
            password = rest.Substring(sep + 3, rest.Length - sep - 4);
            return true;
        }
    }

    /// <summary>Verifies "pbkdf2-sha256$&lt;iter&gt;$&lt;salt b64&gt;$&lt;hash b64&gt;" (password UTF-8, same as server).</summary>
    public static class Pbkdf2
    {
        private const int MaxIterations = 10000000;

        public static bool Verify(string password, string encoded)
        {
            if (password == null || string.IsNullOrEmpty(encoded)) return false;
            var parts = encoded.Split('$');
            int iterations;
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha256"
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
                || iterations < 1 || iterations > MaxIterations)
                return false;
            byte[] salt, expected;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                expected = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException) { return false; }
            if (salt.Length < 8 || expected.Length == 0) return false; // .NET Framework rejects salts < 8 bytes
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256))
                return FixedTimeEquals(kdf.GetBytes(expected.Length), expected);
        }

        public static string Hash(string password, byte[] salt, int iterations)
        {
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256))
                return "pbkdf2-sha256$" + iterations.ToString(CultureInfo.InvariantCulture) + "$"
                    + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(kdf.GetBytes(32));
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    /// <summary>Reconnect delay: 1s doubling to 60s, ±20% jitter. 401 (revoked token) → flat 60s.</summary>
    public sealed class Backoff
    {
        public static readonly TimeSpan Min = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan Max = TimeSpan.FromSeconds(60);
        private const double Jitter = 0.2;
        private readonly Random _random;
        private int _attempt;

        public Backoff(Random random = null) { _random = random ?? new Random(); }

        public void Reset() { _attempt = 0; }

        public TimeSpan Next(bool unauthorized = false)
        {
            double baseSec = unauthorized ? Max.TotalSeconds : Math.Min(Max.TotalSeconds, Min.TotalSeconds * Math.Pow(2, Math.Min(_attempt, 10)));
            _attempt++;
            double factor = 1 + Jitter * (2 * _random.NextDouble() - 1);
            return TimeSpan.FromSeconds(baseSec * factor);
        }
    }
}
