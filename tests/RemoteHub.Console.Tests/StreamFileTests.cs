using System.Security.Cryptography;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Services;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using RemoteHub.Tests;

namespace RemoteHub.Console.Tests;

public class ViewerSessionTests
{
    private sealed class SolidDecoder : ITileDecoder
    {
        public DecodedTile Decode(Tile t)
        {
            if (t.Data.Length == 0) throw new InvalidOperationException("bad tile");
            return new DecodedTile(t.X, t.Y, t.Width, t.Height, Enumerable.Repeat(t.Data[0], t.Width * t.Height * 4).ToArray());
        }
    }

    private static (ViewerSession vs, EnvelopeConnection agent, CancellationTokenSource cts) Make(bool control, Func<long>? clock = null)
    {
        var (a, b) = MemoryTransport.CreatePair();
        var vs = new ViewerSession(new EnvelopeConnection(a, Channel.Stream, "S1"), control, new SolidDecoder(), clock ?? (() => 1000));
        return (vs, new EnvelopeConnection(b, Channel.Stream, "S1"), new CancellationTokenSource(TimeSpan.FromSeconds(10)));
    }

    private static Frame KeyFrame(int w, int h, byte v)
    {
        var f = new Frame { Codec = "jpeg-tiles", Width = w, Height = h, KeyFrame = true, Quality = 80, FrameNo = 1 };
        f.Tiles.Add(new Tile { X = 0, Y = 0, Width = w, Height = h, Data = ByteString.CopyFrom(v) });
        return f;
    }

    [Fact]
    public async Task Frame_ResizesBufferAndBlitsTiles()
    {
        var (vs, agent, cts) = Make(true);
        var applied = new List<(PixelRect, bool)>();
        vs.FrameApplied += (r, resized) => applied.Add((r, resized));
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        await agent.SendAsync(MsgType.Frame, KeyFrame(4, 2, 5), cts.Token);
        var delta = new Frame { Codec = "jpeg-tiles", Width = 4, Height = 2 };
        delta.Tiles.Add(new Tile { X = 2, Y = 0, Width = 2, Height = 2, Data = ByteString.CopyFrom(9) });
        await agent.SendAsync(MsgType.Frame, delta, cts.Token);
        await agent.CloseAsync(cts.Token);
        await closed.Task;

        applied.Should().HaveCount(2);
        applied[0].Item1.Should().Be(new PixelRect(0, 0, 4, 2));
        applied[0].Item2.Should().BeTrue();
        applied[1].Item1.Should().Be(new PixelRect(2, 0, 2, 2));
        applied[1].Item2.Should().BeFalse();
        var px = vs.Buffer.Snapshot();
        px[0].Should().Be(5);
        px[2 * 4].Should().Be(9);
        vs.Stats.Codec.Should().Be("jpeg-tiles");
        vs.Stats.Width.Should().Be(4);
        await run;
    }

    [Fact]
    public async Task CorruptTile_IsSkipped_StreamContinues_UnknownCodecIgnored()
    {
        var (vs, agent, cts) = Make(false);
        int applied = 0;
        vs.FrameApplied += (_, _) => applied++;
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        var f = KeyFrame(2, 2, 1);
        f.Tiles.Add(new Tile { X = 0, Y = 0, Width = 1, Height = 1 }); // empty data -> decoder throws
        await agent.SendAsync(MsgType.Frame, f, cts.Token);
        await agent.SendAsync(MsgType.Frame, new Frame { Codec = "h264", Width = 2, Height = 2 }, cts.Token);
        await agent.CloseAsync(cts.Token);
        await closed.Task;

        applied.Should().Be(1);
        await run;
    }

