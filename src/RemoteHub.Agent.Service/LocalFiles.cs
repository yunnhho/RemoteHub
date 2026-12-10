using System;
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
        public string LogDir { get { return Path.Combine(BaseDir, "logs"); } }
        public string UpdateDir { get { return Path.Combine(BaseDir, "updates"); } }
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
            Uri uri;
            if (s.ServerUrl == null || !Uri.TryCreate(s.ServerUrl, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                throw new InvalidDataException("agent.json serverUrl missing or not http(s)");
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
        public static bool WriteConfig(string path, string serverUrl, string certPin, string enrollCode, string proxy)
        {
            if (string.IsNullOrWhiteSpace(serverUrl)) return false;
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

        internal static void AtomicWrite(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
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

    /// <summary>protect.dat: the uninstall/stop protection hash pushed by AgentConfig. Missing/empty = no protection.</summary>
    public static class ProtectionStore
    {
        public static void Save(string path, string hash)
        {
            if (string.IsNullOrEmpty(hash))
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            AgentSettings.AtomicWrite(path, Encoding.ASCII.GetBytes(hash));
        }

        /// <summary>True when no hash is stored (protection off) or the password matches.</summary>
        public static bool Verify(string path, string password)
        {
            var hash = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return hash.Length == 0 || Pbkdf2.Verify(password ?? "", hash);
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
