using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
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
                Assert.Equal(new[] { file }, Directory.GetFiles(dir)); // device.dat and the rest are not its business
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

    public class WriteConfigSecurityTests
    {
        [Theory]
        [InlineData("http://hub")]
        [InlineData("ws://hub")]
        public void WriteConfig_RejectsNonHttps(string url)
        {
            using (var t = new TempDir())
                Assert.Throws<InvalidDataException>(() => AgentSettings.WriteConfig(t.Combine("agent.json"), url, "", "", ""));
        }

        [Fact]
        public void Save_IgnoresPlantedPredictableTmpPath()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("agent.json");
                Directory.CreateDirectory(path + ".tmp"); // attacker-planted object at the old predictable temp name
                new AgentSettings { ServerUrl = "https://a" }.Save(path);
                new AgentSettings { ServerUrl = "https://b" }.Save(path);
                Assert.Contains("https://b", File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(t.Path));
            }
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
        public void NotEnrolled_NoFile_AllowsAnyPassword()
        {
            using (var t = new TempDir())
                Assert.True(ProtectionStore.Verify(t.Combine("protect.dat"), t.Combine("device.dat"), "anything"));
        }

        [Fact]
        public void Enrolled_ProtectDatMissing_FailsClosed()
        {
            using (var t = new TempDir())
            {
                File.WriteAllText(t.Combine("device.dat"), "x");
                Assert.False(ProtectionStore.Verify(t.Combine("protect.dat"), t.Combine("device.dat"), "anything"));
            }
        }

        [Fact]
        public void SavedHash_IsEnforced_AndEmptyHashWritesExplicitNoProtection()
        {
            using (var t = new TempDir())
            {
                var path = t.Combine("protect.dat");
                var dev = t.Combine("device.dat");
                File.WriteAllText(dev, "x");
                ProtectionStore.Save(path, Pbkdf2.Hash("pw", Encoding.ASCII.GetBytes("saltsalt"), 100));
                Assert.True(ProtectionStore.Verify(path, dev, "pw"));
                Assert.False(ProtectionStore.Verify(path, dev, "nope"));
                Assert.False(ProtectionStore.Verify(path, dev, null));

                ProtectionStore.Save(path, "");
                Assert.Equal(ProtectionStore.NoProtection, File.ReadAllText(path));
                Assert.True(ProtectionStore.Verify(path, dev, "nope"));
                ProtectionStore.Save(path, null);
                Assert.True(ProtectionStore.Verify(path, dev, ""));
            }
        }
    }

    public class UninstallGuardTests
    {
        private const string Pc = "{11111111-2222-3333-4444-555555555555}";

        private static AgentPaths Protected(TempDir t)
        {
            var paths = new AgentPaths(t.Path);
            File.WriteAllText(paths.DeviceDat, "x");
            ProtectionStore.Save(paths.ProtectDat, Pbkdf2.Hash("pw", Encoding.ASCII.GetBytes("saltsalt"), 100));
            return paths;
        }

        [Fact]
        public void UpgradingProductCode_WithoutServiceMarker_StillNeedsPassword()
        {
            using (var t = new TempDir())
            {
                var paths = Protected(t);
                Assert.False(UninstallGuard.Allow(paths, Pc, "", DateTime.UtcNow)); // msiexec /x {PC} UPGRADINGPRODUCTCODE=... bypass
                Assert.True(UninstallGuard.Allow(paths, Pc, "pw", DateTime.UtcNow));
            }
        }

        [Fact]
        public void ServiceStartedUpgrade_FreshMarker_Allows_StaleOrNonGuid_DoesNot()
        {
            using (var t = new TempDir())
            {
                var paths = Protected(t);
                File.WriteAllText(paths.UpgradeMarker, "x");
                var written = File.GetLastWriteTimeUtc(paths.UpgradeMarker);
                Assert.True(UninstallGuard.Allow(paths, Pc, "", written.AddMinutes(1)));
                Assert.False(UninstallGuard.Allow(paths, "", "", written.AddMinutes(1)));        // plain uninstall
                Assert.False(UninstallGuard.Allow(paths, "1", "", written.AddMinutes(1)));       // not a product code
                Assert.False(UninstallGuard.Allow(paths, Pc, "", written.AddMinutes(31)));      // stale
                Assert.False(UninstallGuard.Allow(paths, Pc, "", written.AddMinutes(-5)));      // future-dated
            }
        }

        /// <summary>SEC-7: a removal started without elevation runs this check with a token that may not read the data dir.</summary>
        [Fact]
        public void UnreadableDataDir_RefusesEvenTheRightPassword_MissingDir_Allows()
        {
            using (var t = new TempDir())
            {
                var dir = t.Combine("RemoteHub");
                Directory.CreateDirectory(dir);
                var paths = new AgentPaths(dir);
                File.WriteAllText(paths.DeviceDat, "x");
                ProtectionStore.Save(paths.ProtectDat, Pbkdf2.Hash("pw", Encoding.ASCII.GetBytes("saltsalt"), 100));
                Assert.False(UninstallGuard.Allow(paths, "", "wrong", DateTime.UtcNow));
                Assert.True(UninstallGuard.Allow(paths, "", "pw", DateTime.UtcNow));

                var me = WindowsIdentity.GetCurrent().User;
                var denied = Directory.GetAccessControl(dir);
                denied.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
                Directory.SetAccessControl(dir, denied);
                try
                {
                    Assert.False(UninstallGuard.Allow(paths, "", "wrong", DateTime.UtcNow));
                    Assert.False(UninstallGuard.Allow(paths, "", "pw", DateTime.UtcNow));
                }
                finally
                {
                    denied.RemoveAccessRuleAll(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Deny));
                    Directory.SetAccessControl(dir, denied);
                }
                Assert.True(UninstallGuard.Allow(new AgentPaths(t.Combine("never-installed")), "", "", DateTime.UtcNow));
            }
        }

        [Theory]
        [InlineData("pw")]
        [InlineData("")]
        [InlineData("ends with backslash\\")]
        [InlineData("has \"quotes\" and \" \" inside")]
        [InlineData("[brackets] %PATH% ^&|<>")]
        public void TryParseCommandLine_TakesPasswordVerbatim(string pw)
        {
            string pc, parsed;
            var cmd = "\"C:\\Program Files\\RemoteHub Agent\\RemoteHub.Agent.Service.exe\" --verify-password \"" + Pc + "\" \"" + pw + "\"";
            Assert.True(UninstallGuard.TryParseCommandLine(cmd, out pc, out parsed));
            Assert.Equal(Pc, pc);
            Assert.Equal(pw, parsed);
            Assert.True(UninstallGuard.TryParseCommandLine("x.exe --verify-password \"\" \"" + pw + "\"  ", out pc, out parsed));
            Assert.Equal("", pc);
            Assert.Equal(pw, parsed);
        }

        [Theory]
        [InlineData("x.exe")]
        [InlineData("x.exe --verify-password pw")]
        [InlineData("x.exe --verify-password \"pc\"")]
        [InlineData("x.exe --verify-password \"pc\" \"pw")]
        public void TryParseCommandLine_Malformed_False(string cmd)
        {
            string pc, pw;
            Assert.False(UninstallGuard.TryParseCommandLine(cmd, out pc, out pw));
        }
    }

    public class DataDirTests
    {
        private static readonly SecurityIdentifier Everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

        [Fact]
        public void EnsureSecure_LocksDir_ResetsChildAcls_AndRemovesPlantedJunctions()
        {
            using (var t = new TempDir())
            using (var outside = new TempDir())
            {
                var dir = t.Combine("RemoteHub");
                Directory.CreateDirectory(Path.Combine(dir, "logs"));
                var planted = Path.Combine(dir, "agent.json");
                File.WriteAllText(planted, "{}");
                // Attacker-style child ACL: protected, Everyone full control.
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(true, false);
                fs.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.FullControl, AccessControlType.Allow));
                fs.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
                File.SetAccessControl(planted, fs);
                File.WriteAllText(outside.Combine("victim.txt"), "keep");
                Links.Junction(Path.Combine(dir, "updates"), outside.Path);

                string error;
                Assert.True(DataDir.EnsureSecure(dir, out error), error);

                Assert.True(DataDir.IsLocked(dir));
                var child = File.GetAccessControl(planted);
                Assert.False(child.AreAccessRulesProtected);
                Assert.All(child.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), r =>
                {
                    Assert.True(r.IsInherited);
                    Assert.NotEqual(Everyone, r.IdentityReference);
                });
                Assert.False(Directory.Exists(Path.Combine(dir, "updates")));        // junction removed...
                Assert.Equal("keep", File.ReadAllText(outside.Combine("victim.txt"))); // ...target untouched
                Assert.False(Directory.GetAccessControl(outside.Path).AreAccessRulesProtected);
            }
        }

        [Fact]
        public void EnsureSecure_DirItselfIsJunction_ReplacedByRealDir()
        {
            using (var t = new TempDir())
            using (var outside = new TempDir())
            {
                var dir = t.Combine("RemoteHub");
                Links.Junction(dir, outside.Path);
                string error;
                Assert.True(DataDir.EnsureSecure(dir, out error), error);
                Assert.Equal((FileAttributes)0, File.GetAttributes(dir) & FileAttributes.ReparsePoint);
                Assert.True(Directory.Exists(outside.Path));
                Assert.False(Directory.GetAccessControl(outside.Path).AreAccessRulesProtected);
            }
        }

        private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User;
        private static readonly SecurityIdentifier Admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        /// <summary>A dir as the previous owner left it. Its owner is this account, which stands in for a trusted or a foreign one.</summary>
        private static string Existing(TempDir t)
        {
            var dir = t.Combine("RemoteHub");
            Directory.CreateDirectory(dir);
            var owned = new DirectorySecurity();
            owned.SetOwner(Me); // an elevated run creates as Administrators
            Directory.SetAccessControl(dir, owned);
            File.WriteAllText(Path.Combine(dir, "device.dat"), "registration");
            return dir;
        }

        [Fact]
        public void EnsureSecure_ForeignOwner_FreshInstall_MovesAsideAndStartsEmpty()
        {
            using (var t = new TempDir())
            {
                var dir = Existing(t);
                string error;
                Assert.True(DataDir.EnsureSecure(dir, new[] { Admins }, out error), error);
                Assert.True(DataDir.IsLocked(dir));
                Assert.Empty(Directory.GetFileSystemEntries(dir));
                var aside = Assert.Single(Directory.GetDirectories(t.Path, "RemoteHub.untrusted-*"));
                Assert.Equal("registration", File.ReadAllText(Path.Combine(aside, "device.dat")));
            }
        }

        [Fact]
        public void EnsureSecure_ForeignOwner_CannotBeMoved_Fails_AlsoWhenTriedAgain()
        {
            using (var t = new TempDir())
            {
                var dir = Existing(t);
                using (File.Open(Path.Combine(dir, "device.dat"), FileMode.Open)) // an open file inside keeps the dir from being renamed
                    for (int i = 0; i < 2; i++)
                    {
                        string error;
                        Assert.False(DataDir.EnsureSecure(dir, new[] { Admins }, out error));
                        Assert.NotNull(error);
                        Assert.False(DataDir.IsLocked(dir));
                    }
            }
        }

        [Fact]
        public void EnsureSecure_TrustedOwner_OrUpgrade_KeepsTheContents()
        {
            using (var t = new TempDir())
            {
                var dir = Existing(t);
                string error;
                Assert.True(DataDir.EnsureSecure(dir, out error), error);                        // locked by an earlier install
                Assert.True(DataDir.EnsureSecure(dir, new[] { Admins, Me }, out error), error); // reinstall
                Assert.True(DataDir.EnsureSecure(dir, out error), error);                        // upgrade, service start
                Assert.Equal("registration", File.ReadAllText(Path.Combine(dir, "device.dat")));
                Assert.Empty(Directory.GetDirectories(t.Path, "*untrusted*"));
            }
        }

        /// <summary>Anyone may have put a file with rights of their own into it, and hold it open.</summary>
        [Fact]
        public void EnsureSecure_TrustedOwnerButNeverLocked_FreshInstall_MovesAside()
        {
            using (var t = new TempDir())
            {
                var dir = Existing(t);
                string error;
                Assert.True(DataDir.EnsureSecure(dir, new[] { Admins, Me }, out error), error);
                Assert.True(DataDir.IsLocked(dir));
                Assert.Empty(Directory.GetFileSystemEntries(dir));
                Assert.Single(Directory.GetDirectories(t.Path, "RemoteHub.untrusted-*"));
            }
        }

        [Fact]
        public void IsLocked_FalseForDefaultInheritedDir()
        {
            using (var t = new TempDir())
                Assert.False(DataDir.IsLocked(t.Path));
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
        [InlineData("{\"serverUrl\":\"ws://x\"}")]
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
                var helperOld = t.Combine("helper-20000101.log");
                var helperRecent = t.Combine("helper-" + DateTime.Now.AddDays(-6).ToString("yyyyMMdd") + ".log");
                foreach (var f in new[] { old, recent, other, bogus, helperOld, helperRecent }) File.WriteAllText(f, "x");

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
                Assert.False(File.Exists(helperOld));
                Assert.True(File.Exists(helperRecent));
                Log.Init(null);
            }
        }
    }
}
