using System.Net;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

/// <summary>Regression tests for review findings (crash paths, races, timeouts).</summary>
public class ViewerSessionRobustnessTests
{
    private sealed class FlakyDecoder : ITileDecoder
    {
        public DecodedTile Decode(Tile t) => t.Data[0] == 0
            ? throw new FileFormatException("bad jpeg")
            : new DecodedTile(t.X, t.Y, t.Width, t.Height, Enumerable.Repeat(t.Data[0], t.Width * t.Height * 4).ToArray());
    }

    private static (ViewerSession vs, EnvelopeConnection agent, CancellationTokenSource cts) Make()
    {
        var (a, b) = MemoryTransport.CreatePair();
        var vs = new ViewerSession(new EnvelopeConnection(a, Channel.Stream, "S1"), true, new FlakyDecoder(), () => 1000);
        return (vs, new EnvelopeConnection(b, Channel.Stream, "S1"), new CancellationTokenSource(TimeSpan.FromSeconds(10)));
    }

    private static Frame Frame(int w, int h, params byte[] tileValues)
    {
        var f = new Frame { Codec = ViewerSession.SupportedCodec, Width = w, Height = h };
        foreach (var v in tileValues) f.Tiles.Add(new Tile { X = 0, Y = 0, Width = Math.Min(w, 2), Height = Math.Min(h, 2), Data = ByteString.CopyFrom(v) });
        return f;
    }

    [Fact]
    public async Task FileFormatExceptionTile_IsSkipped_StreamContinues()
    {
        var (vs, agent, cts) = Make();
        int applied = 0;
        vs.FrameApplied += (_, _) => applied++;
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        await agent.SendAsync(MsgType.Frame, Frame(2, 2, 0, 5), cts.Token);
        await agent.SendAsync(MsgType.Frame, Frame(2, 2, 6), cts.Token);
        await agent.CloseAsync(cts.Token);

        (await closed.Task).Should().Be("원격 연결이 종료되었습니다.");
        applied.Should().Be(2);
        vs.Buffer.Snapshot()[0].Should().Be(6);
        await run;
    }

    [Theory]
    [InlineData(20000, 10)]
    [InlineData(10, 20000)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public async Task HostileFrameSize_IsIgnored(int w, int h)
    {
        var (vs, agent, cts) = Make();
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        await agent.SendAsync(MsgType.Frame, Frame(w, h, 1), cts.Token);
        await agent.SendAsync(MsgType.Frame, Frame(4, 4, 1), cts.Token);
        await agent.CloseAsync(cts.Token);

        (await closed.Task).Should().Be("원격 연결이 종료되었습니다.");
        vs.Buffer.Width.Should().Be(4);
        await run;
    }

    [Fact]
    public async Task UnexpectedException_StillRaisesClosed()
    {
        var (vs, agent, cts) = Make();
        vs.FrameApplied += (_, _) => throw new InvalidCastException("boom");
        var closed = new TaskCompletionSource<string>();
        vs.Closed += r => closed.TrySetResult(r);
        var run = vs.RunAsync(cts.Token);

        await agent.SendAsync(MsgType.Frame, Frame(2, 2, 1), cts.Token);

        (await closed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Contain("boom");
        await run;
    }
}

public class ViewerViewModelRaceTests
{
    private sealed class SolidDecoder : ITileDecoder
    {
        public DecodedTile Decode(Tile t) => new(t.X, t.Y, t.Width, t.Height, new byte[t.Width * t.Height * 4]);
    }

    private static async Task<(Harness h, ViewerViewModel vm)> MakeAsync()
    {
        var h = new Harness();
        await h.StartAsync();
        var vm = new ViewerViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A", Permission = "control", Online = true }),
            SessionMode.Control, 0, h.Dialogs, new SolidDecoder(), () => DateTimeOffset.UnixEpoch);
        return (h, vm);
    }

    /// <summary>Makes the n-th relay open (1-based) wait for <paramref name="gate"/>.</summary>
    private static Func<int> GateRelay(Harness h, int n, Task gate)
    {
        var inner = h.Session.RelayOpener;
        int calls = 0;
        h.Session.RelayOpener = async (sid, ch, ct) =>
        {
            if (Interlocked.Increment(ref calls) == n) await gate;
            return await inner(sid, ch, ct);
        };
        return () => Volatile.Read(ref calls);
    }

    [Fact]
    public async Task OverlappingConnects_StaleOneDisposesItsConnection()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        var gate = new TaskCompletionSource();
        var calls = GateRelay(h, 1, gate.Task);

        var first = vm.StartAsync();
        await Harness.WaitUntil(() => calls() == 1);
        await vm.ReconnectCommand.ExecuteAsync(null);
        vm.IsConnected.Should().BeTrue();
        gate.SetResult();
        await first;

        h.Agents.Should().HaveCount(2);
        // Agents[0] = second connect (current), Agents[1] = stale first connect: must be closed
        (await h.Agents[1].ReceiveAsync(h.Cts.Token).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
        vm.IsConnected.Should().BeTrue();
        vm.StatusText.Should().Be("연결됨");
        vm.Dispose();
    }

    [Fact]
    public async Task StaleSessionEnd_DuringReconnect_IsIgnored()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var oldSession = vm.GetType().GetField("_sessionId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm) as string;
        var gate = new TaskCompletionSource();
        var calls = GateRelay(h, 1, gate.Task);

        var reconnect = vm.ReconnectCommand.ExecuteAsync(null);
        await Harness.WaitUntil(() => calls() == 1);
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = oldSession!, Reason = "closed" });
        await Task.Delay(100);
        vm.StatusText.Should().Be("장비 응답 대기 중…");

