using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using RemoteHub.Setup.Core;
using Xunit;

namespace RemoteHub.Setup.Tests
{
    public sealed class CoreTests : IDisposable
    {
        private static readonly string Pin = new string('A', 64);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "rh-setup-" + Guid.NewGuid().ToString("N"));

        public CoreTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { Directory.Delete(_dir, true); }
        private string At(string name) { return Path.Combine(_dir, name); }

        [Fact]
        public void Config_RoundTrips_AndNormalizesPin()
        {
            new SetupConfig("https://hub:443/", "aa:" + new string('a', 62), "http://proxy:8080").Save(At("setup.json"));
            var c = SetupConfig.Load(At("setup.json"));
            Assert.Equal("https://hub:443", c.ServerUrl);
            Assert.Equal(Pin, c.CertPin);
            Assert.Equal(8080, c.ProxyUri.Port);
        }

        [Theory]
        [InlineData("http://hub", null, "")]
        [InlineData("https://hub/path", null, "")]
        [InlineData("https://hub\" ENROLL_CODE=x", null, "")]
        [InlineData("https://hub", "1234", "")]
        [InlineData("https://hub", null, "http://proxy:1\" X=\"")]
        [InlineData("https://hub", null, "http://pro xy:1")]
        [InlineData("https://hub", null, "proxy")]
        public void Config_RejectsValuesThatAreWrongOrCouldBreakOutOfACommandLine(string url, string pin, string proxy)
        {
            Assert.NotNull(new SetupConfig(url, pin ?? Pin, proxy).Validate());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not json")]
        [InlineData("[1]")]
        [InlineData("{}")]
        public void Config_UnusableFile_GivesAMessage(string content)
        {
            if (content != null) File.WriteAllText(At("setup.json"), content);
            Assert.Contains("setup.json", Assert.Throws<InvalidDataException>(() => SetupConfig.Load(At("setup.json"))).Message);
        }

        [Theory]
        [InlineData("ABCD-EFGH-JK23", true)]
        [InlineData(" abcd efgh jk23 ", true)]
        [InlineData("abcdefghjk23", true)]
        [InlineData("ABCD-EFGH-JK2", false)]
        [InlineData("ABCD-EFGH-JK20", false)]
        [InlineData("ABCD-EFGH-JKO1", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void EnrollCode_AcceptsHowPeopleTypeIt(string input, bool ok)
        {
            Assert.Equal(ok, EnrollCode.IsValid(input));
            if (ok) Assert.Equal("ABCDEFGHJK23", EnrollCode.Normalize(input));
        }

        [Theory]
        [InlineData("10.0.0.0/8, 192.168.0.5", "10.0.0.0/8,192.168.0.5")]
        [InlineData("fd00::/8", "fd00::/8")]
        [InlineData("0.0.0.0/0", null)]
        [InlineData("10.0.0.0/0", null)]
        [InlineData("10.0.0.0/33", null)]
        [InlineData("any", null)]
        [InlineData("0x0a.0.0.1", null)]
        [InlineData("fe80::1%3", null)]
        [InlineData("10", null)]
        [InlineData("", null)]
        public void IpRanges_NeverOpensToEveryone(string input, string expected)
        {
            string normalized;
            Assert.Equal(expected != null, IpRanges.TryNormalize(input, out normalized));
            Assert.Equal(expected, normalized);
        }

        private static PcFacts Win10() { return new PcFacts { Windows = new Version(10, 0, 19045), Is64Bit = true, NetFxRelease = 533320, HasSha2Updates = true }; }

        [Fact]
        public void AgentCheck()
        {
            var ok = EnvironmentCheck.Agent(Win10());
            Assert.Empty(ok.Blockers);
            Assert.Empty(ok.Warnings);
            Assert.False(ok.NeedsDotNet);

            var win7 = EnvironmentCheck.Agent(new PcFacts { Windows = new Version(6, 1, 7601), ServicePack = 1 });
            Assert.Empty(win7.Blockers);
            Assert.True(win7.NeedsDotNet);
            Assert.Single(win7.Warnings);

            Assert.Single(EnvironmentCheck.Agent(new PcFacts { Windows = new Version(6, 1, 7600) }).Blockers);
            Assert.Single(EnvironmentCheck.Agent(new PcFacts { Windows = new Version(6, 0) }).Blockers);
            var edge = Win10();
            edge.NetFxRelease = 528039;
            Assert.True(EnvironmentCheck.Agent(edge).NeedsDotNet);
            edge.NetFxRelease = 528040;
            Assert.False(EnvironmentCheck.Agent(edge).NeedsDotNet);
        }

        [Fact]
        public void ServerCheck()
        {
            var f = Win10();
            Assert.Empty(EnvironmentCheck.Server(f).Blockers);
            Assert.True(EnvironmentCheck.Server(f).NeedsSqlServer);
            f.Port443InUse = true;
            Assert.Single(EnvironmentCheck.Server(f).Blockers);
            f.ServerInstalled = true; // our own service holds the port: update
            Assert.Empty(EnvironmentCheck.Server(f).Blockers);
            f.Is64Bit = false;
            Assert.Single(EnvironmentCheck.Server(f).Blockers);
        }

        [Fact]
        public void Facts_ReadOnThisPc()
        {
            var f = PcFacts.Read();
            Assert.True(f.Windows.Major >= 10);
            Assert.True(f.NetFxRelease >= EnvironmentCheck.NetFx48Release);
        }

        [Fact]
        public void ExitCodes_Classify()
        {
            Assert.Equal(ExitKind.Success, ExitCodes.Classify(0));
            Assert.Equal(ExitKind.RebootRequired, ExitCodes.Classify(3010));
            Assert.Equal(ExitKind.RebootRequired, ExitCodes.Classify(1641));
            Assert.Equal(ExitKind.RebootRequired, ExitCodes.Classify(unchecked((int)0x84BE0BC2))); // SQL Server setup
            Assert.Equal(ExitKind.Failed, ExitCodes.Classify(1603));
            Assert.Contains("1603", ExitCodes.Describe("X", 1603));
        }

        [Theory]
        [InlineData("revoked", true)]
        [InlineData("hardware_conflict", true)]
        [InlineData("invalid_code", true)]
        [InlineData("connected", false)]
        [InlineData("unreachable", false)]
        [InlineData("service_stopped", false)]
        [InlineData(null, false)]
        public void Status_NeedsNewCode_OnlyWhenTheServerRefusedThisPc(string state, bool expected)
        {
            Assert.Equal(expected, AgentStatusReader.NeedsNewCode(state));
        }

        [Theory]
        [InlineData("unreachable", "https://old:443", "A", "https://new:443", "A")]
        [InlineData("cert_mismatch", "https://hub:443", "B", "https://hub:443", "A")]
        [InlineData("unreachable", "https://hub:443", "B", "https://hub:443", "A")]
        // nothing in setup.json would help
        [InlineData("cert_mismatch", "https://hub:443", "A", "https://hub:443", null)]
        [InlineData("unreachable", "HTTPS://HUB:443/", "a", "https://hub:443", null)]
        [InlineData("unreachable", "https://hub:443", "B,A", "https://hub:443", null)] // a list received from the server
        // not a matter of address or certificate
        [InlineData("connected", "https://old:443", "B", "https://new:443", null)]
        [InlineData("service_stopped", "https://old:443", "B", "https://new:443", null)]
        [InlineData("error", "https://old:443", "B", "https://new:443", null)]
        [InlineData(null, "https://old:443", "B", "https://new:443", null)]
        [InlineData("unreachable", "https://old:443", "B,A", "https://new:443", "B,A")] // only the address changed: the list stays
        public void NewServerInfo_IsOfferedOnlyWhenItCouldHelp(string state, string installedUrl, string installedPins, string url, string expectedPins)
        {
            var path = At("agent.json");
            File.WriteAllText(path, "{\"serverUrl\":\"" + installedUrl + "\",\"certPin\":\"" + Pins(installedPins) + "\",\"proxy\":\"http://10.0.0.1:8080\"}");

            var change = new SetupConfig(url, Pins("A"), "http://other:1").ForInstalled(state, path);

            if (expectedPins == null) { Assert.Null(change); return; }
            // Applied through --write-config, which replaces the file: the proxy of this PC stays, and it needs no new code.
            Assert.Equal("--write-config \"" + url + "\" \"" + Pins(expectedPins) + "\" \"\" \"http://10.0.0.1:8080\"", change.WriteConfigArguments(""));
        }

        private static string Pins(string letters) { return string.Join(",", letters.Split(',').Select(l => new string(l[0], 64))); }

        [Fact]
        public void NewServerInfo_IsNotOfferedWithoutReadableSettings()
        {
            var config = new SetupConfig("https://new:443", Pins("A"), "");
            Assert.Null(config.ForInstalled("unreachable", At("agent.json")));
            File.WriteAllText(At("agent.json"), "{");
            Assert.Null(config.ForInstalled("unreachable", At("agent.json")));
        }

        [Fact]
        public void Status_IgnoresOldResults_AndHalfWrittenFiles()
        {
            var path = At("status.json");
            var now = DateTime.UtcNow;
            Assert.Null(AgentStatusReader.TryRead(path, now));
            File.WriteAllText(path, "{\"state\":\"connected\",\"error\":\"\",\"at\":\"" + now.AddMinutes(-5).ToString("o") + "\"}");
            Assert.Null(AgentStatusReader.TryRead(path, now));
            Assert.Equal("connected", AgentStatusReader.TryRead(path, now.AddMinutes(-6)));
            File.WriteAllText(path, "{\"state\":\"conn");
            Assert.Null(AgentStatusReader.TryRead(path, DateTime.MinValue));
        }

        [Fact]
        public void Payload_MissingOrDamagedFile_IsNamed()
        {
            File.WriteAllText(At("a.msi"), "content");
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("content"))).Replace("-", "").ToLowerInvariant();
            var manifest = Payload.ParseManifest(hash + " a.msi\r\n");
            Assert.Null(Payload.Verify(_dir, manifest));
            File.WriteAllText(At("planted.dll"), "x");
            Assert.Contains("planted.dll", Payload.Verify(_dir, manifest));
            File.Delete(At("planted.dll"));
            File.AppendAllText(At("a.msi"), "x");
            Assert.Contains("a.msi", Payload.Verify(_dir, manifest));
            File.Delete(At("a.msi"));
            Assert.Contains("a.msi", Payload.Verify(_dir, manifest));
            Assert.NotNull(Payload.Verify(_dir, new Dictionary<string, string>()));
        }

        [Fact]
        public void ProcessRunner_SendsStdinAndReadsOutput()
        {
            var r = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "findstr.exe"), "hello", "hello 1\r\nother\r\n");
            Assert.Equal(0, r.ExitCode);
            Assert.Equal("hello 1", r.Output.Trim());
        }

        [Fact]
        public void ProcessRunner_ChildThatIgnoresStdin_StillReturnsItsResult()
        {
            var r = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit 7", new string('x', 1 << 20));
            Assert.Equal(7, r.ExitCode);
        }

        [Fact]
        public void Folders_Copy_FromReadOnlyMedia_CanBeDeletedAgain()
        {
            Directory.CreateDirectory(At("from"));
            File.WriteAllText(Path.Combine(At("from"), "f"), "x");
            File.SetAttributes(Path.Combine(At("from"), "f"), FileAttributes.ReadOnly);
            Folders.Copy(At("from"), At("to"));
            File.SetAttributes(Path.Combine(At("from"), "f"), FileAttributes.Normal);
            Directory.Delete(At("to"), true);
        }

        private static TcpListener Listen(string reply)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var t = new Thread(() =>
            {
                try
                {
                    using (var c = l.AcceptTcpClient())
                    {
                        if (reply == null) return;
                        var buf = new byte[1024];
                        c.GetStream().Read(buf, 0, buf.Length);
                        var b = Encoding.ASCII.GetBytes(reply);
                        c.GetStream().Write(b, 0, b.Length);
                    }
                }
                catch (SocketException) { }
            }) { IsBackground = true };
            t.Start();
            return l;
        }

        [Fact]
        public void Reachability_Direct_Refused_AndUnknownHost()
        {
            var l = Listen(null);
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            Assert.Null(Reachability.Check(new SetupConfig("https://127.0.0.1:" + port, Pin, ""), 5000));
            l.Stop();
            Assert.NotNull(Reachability.Check(new SetupConfig("https://127.0.0.1:" + port, Pin, ""), 5000));
            Assert.Contains("찾을 수 없습니다", Reachability.Check(new SetupConfig("https://no-such-host.invalid", Pin, ""), 5000));
        }

        [Theory]
        [InlineData("HTTP/1.1 200 OK\r\n\r\n", true)]
        [InlineData("HTTP/1.1 403 Forbidden\r\n\r\n", false)]
        public void Reachability_ThroughProxy(string reply, bool ok)
        {
            var l = Listen(reply);
            var c = new SetupConfig("https://hub.invalid", Pin, "http://127.0.0.1:" + ((IPEndPoint)l.LocalEndpoint).Port);
            Assert.Equal(ok, Reachability.Check(c, 5000) == null);
            l.Stop();
        }
    }
}
