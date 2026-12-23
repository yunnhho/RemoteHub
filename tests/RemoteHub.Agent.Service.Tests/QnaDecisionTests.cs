using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>Upload safety: free space checked up front, an existing file replaced in one step, abandoned parts cleaned up.</summary>
    public class UploadSafetyTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        private readonly FakeTransport _transport = new FakeTransport();
        private static readonly byte[] Data = System.Text.Encoding.ASCII.GetBytes("hello world!");

        public void Dispose() { _dir.Dispose(); }

        private FileSessionHandler Handler(PartRegistry parts, long freeBytes)
        {
            return new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"), 4, parts, p => freeBytes);
        }

        private static Task Send(FileSessionHandler h, MsgType type, IMessage msg)
        {
            return h.HandleAsync(Envelopes.Create(Channel.File, type, msg, 1, "s1"), CancellationToken.None);
        }

        private T Expect<T>(MsgType type, MessageParser<T> parser) where T : IMessage<T>
        {
            var env = _transport.Next();
            Assert.Equal(type, env.Type);
            return parser.ParseFrom(env.Payload);
        }

        private static string Sha(byte[] data)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        [Fact]
        public async Task Upload_WithoutEnoughFreeSpace_IsRefusedBeforeWriting()
        {
            var dest = _dir.Combine("big.bin");
            var h = Handler(null, Data.Length - 1);
            await Send(h, MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            var ready = Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            Assert.Equal("disk_full", ready.Error.Code);
            Assert.Contains("MB", ready.Error.Message);
            Assert.False(File.Exists(dest + FileSessionHandler.PartShaSuffix));
        }

        [Fact]
        public async Task Upload_Resume_OnlyNeedsSpaceForTheRest()
        {
            var dest = _dir.Combine("resume.bin");
            File.WriteAllBytes(dest + FileSessionHandler.PartSuffix, new byte[] { (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' });
            File.WriteAllText(dest + FileSessionHandler.PartShaSuffix, Sha(Data));
            var h = Handler(null, Data.Length - 5);
            await Send(h, MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            var ready = Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            Assert.Null(ready.Error);
            Assert.Equal(5UL, ready.ResumeOffset);
        }

        [Fact]
        public async Task Upload_ReplacesExistingFile_AndRegistryForgetsFinishedPart()
        {
            var dest = _dir.Combine("exists.bin");
            File.WriteAllText(dest, "old content");
            var parts = new PartRegistry(_dir.Combine("parts.txt"));
            var h = Handler(parts, long.MaxValue);
            await Send(h, MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data), Overwrite = true });
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            Assert.Contains(dest, File.ReadAllText(_dir.Combine("parts.txt")));

            await Send(h, MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 0, Data = ByteString.CopyFrom(Data) });
            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(Data, File.ReadAllBytes(dest));
            Assert.DoesNotContain(dest, File.ReadAllText(_dir.Combine("parts.txt")));
        }
    }

    public class PartRegistryTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        public void Dispose() { _dir.Dispose(); }

        [Fact]
        public void Sweep_DeletesOnlyPartsUntouchedForSevenDays()
        {
            var registry = new PartRegistry(_dir.Combine("parts.txt"));
            var old = _dir.Combine("old.bin");
            var fresh = _dir.Combine("fresh.bin");
            var finished = _dir.Combine("finished.bin");
            foreach (var p in new[] { old, fresh })
            {
                File.WriteAllText(p + FileSessionHandler.PartSuffix, "x");
                File.WriteAllText(p + FileSessionHandler.PartShaSuffix, "AB");
                registry.Add(p);
            }
            registry.Add(finished); // its part is already gone
            File.SetLastWriteTimeUtc(old + FileSessionHandler.PartSuffix, DateTime.UtcNow - PartRegistry.MaxAge - TimeSpan.FromHours(1));

            Assert.Equal(1, registry.Sweep(DateTime.UtcNow));

            Assert.False(File.Exists(old + FileSessionHandler.PartSuffix));
            Assert.False(File.Exists(old + FileSessionHandler.PartShaSuffix));
            Assert.True(File.Exists(fresh + FileSessionHandler.PartSuffix));
            var left = File.ReadAllText(_dir.Combine("parts.txt"));
            Assert.Contains(fresh, left);
            Assert.DoesNotContain(old, left);
            Assert.DoesNotContain(finished, left);
        }

        /// <summary>SEC-2a: the service deletes as SYSTEM, so a folder swapped for a link must not redirect it.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Sweep_FolderSwappedForJunction_LeavesTheTargetAlone(bool partExists)
        {
            var registry = new PartRegistry(_dir.Combine("parts.txt"));
            var dir = _dir.Combine("up");
            var victim = _dir.Combine("victim");
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            Directory.CreateDirectory(Path.Combine(victim, "sub"));
            registry.Add(Path.Combine(dir, "sub", "x.bin"));
            var part = Path.Combine(victim, "sub", "x.bin" + FileSessionHandler.PartSuffix);
            var sha = Path.Combine(victim, "sub", "x.bin" + FileSessionHandler.PartShaSuffix);
            if (partExists)
            {
                File.WriteAllText(part, "x");
                File.SetLastWriteTimeUtc(part, DateTime.UtcNow - PartRegistry.MaxAge - TimeSpan.FromHours(1));
            }
            File.WriteAllText(sha, "AB");
            Links.Swap(dir, victim); // a parent, not the folder itself

            Assert.Equal(0, registry.Sweep(DateTime.UtcNow));

            Assert.Equal(partExists, File.Exists(part));
            Assert.True(File.Exists(sha));
        }

        [Fact]
        public void Sweep_WithoutListFile_IsNoop()
        {
            Assert.Equal(0, new PartRegistry(_dir.Combine("none.txt")).Sweep(DateTime.UtcNow));
        }
    }

    public class CertPinRenewalTests
    {
        private const string A = "AAAA";
        private const string B = "BBBB";

        [Fact]
        public void Merge_StoresTheOfferedList_WhenItIncludesTheLiveCertificate()
        {
            Assert.Equal("AAAA,BBBB", AgentRuntime.MergePins(A, new[] { A, B }, "aaaa"));
        }

        [Fact]
        public void Merge_KeepsCurrent_WhenListIsEmptyUnchangedOrLacksTheLiveCertificate()
        {
            Assert.Null(AgentRuntime.MergePins(A, new string[0], A));
            Assert.Null(AgentRuntime.MergePins("aa:aa, bb:bb", new[] { A, B }, A));
            Assert.Null(AgentRuntime.MergePins(A, new[] { B }, A)); // would lock the agent out of the server it is talking to
            Assert.Null(AgentRuntime.MergePins(A, new[] { A, B }, null));
        }

        [Fact]
        public void ParsePins_NormalizesSeparatorsColonsCaseAndDuplicates()
        {
            Assert.Equal(new[] { "AB12", "CD34" }, CertPinning.ParsePins(" ab:12 ;cd34,AB12\n"));
            Assert.Empty(CertPinning.ParsePins(null));
            Assert.Empty(CertPinning.ParsePins(" , "));
        }

        [Fact]
        public void WriteConfig_RefusesAnEmptyPin()
        {
            using (var dir = new TempDir())
                Assert.Throws<InvalidDataException>(() => AgentSettings.WriteConfig(dir.Combine("agent.json"), "https://hub", " ", "123", ""));
        }
    }

    public class HardwareIdRetryTests
    {
        [Fact]
        public void TryRead_RetriesWmiErrors_ThenGivesUpWithoutCaching()
        {
            var calls = 0;
            string value;
            Assert.False(HardwareId.TryRead(() => { calls++; throw new InvalidOperationException("not ready"); }, 3, TimeSpan.Zero, out value));
            Assert.Equal(3, calls);
            Assert.Null(value);
        }

        [Fact]
        public void TryRead_SucceedsOnALaterAttempt_AndAcceptsNoFirmwareId()
        {
            var calls = 0;
            string value;
            Assert.True(HardwareId.TryRead(() => { if (++calls < 2) throw new InvalidOperationException(); return "ID"; }, 3, TimeSpan.Zero, out value));
            Assert.Equal("ID", value);
            Assert.True(HardwareId.TryRead(() => null, 3, TimeSpan.Zero, out value));
            Assert.Null(value);
        }
    }
    public class UpdateFailuresTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        private static readonly DateTime Now = new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc);
        private const string V = "1.2.0";

        public void Dispose() { _dir.Dispose(); }

        private UpdateFailures Make(string current = "1.0.0") { return new UpdateFailures(_dir.Combine("update-failure.json"), current); }

        [Fact]
        public void Version_IsGivenUp_AfterTheLimit_PerVersion_UntilAReconnect()
        {
            var f = Make();
            for (var i = 1; i < UpdateFailures.Limit; i++) f.Record(V, UpdateFailures.Download, 0, Now);
            Assert.False(f.GaveUp(V));

            f.Record(V, UpdateFailures.Download, 0, Now);
            Assert.True(f.GaveUp(V));
            Assert.False(f.GaveUp("1.3.0")); // a newer release gets its own chances

            f.NewChance(Now.AddMinutes(1)); // an unstable line
            Assert.True(f.GaveUp(V));
            f.NewChance(Now + UpdateFailures.RetryDelay);
            Assert.False(f.GaveUp(V));
            f.Record(V, UpdateFailures.Download, 0, Now);
            Assert.False(f.GaveUp(V)); // five new tries
            Assert.Equal(UpdateFailures.Limit + 1, f.Last.Attempts);

            f.Record("1.3.0", UpdateFailures.Verify, 0, Now);
            Assert.Equal(1, f.Last.Attempts);
        }

        [Fact]
        public void RolledBackInstall_WaitsAndCounts_AcrossRestarts()
        {
            var now = Now;
            for (var i = 1; i <= UpdateFailures.Limit; i++)
            {
                var f = Make(); // Windows Installer restarted the service
                f.Record(V, UpdateFailures.Install, 0, now);
                f.NewChance(now.AddSeconds(5)); // the reconnect right after it is no new chance
                Assert.Equal(i, f.Last.Attempts);
                Assert.Equal(i == UpdateFailures.Limit, f.GaveUp(V));
                Assert.InRange(f.WaitBeforeRetry(V, now.AddMinutes(1)), TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(59));
                Assert.Equal(TimeSpan.Zero, f.WaitBeforeRetry("1.3.0", now));
                now += UpdateFailures.RetryDelay;
                Assert.Equal(TimeSpan.Zero, f.WaitBeforeRetry(V, now));
            }
            var later = Make();
            Assert.True(later.GaveUp(V));
            later.NewChance(now);
            Assert.False(later.GaveUp(V));
        }

        [Fact]
        public void Failure_IsForgotten_OnceUpdated_OrWhenTheFileIsDamaged()
        {
            var f = Make();
            f.Record(V, UpdateFailures.Install, 0, Now);
            f.SetCode(V, 1603);
            Assert.Equal(1603, Make().Last.Code);
            Assert.Null(Make(V).Last);
            Assert.Equal(1, Make().Last.Attempts); // rolled back to the old version: it goes on counting

            File.WriteAllText(_dir.Combine("update-failure.json"), "{\"version\":\"1.2.0\"");
            Assert.Null(Make().Last);
            File.WriteAllText(_dir.Combine("update-failure.json"), "{\"version\":\"1.2.0\"}");
            Assert.Null(Make().Last);
        }

        [Fact]
        public void ExitCode_IsTheLastOneInTheMsiLog()
        {
            var log = _dir.Combine("msi.txt");
            Assert.Equal(0, UpdateFailures.ExitCodeFromLog(log));
            File.WriteAllText(log, "MainEngineThread is returning 0\r\nx\r\nMSI (s) MainEngineThread is returning 1603\r\nend", System.Text.Encoding.Unicode);
            Assert.Equal(1603, UpdateFailures.ExitCodeFromLog(log));
        }

        [Theory]
        [InlineData("1.2.0", "1.2.0")]
        [InlineData("1.0.0", null)] // it worked
        [InlineData("2026-12-22T03:00:00.0000000Z", null)] // written by 1.0.8
        public void InterruptedUpdate_IsReadFromTheMarker(string marker, string expected)
        {
            var paths = new AgentPaths(_dir.Path);
            Assert.Null(Program.InterruptedUpdate(paths, "1.0.0"));
            File.WriteAllText(paths.UpgradeMarker, marker);
            Assert.Equal(expected, Program.InterruptedUpdate(paths, "1.0.0"));
        }
    }
}