        gate.SetResult();
        await reconnect;
        vm.IsConnected.Should().BeTrue();
        vm.Dispose();
    }

    [Fact]
    public async Task ReleaseAllInput_SendsUpForHeldKeysAndButtons()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var agent = h.Agents[0];
        var f = new Frame { Codec = ViewerSession.SupportedCodec, Width = 100, Height = 50 };
        f.Tiles.Add(new Tile { Width = 100, Height = 50, Data = ByteString.CopyFrom(1) });
        await agent.SendAsync(MsgType.Frame, f, h.Cts.Token);
        await Harness.WaitUntil(() => vm.RemoteWidth == 100);

        vm.OnKey(0x41, true);
        vm.OnKey(0x42, true);
        vm.OnKey(0x42, false);
        vm.OnMouseButton(true, 2, 100, 50, 200, 100);
        vm.ReleaseAllInput();
        vm.ReleaseAllInput();                     // nothing left to release

        var got = new List<Envelope>();
        while (got.Count < 6)
        {
            var e = (await agent.ReceiveAsync(h.Cts.Token))!;
            if (e.Type is MsgType.KeyEvent or MsgType.MouseEvent) got.Add(e);
        }
        var releases = got.Skip(4).ToList();
        releases.Should().Contain(e => e.Type == MsgType.KeyEvent && e.Unpack(KeyEvent.Parser).VirtualKey == 0x41 && !e.Unpack(KeyEvent.Parser).Down);
        releases.Should().Contain(e => e.Type == MsgType.MouseEvent && e.Unpack(MouseEvent.Parser).Action == MouseAction.Up
                                       && e.Unpack(MouseEvent.Parser).Button == MouseButton.Right && e.Unpack(MouseEvent.Parser).X == 50);
        vm.Dispose();
    }
}

public class FileTransferViewModelErrorTests
{
    private static FileTransferViewModel Make(Harness h, Exception ex) =>
        new(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs,
            new FileTransferService(_ => throw ex, 1, _ => TimeSpan.Zero)) { RemoteDir = @"C:\x" };

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(System.Text.Json.JsonException))]
    public async Task UnexpectedErrors_AreShown_NotThrown(Type type)
    {
        using var h = new Harness();
        var vm = Make(h, (Exception)Activator.CreateInstance(type, "denied")!);

        await vm.RefreshRemoteAsync();
        vm.StatusText.Should().Be("denied");

        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { new() { Name = "a", FullPath = @"C:\x\a" } });
        vm.Transfers.Single().IsFailed.Should().BeTrue();
        vm.Transfers.Single().Status.Should().Contain("denied");

        h.Dialogs.Prompts.Enqueue("new");
        await vm.RemoteMkdirCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Be("denied");
        vm.Dispose();
    }
}

public class FileSessionTimeoutTests
{
    private static (FileSession s, EnvelopeConnection agent) Silent(CancellationToken ct)
    {
        var (c, a) = MemoryTransport.CreatePair();
        var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        s.Start(ct);
        return (s, new EnvelopeConnection(a, Channel.File, "F"));
    }

