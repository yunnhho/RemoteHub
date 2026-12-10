using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class WriteConfigTests
    {
        [Fact]
        public void WriteConfig_WritesJson_AndEmptyUrlKeepsExisting()
        {
            var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var file = Path.Combine(dir, "agent.json");
            try
            {
                Assert.False(AgentSettings.WriteConfig(file, "", "", "", ""));
                Assert.False(File.Exists(file));
                Assert.True(AgentSettings.WriteConfig(file, "https://hub:443/", "AB", "123", ""));
                Assert.False(AgentSettings.WriteConfig(file, "", "", "", ""));
                var s = AgentSettings.Load(file);
                Assert.Equal("https://hub:443", s.ServerUrl);
                Assert.Equal("AB", s.CertPin);
                Assert.Equal("123", s.EnrollCode);
                Assert.Null(s.Proxy);
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }
    }

    public class BackoffTests
    {
        [Fact]
        public void Next_DoublesFrom1sAndCapsAt60s_WithinJitter()
        {
            var b = new Backoff(new Random(1));
            var expected = new[] { 1, 2, 4, 8, 16, 32, 60, 60, 60, 60, 60, 60, 60 };
            foreach (var e in expected)
            {
                var d = b.Next().TotalSeconds;
                Assert.InRange(d, e * 0.8, e * 1.2);
            }
        }

        [Fact]
        public void Reset_StartsOverAt1s()
        {
            var b = new Backoff(new Random(2));
            for (int i = 0; i < 5; i++) b.Next();
            b.Reset();
            Assert.InRange(b.Next().TotalSeconds, 0.8, 1.2);
        }

        [Fact]
        public void Next_Unauthorized_Is60s()
        {
            var b = new Backoff(new Random(3));
            Assert.InRange(b.Next(unauthorized: true).TotalSeconds, 48, 72);
        }

        [Fact]
        public void Jitter_ActuallyVaries()
        {
            var values = Enumerable.Range(0, 20).Select(i => { var b = new Backoff(new Random(i)); return b.Next().TotalMilliseconds; }).Distinct().Count();
            Assert.True(values > 10);
        }
    }

    public class Pbkdf2Tests
    {
        private static readonly byte[] Salt = Encoding.ASCII.GetBytes("0123456789abcdef");

        [Fact]
        public void Verify_AcceptsCorrectPassword()
        {
            var hash = Pbkdf2.Hash("s3cret!", Salt, 1000);
            Assert.True(Pbkdf2.Verify("s3cret!", hash));
        }

        [Fact]
        public void Verify_RejectsWrongPassword()
        {
            Assert.False(Pbkdf2.Verify("wrong", Pbkdf2.Hash("s3cret!", Salt, 1000)));
        }

        [Fact]
        public void Verify_MatchesKnownVector()
        {
            // Published PBKDF2-HMAC-SHA256 vector: P="passwordPASSWORDpassword", S="saltSALTsaltSALTsaltSALTsaltSALTsalt", c=4096 (first 32 bytes).
            const string expectedHex = "348C89DBCBD32B2F32D814B8116E84CF2B17347EBC1800181C4E2A1FB8DD53E1";
            var dk = Enumerable.Range(0, 32).Select(i => Convert.ToByte(expectedHex.Substring(i * 2, 2), 16)).ToArray();
            var encoded = "pbkdf2-sha256$4096$" + Convert.ToBase64String(Encoding.ASCII.GetBytes("saltSALTsaltSALTsaltSALTsaltSALTsalt")) + "$" + Convert.ToBase64String(dk);
            Assert.True(Pbkdf2.Verify("passwordPASSWORDpassword", encoded));
            Assert.False(Pbkdf2.Verify("passwordPASSWORDpasswor", encoded));
        }

        [Theory]
        [InlineData("")]
        [InlineData("pbkdf2-sha256$1000$abc")]
        [InlineData("pbkdf2-sha1$1000$MDEyMzQ1Njc4OWFiY2RlZg==$AAAA")]
        [InlineData("pbkdf2-sha256$x$MDEyMzQ1Njc4OWFiY2RlZg==$AAAA")]
        [InlineData("pbkdf2-sha256$0$MDEyMzQ1Njc4OWFiY2RlZg==$AAAA")]
        [InlineData("pbkdf2-sha256$99999999$MDEyMzQ1Njc4OWFiY2RlZg==$AAAA")]
        [InlineData("pbkdf2-sha256$1000$!!notb64$AAAA")]
        [InlineData("pbkdf2-sha256$1000$AAAA$AAAA")]
        [InlineData("pbkdf2-sha256$1000$MDEyMzQ1Njc4OWFiY2RlZg==$")]
        public void Verify_RejectsMalformed(string encoded)
        {
            Assert.False(Pbkdf2.Verify("pw", encoded));
        }

        [Fact]
        public void Verify_NullPassword_False()
        {
            Assert.False(Pbkdf2.Verify(null, Pbkdf2.Hash("x", Salt, 10)));
        }
    }

    public class ProtectionStoreTests
    {
        [Fact]
        public void NoFile_AllowsAnyPassword()
        {
            using (var t = new TempDir())
                Assert.True(ProtectionStore.Verify(t.Combine("protect.dat"), "anything"));
        }

        [Fact]
        public void SavedHash_IsEnforced_AndEmptyHashRemovesProtection()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("protect.dat");
                ProtectionStore.Save(path, Pbkdf2.Hash("pw", Encoding.ASCII.GetBytes("saltsalt"), 100));
                Assert.True(ProtectionStore.Verify(path, "pw"));
                Assert.False(ProtectionStore.Verify(path, "nope"));
                Assert.False(ProtectionStore.Verify(path, null));

                ProtectionStore.Save(path, "");
                Assert.False(File.Exists(path));
                Assert.True(ProtectionStore.Verify(path, "nope"));
                ProtectionStore.Save(path, null); // deleting twice is fine
            }
        }
    }

    public class AgentSettingsTests
    {
        [Fact]
        public void Load_ReadsAllFields_AndTrimsTrailingSlash()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("agent.json");
                File.WriteAllText(path, "﻿{ \"serverUrl\": \"https://hub:8443/\", \"certPin\": \"AB:CD\", \"enrollCode\": \"XYZ\", \"proxy\": \"http://proxy:8080\" }");
                var s = AgentSettings.Load(path);
                Assert.Equal("https://hub:8443", s.ServerUrl);
                Assert.Equal("AB:CD", s.CertPin);
                Assert.Equal("XYZ", s.EnrollCode);
                Assert.Equal(new Uri("http://proxy:8080"), s.ProxyUri);
            }
        }

        [Fact]
        public void Save_ThenLoad_RoundTrips_AndOmitsEmptyEnrollCode()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("sub", "agent.json");
                new AgentSettings { ServerUrl = "https://a", CertPin = "P", EnrollCode = "C" }.Save(path);
                var s = AgentSettings.Load(path);
                Assert.Equal("C", s.EnrollCode);
                s.EnrollCode = null;
                s.Save(path); // overwrite path (File.Replace)
                var again = AgentSettings.Load(path);
                Assert.Null(again.EnrollCode);
                Assert.Null(again.ProxyUri);
                Assert.DoesNotContain("enrollCode", File.ReadAllText(path));
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("not json")]
        [InlineData("{\"certPin\":\"x\"}")]
        [InlineData("{\"serverUrl\":\"ftp://x\"}")]
        [InlineData("{\"serverUrl\":\"https://x\",\"proxy\":\"not a url\"}")]
        public void Load_Invalid_Throws(string content)
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("agent.json");
                if (content != null) File.WriteAllText(path, content);
                Assert.Throws<InvalidDataException>(() => AgentSettings.Load(path));
            }
        }

        [Theory]
        [InlineData("https://hub:8443", "/ws/agent", "wss://hub:8443/ws/agent")]
        [InlineData("http://localhost:5000", "/ws/relay?session_id=a%20b", "ws://localhost:5000/ws/relay?session_id=a%20b")]
        [InlineData("https://hub", "/ws/agent", "wss://hub/ws/agent")]
        public void WsUri_MapsScheme(string server, string path, string expected)
        {
            Assert.Equal(expected, new AgentSettings { ServerUrl = server }.WsUri(path).AbsoluteUri);
        }

        [Fact]
        public void DefaultPaths_UnderProgramData()
        {
            var p = AgentPaths.Default;
            Assert.EndsWith(@"\RemoteHub", p.BaseDir);
            Assert.EndsWith(@"\RemoteHub\agent.json", p.AgentJson);
            Assert.EndsWith(@"\RemoteHub\device.dat", p.DeviceDat);
            Assert.EndsWith(@"\RemoteHub\protect.dat", p.ProtectDat);
            Assert.EndsWith(@"\RemoteHub\logs", p.LogDir);
            Assert.EndsWith(@"\RemoteHub\updates", p.UpdateDir);
        }
    }

    public class DeviceStoreTests
    {
        [Fact]
        public void SaveLoad_RoundTrips_AndIsEncrypted()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("device.dat");
                DeviceStore.Save(path, new DeviceCredentials("dev-42", "tok_secret_value"));
                Assert.DoesNotContain("tok_secret_value", Encoding.UTF8.GetString(File.ReadAllBytes(path)));
                var c = DeviceStore.Load(path);
                Assert.Equal("dev-42", c.DeviceId);
                Assert.Equal("tok_secret_value", c.DeviceToken);
            }
        }

        [Fact]
        public void Load_MissingOrGarbage_ReturnsNull()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("device.dat");
                Assert.Null(DeviceStore.Load(path));
                File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
                Assert.Null(DeviceStore.Load(path));
            }
        }
    }

    public class LogTests
    {
        [Fact]
        public void Writes_DailyFile_AndDeletesOlderThan7Days()
        {
            using (var t = new TempDir())
            {
                var old = t.Combine("2000-01-01.log");
                var recent = t.Combine(DateTime.Now.AddDays(-6).ToString("yyyy-MM-dd") + ".log");
                var other = t.Combine("update-1.0.msi.txt");
                var bogus = t.Combine("notadate.log");
                foreach (var f in new[] { old, recent, other, bogus }) File.WriteAllText(f, "x");

                Log.Init(t.Path);
                Log.Info("hello");
                Log.Warn("warn", new InvalidOperationException("boom"));
                Log.Error("err");

                var today = File.ReadAllText(t.Combine(DateTime.Now.ToString("yyyy-MM-dd") + ".log"));
                Assert.Contains("INFO hello", today);
                Assert.Contains("WARN warn | InvalidOperationException: boom", today);
                Assert.Contains("ERROR err", today);
                Assert.False(File.Exists(old));
                Assert.True(File.Exists(recent));
                Assert.True(File.Exists(other));
                Assert.True(File.Exists(bogus));
                Log.Init(null);
            }
        }
    }
}
