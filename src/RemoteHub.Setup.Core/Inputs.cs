using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace RemoteHub.Setup.Core
{
    public static class SetupJson
    {
        public static string Serialize(object value) { return new JavaScriptSerializer().Serialize(value); }

        /// <exception cref="ArgumentException">not JSON</exception>
        /// <exception cref="InvalidOperationException">JSON, but not an object</exception>
        public static Dictionary<string, object> Parse(string json)
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json) ?? new Dictionary<string, object>();
        }

        public static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture).Trim() : "";
        }
    }

    /// <summary>setup.json next to the client setup: {serverUrl, certPin, proxy}. Written by the server setup.</summary>
    public sealed class SetupConfig
    {
        public const string FileName = "setup.json";
        private const int PinLength = 64;

        public SetupConfig(string serverUrl, string certPin, string proxy)
        {
            ServerUrl = (serverUrl ?? "").Trim().TrimEnd('/');
            CertPin = (certPin ?? "").Replace(":", "").Replace(" ", "").ToUpperInvariant();
            Proxy = (proxy ?? "").Trim().TrimEnd('/');
        }

        public string ServerUrl { get; private set; }
        public string CertPin { get; private set; }
        public string Proxy { get; private set; }
        public Uri ServerUri { get { return new Uri(ServerUrl); } }
        public Uri ProxyUri { get { return Proxy.Length == 0 ? null : new Uri(Proxy); } }

        public SetupConfig WithProxy(string proxy) { return new SetupConfig(ServerUrl, CertPin, proxy); }

        /// <summary>Korean message, or null when valid. Valid values contain no quotes or spaces, so they are safe as msiexec arguments.</summary>
        public string Validate()
        {
            if (!IsPlainUrl(ServerUrl, "https")) return "서버 주소가 올바르지 않습니다. (https://서버이름:443 형식)";
            if (CertPin.Length != PinLength || !IsHex(CertPin)) return "인증서 지문이 올바르지 않습니다. (16진수 64자리)";
            if (Proxy.Length != 0 && !IsPlainUrl(Proxy, "http")) return "프록시 주소가 올바르지 않습니다. (http://주소:포트 형식)";
            return null;
        }

        /// <summary>Arguments of the installed Agent exe that replace its agent.json. Empty <paramref name="code"/>: the PC stays enrolled.</summary>
        public string WriteConfigArguments(string code)
        {
            return "--write-config \"" + ServerUrl + "\" \"" + CertPin + "\" \"" + code + "\" \"" + Proxy + "\"";
        }

        /// <summary>
        /// What to write into the agent.json of an enrolled PC that does not reach the server, or null when this file would change nothing.
        /// Keeps the PC's proxy, and its pin list when that already holds our pin (the server may have announced the next one).
        /// </summary>
        public SetupConfig ForInstalled(string state, string agentJson)
        {
            if (state != AgentStatusReader.CertMismatch && state != AgentStatusReader.Unreachable) return null;
            SetupConfig installed;
            try
            {
                var d = SetupJson.Parse(File.ReadAllText(agentJson, Encoding.UTF8));
                installed = new SetupConfig(SetupJson.GetString(d, "serverUrl"), SetupJson.GetString(d, "certPin"), SetupJson.GetString(d, "proxy"));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException) { return null; }
            var pinned = Array.IndexOf(installed.CertPin.Split(',', ';'), CertPin) >= 0;
            if (pinned && string.Equals(installed.ServerUrl, ServerUrl, StringComparison.OrdinalIgnoreCase)) return null;
            return new SetupConfig(ServerUrl, pinned ? installed.CertPin : CertPin, installed.Proxy);
        }

        /// <exception cref="InvalidDataException">Korean message for the user</exception>
        public static SetupConfig Load(string path)
        {
            if (!File.Exists(path)) throw new InvalidDataException("설치 정보 파일(" + FileName + ")이 없습니다. 본사에서 받은 폴더 전체를 복사했는지 확인하세요.");
            Dictionary<string, object> d;
            try { d = SetupJson.Parse(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new InvalidDataException("설치 정보 파일(" + FileName + ")을 읽을 수 없습니다. 본사에 새 파일을 요청하세요.", ex);
            }
            var c = new SetupConfig(SetupJson.GetString(d, "serverUrl"), SetupJson.GetString(d, "certPin"), SetupJson.GetString(d, "proxy"));
            var error = c.Validate();
            if (error != null) throw new InvalidDataException(FileName + ": " + error);
            return c;
        }

        public void Save(string path)
        {
            var d = new Dictionary<string, object> { { "serverUrl", ServerUrl }, { "certPin", CertPin }, { "proxy", Proxy } };
            File.WriteAllText(path, SetupJson.Serialize(d), new UTF8Encoding(false));
        }

        private static bool IsPlainUrl(string url, string scheme)
        {
            Uri uri;
            if (url.IndexOfAny(new[] { '"', ' ', '\t', '\r', '\n', '\'', '%' }) >= 0) return false;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == scheme && uri.Host.Length > 0
                && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;
        }

        private static bool IsHex(string s)
        {
            foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }
    }

    /// <summary>One-time enrollment code, shown by the Console as XXXX-XXXX-XXXX (server: EnrollCodes).</summary>
    public static class EnrollCode
    {
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        private const int Length = 12;

        public static string Normalize(string input)
        {
            var sb = new StringBuilder();
            foreach (var c in input ?? "") if (c != '-' && !char.IsWhiteSpace(c)) sb.Append(char.ToUpperInvariant(c));
            return sb.ToString();
        }

        public static bool IsValid(string input)
        {
            var s = Normalize(input);
            if (s.Length != Length) return false;
            foreach (var c in s) if (Alphabet.IndexOf(c) < 0) return false;
            return true;
        }
    }

    /// <summary>Remote addresses allowed through the server's firewall rule.</summary>
    public static class IpRanges
    {
        /// <summary>"10.0.0.0/8, 192.168.0.5" → "10.0.0.0/8,192.168.0.5" for netsh. Open to everyone (/0) is refused.</summary>
        public static bool TryNormalize(string input, out string normalized)
        {
            normalized = null;
            var parts = (input ?? "").Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            foreach (var part in parts) if (!IsRange(part)) return false;
            normalized = string.Join(",", parts);
            return true;
        }

        private static bool IsRange(string s)
        {
            var slash = s.IndexOf('/');
            var address = slash < 0 ? s : s.Substring(0, slash);
            foreach (var c in address) if (c != '.' && c != ':' && !Uri.IsHexDigit(c)) return false; // netsh knows no 0x.. or %scope
            IPAddress ip;
            if (!IPAddress.TryParse(address, out ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
            bool v4 = ip.GetAddressBytes().Length == 4;
            if (v4 && address.Split('.').Length != 4) return false; // "10" parses as 0.0.0.10
            if (slash < 0) return true;
            int prefix;
            return int.TryParse(s.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix) && prefix >= 1 && prefix <= (v4 ? 32 : 128);
        }
    }
}
