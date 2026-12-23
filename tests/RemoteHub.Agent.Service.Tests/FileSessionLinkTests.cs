using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>SEC-2b: a user of the PC swaps a folder for a link; the SYSTEM service must not write or delete behind it.</summary>
    public class FileSessionLinkTests : IDisposable
    {
        private static readonly byte[] Data = Encoding.ASCII.GetBytes("hello world!");
        private readonly TempDir _temp = new TempDir();
        private readonly FakeTransport _transport = new FakeTransport();
        private readonly FileSessionHandler _h;
        private readonly string _dir, _victim;

        public FileSessionLinkTests()
        {
            _h = new FileSessionHandler(new EnvelopeConnection(_transport, Channel.File, "s1"));
            _dir = _temp.Combine("public");
            _victim = _temp.Combine("victim");
            Directory.CreateDirectory(_dir);
            Directory.CreateDirectory(_victim);
        }

        public void Dispose() { _temp.Dispose(); }

        private Task Send(MsgType type, IMessage msg) { return _h.HandleAsync(Envelopes.Create(Channel.File, type, msg, 1, "s1"), CancellationToken.None); }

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

        private Task Begin(string path, byte[] expected)
        {
            return Send(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t", RemotePath = path, Size = (ulong)Data.Length, Sha256Hex = Sha(expected), Overwrite = true });
        }

        private Task Chunk() { return Send(MsgType.FileChunk, new FileChunk { TransferId = "t", Offset = 0, Data = ByteString.CopyFrom(Data) }); }

        private void AssertRefused(Error error)
        {
            Assert.Equal("linked_path", error.Code);
            Assert.Contains("실제 위치 " + _victim, error.Message);
        }

        [Fact]
        public async Task Upload_IntoALink_IsRefused()
        {
            Links.Swap(_dir, _victim);
            await Begin(Path.Combine(_dir, "new", "x.bin"), Data);
            AssertRefused(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            Assert.Empty(Directory.GetFileSystemEntries(_victim));
        }

        [Fact]
        public async Task Chunk_AfterTheFolderWasSwapped_IsNotWritten()
        {
            var dest = Path.Combine(_dir, "x.bin");
            await Begin(dest, Data);
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            Links.Swap(_dir, _victim);
            await Chunk();
            AssertRefused(Expect(MsgType.FileError, FileError.Parser).Error);
            Assert.Empty(Directory.GetFileSystemEntries(_victim));
        }

        [Theory]
        [InlineData(true)]  // would replace the target's file
        [InlineData(false)] // would delete the target's part
        public async Task Finish_AfterTheFolderWasSwapped_ChangesNothing(bool hashMatches)
        {
            var dest = Path.Combine(_dir, "x.bin");
            await Begin(dest, hashMatches ? Data : new byte[] { 1 });
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            File.WriteAllText(Path.Combine(_victim, "x.bin"), "keep");
            File.WriteAllBytes(Path.Combine(_victim, "x.bin" + FileSessionHandler.PartSuffix), Data);
            File.WriteAllText(Path.Combine(_victim, "x.bin" + FileSessionHandler.PartShaSuffix), "keep");
            _transport.AfterSend = t => { if (t == MsgType.FileChunkAck) Links.Swap(_dir, _victim); };

            await Chunk();

            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            var done = Expect(MsgType.FileComplete, FileComplete.Parser);
            Assert.False(done.Ok);
            AssertRefused(done.Error);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(_victim, "x.bin")));
            Assert.Equal(3, Directory.GetFiles(_victim).Length);
        }

        [Fact]
        public async Task Upload_HashRecordIsAHardLink_IsRefused()
        {
            var dest = Path.Combine(_dir, "x.bin");
            var kept = Victim("keep");
            Links.Hard(dest + FileSessionHandler.PartShaSuffix, kept);
            await Begin(dest, Data);
            AssertHardLinkRefused(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            Assert.Equal("keep", File.ReadAllText(kept));
        }

        [Fact]
        public async Task Chunk_PartIsAHardLink_IsNotWritten()
        {
            var dest = Path.Combine(_dir, "x.bin");
            var kept = Victim("");
            await Begin(dest, Data);
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            Links.Hard(dest + FileSessionHandler.PartSuffix, kept);
            await Chunk();
            AssertHardLinkRefused(Expect(MsgType.FileError, FileError.Parser).Error);
            Assert.Equal("", File.ReadAllText(kept));
        }

        /// <summary>Same content as the upload: replacing would give the other file the access rights of the target.</summary>
        [Fact]
        public async Task Finish_CompletePartIsAHardLink_IsRefused()
        {
            var dest = Path.Combine(_dir, "x.bin");
            File.WriteAllText(dest, "old");
            Links.Hard(dest + FileSessionHandler.PartSuffix, Victim(Encoding.ASCII.GetString(Data)));
            File.WriteAllText(dest + FileSessionHandler.PartShaSuffix, Sha(Data));
            await Begin(dest, Data);
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            var done = Expect(MsgType.FileComplete, FileComplete.Parser);
            Assert.False(done.Ok);
            AssertHardLinkRefused(done.Error);
            Assert.Equal("old", File.ReadAllText(dest));
        }

        [Fact]
        public async Task HardLinkedTarget_CanBeOverwrittenAndDeleted_TheOtherNameKeepsItsContent()
        {
            var dest = Path.Combine(_dir, "x.bin");
            var kept = Victim("keep");
            Links.Hard(dest, kept);
            await Begin(dest, Data);
            Assert.Null(Expect(MsgType.FileUploadReady, FileUploadReady.Parser).Error);
            await Chunk();
            Expect(MsgType.FileChunkAck, FileChunkAck.Parser);
            Assert.True(Expect(MsgType.FileComplete, FileComplete.Parser).Ok);
            Assert.Equal(Data, File.ReadAllBytes(dest));
            Assert.Equal("keep", File.ReadAllText(kept));

            var second = Path.Combine(_dir, "y.bin");
            Links.Hard(second, kept);
            await Send(MsgType.FileOp, new FileOp { Kind = FileOpKind.Delete, Path = second });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.False(File.Exists(second));
            Assert.Equal("keep", File.ReadAllText(kept));
        }

        private string Victim(string content)
        {
            var file = Path.Combine(_victim, "kept.txt");
            File.WriteAllText(file, content);
            return file;
        }

        private static void AssertHardLinkRefused(Error error)
        {
            Assert.Equal("linked_path", error.Code);
            Assert.Contains("하드 링크", error.Message);
        }

        [Fact]
        public async Task Ops_BehindALink_AreRefused()
        {
            var sub = Path.Combine(_victim, "sub");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(_victim, "a.txt"), "keep");
            File.WriteAllText(Path.Combine(sub, "b.txt"), "keep");
            var own = _temp.Combine("own.txt");
            File.WriteAllText(own, "own");
            Links.Swap(_dir, _victim);

            foreach (var op in new[]
            {
                new FileOp { Kind = FileOpKind.Delete, Path = Path.Combine(_dir, "a.txt") },
                new FileOp { Kind = FileOpKind.Delete, Path = Path.Combine(_dir, "sub"), Recursive = true },
                new FileOp { Kind = FileOpKind.Rename, Path = Path.Combine(_dir, "a.txt"), NewPath = _temp.Combine("taken.txt") },
                new FileOp { Kind = FileOpKind.Rename, Path = own, NewPath = Path.Combine(_dir, "planted.txt") },
                new FileOp { Kind = FileOpKind.Mkdir, Path = Path.Combine(_dir, "new", "deep") },
                new FileOp { Kind = FileOpKind.Zip, Path = Path.Combine(_dir, "new.zip"), Paths = { own } },
            })
            {
                await Send(MsgType.FileOp, op);
                var result = Expect(MsgType.FileOpResult, FileOpResult.Parser);
                Assert.False(result.Ok, op.ToString());
                AssertRefused(result.Error);
            }
            Assert.Equal(2, Directory.GetFileSystemEntries(_victim).Length);
            Assert.True(File.Exists(Path.Combine(_victim, "a.txt")) && File.Exists(Path.Combine(sub, "b.txt")) && File.Exists(own));
        }

        [Fact]
        public async Task DeleteAndRename_OfALinkItself_ActOnTheLink()
        {
            File.WriteAllText(Path.Combine(_victim, "a.txt"), "keep");
            var link = _temp.Combine("link");
            var renamed = _temp.Combine("renamed");
            Links.Junction(link, _victim);

            await Send(MsgType.FileOp, new FileOp { Kind = FileOpKind.Rename, Path = link, NewPath = renamed });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.True((File.GetAttributes(renamed) & FileAttributes.ReparsePoint) != 0);

            await Send(MsgType.FileOp, new FileOp { Kind = FileOpKind.Delete, Path = renamed, Recursive = true });
            Assert.True(Expect(MsgType.FileOpResult, FileOpResult.Parser).Ok);
            Assert.False(Directory.Exists(renamed));

            Links.Junction(Path.Combine(_dir, "inside"), _victim);
            await Send(MsgType.FileOp, new FileOp { Kind = FileOpKind.Delete, Path = _dir, Recursive = true });
            // .NET Framework removes the link but may report access_denied for the folder; deleting again then works.
            Expect(MsgType.FileOpResult, FileOpResult.Parser);
            Assert.False(Directory.Exists(Path.Combine(_dir, "inside")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(_victim, "a.txt")));
        }
    }
}
