using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Monitor ordering contract shared with the Helper (MonitorInfo.index):
    ///   1. primary monitor first,
    ///   2. then the others by X ascending, then Y ascending (desktop coordinates in physical pixels),
    ///   3. index = 0-based position in that order.
    /// Ties (identical X,Y — mirrored outputs) fall back to device name ordinal order.
    /// The Helper must produce the same order (e.g. Screen.AllScreens with per-monitor DPI awareness sorted the same way).
    /// </summary>
    public static class MonitorOrdering
    {
        public static List<MonitorInfo> Order(IEnumerable<MonitorInfo> monitors)
        {
            var ordered = monitors
                .OrderByDescending(m => m.Primary)
                .ThenBy(m => m.X)
                .ThenBy(m => m.Y)
                .ThenBy(m => m.Name, StringComparer.Ordinal)
                .Select(m => m.Clone())
                .ToList();
            for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i;
            return ordered;
        }
    }

    /// <summary>CPU % from two GetSystemTimes samples (kernel time includes idle).</summary>
    public sealed class CpuSampler
    {
        private long _idle, _kernel, _user;
        private bool _hasSample;

        public static double Compute(long idleDelta, long kernelDelta, long userDelta)
        {
            long total = kernelDelta + userDelta;
            if (total <= 0) return 0;
            double busy = (total - idleDelta) * 100.0 / total;
            return Math.Round(Math.Max(0, Math.Min(100, busy)), 1);
        }

        /// <summary>Usage since the previous call (first call: 0).</summary>
        public double Sample()
        {
            long idle, kernel, user;
            if (!NativeMethods.GetSystemTimes(out idle, out kernel, out user)) return 0;
            double result = _hasSample ? Compute(idle - _idle, kernel - _kernel, user - _user) : 0;
            _idle = idle; _kernel = kernel; _user = user; _hasSample = true;
            return result;
        }
    }

    public sealed class HeartbeatCollector
    {
        private readonly CpuSampler _cpu = new CpuSampler();
        private readonly string _os = OsDescription();

        public static string AgentVersion
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(3); }
        }

        /// <summary>Each part is collected independently; a failing part is logged and left empty.</summary>
        public Heartbeat Collect()
        {
            var hb = new Heartbeat { Os = _os, AgentVersion = AgentVersion, MachineName = Environment.MachineName };
            Try("cpu", () => hb.CpuPercent = _cpu.Sample());
            Try("memory", () => FillMemory(hb));
            Try("disks", () => hb.Disks.AddRange(Disks()));
            Try("user", () => hb.LoggedInUser = Sessions.ActiveConsoleUser() ?? "");
            Try("monitors", () => hb.Monitors.AddRange(Monitors()));
            Try("ip", () => hb.IpAddresses.AddRange(Ipv4Addresses()));
            return hb;
        }

        private static void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { Log.Warn("heartbeat: " + what + " failed", ex); }
        }

        private static void FillMemory(Heartbeat hb)
        {
            var m = new NativeMethods.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(NativeMethods.MEMORYSTATUSEX)) };
            if (!NativeMethods.GlobalMemoryStatusEx(ref m)) return;
            hb.MemTotalBytes = m.ullTotalPhys;
            hb.MemUsedBytes = m.ullTotalPhys - m.ullAvailPhys;
        }

        public static IEnumerable<DiskInfo> Disks()
        {
            return DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => new DiskInfo { Name = d.Name, TotalBytes = (ulong)d.TotalSize, FreeBytes = (ulong)d.TotalFreeSpace });
        }

        public static IEnumerable<string> Ipv4Addresses()
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct();
        }

        /// <summary>Attached desktop monitors via EnumDisplayDevices/EnumDisplaySettings (works from session 0), ordered per <see cref="MonitorOrdering"/>.</summary>
        public static List<MonitorInfo> Monitors()
        {
            var list = new List<MonitorInfo>();
            var dd = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(NativeMethods.DISPLAY_DEVICE)) };
            for (uint i = 0; NativeMethods.EnumDisplayDevices(null, i, ref dd, 0); i++)
            {
                if ((dd.StateFlags & NativeMethods.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0
                    && (dd.StateFlags & NativeMethods.DISPLAY_DEVICE_MIRRORING_DRIVER) == 0)
                {
                    var dm = new NativeMethods.DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(NativeMethods.DEVMODE)) };
                    if (NativeMethods.EnumDisplaySettings(dd.DeviceName, NativeMethods.ENUM_CURRENT_SETTINGS, ref dm))
                        list.Add(new MonitorInfo
                        {
                            Name = dd.DeviceName,
                            X = dm.dmPositionX,
                            Y = dm.dmPositionY,
                            Width = dm.dmPelsWidth,
                            Height = dm.dmPelsHeight,
                            Primary = (dd.StateFlags & NativeMethods.DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
                        });
                }
                dd.cb = Marshal.SizeOf(typeof(NativeMethods.DISPLAY_DEVICE));
            }
            return MonitorOrdering.Order(list);
        }

        /// <summary>e.g. "Windows 11 Pro 23H2 (10.0.22631) x64", "Windows 7 Professional Service Pack 1 (6.1.7601) x64".</summary>
        public static string OsDescription()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                if (key == null) return Environment.OSVersion.VersionString;
                return FormatOs(key.GetValue("ProductName") as string, key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string,
                    key.GetValue("CSDVersion") as string, key.GetValue("CurrentMajorVersionNumber"), key.GetValue("CurrentMinorVersionNumber"),
                    key.GetValue("CurrentVersion") as string, key.GetValue("CurrentBuild") as string, Environment.Is64BitOperatingSystem);
            }
        }

        public static string FormatOs(string product, string displayVersion, string servicePack, object major, object minor,
            string currentVersion, string build, bool is64)
        {
            int buildNo;
            int.TryParse(build, NumberStyles.None, CultureInfo.InvariantCulture, out buildNo);
            product = product ?? "Windows";
            // Windows 11 still reports "Windows 10" in ProductName.
            if (buildNo >= 22000 && product.StartsWith("Windows 10", StringComparison.Ordinal)) product = "Windows 11" + product.Substring(10);
            var version = major != null && minor != null
                ? Convert.ToString(major, CultureInfo.InvariantCulture) + "." + Convert.ToString(minor, CultureInfo.InvariantCulture)
                : currentVersion ?? "?";
            var parts = new List<string> { product };
            if (!string.IsNullOrEmpty(displayVersion)) parts.Add(displayVersion);
            if (!string.IsNullOrEmpty(servicePack)) parts.Add(servicePack);
            parts.Add("(" + version + "." + (build ?? "?") + ")");
            parts.Add(is64 ? "x64" : "x86");
            return string.Join(" ", parts);
        }
    }

    public static class Sessions
    {
        /// <summary>Active console session id, or null when there is none (e.g. during session switch).</summary>
        public static uint? ActiveConsoleSessionId()
        {
            uint id = NativeMethods.WTSGetActiveConsoleSessionId();
            return id == NativeMethods.NoSession ? (uint?)null : id;
        }

        /// <summary>"DOMAIN\user" of the active console session, or null when nobody is logged on.</summary>
        public static string ActiveConsoleUser()
        {
            var id = ActiveConsoleSessionId();
            if (id == null) return null;
            var user = QueryString(id.Value, NativeMethods.WTSUserName);
            if (string.IsNullOrEmpty(user)) return null;
            var domain = QueryString(id.Value, NativeMethods.WTSDomainName);
            return string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
        }

        private static string QueryString(uint sessionId, int infoClass)
        {
            IntPtr buffer;
            int bytes;
            if (!NativeMethods.WTSQuerySessionInformation(NativeMethods.WTS_CURRENT_SERVER_HANDLE, sessionId, infoClass, out buffer, out bytes))
                return null;
            try { return Marshal.PtrToStringUni(buffer); }
            finally { NativeMethods.WTSFreeMemory(buffer); }
        }
    }
}
