using System;
using System.Linq;
using System.Runtime.InteropServices;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class MonitorOrderingTests
    {
        private static MonitorInfo M(string name, int x, int y, bool primary = false)
        {
            return new MonitorInfo { Name = name, X = x, Y = y, Width = 1920, Height = 1080, Primary = primary, Index = 99 };
        }

        [Fact]
        public void Order_PrimaryFirst_ThenX_ThenY_AndAssignsIndex()
        {
            var input = new[]
            {
                M(@"\\.\DISPLAY3", 1920, 0),
                M(@"\\.\DISPLAY1", -1920, 0),
                M(@"\\.\DISPLAY4", 1920, -1080),
                M(@"\\.\DISPLAY2", 0, 0, primary: true),
            };
            var ordered = MonitorOrdering.Order(input);
            Assert.Equal(new[] { @"\\.\DISPLAY2", @"\\.\DISPLAY1", @"\\.\DISPLAY4", @"\\.\DISPLAY3" }, ordered.Select(m => m.Name).ToArray());
            Assert.Equal(new[] { 0, 1, 2, 3 }, ordered.Select(m => m.Index).ToArray());
            Assert.All(input, m => Assert.Equal(99, m.Index)); // input untouched
        }

        [Fact]
        public void Order_SamePosition_FallsBackToName()
        {
            var ordered = MonitorOrdering.Order(new[] { M("B", 0, 0), M("A", 0, 0) });
            Assert.Equal("A", ordered[0].Name);
        }
    }

    public class HeartbeatTests
    {
        [Theory]
        [InlineData(0, 100, 0, 100.0)]
        [InlineData(50, 100, 0, 50.0)]
        [InlineData(100, 100, 100, 50.0)]
        [InlineData(0, 0, 0, 0.0)]
        [InlineData(200, 100, 0, 0.0)]
        public void Cpu_Compute(long idle, long kernel, long user, double expected)
        {
            Assert.Equal(expected, CpuSampler.Compute(idle, kernel, user));
        }

        [Fact]
        public void Cpu_Sample_SecondCallInRange()
        {
            var s = new CpuSampler();
            Assert.Equal(0, s.Sample());
            for (int i = 0; i < 2000000; i++) { }
            Assert.InRange(s.Sample(), 0, 100);
        }

        [Theory]
        [InlineData("Windows 10 Pro", "23H2", null, 10, 0, "6.3", "22631", true, "Windows 11 Pro 23H2 (10.0.22631) x64")]
        [InlineData("Windows 10 Pro", "22H2", null, 10, 0, "6.3", "19045", true, "Windows 10 Pro 22H2 (10.0.19045) x64")]
        [InlineData("Windows 7 Professional", null, "Service Pack 1", null, null, "6.1", "7601", false, "Windows 7 Professional Service Pack 1 (6.1.7601) x86")]
        [InlineData(null, null, null, null, null, null, null, true, "Windows (?.?) x64")]
        public void FormatOs(string product, string display, string sp, object major, object minor, string cur, string build, bool x64, string expected)
        {
            Assert.Equal(expected, HeartbeatCollector.FormatOs(product, display, sp, major, minor, cur, build, x64));
        }

        [Fact]
        public void Collect_Smoke()
        {
            var hb = new HeartbeatCollector().Collect();
            Assert.Equal(Environment.MachineName, hb.MachineName);
            Assert.StartsWith("Windows", hb.Os);
            Assert.Matches(@"^\d+\.\d+\.\d+$", hb.AgentVersion);
            Assert.True(hb.MemTotalBytes > 0 && hb.MemUsedBytes <= hb.MemTotalBytes);
            Assert.NotEmpty(hb.Disks);
            Assert.All(hb.Disks, d => Assert.True(d.TotalBytes >= d.FreeBytes));
            Assert.All(hb.IpAddresses, ip => Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", ip));
            Assert.NotEmpty(hb.Monitors); // interactive test run; a service in session 0 sees the same devices
            Assert.True(hb.Monitors[0].Primary);
            Assert.Equal(Enumerable.Range(0, hb.Monitors.Count), hb.Monitors.Select(m => m.Index));
        }

        [Fact]
        public void ActiveConsoleUser_IsCurrentUserWhenRunInteractively()
        {
            var user = Sessions.ActiveConsoleUser();
            if (user == null) return; // CI / remote session without a console user
            Assert.EndsWith("\\" + Environment.UserName, user, StringComparison.OrdinalIgnoreCase);
        }
    }

    public class HelperArgsTests
    {
        [DllImport("shell32.dll", SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string cmd, out int argc);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private static string[] Parse(string args)
        {
            int argc;
            var p = CommandLineToArgvW("x.exe " + args, out argc);
            try
            {
                return Enumerable.Range(1, argc - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size))).ToArray();
            }
            finally { LocalFree(p); }
        }

        [Theory]
        [InlineData("plain")]
        [InlineData("")]
        [InlineData("with space")]
        [InlineData("quote\"inside")]
        [InlineData(@"trailing\")]
        [InlineData(@"C:\Program Files\x\")]
        [InlineData("back\\\\\"slash")]
        public void Quote_RoundTripsThroughCommandLineToArgvW(string arg)
        {
            Assert.Equal(new[] { arg }, Parse(CommandLine.Quote(arg)));
        }

        [Fact]
        public void Relay_ExactArgs()
        {
            var s = new SessionStart { SessionId = "sid", AgentToken = "tok", Monitor = 1, Mode = SessionMode.View, AdminLogin = "kim admin" };
            var line = HelperArgs.Relay("https://hub:8443", "ABCD", "http://proxy:3128", s);
            // The one-time token travels in REMOTEHUB_TOKEN, never on the command line (process-creation logs).
            Assert.Equal("--relay --server https://hub:8443 --pin ABCD --session sid --monitor 1 --mode view --admin \"kim admin\" --proxy http://proxy:3128", line);
            Assert.Equal(new[] { "--relay", "--server", "https://hub:8443", "--pin", "ABCD", "--session", "sid", "--monitor", "1", "--mode", "view", "--admin", "kim admin", "--proxy", "http://proxy:3128" }, Parse(line));
            Assert.DoesNotContain("tok", line);
        }

        [Fact]
        public void Relay_ControlMode_EmptyPin()
        {
            var line = HelperArgs.Relay("https://h", null, null, new SessionStart { SessionId = "s", AgentToken = "t", Mode = SessionMode.Control });
            Assert.Equal("--relay --server https://h --pin \"\" --session s --monitor 0 --mode control --admin \"\" --proxy \"\"", line);
        }

        [Fact]
        public void Thumbnails_ExactArgs_DefaultWidth320()
        {
            var r = new ThumbnailRequest { RequestId = "req", UploadToken = "up" };
            Assert.Equal("--thumbnails --server https://h --pin P --request req --max-width 320 --proxy \"\"", HelperArgs.Thumbnails("https://h", "P", null, r));
            r.MaxWidth = 640;
            Assert.EndsWith("--max-width 640 --proxy http://p:1", HelperArgs.Thumbnails("https://h", "P", "http://p:1", r));
        }

        [Fact]
        public void EnvironmentBlock_AddsToken_ReplacingAnOldValue()
        {
            var block = EnvironmentBlock.With(new[] { "PATH=C:\\x", "remotehub_token=old", "TEMP=C:\\t" }, HelperArgs.TokenVariable, "new");
            Assert.Equal("PATH=C:\\x\0TEMP=C:\\t\0REMOTEHUB_TOKEN=new\0\0", block);
        }

        [Fact]
        public void EnvironmentBlock_Read_RoundTripsANativeBlock()
        {
            var text = EnvironmentBlock.With(new[] { "A=1", "B=two" }, "C", "3");
            var ptr = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(text);
            try { Assert.Equal(new[] { "A=1", "B=two", "C=3" }, EnvironmentBlock.Read(ptr)); }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
            Assert.Empty(EnvironmentBlock.Read(IntPtr.Zero));
        }

        [Fact]
        public void Launcher_Stop_UnknownSession_IsNoop()
        {
            var l = new HelperLauncher(HelperLauncher.DefaultExePath);
            l.Stop("nope");
            l.StopAll();
            Assert.EndsWith(HelperArgs.ExeName, HelperLauncher.DefaultExePath);
        }
    }
}
