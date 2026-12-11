using System;
using System.IO;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class LogCleanupTests
    {
        [Fact]
        public void DeleteOld_RemovesOldDailyHelperAndUpdateLogs_KeepsRecentAndOthers()
        {
            using (var dir = new TempDir())
            {
                var now = new DateTime(2026, 12, 11, 10, 0, 0);
                File.WriteAllText(dir.Combine("2026-12-01.log"), "");
                File.WriteAllText(dir.Combine("2026-12-10.log"), "");
                File.WriteAllText(dir.Combine("helper-20261201.log"), "");
                var oldUpdate = dir.Combine("update-1.2.0.msi.txt");
                var newUpdate = dir.Combine("update-1.3.0.msi.txt");
                File.WriteAllText(oldUpdate, "");
                File.WriteAllText(newUpdate, "");
                File.SetLastWriteTime(oldUpdate, now.AddDays(-30));
                File.SetLastWriteTime(newUpdate, now.AddDays(-1));
                File.WriteAllText(dir.Combine("notes.txt"), "");

                Log.DeleteOld(dir.Path, now);

                Assert.False(File.Exists(dir.Combine("2026-12-01.log")));
                Assert.True(File.Exists(dir.Combine("2026-12-10.log")));
                Assert.False(File.Exists(dir.Combine("helper-20261201.log")));
                Assert.False(File.Exists(oldUpdate));
                Assert.True(File.Exists(newUpdate));
                Assert.True(File.Exists(dir.Combine("notes.txt")));
            }
        }
    }
}
