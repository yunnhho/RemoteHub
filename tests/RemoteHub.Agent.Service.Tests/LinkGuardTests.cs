using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>SEC-2: what counts as the same path, and what does not.</summary>
    public class LinkGuardTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        public void Dispose() { _dir.Dispose(); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetShortPathName(string path, StringBuilder buffer, uint length);

        private static void AssertWorks(string dir)
        {
            var file = Path.Combine(dir, "not", "there", "yet", "a.bin");
            LinkGuard.CheckFolder(file);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            LinkGuard.CheckFolder(file);
            using (var f = LinkGuard.Open(file, FileMode.OpenOrCreate)) f.WriteByte(7);
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(file));
            LinkGuard.DeleteFile(file);
            Assert.False(File.Exists(file));
        }

        [Fact]
        public void SameFolder_InOtherSpellings_IsAccepted()
        {
            var dir = _dir.Combine("Some Long Folder Name");
            Directory.CreateDirectory(dir);
            AssertWorks(dir);
            AssertWorks(dir.ToUpperInvariant());
            LinkGuard.CheckFolder(@"C:\x.bin");
            var programs = new StringBuilder(260);
            GetShortPathName(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), programs, 260);
            Assert.Contains("~", programs.ToString()); // C:\PROGRA~1; drives without 8.3 names cannot run this check
            LinkGuard.CheckFolder(Path.Combine(programs.ToString(), "nope", "x.bin"));
        }

        [Fact]
        public void SubstDrive_IsAccepted_AndALinkOnItIsNot()
        {
            var victim = _dir.Combine("victim");
            Directory.CreateDirectory(victim);
            Links.Junction(_dir.Combine("link"), victim);
            WithDrive(_dir.Path, drive =>
            {
                AssertWorks(drive + @"\real");
                Assert.Throws<LinkedPathException>(() => LinkGuard.CheckFolder(drive + @"\link\a.bin"));
            });
        }

        [Fact]
        public void UncPath_AndDriveMappedToIt_AreAccepted()
        {
            var unc = @"\\localhost\" + _dir.Path[0] + "$" + _dir.Path.Substring(2);
            if (!Directory.Exists(unc)) return; // no admin shares, or no right to use them, on this PC
            AssertWorks(unc + @"\u");
            WithDrive(unc, drive => AssertWorks(drive + @"\d"));
        }

        [Fact]
        public void Link_IsRefused_AndTheMessageNamesTheRealFolder()
        {
            var victim = _dir.Combine("victim");
            Directory.CreateDirectory(Path.Combine(victim, "sub"));
            var kept = Path.Combine(victim, "sub", "a.bin");
            File.WriteAllText(kept, "keep");
            var link = _dir.Combine("link");
            Links.Junction(link, victim);
            var file = Path.Combine(link, "sub", "a.bin");

            Assert.Contains(Path.Combine(victim, "sub"), Assert.Throws<LinkedPathException>(() => LinkGuard.CheckFolder(file)).Message);
            Assert.Contains("실제 위치 " + victim + "에서", Assert.Throws<LinkedPathException>(() => LinkGuard.CheckFolder(Path.Combine(link, "new", "b.bin"))).Message);
            Assert.Throws<LinkedPathException>(() => LinkGuard.Open(file, FileMode.OpenOrCreate));
            Assert.Contains("실제 위치 " + Path.Combine(victim, "sub") + "에서", Assert.Throws<LinkedPathException>(() => LinkGuard.DeleteFile(file)).Message);
            Assert.Equal("keep", File.ReadAllText(kept));

            Directory.Delete(victim, true); // a link to nowhere is still a link
            Assert.Throws<LinkedPathException>(() => LinkGuard.CheckFolder(file));
        }

        [Fact]
        public void DeleteFile_FailsLikeFileDelete()
        {
            LinkGuard.DeleteFile(_dir.Combine("missing.bin"));
            Assert.Throws<DirectoryNotFoundException>(() => LinkGuard.DeleteFile(_dir.Combine("missing", "a.bin")));
            var readOnly = _dir.Combine("ro.bin");
            File.WriteAllText(readOnly, "x");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            Assert.Throws<UnauthorizedAccessException>(() => LinkGuard.DeleteFile(readOnly));
            File.SetAttributes(readOnly, FileAttributes.Normal);
            using (File.Open(readOnly, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<IOException>(() => LinkGuard.DeleteFile(readOnly));
        }

        private static void WithDrive(string target, Action<string> test)
        {
            string drive = null;
            for (var c = 'Z'; c > 'F' && drive == null; c--)
                if (!Directory.Exists(c + @":\") && Subst(c + ": \"" + target + "\"")) drive = c + ":";
            Assert.NotNull(drive);
            try { test(drive); }
            finally { Subst(drive + " /D"); }
        }

        private static bool Subst(string arguments)
        {
            using (var p = Process.Start(new ProcessStartInfo("subst.exe", arguments) { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                return p.ExitCode == 0;
            }
        }
    }
}
