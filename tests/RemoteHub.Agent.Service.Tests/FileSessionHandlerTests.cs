using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using RemoteHub.Tests;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class PathGuardTests
    {
        [Theory]
        [InlineData(@"C:\temp\a.txt", @"C:\temp\a.txt")]
        [InlineData(@"c:/temp/x/../a.txt", @"c:\temp\a.txt")]
        [InlineData(@"D:\", @"D:\")]
        public void Normalize_AcceptsAbsoluteDrivePaths(string input, string expected)
        {
            Assert.Equal(expected, PathGuard.Normalize(input));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(@"relative\a.txt")]
        [InlineData(@"C:relative.txt")]
        [InlineData(@"\temp\a.txt")]
        [InlineData(@"\\server\share\a.txt")]
        [InlineData(@"\\.\PhysicalDrive0")]
        [InlineData(@"\\?\C:\a.txt")]
        [InlineData(@"C:\temp\a.txt:stream")]
        [InlineData(@"C:\temp\CON")]
        [InlineData(@"C:\temp\nul.txt")]
        [InlineData(@"C:\temp\COM1\x")]
        [InlineData("C:\\temp\\a|b")]
        public void Normalize_RejectsTrickyPaths(string input)
        {
            Assert.Throws<ArgumentException>(() => PathGuard.Normalize(input));
        }
    }

    public class FileSessionHandlerTests : IDisposable
    {
        private readonly TempDir _dir = new TempDir();
        private readonly FakeTransport _transport = new FakeTransport();
        private readonly FileSessionHandler _handler;

        public FileSessionHandlerTests()
        {
            _handler = new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"), chunkSize: 4);
        }

        public void Dispose() { _dir.Dispose(); }

        private Task Send(MsgType type, IMessage msg)
        {
            return _handler.HandleAsync(Envelopes.Create(Channel.File, type, msg, 1, "s1"), CancellationToken.None);
        }

        private T Expect<T>(MsgType type, MessageParser<T> parser) where T : IMessage<T>
        {
            var env = _transport.Next();
            Assert.Equal(type, env.Type);
            Assert.Equal("s1", env.SessionId);
            Assert.Equal(Channel.File, env.Channel);
            return parser.ParseFrom(env.Payload);
        }

        private static string Sha(byte[] data)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        private static readonly byte[] Data = System.Text.Encoding.ASCII.GetBytes("hello world!");

        /// <summary>A .rhpart left by an interrupted upload of the file whose final SHA-256 is <paramref name="sha"/>.</summary>
        private static void WritePart(string dest, byte[] part, string sha)
        {
            File.WriteAllBytes(dest + FileSessionHandler.PartSuffix, part);
            File.WriteAllText(dest + FileSessionHandler.PartShaSuffix, sha);
        }

        // ---- upload ----

        [Fact]
        public async Task Upload_FullFile_AcksEachChunk_VerifiesHash_AndRenames()
        {
            var dest = _dir.Combine("sub", "up.bin");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data).ToLowerInvariant() });
            Assert.Equal(0UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);

            for (int off = 0; off < Data.Length; off += 5)
            {
                var n = Math.Min(5, Data.Length - off);
                await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = (ulong)off, Data = ByteString.CopyFrom(Data, off, n) });
                Assert.Equal((ulong)(off + n), Expect(MsgType.FileChunkAck, FileChunkAck.Parser).NextOffset);
            }
            var done = Expect(MsgType.FileComplete, FileComplete.Parser);
            Assert.True(done.Ok);
            Assert.Equal(Sha(Data), done.Sha256Hex);
            Assert.Equal(Data, File.ReadAllBytes(dest));
            Assert.False(File.Exists(dest + FileSessionHandler.PartSuffix));
            Assert.False(File.Exists(dest + FileSessionHandler.PartShaSuffix));
        }

        [Fact]
        public async Task Upload_ResumesFromExistingPartFile()
        {
            var dest = _dir.Combine("resume.bin");
            WritePart(dest, Data.Take(7).ToArray(), Sha(Data).ToLowerInvariant()); // hash compare ignores case
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal(7UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);

            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 7, Data = ByteString.CopyFrom(Data, 7, Data.Length - 7) });
            Assert.Equal((ulong)Data.Length, Expect(MsgType.FileChunkAck, FileChunkAck.Parser).NextOffset);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(Data, File.ReadAllBytes(dest));
        }

        [Fact]
        public async Task Upload_PartOfAnotherFile_IsDiscarded()
        {
            // e.g. v1 of an installer was interrupted at this path; now v2 (same name, other content) is uploaded.
            var dest = _dir.Combine("setup.msi");
            WritePart(dest, new byte[] { 1, 2, 3 }, Sha(new byte[] { 9, 9, 9, 9 }));
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal(0UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);
            Assert.False(File.Exists(dest + FileSessionHandler.PartSuffix));
            Assert.Equal(Sha(Data), File.ReadAllText(dest + FileSessionHandler.PartShaSuffix));
        }

        [Fact]
        public async Task Upload_PartWithoutHashRecord_IsDiscarded()
        {
            var dest = _dir.Combine("legacy.bin");
            File.WriteAllBytes(dest + FileSessionHandler.PartSuffix, Data.Take(7).ToArray()); // unknown origin
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal(0UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);
        }

        [Fact]
        public async Task Upload_PartLargerThanSize_IsDiscarded()
        {
            var dest = _dir.Combine("big.bin");
            WritePart(dest, new byte[100], Sha(Data));
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal(0UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);
            Assert.False(File.Exists(dest + ".rhpart"));
        }

        [Fact]
        public async Task Upload_CompletePartFromEarlierRun_FinishesImmediately()
        {
            var dest = _dir.Combine("done.bin");
            WritePart(dest, Data, Sha(Data));
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal((ulong)Data.Length, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(Data, File.ReadAllBytes(dest));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Upload_PartGone_SucceedsOnlyWhenTheFileIsAlreadyStored(bool stored)
        {
            // The connection broke during the final check; the check of the old session goes on and moves the part first.
            var dest = _dir.Combine("twice.bin");
            WritePart(dest, Data, Sha(Data));
            _transport.OnSend = env =>
            {
                if (env.Type != MsgType.FileUploadReady) return;
                File.Delete(dest + FileSessionHandler.PartSuffix);
                File.WriteAllBytes(dest, stored ? Data : new byte[] { 1 });
            };
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data), Overwrite = true });
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            var done = Expect(MsgType.FileComplete, FileComplete.Parser);
            Assert.Equal(stored, done.Ok);
            Assert.Equal(stored ? Data : new byte[] { 1 }, File.ReadAllBytes(dest));
            Assert.False(File.Exists(dest + FileSessionHandler.PartSuffix));
            if (!stored) { Assert.Equal("not_found", done.Error.Code); return; }
            Assert.Null(done.Error);
            Assert.Equal(Sha(Data), done.Sha256Hex);
            Assert.False(File.Exists(dest + FileSessionHandler.PartShaSuffix));
        }

        [Fact]
        public async Task Upload_TwoSessionsCheckTheSamePart_BothSucceed()
        {
            var dest = _dir.Combine("race.bin");
            var data = new byte[32 * 1024 * 1024];
            new Random(2).NextBytes(data);
            WritePart(dest, data, Sha(data));
            var begin = new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)data.Length, Sha256Hex = Sha(data), Overwrite = true };
            // Both have accepted the part before either one checks and moves it.
            Func<Action, Task<FileComplete>> run = accepted => Task.Run(async () =>
            {
                var t = new FakeTransport { OnSend = env => { if (env.Type == MsgType.FileUploadReady) accepted(); } };
                var handler = new FileSessionHandler(new EnvelopeConnection(t, Channel.File, "s"));
                await handler.HandleAsync(Envelopes.Create(Channel.File, MsgType.FileUploadBegin, begin, 1, "s"), CancellationToken.None);
                t.Next();
                return FileComplete.Parser.ParseFrom(t.Next().Payload);
            });
            Task<FileComplete> second = null;
            var first = run(() =>
            {
                var secondAccepted = new ManualResetEventSlim();
                second = run(() => { secondAccepted.Set(); Thread.Sleep(30); }); // still checking when the first one moves the part
                secondAccepted.Wait();
            });
            var results = new[] { await first, await second };
            Assert.All(results, r => Assert.True(r.Ok, r.Error == null ? "" : r.Error.Code + " " + r.Error.Message));
            Assert.Equal(Sha(data), Sha(File.ReadAllBytes(dest)));
        }

        [Fact]
        public async Task Upload_EmptyFile_CompletesWithoutChunks()
        {
            var dest = _dir.Combine("empty.bin");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = 0, Sha256Hex = Sha(new byte[0]) });
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(0, new FileInfo(dest).Length);
        }

        [Fact]
        public async Task Upload_HashMismatch_FailsAndDeletesPart()
        {
            var dest = _dir.Combine("bad.bin");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = new string('0', 64) });
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 0, Data = ByteString.CopyFrom(Data) });
            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            var done = Expect(MsgType.FileComplete, FileComplete.Parser);
            Assert.False(done.Ok);
            Assert.Equal("hash_mismatch", done.Error.Code);
            Assert.False(File.Exists(dest));
            Assert.False(File.Exists(dest + ".rhpart"));
            Assert.False(File.Exists(dest + FileSessionHandler.PartShaSuffix));
        }

        [Fact]
        public async Task Upload_ExistingFileWithoutOverwrite_IsRefused_WithOverwrite_IsReplaced()
        {
            var dest = _dir.Combine("exists.bin");
            File.WriteAllText(dest, "old");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal("exists", Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error.Code);

            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t2", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data), Overwrite = true });
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t2", Offset = 0, Data = ByteString.CopyFrom(Data) });
            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(Data, File.ReadAllBytes(dest));
        }

        [Fact]
        public async Task Upload_WrongOffset_AndUnknownTransfer_AreFileErrors()
        {
            var dest = _dir.Combine("off.bin");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 3, Data = ByteString.CopyFrom(Data) });
            Assert.Equal("bad_offset", Expect(MsgType.FileError, FileError.Parser).Error.Code);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 0, Data = ByteString.CopyFrom(new byte[50]) });
            Assert.Equal("bad_offset", Expect(MsgType.FileError, FileError.Parser).Error.Code);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "nope", Offset = 0, Data = ByteString.CopyFrom(Data) });
            Assert.Equal("unknown_transfer", Expect(MsgType.FileError, FileError.Parser).Error.Code);
        }

        [Fact]
        public async Task Upload_InvalidPathOrDirectoryTarget_ReadyCarriesError()
        {
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = @"relative\x", Size = 1 });
            Assert.Equal("invalid_path", Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error.Code);
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = _dir.Path, Size = 1 });
            Assert.Equal("io_error", Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error.Code);
        }

        [Fact]
        public async Task PeerError_DropsTransfer_ButKeepsPartForResume()
        {
            var dest = _dir.Combine("peer.bin");
            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 0, Data = ByteString.CopyFrom(Data, 0, 4) });
            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            await Send(MsgType.FileError, new FileError { TransferId = "t", Error = new Error { Code = "cancelled" } });
            await Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 4, Data = ByteString.CopyFrom(Data, 4, 4) });
            Assert.Equal("unknown_transfer", Expect(MsgType.FileError, FileError.Parser).Error.Code);
            Assert.Equal(4, new FileInfo(dest + ".rhpart").Length);

            await Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t2", RemotePath = dest, Size = (ulong)Data.Length, Sha256Hex = Sha(Data) });
            Assert.Equal(4UL, Expect(MsgType.FileUploadReady, FileUploadReady.Parser).ResumeOffset); // same file again: resumes
        }

        // ---- download ----

        [Fact]
        public async Task Download_FromOffset_SendsInfoThenChunksOnAck()
        {
            var src = _dir.Combine("down.bin");
            File.WriteAllBytes(src, Data);
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src, Offset = 2 });
            var info = Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser);
            Assert.Equal((ulong)Data.Length, info.Size);
            Assert.Equal(Sha(Data), info.Sha256Hex);

            var received = new System.Collections.Generic.List<byte>();
            ulong next = 2;
            while (true)
            {
                var chunk = Expect(MsgType.FileChunk, FileChunk.Parser);
                Assert.Equal(next, chunk.Offset);
                Assert.True(chunk.Data.Length <= 4);
                received.AddRange(chunk.Data.ToByteArray());
                next += (ulong)chunk.Data.Length;
                await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = next });
                if (next == info.Size) break;
            }
            Assert.Equal(Data.Skip(2).ToArray(), received.ToArray());
            Assert.True(_transport.NothingSent);
            await Send(MsgType.FileComplete, new FileComplete { TransferId = "d", Ok = true, Sha256Hex = info.Sha256Hex });
            await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = 0 }); // finished: ignored
            Assert.True(_transport.NothingSent);
        }

        [Fact]
        public async Task Download_OffsetAtEnd_SendsOnlyInfo()
        {
            var src = _dir.Combine("end.bin");
            File.WriteAllBytes(src, Data);
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src, Offset = (ulong)Data.Length });
            Assert.Null(Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser).Error);
            Assert.True(_transport.NothingSent);
        }

        [Fact]
        public async Task Download_MissingFileOrBadOffset_InfoCarriesError()
        {
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = _dir.Combine("missing.bin") });
            Assert.Equal("not_found", Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser).Error.Code);

            var src = _dir.Combine("small.bin");
            File.WriteAllBytes(src, Data);
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src, Offset = 1000 });
            Assert.Equal("bad_offset", Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser).Error.Code);
            Assert.True(_transport.NothingSent);
        }

        [Fact]
        public async Task Download_FileDeletedMidway_SendsFileError()
        {
            var src = _dir.Combine("vanish.bin");
            File.WriteAllBytes(src, Data);
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src });
            Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser);
            Expect(MsgType.FileChunk, FileChunk.Parser);
            File.Delete(src);
            await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = 4 });
            Assert.Equal("not_found", Expect(MsgType.FileError, FileError.Parser).Error.Code);
        }

        /// <summary>FileInfo.Length of a file symlink is 0: the Console stored an empty file as complete.</summary>
        [FileLinkFact]
        public async Task Download_FileLink_SendsTheContentOfItsTarget()
        {
            using (var link = FileLink.Get())
            {
                var content = File.ReadAllBytes(link.Path);
                Assert.Equal(0, new FileInfo(link.Path).Length);
                await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = link.Path });
                var info = Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser);
                Assert.Equal((ulong)content.Length, info.Size);
                Assert.Equal(Sha(content), info.Sha256Hex);
                Assert.Equal(content.Take(4).ToArray(), Expect(MsgType.FileChunk, FileChunk.Parser).Data.ToByteArray());
            }
        }

        [Fact]
        public async Task Download_FileThatShrinks_EndsWithFileChanged()
        {
            var src = _dir.Combine("rotated.log");
            File.WriteAllBytes(src, Data);
            await Send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src });
            Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser);
            Expect(MsgType.FileChunk, FileChunk.Parser);
            File.WriteAllBytes(src, Data.Take(6).ToArray()); // the next chunk is cut short
            await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = 4 });
            var error = Expect(MsgType.FileError, FileError.Parser).Error;
            Assert.Equal("file_changed", error.Code);
            Assert.Contains("전송 중 파일이 바뀌었습니다", error.Message);
            await Send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = 4 }); // the transfer is over
            Assert.True(_transport.NothingSent);
        }

        [Fact]
        public async Task Download_FileThatGrows_DeliversWhatWasThereAtTheStart()
        {
            var src = _dir.Combine("busy.log");
            var start = new byte[16 * 1024 * 1024];
            new Random(1).NextBytes(start);
            File.WriteAllBytes(src, start);
            var handler = new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"));
            using (var stop = new CancellationTokenSource())
            using (var writing = new ManualResetEventSlim())
            {
                var writer = Task.Run(() =>
                {
                    using (var fs = new FileStream(src, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        while (!stop.IsCancellationRequested)
                        {
                            fs.Write(Data, 0, Data.Length);
                            fs.Flush();
                            writing.Set();
                        }
                });
                writing.Wait();
                try
                {
                    Func<MsgType, IMessage, Task> send = (type, msg) => handler.HandleAsync(Envelopes.Create(Channel.File, type, msg, 1, "s1"), CancellationToken.None);
                    await send(MsgType.FileDownloadBegin, new FileDownloadBegin { TransferId = "d", RemotePath = src });
                    var info = Expect(MsgType.FileDownloadInfo, FileDownloadInfo.Parser);
                    var received = new MemoryStream();
                    while ((ulong)received.Length < info.Size)
                    {
                        Expect(MsgType.FileChunk, FileChunk.Parser).Data.WriteTo(received);
                        await send(MsgType.FileChunkAck, new FileChunkAck { TransferId = "d", NextOffset = (ulong)received.Length });
                    }
                    Assert.Equal(info.Size, (ulong)received.Length);
                    Assert.Equal(info.Sha256Hex, Sha(received.ToArray()));
                    Assert.Equal(start, received.ToArray().Take(start.Length).ToArray());
                }
                finally { stop.Cancel(); await writer; }
            }
        }

        [Fact]
        public void Sha256_StopsAtTheGivenLength_AndFailsWhenTheFileIsShorter()
        {
            Assert.Equal(Sha(Data.Take(5).ToArray()), FileSessionHandler.Sha256(new MemoryStream(Data), 5));
            var ex = Assert.ThrowsAny<IOException>(() => FileSessionHandler.Sha256(new MemoryStream(Data), Data.Length + 1));
            Assert.Equal("file_changed", FileSessionHandler.ToError(ex).Code);
        }

        // ---- list ----

        [Fact]
        public async Task List_Directory_FlatAndRecursive()
        {
            Directory.CreateDirectory(_dir.Combine("a", "b"));
            File.WriteAllBytes(_dir.Combine("top.txt"), Data);
            File.WriteAllBytes(_dir.Combine("a", "b", "deep.txt"), Data);

            await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r1", Path = _dir.Path });
            var flat = Expect(MsgType.FileListResponse, FileListResponse.Parser);
            Assert.Equal("r1", flat.RequestId);
            Assert.Equal(new[] { "a", "top.txt" }, flat.Entries.Select(e => e.Name).OrderBy(n => n).ToArray());
            var top = flat.Entries.Single(e => e.Name == "top.txt");
            Assert.Equal((ulong)Data.Length, top.Size);
            Assert.False(top.IsDirectory);
            Assert.True(top.ModifiedUnixMs > 0);
            Assert.True(flat.Entries.Single(e => e.Name == "a").IsDirectory);

            await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r2", Path = _dir.Path, Recursive = true });
            var all = Expect(MsgType.FileListResponse, FileListResponse.Parser);
            Assert.Contains(all.Entries, e => e.FullPath == _dir.Combine("a", "b", "deep.txt"));
            Assert.Equal(4, all.Entries.Count);
        }

        [Fact]
        public async Task List_Recursive_NamesTheFoldersItLeftOut()
        {
            Directory.CreateDirectory(_dir.Combine("ok"));
            File.WriteAllBytes(_dir.Combine("ok", "in.txt"), Data);
            Directory.CreateDirectory(_dir.Combine("ok", "locked"));
            var target = _dir.Combine("ok"); // the link points back up
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                "/c mklink /J \"" + _dir.Combine("ok", "link") + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true }))
                p.WaitForExit();
            var locked = new DirectoryInfo(_dir.Combine("ok", "locked"));
            var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            var acl = locked.GetAccessControl();
            acl.AddAccessRule(deny);
            locked.SetAccessControl(acl);
            try
            {
                await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r", Path = _dir.Path, Recursive = true });
                var all = Expect(MsgType.FileListResponse, FileListResponse.Parser);
                Assert.Null(all.Error);
                Assert.Equal(new[] { _dir.Combine("ok", "link"), _dir.Combine("ok", "locked") }, all.Skipped.OrderBy(p => p));
                Assert.Contains(all.Entries, e => e.Name == "in.txt");

                await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r", Path = _dir.Combine("ok") });
                Assert.Empty(Expect(MsgType.FileListResponse, FileListResponse.Parser).Skipped); // browsing leaves nothing out
            }
            finally
            {
                acl.RemoveAccessRule(deny);
                locked.SetAccessControl(acl);
                Directory.Delete(_dir.Combine("ok", "link"));
            }
        }

        [Fact]
        public async Task List_EmptyPath_ListsDrives()
        {
            await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r" });
            var resp = Expect(MsgType.FileListResponse, FileListResponse.Parser);
            Assert.Contains(resp.Entries, e => e.IsDirectory && e.FullPath.StartsWith(Path.GetPathRoot(_dir.Path), StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task List_MissingOrInvalid_Error()
        {
            await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r", Path = _dir.Combine("nope") });
            Assert.Equal("not_found", Expect(MsgType.FileListResponse, FileListResponse.Parser).Error.Code);
            await Send(MsgType.FileListRequest, new FileListRequest { RequestId = "r", Path = "rel" });
            Assert.Equal("invalid_path", Expect(MsgType.FileListResponse, FileListResponse.Parser).Error.Code);
        }

        // ---- ops ----

        [Fact]
        public async Task Ops_MkdirRenameDelete()
        {
            var dir = _dir.Combine("new");
            await Send(MsgType.FileOp, new FileOp { RequestId = "1", Kind = FileOpKind.Mkdir, Path = dir });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.True(Directory.Exists(dir));

            File.WriteAllBytes(Path.Combine(dir, "f.txt"), Data);
            await Send(MsgType.FileOp, new FileOp { RequestId = "2", Kind = FileOpKind.Rename, Path = Path.Combine(dir, "f.txt"), NewPath = Path.Combine(dir, "g.txt") });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.True(File.Exists(Path.Combine(dir, "g.txt")));

            var renamedDir = _dir.Combine("renamed");
            await Send(MsgType.FileOp, new FileOp { RequestId = "3", Kind = FileOpKind.Rename, Path = dir, NewPath = renamedDir });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);

            await Send(MsgType.FileOp, new FileOp { RequestId = "4", Kind = FileOpKind.Delete, Path = renamedDir });
            var notEmpty = Expect(MsgType.FileOpResult, FileOpResult.Parser);
            Assert.False(notEmpty.Ok);
            Assert.Equal("io_error", notEmpty.Error.Code);

            await Send(MsgType.FileOp, new FileOp { RequestId = "5", Kind = FileOpKind.Delete, Path = Path.Combine(renamedDir, "g.txt") });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            File.WriteAllBytes(Path.Combine(renamedDir, "h.txt"), Data);
            await Send(MsgType.FileOp, new FileOp { RequestId = "6", Kind = FileOpKind.Delete, Path = renamedDir, Recursive = true });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.False(Directory.Exists(renamedDir));
        }

        [Fact]
        public async Task Ops_Errors()
        {
            await Send(MsgType.FileOp, new FileOp { RequestId = "1", Kind = FileOpKind.Delete, Path = _dir.Combine("ghost") });
            Assert.Equal("not_found", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            await Send(MsgType.FileOp, new FileOp { RequestId = "2", Kind = FileOpKind.Rename, Path = _dir.Combine("ghost"), NewPath = _dir.Combine("x") });
            Assert.Equal("not_found", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            await Send(MsgType.FileOp, new FileOp { RequestId = "3", Kind = FileOpKind.Unspecified, Path = _dir.Path });
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            await Send(MsgType.FileOp, new FileOp { RequestId = "4", Kind = FileOpKind.Rename, Path = _dir.Path, NewPath = "rel" });
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
        }

        // ---- robustness ----

        [Fact]
        public async Task GarbagePayload_AndUnknownType_AreIgnored()
        {
            var env = new Envelope { Type = MsgType.FileOp, Payload = ByteString.CopyFrom(new byte[] { 0xFF, 0xFF, 0xFF }) };
            await _handler.HandleAsync(env, CancellationToken.None);
            await Send(MsgType.Heartbeat, new Heartbeat());
            Assert.True(_transport.NothingSent);
        }

        /// <summary>Pings are answered inside ReceiveAsync, so one must be pending while a large file is hashed.</summary>
        [Fact]
        public async Task RunAsync_KeepsReceiving_WhileAMessageIsHandled()
        {
            var receives = 0;
            var pendingDuringWork = 0;
            var transport = new CountingTransport(_transport, () => Interlocked.Increment(ref receives));
            var handler = new FileSessionHandler(new EnvelopeConnection(transport, Channel.File, "s1"), freeBytes: _ =>
            {
                pendingDuringWork = Volatile.Read(ref receives);
                return long.MaxValue;
            });
            _transport.Push(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = _dir.Combine("a"), Size = 5, Sha256Hex = "x" }, Channel.File);
            var run = handler.RunAsync(CancellationToken.None);
            Expect(MsgType.FileUploadReady, FileUploadReady.Parser);
            Assert.Equal(2, pendingDuringWork);
            _transport.Incoming.CompleteAdding();
            await run;
        }

        private sealed class CountingTransport : IMessageTransport
        {
            public string CloseReason { get; set; }
            private readonly IMessageTransport _inner;
            private readonly Action _onReceive;
            public CountingTransport(IMessageTransport inner, Action onReceive) { _inner = inner; _onReceive = onReceive; }
            public Task SendAsync(byte[] message, CancellationToken ct) { return _inner.SendAsync(message, ct); }
            public Task<byte[]> ReceiveAsync(CancellationToken ct) { _onReceive(); return _inner.ReceiveAsync(ct); }
            public Task CloseAsync(CancellationToken ct) { return _inner.CloseAsync(ct); }
            public void Dispose() { _inner.Dispose(); }
        }

        private static FileOp ZipOp(string target, params string[] paths)
        {
            var op = new FileOp { RequestId = "z", Kind = FileOpKind.Zip, Path = target };
            op.Paths.AddRange(paths);
            return op;
        }

        [Fact]
        public async Task Zip_PacksFilesAndFolders_WithRelativeNames()
        {
            Directory.CreateDirectory(_dir.Combine("폴더\\빈 폴더"));
            File.WriteAllText(_dir.Combine("폴더\\안쪽.txt"), "inner");
            File.WriteAllText(_dir.Combine("a.txt"), "outer");
            File.SetLastWriteTime(_dir.Combine("a.txt"), new DateTime(1975, 1, 1)); // zip cannot store it
            var target = _dir.Combine("out.zip");

            await Send(MsgType.FileOp, ZipOp(target, _dir.Combine("폴더"), _dir.Combine("a.txt")));

            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(target))
            {
                Assert.Equal(new[] { "a.txt", "폴더/", "폴더/빈 폴더/", "폴더/안쪽.txt" }, zip.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal));
                using (var r = new StreamReader(zip.GetEntry("폴더/안쪽.txt").Open())) Assert.Equal("inner", r.ReadToEnd());
            }
        }

        [Fact]
        public async Task Zip_Failures_NameTheReason_AndLeaveNothingBehind()
        {
            var a = _dir.Combine("a.txt");
            File.WriteAllText(a, "x");
            File.WriteAllText(_dir.Combine("there.zip"), "keep");
            await Send(MsgType.FileOp, ZipOp(_dir.Combine("there.zip"), a));
            Assert.Equal("exists", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            Assert.Equal("keep", File.ReadAllText(_dir.Combine("there.zip")));

            using (new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.None))
                await Send(MsgType.FileOp, ZipOp(_dir.Combine("new.zip"), a));
            var locked = Expect(MsgType.FileOpResult, FileOpResult.Parser);
            Assert.Equal("zip_source", locked.Error.Code);
            Assert.Contains("a.txt", locked.Error.Message);

            await Send(MsgType.FileOp, ZipOp(_dir.Combine("new.zip")));
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            await Send(MsgType.FileOp, ZipOp(_dir.Combine("new.zip"), "relative.txt"));
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            await Send(MsgType.FileOp, ZipOp(_dir.Combine("new.zip"), @"C:\"));
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
            Assert.Equal(new[] { "a.txt", "there.zip" }, Directory.GetFiles(_dir.Path).Select(Path.GetFileName).OrderBy(n => n));
        }

        [Fact]
        public async Task Zip_RegistersItsPart_SoALeftoverIsSwept()
        {
            File.WriteAllText(_dir.Combine("a.txt"), "x");
            var list = _dir.Combine("parts.txt");
            string during = null;
            var parts = new PartRegistry(list);
            var handler = new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"), parts: parts);
            using (var watcher = new FileSystemWatcher(_dir.Path, "*" + FileSessionHandler.PartSuffix))
            {
                var seen = new ManualResetEventSlim();
                watcher.Created += (s, e) => { during = e.FullPath; seen.Set(); };
                watcher.EnableRaisingEvents = true;
                await handler.HandleAsync(Envelopes.Create(Channel.File, MsgType.FileOp, ZipOp(_dir.Combine("out.zip"), _dir.Combine("a.txt")), 1, "s1"), CancellationToken.None);
                Assert.True(seen.Wait(5000));
            }
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.StartsWith(_dir.Combine("out.zip."), during);
            Assert.Equal("", File.ReadAllText(list).Trim('\uFEFF')); // was listed, forgotten when done
        }

        [Fact]
        public async Task Zip_Stops_WhenTheConsoleLeaves()
        {
            File.WriteAllText(_dir.Combine("a.txt"), "x");
            _transport.Push(MsgType.FileOp, ZipOp(_dir.Combine("out.zip"), _dir.Combine("a.txt")), Channel.File);
            _transport.Incoming.CompleteAdding();
            // The receive that is pending during the work has already ended here.
            var handler = new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"));
            await handler.RunAsync(CancellationToken.None);
            Assert.Equal(new[] { "a.txt" }, Directory.GetFiles(_dir.Path).Select(Path.GetFileName));
        }

        [Fact]
        public async Task Delete_RefusesAWholeDrive()
        {
            // A drive letter that does not exist: harmless if the check were missing.
            var free = Enumerable.Range('A', 26).Select(c => (char)c + ":\\").First(d => !Directory.Exists(d));
            await Send(MsgType.FileOp, new FileOp { RequestId = "d", Kind = FileOpKind.Delete, Path = free, Recursive = true });
            Assert.Equal("invalid_path", Expect(MsgType.FileOpResult, FileOpResult.Parser).Error.Code);
        }

        [Fact]
        public async Task RunAsync_ProcessesUntilPeerCloses()
        {
            _transport.Push(MsgType.FileOp, new FileOp { RequestId = "x", Kind = FileOpKind.Mkdir, Path = _dir.Combine("run") }, Channel.File);
            _transport.Incoming.CompleteAdding();
            await _handler.RunAsync(CancellationToken.None);
            Assert.True(Directory.Exists(_dir.Combine("run")));
        }

        [Fact]
        public void ToError_MapsExceptionTypes()
        {
            Assert.Equal("access_denied", FileSessionHandler.ToError(new UnauthorizedAccessException()).Code);
            Assert.Equal("not_found", FileSessionHandler.ToError(new DirectoryNotFoundException()).Code);
            Assert.Equal("io_error", FileSessionHandler.ToError(new IOException()).Code);
            Assert.Equal("invalid_path", FileSessionHandler.ToError(new NotSupportedException()).Code);
        }
    }
}
