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

        private static readonly Lazy<string> Current = new Lazy<string>(Read);

        /// <summary>The fingerprint, or null when firmware gives nothing usable (the server then skips the check).</summary>
        public static string Value { get { return Current.Value; } }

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
            try
            {
                return Compute(Wmi("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID"),
                               Wmi("SELECT SerialNumber FROM Win32_BIOS", "SerialNumber"));
            }
            catch (Exception ex)
            {
                Log.Warn("hardware id unavailable", ex);
                return null;
            }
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