    [Fact]
    public async Task Request_NoResponse_TimesOutAndClosesSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (s, _) = Silent(cts.Token);
        await Assert.ThrowsAsync<FileSessionClosedException>(() => s.ListAsync(@"C:\", false, cts.Token));
        s.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task Transfer_NoResponse_TimesOutAndClosesSession()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (s, _) = Silent(cts.Token);
        var dir = Path.Combine(Path.GetTempPath(), "rh-to-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Assert.ThrowsAsync<FileSessionClosedException>(() => s.DownloadAsync(@"C:\a", Path.Combine(dir, "a"), null, cts.Token));
            s.IsClosed.Should().BeTrue();
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Service_TimedOutSession_IsReopened()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int opens = 0;
        var svc = new FileTransferService(_ =>
        {
            if (opens++ == 0) return Task.FromResult(Silent(cts.Token).s);
            var (c, a) = MemoryTransport.CreatePair();
            var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F2"));
            s.Start(cts.Token);
            var agent = new FakeFileAgent(a);
            agent.ListEntries.Add(new FileEntry { Name = "ok" });
            agent.Start(cts.Token);
            return Task.FromResult(s);
        }, 3, _ => TimeSpan.Zero);

        (await svc.ListAsync(@"C:\", false, cts.Token)).Single().Name.Should().Be("ok");
        opens.Should().Be(2);
    }

    [Fact]
    public async Task Service_LocalDiskError_IsNotRetried()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (c, a) = MemoryTransport.CreatePair();
        var s = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
        s.Start(cts.Token);
        new FakeFileAgent(a).Start(cts.Token);
        int retries = 0;
        var svc = new FileTransferService(_ => Task.FromResult(s), 3, _ => { retries++; return TimeSpan.Zero; });
        var path = Path.Combine(Path.GetTempPath(), "rh-lock-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "x");
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => svc.UploadAsync(path, @"C:\a", null, null, cts.Token));
            retries.Should().Be(0);
        }
        finally { File.Delete(path); }
    }
}

public class ControlConnectionSendFailureTests
{
    private sealed class DeadSendTransport : IMessageTransport
    {
        public string? CloseReason { get; set; }
        public Task SendAsync(byte[] message, CancellationToken ct) => throw new ObjectDisposedException("ws");
        public async Task<byte[]> ReceiveAsync(CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return null!; }
        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task SendFailure_BecomesDisconnectedControlException()
    {
        var cc = new ControlConnection(_ => Task.FromResult<IMessageTransport>(new DeadSendTransport()), _ => TimeSpan.FromSeconds(1));
        var connected = new TaskCompletionSource();
        cc.ConnectionChanged += up => { if (up) connected.TrySetResult(); };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = cc.RunAsync(cts.Token);
        await connected.Task;

        var ex = await Assert.ThrowsAsync<ControlException>(() => cc.SasAsync("d", cts.Token));
        ex.Code.Should().Be("disconnected");
        cts.Cancel(); await run;
    }
}

public class SessionLifecycleTests
{
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task ApiRequest_UsesShortDefaultTimeout()
    {
        using var api = new ApiClient(new HangingHandler(), new Uri("https://srv/"), TimeSpan.FromMilliseconds(100));
        var ex = await Assert.ThrowsAsync<ApiException>(() => api.GetDevicesAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        ex.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);
    }

    [Fact]
    public async Task Logout_WithExpiredToken_DoesNotRaiseExpired()
    {
        using var h = new Harness();
        await h.StartAsync();
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        bool expired = false, logout = false;
        h.Session.Expired += () => expired = true;
        vm.LogoutRequested += () => logout = true;
        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        await vm.LogoutCommand.ExecuteAsync(null);

        logout.Should().BeTrue();
        expired.Should().BeFalse();
    }

    [Fact]
    public void DisposedSession_NoLongerRaisesExpired()
    {
        var api = new ApiClient(new FakeHandler(), new Uri("https://srv/"));
        var s = new AppSession(new ConsoleSettings(), api, "u", "User");
        int n = 0;
        s.Expired += () => n++;
        s.Dispose();
        s.NotifyExpired();
        n.Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentHeartbeats_ForUnknownDevice_FetchOnce()
    {
        using var h = new Harness();
        int gets = 0;
        h.Http.Respond = r =>
        {
            if (r.RequestUri!.AbsolutePath != "/api/devices/d8") return new HttpResponseMessage(HttpStatusCode.OK);
            if (Interlocked.Increment(ref gets) == 1) SpinWait.SpinUntil(() => Volatile.Read(ref gets) > 1, 500);
            return FakeHandler.Json("""{"id":"d8","name":"N","online":true}""");
        };
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);

        var first = Task.Run(() => vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d8", Online = true }));
        await Harness.WaitUntil(() => Volatile.Read(ref gets) == 1);
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d8", Online = true });
        await first;
        await Harness.WaitUntil(() => vm.Devices.Any(d => d.Id == "d8"));

        gets.Should().Be(1);
        vm.Devices.Count(d => d.Id == "d8").Should().Be(1);
    }

    [Fact]
    public async Task UnknownDevice_MalformedJson_IsIgnored()
    {
        using var h = new Harness();
        h.Http.Respond = _ => FakeHandler.Json("{not json");
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d7", Online = true });
        await Task.Delay(100);
        vm.Devices.Should().BeEmpty();
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d7", Online = true });  // not stuck as pending
        await Harness.WaitUntil(() => h.Http.Requests.Count == 2);
    }

    [Fact]
    public async Task AuditDeviceFilter_TakesNameOrId()
    {
        using var h = new Harness();
        h.Http.Respond = r => FakeHandler.Json(r.RequestUri!.AbsolutePath.EndsWith("/count") ? "{}" : "[]");
        var vm = new AdminViewModel(h.Session, h.Dialogs) { AuditDevice = "abc" };

        await vm.SearchAuditCommand.ExecuteAsync(null);
        h.Http.Requests.Should().HaveCount(2).And.OnlyContain(r => r.RequestUri!.Query.Contains("deviceName=abc"), "the count uses the same filter");

        vm.AuditDevice = Guid.Empty.ToString();
        await vm.SearchAuditCommand.ExecuteAsync(null);
        h.Http.Requests.Last().RequestUri!.Query.Should().Contain("deviceId=" + Guid.Empty);
    }
}
