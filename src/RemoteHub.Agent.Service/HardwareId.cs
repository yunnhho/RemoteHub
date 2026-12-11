using System;
using System.Management;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Hardware fingerprint sent with the /ws/agent handshake so the server can refuse a cloned PC (same device token on
    /// other hardware). SHA-256 hex of the SMBIOS UUID + BIOS serial; vendor placeholder values are ignored.
    /// </summary>
    public static class HardwareId
    {
        public const string Header = "X-RemoteHub-Hardware-Id";

        /// <summary>WMI can fail right after boot (service not ready): a few tries before connecting without the header.</summary>
        internal const int ReadAttempts = 3;
        internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

        private static readonly object Gate = new object();
        private static bool _known;
        private static string _value;

        /// <summary>
        /// The fingerprint, or null when firmware gives nothing usable (the server then skips the check and flags the
        /// device). A WMI error is not remembered: the next connection attempt reads again.
        /// </summary>
        public static string Value
        {
            get
            {
                lock (Gate)
                {
                    if (_known) return _value;
                    string value;
                    if (!TryRead(Read, ReadAttempts, RetryDelay, out value)) return null;
                    _value = value;
                    _known = true;
                    return _value;
                }
            }
        }

        /// <summary>False when every attempt threw; true with the value (null = firmware has no usable id) otherwise.</summary>
        internal static bool TryRead(Func<string> read, int attempts, TimeSpan delay, out string value)
        {
            for (var i = 1; i <= attempts; i++)
            {
                try
                {
                    value = read();
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Warn("hardware id unavailable (attempt " + i + "/" + attempts + ")", ex);
                    if (i < attempts) System.Threading.Thread.Sleep(delay);
                }
            }
            value = null;
            return false;
        }

        /// <summary>Null when both inputs are missing or placeholders.</summary>
        public static string Compute(string uuid, string serial)
        {
            uuid = Clean(uuid);
            serial = Clean(serial);
            if (uuid.Length == 0 && serial.Length == 0) return null;
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(uuid.ToUpperInvariant() + "|" + serial.ToUpperInvariant()));
                var sb = new StringBuilder(64);
                foreach (var b in hash) sb.Append(b.ToString("X2"));
                return sb.ToString();
            }
        }

        internal static string Clean(string value)
        {
            var v = (value ?? "").Trim();
            if (v.Length == 0) return "";
            var digits = v.Replace("-", "");
            if (digits.Trim('0').Length == 0 || digits.Trim('F', 'f').Length == 0) return ""; // all-zero / all-FF UUID
            var lower = v.ToLowerInvariant().TrimEnd('.');
            foreach (var junk in new[] { "none", "o.e.m", "oem", "n/a", "na", "0", "default" })
                if (lower == junk) return "";
            foreach (var junk in new[] { "to be filled", "default string", "system serial number", "not specified", "not applicable" })
                if (lower.Contains(junk)) return "";
            return v;
        }

        private static string Read()
        {
            return Compute(Wmi("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID"),
                           Wmi("SELECT SerialNumber FROM Win32_BIOS", "SerialNumber"));
        }

        private static string Wmi(string query, string property)
        {
            using (var searcher = new ManagementObjectSearcher(query))
            using (var results = searcher.Get())
                foreach (ManagementBaseObject o in results)
                    using (o) return Convert.ToString(o[property]);
            return "";
        }
    }
}
