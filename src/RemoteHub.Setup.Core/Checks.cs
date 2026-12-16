using System;
using System.Collections.Generic;
using System.Management;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using Microsoft.Win32;

namespace RemoteHub.Setup.Core
{
    /// <summary>What was found on this PC. Plain values so the rules below can be tested without the PC.</summary>
    public sealed class PcFacts
    {
        private const int HttpsPort = 443;

        public Version Windows = new Version(0, 0);
        public int ServicePack;
        public bool Is64Bit;
        /// <summary>HKLM NDP\v4\Full Release; 0 = no .NET Framework 4.5 or later.</summary>
        public int NetFxRelease;
        public bool HasSha2Updates;
        public bool WriteFilterEnabled;
        public bool Port443InUse;
        public bool SqlExpressInstalled;
        public bool ServerInstalled;

        public static PcFacts Read()
        {
            var v = ReadWindowsVersion();
            return new PcFacts
            {
                Windows = v,
                ServicePack = Environment.OSVersion.ServicePack.Length == 0 ? 0 : Environment.OSVersion.Version.MajorRevision,
                Is64Bit = IntPtr.Size == 8, // AnyCPU: 64-bit process on 64-bit Windows
                NetFxRelease = ReadDword(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", 0),
                HasSha2Updates = v.Major != 6 || v.Minor != 1 || HasHotfixes("KB4490628", "KB4474419"),
                WriteFilterEnabled = IsDriverEnabled("fbwf") || IsDriverEnabled("ewf"),
                Port443InUse = IsListening(HttpsPort),
                SqlExpressInstalled = ServiceExists(EnvironmentCheck.SqlService),
                ServerInstalled = ServiceExists(EnvironmentCheck.ServerService),
            };
        }

        public static bool ServiceExists(string name)
        {
            foreach (var s in ServiceController.GetServices())
                using (s)
                    if (string.Equals(s.ServiceName, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>From the registry: Environment.OSVersion reports 6.2 on newer Windows to programs without a matching manifest.</summary>
        private static Version ReadWindowsVersion()
        {
            const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
            int major = ReadDword(key, "CurrentMajorVersionNumber", 0);
            if (major == 0) return Environment.OSVersion.Version;
            using (var k = Registry.LocalMachine.OpenSubKey(key))
            {
                int build;
                int.TryParse(Convert.ToString(k == null ? null : k.GetValue("CurrentBuildNumber")), out build);
                return new Version(major, ReadDword(key, "CurrentMinorVersionNumber", 0), build);
            }
        }

        private static int ReadDword(string key, string name, int fallback)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(key))
            {
                var v = k == null ? null : k.GetValue(name);
                return v is int ? (int)v : fallback;
            }
        }

        /// <summary>Start 0..2 = boot, system, auto.</summary>
        private static bool IsDriverEnabled(string name) { return ReadDword(@"SYSTEM\CurrentControlSet\Services\" + name, "Start", 4) <= 2; }

        private static bool IsListening(int port)
        {
            foreach (var e in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()) if (e.Port == port) return true;
            return false;
        }

        private static bool HasHotfixes(params string[] ids)
        {
            try
            {
                var found = new List<string>();
                using (var q = new ManagementObjectSearcher("SELECT HotFixID FROM Win32_QuickFixEngineering"))
                    foreach (ManagementObject m in q.Get()) found.Add(Convert.ToString(m["HotFixID"]).ToUpperInvariant());
                foreach (var id in ids) if (!found.Contains(id)) return false;
                return true;
            }
            catch (Exception ex) when (ex is ManagementException || ex is System.Runtime.InteropServices.COMException || ex is UnauthorizedAccessException)
            {
                return false; // unknown → only a warning
            }
        }
    }

    public sealed class CheckResult
    {
        public readonly List<string> Blockers = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public bool NeedsDotNet;
        public bool NeedsSqlServer;
    }

    public static class EnvironmentCheck
    {
        public const string AgentService = "RemoteHubAgent";
        public const string ServerService = "RemoteHubServer";
        public const string SqlService = "MSSQL$SQLEXPRESS";
        public const int NetFx48Release = 528040;
        private static readonly Version Windows7 = new Version(6, 1);
        private static readonly Version ServerMinimum = new Version(10, 0, 14393); // Windows 10 1607 / Server 2016

        public static CheckResult Agent(PcFacts f)
        {
            var r = new CheckResult();
            if (f.Windows < Windows7) r.Blockers.Add("Windows 7 SP1 이상에서만 설치할 수 있습니다.");
            else if (f.Windows.Major == 6 && f.Windows.Minor == 1 && f.ServicePack < 1) r.Blockers.Add("Windows 7 서비스 팩 1을 먼저 설치하세요.");
            r.NeedsDotNet = f.NetFxRelease < NetFx48Release;
            // Later updates replace these two, so a missing entry is not proof: warn, do not block.
            if (r.NeedsDotNet && !f.HasSha2Updates)
                r.Warnings.Add("필요한 Windows 7 보안 업데이트가 확인되지 않습니다. 설치가 실패하면 KB4490628과 KB4474419를 먼저 설치하세요.");
            if (f.WriteFilterEnabled)
                r.Warnings.Add("쓰기 필터(FBWF/EWF)가 켜져 있습니다. 예외로 등록하지 않으면 재부팅 때 설치 내용이 사라집니다. 본사에 문의하세요.");
            return r;
        }

        public static CheckResult Server(PcFacts f)
        {
            var r = new CheckResult();
            if (!f.Is64Bit || f.Windows < ServerMinimum) r.Blockers.Add("64비트 Windows 10(1607) 또는 Windows Server 2016 이상이 필요합니다.");
            if (f.Port443InUse && !f.ServerInstalled) r.Blockers.Add("다른 프로그램이 443 포트를 사용 중입니다. IIS 같은 웹 서버를 끄고 다시 실행하세요.");
            r.NeedsSqlServer = !f.SqlExpressInstalled;
            return r;
        }
    }
}