    [Fact]
    public async Task MonitorList_Clipboard_Pong_AreSurfaced()
    {
        long now = 1000;
        var (vs, agent, cts) = Make(true, () => now);
        MonitorList? ml = null; string? clip = null;
        vs.MonitorsReceived += m => ml = m;
        vs.ClipboardReceived += c => clip = c;
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        var list = new MonitorList { Current = 1 };
        list.Monitors.Add(new MonitorInfo { Index = 0 });
        list.Monitors.Add(new MonitorInfo { Index = 1 });
        await agent.SendAsync(MsgType.MonitorList, list, cts.Token);
        await agent.SendAsync(MsgType.Clipboard, new RemoteHub.Protocol.Clipboard { Text = "hi" }, cts.Token);
        now = 1100;
        await agent.SendAsync(MsgType.Pong, new Ping { TimestampMs = 1000 }, cts.Token);
        await agent.CloseAsync(cts.Token);
        await closed.Task;

        ml!.Monitors.Should().HaveCount(2);
        clip.Should().Be("hi");
        vs.Stats.LatencyMs.Should().Be(50);
        await run;
    }

    [Fact]
    public async Task ControlMode_SendsInput_ViewMode_Blocks()
    {
        var (ctl, agentC, cts) = Make(true);
        (await ctl.SendMouseAsync(new MouseEvent { Action = MouseAction.Move, X = 3, Y = 4 })).Should().BeTrue();
        (await ctl.SendKeysAsync(KeyMapper.WinKey())).Should().BeTrue();
        (await ctl.SendClipboardAsync("x")).Should().BeTrue();
        (await ctl.SendSettingsAsync(1, StreamQuality.Low, true)).Should().BeTrue();
        (await ctl.SendPingAsync()).Should().BeTrue();
        var types = new List<MsgType>();
        for (int i = 0; i < 6; i++) types.Add((await agentC.ReceiveAsync(cts.Token))!.Type);
        types.Should().Equal(MsgType.MouseEvent, MsgType.KeyEvent, MsgType.KeyEvent, MsgType.Clipboard, MsgType.StreamSettings, MsgType.Ping);

        var (view, agentV, cts2) = Make(false);
        (await view.SendMouseAsync(new MouseEvent())).Should().BeFalse();
        (await view.SendKeyAsync(new KeyEvent())).Should().BeFalse();
        (await view.SendClipboardAsync("x")).Should().BeFalse();
        (await view.SendSettingsAsync(0, StreamQuality.Auto, false)).Should().BeTrue(); // settings are allowed in view mode
        (await agentV.ReceiveAsync(cts2.Token))!.Type.Should().Be(MsgType.StreamSettings);
    }

    [Fact]
    public async Task Send_AfterPeerClosed_ReturnsFalse()
    {
        var (vs, agent, cts) = Make(true);
        vs.Dispose();
        (await vs.SendMouseAsync(new MouseEvent())).Should().BeFalse();
    }

    [Fact]
    public async Task PingLoop_SendsPings_UntilCancelled()
    {
        var (vs, agent, cts) = Make(true);
        using var loopCts = new CancellationTokenSource();
        var loop = vs.PingLoopAsync(TimeSpan.FromMilliseconds(10), loopCts.Token);
        (await agent.ReceiveAsync(cts.Token))!.Type.Should().Be(MsgType.Ping);
        (await agent.ReceiveAsync(cts.Token))!.Type.Should().Be(MsgType.Ping);
        loopCts.Cancel();
        await loop;
        await vs.CloseAsync();
    }
}

public class FileTransferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rh-ft-" + Guid.NewGuid().ToString("N"));
    public FileTransferTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private string WriteLocal(string name, byte[] data) { var p = Path.Combine(_dir, name); File.WriteAllBytes(p, data); return p; }
    private static byte[] Data(int n) { var d = new byte[n]; new Random(7).NextBytes(d); return d; }

    private static (FileSession s, FakeFileAgent a, CancellationTokenSource cts) NewSession()
    {
        var (c, a) = MemoryTransport.CreatePair();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var session = new FileSession(new EnvelopeConnection(c, Channel.File, "F1"));
        session.Start(cts.Token);
        var agent = new FakeFileAgent(a);
        agent.Start(cts.Token);
        return (session, agent, cts);
    }

    [Fact]
    public async Task Upload_SendsChunksStopAndWait_AndVerifiesHash()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize * 2 + 100);
        var progress = new List<TransferProgress>();
        await s.UploadAsync(WriteLocal("a.bin", data), @"C:\dst\a.bin", true, new Progress<TransferProgress>(progress.Add), cts.Token);
        await Task.Delay(50);

        agent.Files[@"C:\dst\a.bin"].Should().Equal(data);
        agent.ChunksReceived.Should().Be(3);
        progress.Last().Should().Be(new TransferProgress("a.bin", data.Length, data.Length));
    }

    [Fact]
    public async Task Upload_ZeroByteFile_StillCompletes()
    {
        var (s, agent, cts) = NewSession();
        await s.UploadAsync(WriteLocal("z.bin", Array.Empty<byte>()), @"C:\z.bin", false, null, cts.Token);
        agent.Files[@"C:\z.bin"].Should().BeEmpty();
    }

    [Fact]
    public async Task Upload_ResumesFromRemoteOffset()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize + 500);
        agent.Partials[@"C:\r.bin"] = data.Take(ProtocolInfo.FileChunkSize).ToArray();
        await s.UploadAsync(WriteLocal("r.bin", data), @"C:\r.bin", true, null, cts.Token);
        agent.ChunksReceived.Should().Be(1);
        agent.Files[@"C:\r.bin"].Should().Equal(data);
    }

    [Fact]
    public async Task Upload_HashMismatchFromAgent_IsReported()
    {
        var (s, agent, cts) = NewSession();
        agent.CorruptHash = true;
        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.UploadAsync(WriteLocal("h.bin", Data(10)), @"C:\h", true, null, cts.Token));
        ex.Message.Should().Contain("무결성");
    }

    [Fact]
    public async Task Upload_AgentReportsFailure_AndBadAck()
    {
        var (s, agent, cts) = NewSession();
        agent.FailComplete = true;
        (await Assert.ThrowsAsync<FileTransferException>(() => s.UploadAsync(WriteLocal("f.bin", Data(10)), @"C:\f", true, null, cts.Token)))
            .Message.Should().Contain("디스크 공간 부족");

        var (s2, agent2, cts2) = NewSession();
        agent2.BadAckOffset = true;
        (await Assert.ThrowsAsync<FileTransferException>(() => s2.UploadAsync(WriteLocal("g.bin", Data(10)), @"C:\g", true, null, cts2.Token)))
            .Message.Should().Contain("오프셋");
    }

    [Fact]
    public async Task Upload_RemotePartialLargerThanSource_Fails()
    {
        var (s, agent, cts) = NewSession();
        agent.Partials[@"C:\p"] = new byte[50];
        await Assert.ThrowsAsync<FileTransferException>(() => s.UploadAsync(WriteLocal("p.bin", Data(10)), @"C:\p", true, null, cts.Token));
    }

    /// <summary>FileInfo.Length of a file symlink is 0: the agent got an empty file with the hash of the content and refused it every time.</summary>
    [FileLinkFact]
    public async Task Upload_FileLink_SendsTheContentOfItsTarget()
    {
        using var link = FileLink.Get();
        var (s, agent, cts) = NewSession();
        await s.UploadAsync(link.Path, @"C:\link", true, null, cts.Token);
        agent.Files[@"C:\link"].SequenceEqual(File.ReadAllBytes(link.Path)).Should().BeTrue();
    }

    [Fact]
    public async Task Upload_SourceShrinksMeanwhile_FailsAtOnce()
    {
        var (s, agent, cts) = NewSession();
        var path = WriteLocal("shrink.log", Data(ProtocolInfo.FileChunkSize + 500));
        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.UploadAsync(path, @"C:\s", true, null, cts.Token,
            onAccepted: () => File.WriteAllBytes(path, Data(10))));
        ex.Message.Should().Contain("전송 중 파일이 바뀌었습니다");
        agent.ChunksReceived.Should().Be(0);
    }

    [Fact]
    public async Task Upload_SourceGrowsMeanwhile_SendsWhatWasThereAtTheStart()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(500);
        var path = WriteLocal("grow.log", data);
        await s.UploadAsync(path, @"C:\g", true, null, cts.Token, onAccepted: () => File.AppendAllText(path, "one more line"));
        agent.Files[@"C:\g"].Should().Equal(data);
    }

    [Fact]
    public async Task Download_EmptyChunk_FailsAtOnce()
    {
        var (s, agent, cts) = NewSession();
        agent.Files[@"C:\x"] = Data(100);
        agent.EmptyChunks = true;
        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.DownloadAsync(@"C:\x", Path.Combine(_dir, "x"), null, cts.Token));
        ex.Message.Should().Contain("전송 중 파일이 바뀌었습니다");
    }

    [Fact]
    public async Task Download_WritesFileAfterVerifying_RemovesPartial()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize + 77);
        agent.Files[@"C:\src\d.bin"] = data;
        var local = Path.Combine(_dir, "out", "d.bin");
        await s.DownloadAsync(@"C:\src\d.bin", local, null, cts.Token);
        File.ReadAllBytes(local).Should().Equal(data);
        File.Exists(local + ".rhpart").Should().BeFalse();
    }

    [Fact]
    public async Task Download_ResumesFromLocalPartial()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize * 2);
        agent.Files[@"C:\x"] = data;
        var local = Path.Combine(_dir, "x.bin");
        File.WriteAllBytes(local + ".rhpart", data.Take(ProtocolInfo.FileChunkSize).ToArray());
        File.WriteAllText(local + FileSession.PartialShaSuffix, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant());
        await s.DownloadAsync(@"C:\x", local, null, cts.Token);
        File.ReadAllBytes(local).Should().Equal(data);
        agent.DownloadBegins.Should().Be(1);
        File.Exists(local + FileSession.PartialShaSuffix).Should().BeFalse();
    }

    [Fact]
    public async Task Download_PartialOfOtherVersion_CancelsAndRestartsFromZero()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize * 2);
        agent.Files[@"C:\x"] = data;
        var local = Path.Combine(_dir, "v2.bin");
        File.WriteAllBytes(local + ".rhpart", new byte[ProtocolInfo.FileChunkSize]);            // left by an older version
        File.WriteAllText(local + FileSession.PartialShaSuffix, new string('0', 64));
        await s.DownloadAsync(@"C:\x", local, null, cts.Token);
        File.ReadAllBytes(local).Should().Equal(data);
        agent.DownloadBegins.Should().Be(2);
        agent.PeerErrors.Should().ContainSingle();
    }

    [Fact]
    public async Task Download_PartialWithoutHashRecord_RestartsFromZero()
    {
        var (s, agent, cts) = NewSession();
        var data = Data(ProtocolInfo.FileChunkSize + 10);
        agent.Files[@"C:\x"] = data;
        var local = Path.Combine(_dir, "legacy.bin");
        File.WriteAllBytes(local + ".rhpart", new byte[ProtocolInfo.FileChunkSize]);
        await s.DownloadAsync(@"C:\x", local, null, cts.Token);
        File.ReadAllBytes(local).Should().Equal(data);
    }

    [Fact]
    public async Task Download_HashMismatch_DeletesPartialAndThrows()
    {
        var (s, agent, cts) = NewSession();
        agent.Files[@"C:\x"] = Data(100);
        agent.CorruptHash = true;
        var local = Path.Combine(_dir, "bad.bin");
        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.DownloadAsync(@"C:\x", local, null, cts.Token));
        ex.Message.Should().Contain("무결성");
        File.Exists(local).Should().BeFalse();
        File.Exists(local + ".rhpart").Should().BeFalse();
    }

    [Fact]
    public async Task Download_ErrorFromAgent_AndOversizedPartial()
    {
        var (s, agent, cts) = NewSession();
        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.DownloadAsync(@"C:\missing", Path.Combine(_dir, "m"), null, cts.Token));
        ex.Message.Should().Contain("찾을 수");

        agent.Files[@"C:\small"] = Data(5);
        var local = Path.Combine(_dir, "small.bin");
        File.WriteAllBytes(local + ".rhpart", new byte[100]);                                   // bigger than the source: agent says bad_offset, discarded
        File.WriteAllText(local + FileSession.PartialShaSuffix, "OLD");
        await s.DownloadAsync(@"C:\small", local, null, cts.Token);
        File.ReadAllBytes(local).Should().Equal(Data(5));
    }

    [Fact]
    public async Task ListAndOps_Work_AndErrorsSurface()
    {
        var (s, agent, cts) = NewSession();
        agent.ListEntries.Add(new FileEntry { Name = "a", FullPath = @"C:\a", IsDirectory = true });
        (await s.ListAsync(@"C:\", false, cts.Token)).Should().ContainSingle().Which.Name.Should().Be("a");
        await Assert.ThrowsAsync<FileTransferException>(() => s.ListAsync(@"C:\denied", false, cts.Token));
        await s.OpAsync(FileOpKind.Mkdir, @"C:\new", "", false, cts.Token);
        agent.Dirs.Should().Contain(@"C:\new");
        await Assert.ThrowsAsync<FileTransferException>(() => s.OpAsync(FileOpKind.Delete, @"C:\bad", "", false, cts.Token));
    }

    [Fact]
    public async Task ConnectionDrop_FailsWithSessionClosed()
    {
        var (s, agent, cts) = NewSession();
        agent.DropAfterChunks = 1;
        var data = Data(ProtocolInfo.FileChunkSize * 2);
        await Assert.ThrowsAsync<FileSessionClosedException>(() => s.UploadAsync(WriteLocal("d.bin", data), @"C:\d", true, null, cts.Token));
        s.IsClosed.Should().BeTrue();
        await Assert.ThrowsAsync<FileSessionClosedException>(() => s.ListAsync("", false, cts.Token));
    }

    [Fact]
    public async Task Service_ResumesUploadOnNewSession_AfterDrop()
    {
        var agents = new List<FakeFileAgent>();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int opens = 0;
        var svc = new FileTransferService(async ct =>
        {
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F" + opens));
            s.Start(cts.Token);
            var agent = new FakeFileAgent(a);
            if (opens > 0)
            {
                await agents[0].Loop; // the dropped agent keeps its .rhpart; the new session sees it
                foreach (var kv in agents[0].Partials) agent.Partials[kv.Key] = kv.Value;
            }
            if (opens++ == 0) agent.DropAfterChunks = 1;
            agent.Start(cts.Token);
            agents.Add(agent);
            return s;
        }, 3, _ => TimeSpan.FromMilliseconds(5));

        var data = Data(ProtocolInfo.FileChunkSize * 2 + 10);
        await svc.UploadAsync(WriteLocal("res.bin", data), @"C:\res", null, null, cts.Token);

        opens.Should().Be(2);
        agents[1].Files[@"C:\res"].Should().Equal(data);
        agents[1].ChunksReceived.Should().Be(2); // only the remaining two chunks were sent
    }

    [Fact]
    public async Task Service_WaitsForOfflineDevice_ThenResumesUpload()
    {
        // Arrange: the agent dies after 1 chunk; more refusals follow than there are retry attempts
        var agents = new List<FakeFileAgent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int opens = 0, waits = 0;
        var svc = new FileTransferService(async _ =>
        {
            var n = opens++;
            if (n is >= 1 and <= 5) throw new DeviceOfflineException("offline");
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F" + n));
            s.Start(cts.Token);
            var agent = new FakeFileAgent(a);
            if (n == 0) agent.DropAfterChunks = 1;
            else
            {
                await agents[0].Loop;
                foreach (var kv in agents[0].Partials) agent.Partials[kv.Key] = kv.Value;
            }
            agent.Start(cts.Token);
            agents.Add(agent);
            return s;
        }, 2, _ => TimeSpan.Zero, offlinePoll: TimeSpan.FromMilliseconds(1));
        var data = Data(ProtocolInfo.FileChunkSize * 2 + 10);

        // Act
        await svc.UploadAsync(WriteLocal("off.bin", data), @"C:\off", null,
            new SyncProgress(p => { if (p.Stage == TransferStage.WaitingForDevice) waits++; }), cts.Token);

        // Assert
        waits.Should().Be(5);
        agents[1].Files[@"C:\off"].Should().Equal(data);
        agents[1].ChunksReceived.Should().Be(2);
    }

    [Fact]
    public async Task Service_OfflineDevice_TransferGivesUpAfterTheWait_ListFailsAtOnce()
    {
        int opens = 0;
        var svc = new FileTransferService(_ => { opens++; throw new DeviceOfflineException("offline"); }, 5, _ => TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(5));

        await Assert.ThrowsAsync<DeviceOfflineException>(() => svc.ListAsync("", false, CancellationToken.None));
        opens.Should().Be(1);

        var folder = Directory.CreateDirectory(Path.Combine(_dir, "offline-folder")).FullName;
        await Assert.ThrowsAsync<DeviceOfflineException>(() => svc.UploadFolderAsync(folder, @"C:\d", null, null, CancellationToken.None));
        opens.Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task Service_DoesNotRetryLogicalErrors()
    {
        int opens = 0;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var svc = new FileTransferService(ct =>
        {
            opens++;
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File));
            s.Start(cts.Token);
            new FakeFileAgent(a).Start(cts.Token);
            return Task.FromResult(s);
        }, 3, _ => TimeSpan.Zero);
        await Assert.ThrowsAsync<FileTransferException>(() => svc.DownloadAsync(@"C:\nope", Path.Combine(_dir, "n"), null, null, cts.Token));
        opens.Should().Be(1);
        svc.Dispose();
    }

    [Fact]
    public async Task Upload_LostAnswerAfterFinish_RetriesWithoutAsking()
    {
        // Arrange: the first agent accepts the upload, stores the file and drops before saying so
        var agents = new List<FakeFileAgent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var svc = new FileTransferService(async _ =>
        {
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
            s.Start(cts.Token);
            var agent = new FakeFileAgent(a);
            if (agents.Count == 0) agent.DropAfterChunks = 1;
            else { await agents[0].Loop; agent.Files[@"C:\one"] = Data(10); }
            agent.Start(cts.Token);
            agents.Add(agent);
            return s;
        }, 3, _ => TimeSpan.Zero);

        // Act
        var skipped = await svc.UploadAsync(WriteLocal("one.bin", Data(10)), @"C:\one", (_, _) => throw new InvalidOperationException("asked"), null, cts.Token);

        // Assert
        skipped.Should().Be(0);
        agents.Should().HaveCount(2);
    }

    /// <summary>The agent hashes the whole file before its first answer: longer than the normal reply timeout.</summary>
    [Fact]
    public async Task Download_SlowRemoteCheck_IsNotATimeout_AndIsReported()
    {
        var (c, a) = MemoryTransport.CreatePair();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"), TimeSpan.FromMilliseconds(200));
        s.Start(cts.Token);
        var agent = new EnvelopeConnection(a, Channel.File);
        var stages = new System.Collections.Concurrent.ConcurrentQueue<TransferStage>();
        var data = Data(5);

        var download = s.DownloadAsync(@"C:\big", Path.Combine(_dir, "big"), new SyncProgress(p => stages.Enqueue(p.Stage)), cts.Token);
        var begin = (await agent.ReceiveAsync(cts.Token))!.Unpack(FileDownloadBegin.Parser);
        await Task.Delay(1300);
        await agent.SendAsync(MsgType.FileDownloadInfo, new FileDownloadInfo
        {
            TransferId = begin.TransferId, Size = 5, Sha256Hex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)),
        }, cts.Token);
        await agent.SendAsync(MsgType.FileChunk, new FileChunk { TransferId = begin.TransferId, Data = Google.Protobuf.ByteString.CopyFrom(data) }, cts.Token);

        await download;
        File.ReadAllBytes(Path.Combine(_dir, "big")).Should().Equal(data);
        stages.First().Should().Be(TransferStage.CheckingRemote);
    }

    /// <summary>The user cancels while the agent is still checking a large file: the next request must not wait for that agent.</summary>
    [Fact]
    public async Task Service_CancelledTransfer_NextRequestUsesANewSession()
    {
        using var life = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancel = new CancellationTokenSource();
        var silent = new List<EnvelopeConnection>();
        int opens = 0;
        using var svc = new FileTransferService(_ =>
        {
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
            s.Start(life.Token);
            if (opens++ == 0) silent.Add(new EnvelopeConnection(a, Channel.File));
            else new FakeFileAgent(a).Start(life.Token);
            return Task.FromResult(s);
        }, 1);

        var download = svc.DownloadAsync(@"C:\big", Path.Combine(_dir, "big"), null, null, cancel.Token);
        await silent[0].ReceiveAsync(life.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);

        await svc.ListAsync("", false, life.Token);
        opens.Should().Be(2);
    }

    private sealed class SyncProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }

    [Fact]
    public async Task Download_LocalDiskFull_IsRefusedBeforeCopying()
    {
        var (c, a) = MemoryTransport.CreatePair();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"), freeBytes: _ => 9);
        s.Start(cts.Token);
        var agent = new FakeFileAgent(a);
        agent.Files[@"C:\ten"] = Data(10);
        agent.Files[@"C:\nine"] = Data(9);
        agent.Start(cts.Token);

        var ex = await Assert.ThrowsAsync<FileTransferException>(() => s.DownloadAsync(@"C:\ten", Path.Combine(_dir, "ten"), null, cts.Token));
        ex.Message.Should().Contain("디스크 공간").And.Contain("10 B").And.Contain("9 B");
        Directory.GetFiles(_dir, "ten*").Should().BeEmpty();
        await s.DownloadAsync(@"C:\nine", Path.Combine(_dir, "nine"), null, cts.Token); // the session is still usable
        agent.PeerErrors.Should().ContainSingle();
    }

    [Fact]
    public async Task Service_GivesUpAfterMaxAttempts()
    {
        int opens = 0;
        var svc = new FileTransferService(_ => { opens++; throw new IOException("down"); }, 3, _ => TimeSpan.Zero);
        await Assert.ThrowsAsync<IOException>(() => svc.ListAsync("", false, CancellationToken.None));
        opens.Should().Be(3);
    }

    [Fact]
    public async Task Service_UploadFolder_CreatesDirsAndUploadsFiles()
    {
        var (s, agent, cts) = NewSession();
        var svc = new FileTransferService(_ => Task.FromResult(s));
        var root = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllBytes(Path.Combine(root, "a.txt"), Data(10));
        File.WriteAllBytes(Path.Combine(root, "sub", "b.txt"), Data(20));
        var progress = new List<TransferProgress>();

        await svc.UploadFolderAsync(root, @"C:\dest", null, new Progress<TransferProgress>(progress.Add), cts.Token);
        await Task.Delay(50);

        agent.Dirs.Should().BeEquivalentTo(new[] { @"C:\dest\proj", @"C:\dest\proj\sub" });
        agent.Files.Keys.Should().BeEquivalentTo(new[] { @"C:\dest\proj\a.txt", @"C:\dest\proj\sub\b.txt" });
        progress.Last().Done.Should().Be(30);
    }

    [Fact]
    public async Task Service_DownloadFolder_UsesRecursiveListing_AndBlocksTraversal()
    {
        var (s, agent, cts) = NewSession();
        var svc = new FileTransferService(_ => Task.FromResult(s));
        agent.Files[@"C:\r\a.txt"] = Data(10);
        agent.Files[@"C:\r\sub\b.txt"] = Data(20);
        agent.ListEntries.Add(new FileEntry { Name = "sub", FullPath = @"C:\r\sub", IsDirectory = true });
        agent.ListEntries.Add(new FileEntry { Name = "a.txt", FullPath = @"C:\r\a.txt", Size = 10 });
        agent.ListEntries.Add(new FileEntry { Name = "b.txt", FullPath = @"C:\r\sub\b.txt", Size = 20 });
        agent.ListEntries.Add(new FileEntry { Name = "other", FullPath = @"C:\elsewhere\o.txt", Size = 1 });

        await svc.DownloadFolderAsync(@"C:\r", _dir, null, null, cts.Token);

        File.Exists(Path.Combine(_dir, "r", "a.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_dir, "r", "sub", "b.txt")).Should().BeTrue();

        Assert.Throws<FileTransferException>(() => FileTransferService.SafeLocal(_dir, @"..\..\evil.txt"));
        FileTransferService.SafeLocal(_dir, @"x\y.txt").Should().StartWith(_dir);
    }

    public static IEnumerable<object[]> HostileNames() => new[]
    {
        @"C:\Users\x\Startup\x.bat", @"\\srv\share\x", "..", ".", "", "a/b", @"a\..\b".Replace(@"\", "/"), "a:b", "x:",
        "a<b", "a|b", "a?b", "a*b", "a\"b", "a\0b", "trail.", "trail ", "CON", "con", "NUL.txt", "COM1", "lpt9.log", "AUX", "PRN",
    }.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void SafeLocal_RejectsHostileSegment(string name)
    {
        Assert.Throws<FileTransferException>(() => FileTransferService.SafeLocal(_dir, name));
        Assert.Throws<FileTransferException>(() => FileTransferService.SafeLocal(_dir, @"ok\" + name));
    }

    [Fact]
    public void SafeLocal_AcceptsNormalNames()
    {
        FileTransferService.SafeLocal(_dir, "보고서 1.txt").Should().Be(Path.Combine(_dir, "보고서 1.txt"));
        FileTransferService.SafeLocal(_dir, @"a\.hidden").Should().Be(Path.Combine(_dir, "a", ".hidden"));
        FileTransferService.SafeLocal(_dir, "console.txt").Should().StartWith(_dir);
    }

    [Fact]
    public async Task Service_DownloadFolder_RejectsHostileRootAndChildren_WritesNothing()
    {
        var (s, agent, cts) = NewSession();
        var svc = new FileTransferService(_ => Task.FromResult(s));
        var target = Path.Combine(_dir, "target"); Directory.CreateDirectory(target);

        await Assert.ThrowsAsync<FileTransferException>(() => svc.DownloadFolderAsync(@"x/../../..", target, null, null, cts.Token));
        await Assert.ThrowsAsync<FileTransferException>(() => svc.DownloadFolderAsync(@"C:\a\..", target, null, null, cts.Token));

        agent.Files[@"C:\r\..\evil.txt"] = Data(5);
        agent.ListEntries.Add(new FileEntry { Name = "evil.txt", FullPath = @"C:\r\..\evil.txt", Size = 5 });
        await Assert.ThrowsAsync<FileTransferException>(() => svc.DownloadFolderAsync(@"C:\r", target, null, null, cts.Token));
        File.Exists(Path.Combine(_dir, "evil.txt")).Should().BeFalse();
        File.Exists(Path.Combine(target, "evil.txt")).Should().BeFalse();
    }
}
