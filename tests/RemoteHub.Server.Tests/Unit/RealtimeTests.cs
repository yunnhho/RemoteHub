using FluentAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Unit;

public class ReleaseSignatureTests
{
    [Fact]
    public void Verify_BindsVersionAndHash()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var pub = key.ToXmlString(false);
        const string sha = "abc123";
        var sig = Convert.ToBase64String(key.SignData(ReleaseSignature.Payload("2.0.0", "ABC123"),
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));
        ReleaseSignature.Verify("2.0.0", sha, sig, pub).Should().BeTrue("the hash is compared lower-case");
        ReleaseSignature.Verify("3.0.0", sha, sig, pub).Should().BeFalse();
        ReleaseSignature.Verify("2.0.0", "def456", sig, pub).Should().BeFalse();
        ReleaseSignature.Verify("2.0.0", sha, "%%", pub).Should().BeFalse();
        ReleaseSignature.Verify("2.0.0", sha, sig, "<bad/>").Should().BeFalse();
        ReleaseSignature.Verify("2.0.0", sha, sig, ReleaseSignature.PublicKeyXml).Should().BeFalse("another key signed it");
    }
}

public class RolloutTests
{
    [Fact]
    public void Pick_ChoosesHighestNewerReleaseForTheGroup()
    {
        var releases = new[]
        {
            new ReleaseInfo("1.1.0", "a", "s", true, []),
            new ReleaseInfo("1.10.0", "b", "s", true, []),
            new ReleaseInfo("2.0.0", "c", "s", false, [0, 3]),
            new ReleaseInfo("3.0.0", "c", "s", false, []), // to nobody
            new ReleaseInfo("garbage", "d", "s", true, []),
        };
        Rollout.Pick(releases, 4, "1.0.0")!.Version.Should().Be("1.10.0");
        Rollout.Pick(releases, 4, "1.10.0").Should().BeNull();
        Rollout.Pick(releases, 3, "1.10.0")!.Version.Should().Be("2.0.0");
        Rollout.Pick(releases, 0, "1.0.0")!.Version.Should().Be("2.0.0", "0 = no group");
        Rollout.Pick(releases, 3, "2.0.0").Should().BeNull();
        Rollout.Pick(releases, 3, "").Should().BeNull();
    }
}

public class SessionPolicyTests
{
    private static RelaySession S(SessionKind kind, SessionMode mode, int userId = 1) =>
        new(Guid.NewGuid(), Guid.NewGuid(), userId, "kim", kind, mode, 0, DateTimeOffset.UtcNow);

    [Fact]
    public void SecondStreamControl_IsBusy()
    {
        SessionPolicy.IsBusy([S(SessionKind.Stream, SessionMode.Control)], 2, SessionKind.Stream, SessionMode.Control).Should().BeTrue();
    }

    [Fact]
    public void ViewAndFileSessions_AreNotBusy_BelowTheCaps()
    {
        var existing = new[] { S(SessionKind.Stream, SessionMode.Control) };
        SessionPolicy.IsBusy(existing, 1, SessionKind.Stream, SessionMode.View).Should().BeFalse();
        SessionPolicy.IsBusy(existing, 1, SessionKind.File, SessionMode.Control).Should().BeFalse();
        SessionPolicy.IsBusy([S(SessionKind.Stream, SessionMode.View), S(SessionKind.File, SessionMode.Control)],
            1, SessionKind.Stream, SessionMode.Control).Should().BeFalse();
    }

    [Fact]
    public void ViewSessions_AreCappedPerUserAndPerDevice()
    {
        var mine = Enumerable.Range(0, SessionPolicy.MaxViewSessionsPerUserPerDevice).Select(_ => S(SessionKind.Stream, SessionMode.View, 1)).ToList();
        SessionPolicy.IsBusy(mine, 1, SessionKind.Stream, SessionMode.View).Should().BeTrue();
        SessionPolicy.IsBusy(mine, 2, SessionKind.Stream, SessionMode.View).Should().BeFalse();

        var full = Enumerable.Range(0, SessionPolicy.MaxViewSessionsPerDevice).Select(i => S(SessionKind.Stream, SessionMode.View, 100 + i)).ToList();
        SessionPolicy.IsBusy(full, 1, SessionKind.Stream, SessionMode.View).Should().BeTrue();
        full[0].MarkEnded();
        SessionPolicy.IsBusy(full, 1, SessionKind.Stream, SessionMode.View).Should().BeFalse();
    }

    [Fact]
    public void EndedSession_DoesNotBlock()
    {
        var ended = S(SessionKind.Stream, SessionMode.Control);
        ended.MarkEnded().Should().BeTrue();
        ended.MarkEnded().Should().BeFalse();
        SessionPolicy.IsBusy([ended], 1, SessionKind.Stream, SessionMode.Control).Should().BeFalse();
    }

    [Theory]
    [InlineData(SessionKind.Stream, SessionMode.Control, AccessLevel.Control, null)]
    [InlineData(SessionKind.Stream, SessionMode.Control, AccessLevel.View, "forbidden")]
    [InlineData(SessionKind.Stream, SessionMode.View, AccessLevel.View, null)]
    [InlineData(SessionKind.Stream, SessionMode.View, AccessLevel.None, "forbidden")]
    [InlineData(SessionKind.File, SessionMode.Control, AccessLevel.Control, null)]
    [InlineData(SessionKind.File, SessionMode.Control, AccessLevel.View, "forbidden")]
    [InlineData(SessionKind.File, SessionMode.View, AccessLevel.Control, "invalid_request")]
    [InlineData(SessionKind.Unspecified, SessionMode.View, AccessLevel.Control, "invalid_request")]
    [InlineData(SessionKind.Stream, SessionMode.Unspecified, AccessLevel.Control, "invalid_request")]
    public void Check_EnforcesPermissionMatrix(SessionKind kind, SessionMode mode, AccessLevel level, string? expected) =>
        SessionPolicy.Check(kind, mode, level, isAdmin: false).Should().Be(expected);

    [Theory]
    [InlineData(true, SessionMode.Control, null)]
    [InlineData(false, SessionMode.Control, "forbidden")]
    [InlineData(true, SessionMode.View, "invalid_request")]
    public void Check_TerminalIsAdminOnly_AndControlOnly(bool isAdmin, SessionMode mode, string? expected) =>
        SessionPolicy.Check(SessionKind.Terminal, mode, AccessLevel.Control, isAdmin).Should().Be(expected);

    [Fact]
    public void ClaimAndAttach_PairOnlyOncePerSide()
    {
        var s = S(SessionKind.Stream, SessionMode.View);
        s.Label.Should().Be("view:kim");
        s.Claim(agentSide: false).Should().BeTrue();
        s.Claim(agentSide: false).Should().BeFalse();
        s.Claim(agentSide: true).Should().BeTrue();
        s.Paired.Task.IsCompleted.Should().BeFalse();
        s.MarkEnded();
        s.Claim(agentSide: true).Should().BeFalse();
    }
}

public class NotifierTests
{
    /// <summary>A peer that never drains its receive window: every write hangs (half-open TCP, sleeping laptop).</summary>
    private sealed class StalledStream : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => new(Task.Delay(Timeout.Infinite, ct));
    }

    /// <summary>Holds every write until <see cref="Open"/> is set.</summary>
    private sealed class GatedStream : MemoryStream
    {
        public readonly TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await Open.Task.WaitAsync(ct);
            lock (this) base.Write(buffer.Span);
        }
        public byte[] Written() { lock (this) return ToArray(); }
    }

    [Fact]
    public async Task HeartbeatOvertakingARename_CarriesTheNewNameAndGroup()
    {
        var presence = new Presence(new FakeTimeProvider());
        var consoles = new ConsoleRegistry();
        var id = Guid.NewGuid();
        presence.Connect(id, new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new() { IsServer = true })));
        var stream = new GatedStream();
        consoles.Add(new ConsoleClient(1, "kim", isAdmin: true, [], "hash", new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(stream, new() { IsServer = true }))));
        var notifier = new Notifier(presence, consoles);

        notifier.DeviceChanged(id); // held in the send
        notifier.DeviceMoved(id, 7, "NEW");
        notifier.DeviceChanged(id);
        stream.Open.SetResult();

        var messages = new List<DeviceStatus>();
        for (var i = 0; i < 200 && messages.Count < 2; i++)
        {
            await Task.Delay(20);
            messages.Clear();
            var peer = new Integration.WsPeer(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(stream.Written()), new() { IsServer = false }));
            while (await peer.ReceiveAsync() is { } env) messages.Add(env.Unpack(DeviceStatus.Parser));
        }
        messages.Should().HaveCount(2);
        messages[0].HasName.Should().BeFalse();
        (messages[1].CustomerId, messages[1].Name).Should().Be((7, "NEW"));
    }

    [Fact]
    public void DeviceChanged_DoesNotWaitForStalledConsole()
    {
        var presence = new Presence(new FakeTimeProvider());
        var consoles = new ConsoleRegistry();
        var id = Guid.NewGuid();
        presence.Connect(id, new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new() { IsServer = true })));
        var stalled = new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(new StalledStream(), new() { IsServer = true }));
        consoles.Add(new ConsoleClient(1, "kim", isAdmin: true, [], "hash", stalled));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        new Notifier(presence, consoles).DeviceChanged(id);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1)); // the stalled send itself times out after 10 s in the background
    }
}

public class ControlIdleTests
{
    private readonly FakeTimeProvider _clock = new();

    private RelaySession S(SessionMode mode, SessionKind kind = SessionKind.Stream) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, "kim", kind, mode, 0, _clock.GetUtcNow()) { Clock = _clock };

    private static byte[] Env(MsgType type, IMessage msg) => Envelopes.Create(Channel.Stream, type, msg, 1, "x").ToByteArray();

    [Fact]
    public void ControlSession_IdleAfterFifteenMinutesWithoutInput()
    {
        var s = S(SessionMode.Control);
        _clock.Advance(SessionManager.ControlIdleTimeout - TimeSpan.FromSeconds(1));
        s.IsControlIdle(_clock.GetUtcNow()).Should().BeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));
        s.IsControlIdle(_clock.GetUtcNow()).Should().BeTrue();
    }

    [Theory]
    [InlineData(MsgType.MouseEvent)]
    [InlineData(MsgType.KeyEvent)]
    [InlineData(MsgType.Clipboard)]
    public void ConsoleInput_ResetsIdle(MsgType type)
    {
        var s = S(SessionMode.Control);
        _clock.Advance(TimeSpan.FromMinutes(14));
        RelayFilter.Inspect(s, fromAgent: false, Env(type, new Ping()));
        _clock.Advance(TimeSpan.FromMinutes(14));
        s.IsControlIdle(_clock.GetUtcNow()).Should().BeFalse();
    }

    [Fact]
    public void PingsAndAgentTraffic_DoNotCountAsInput()
    {
        var s = S(SessionMode.Control);
        _clock.Advance(TimeSpan.FromMinutes(10));
        RelayFilter.Inspect(s, fromAgent: false, Env(MsgType.Ping, new Ping()));
        RelayFilter.Inspect(s, fromAgent: true, Env(MsgType.KeyEvent, new KeyEvent()));
        _clock.Advance(TimeSpan.FromMinutes(5));
        s.IsControlIdle(_clock.GetUtcNow()).Should().BeTrue();
    }

    [Fact]
    public void ViewAndFileSessions_NeverIdle()
    {
        var view = S(SessionMode.View);
        var file = S(SessionMode.Control, SessionKind.File);
        _clock.Advance(TimeSpan.FromHours(5));
        view.IsControlIdle(_clock.GetUtcNow()).Should().BeFalse();
        file.IsControlIdle(_clock.GetUtcNow()).Should().BeFalse();
    }
}

public class RelayFilterTests
{
    private static RelaySession S(SessionMode mode, int monitor = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, "kim", SessionKind.Stream, mode, monitor, DateTimeOffset.UtcNow);

    private static byte[] Env(MsgType type, IMessage msg) => Envelopes.Create(Channel.Stream, type, msg, 1, "x").ToByteArray();

    [Theory]
    [InlineData(MsgType.MouseEvent)]
    [InlineData(MsgType.KeyEvent)]
    [InlineData(MsgType.Clipboard)]
    [InlineData(MsgType.FileOp)]
    public void ViewMode_DropsConsoleInput(MsgType type)
    {
        RelayFilter.Inspect(S(SessionMode.View), fromAgent: false, Env(type, new Ping())).Forward.Should().BeFalse();
        RelayFilter.Inspect(S(SessionMode.Control), fromAgent: false, Env(type, new Ping())).Forward.Should().BeTrue();
    }

    [Fact]
    public void ViewMode_StillForwardsSettingsPingAndAgentClipboard()
    {
        var s = S(SessionMode.View);
        RelayFilter.Inspect(s, false, Env(MsgType.Ping, new Ping())).Forward.Should().BeTrue();
        RelayFilter.Inspect(s, false, Env(MsgType.StreamSettings, new StreamSettings())).Forward.Should().BeTrue();
        RelayFilter.Inspect(s, true, Env(MsgType.Clipboard, new Clipboard { Text = "x" })).Forward.Should().BeTrue();
    }

    [Fact]
    public void Garbage_IsDropped() =>
        RelayFilter.Inspect(S(SessionMode.Control), false, [0xFF, 0xFF, 0xFF]).Forward.Should().BeFalse();

    [Fact]
    public void MonitorSwitch_IsAuditedOnlyWhenChanged()
    {
        var s = S(SessionMode.View, monitor: 0);
        RelayFilter.Inspect(s, false, Env(MsgType.StreamSettings, new StreamSettings { Monitor = 0 })).Audit.Should().BeNull();
        var (forward, audit) = RelayFilter.Inspect(s, false, Env(MsgType.StreamSettings, new StreamSettings { Monitor = 1 }));
        forward.Should().BeTrue();
        audit!.Action.Should().Be("session.monitor_switch");
        s.Monitor.Should().Be(1);
    }

    [Fact]
    public void FileMessages_AreAudited()
    {
        var s = S(SessionMode.Control);
        RelayFilter.Inspect(s, false, Env(MsgType.FileUploadBegin, new FileUploadBegin { RemotePath = @"C:\a.txt", Size = 3 })).Audit!.Action.Should().Be("file.upload");
        RelayFilter.Inspect(s, false, Env(MsgType.FileOp, new FileOp { Kind = FileOpKind.Delete, Path = @"C:\a" })).Audit!.Action.Should().Be("file.op");
        var zip = new FileOp { Kind = FileOpKind.Zip, Path = @"C:\a.zip", Paths = { Enumerable.Range(0, 60).Select(i => @"C:\f" + i) } };
        System.Text.Json.JsonSerializer.Serialize(RelayFilter.Inspect(s, false, Env(MsgType.FileOp, zip)).Audit!.Detail)
            .Should().Contain("f49").And.NotContain(@"\\f50").And.Contain("\"sourceCount\":60");
        RelayFilter.Inspect(s, false, Env(MsgType.FileComplete, new FileComplete { Ok = true })).Audit!.Action.Should().Be("file.complete");
        RelayFilter.Inspect(s, true, Env(MsgType.FileDownloadInfo, new FileDownloadInfo { RemotePath = @"C:\b", Size = 9 })).Audit!.Action.Should().Be("file.download");
        RelayFilter.Inspect(s, true, Env(MsgType.FileDownloadInfo, new FileDownloadInfo { Error = new Error { Code = "x" } })).Audit.Should().BeNull();
        RelayFilter.Inspect(s, true, Env(MsgType.FileComplete, new FileComplete { Ok = false })).Audit!.Action.Should().Be("file.complete");
        RelayFilter.Inspect(s, true, Env(MsgType.Frame, new Frame())).Audit.Should().BeNull();
        RelayFilter.Inspect(s, false, Env(MsgType.Ping, new Ping())).Audit.Should().BeNull();
    }

    [Fact]
    public void UploadAndFileOp_CarryARefusal_ForWhenTheAuditCannotBeWritten()
    {
        var s = S(SessionMode.Control);
        var up = RelayFilter.Inspect(s, false, Env(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t1", RemotePath = @"C:\a" })).Audit!.Refusal!.Value;
        up.Type.Should().Be(MsgType.FileUploadReady);
        ((FileUploadReady)up.Message).Should().Match<FileUploadReady>(r => r.TransferId == "t1" && r.Error.Code == "audit_unavailable");
        var op = RelayFilter.Inspect(s, false, Env(MsgType.FileOp, new FileOp { RequestId = "r1", Kind = FileOpKind.Delete, Path = @"C:\a" })).Audit!.Refusal!.Value;
        ((FileOpResult)op.Message).Should().Match<FileOpResult>(r => r.RequestId == "r1" && r.Error.Code == "audit_unavailable");
        // Records of what already happened are best-effort: no refusal.
        RelayFilter.Inspect(s, false, Env(MsgType.FileComplete, new FileComplete { Ok = true })).Audit!.Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModeMessages_AreNeverRelayed_TheServerOwnsTheMode(bool fromAgent)
    {
        var s = S(SessionMode.View);
        RelayFilter.Inspect(s, fromAgent, Env(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.Control })).Forward.Should().BeFalse();
        RelayFilter.Inspect(s, fromAgent, Env(MsgType.ControlRequest, new ControlRequest())).Forward.Should().BeFalse();
        RelayFilter.IsControlRequest(Env(MsgType.ControlRequest, new ControlRequest())).Should().BeTrue();
        RelayFilter.IsControlRequest(Env(MsgType.Ping, new Ping())).Should().BeFalse();
    }

    [Fact]
    public void MalformedPayload_IsForwardedWithoutAudit()
    {
        var env = new Envelope { Type = MsgType.FileUploadBegin, Payload = ByteString.CopyFrom(0xFF, 0xFF) }.ToByteArray();
        RelayFilter.Inspect(S(SessionMode.Control), false, env).Audit.Should().BeNull();
        var agentEnv = new Envelope { Type = MsgType.FileDownloadInfo, Payload = ByteString.CopyFrom(0xFF, 0xFF) }.ToByteArray();
        RelayFilter.Inspect(S(SessionMode.Control), true, agentEnv).Audit.Should().BeNull();
    }
}

public class PresenceTests
{
    private readonly FakeTimeProvider _clock = new();
    private static WsConn Conn() => new(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new() { IsServer = true }));

    [Fact]
    public void HeartbeatTimeout_MarksOffline()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        p.Connect(id, Conn()).Should().BeNull();
        p.OnlineCount.Should().Be(1);
        _clock.Advance(TimeSpan.FromSeconds(20));
        p.Heartbeat(id, new Heartbeat { AgentVersion = "1.0.0" });
        _clock.Advance(TimeSpan.FromSeconds(20));
        p.SweepTimeouts().Should().BeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(11));
        p.SweepTimeouts().Select(s => s.Id).Should().Equal(id);
        p.Get(id)!.Online.Should().BeFalse();
        p.StatusOf(p.Get(id)!).Online.Should().BeFalse();
    }

    [Fact]
    public void Heartbeat_PushesOnlyOnChangeOrOncePerMinute()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        p.Connect(id, Conn());
        Heartbeat Beat(string user) => new() { AgentVersion = "1.0.0", LoggedInUser = user, CpuPercent = 5 };

        p.Heartbeat(id, Beat("kim")).Should().BeTrue("first heartbeat");
        _clock.Advance(TimeSpan.FromSeconds(15));
        p.Heartbeat(id, Beat("kim")).Should().BeFalse("only metrics may differ");
        p.Heartbeat(id, Beat("lee")).Should().BeTrue("the logged-in user changed");
        _clock.Advance(Presence.MetricsPushInterval - TimeSpan.FromSeconds(1));
        p.Heartbeat(id, Beat("lee")).Should().BeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));
        p.Heartbeat(id, Beat("lee")).Should().BeTrue("metrics refresh every 60 s");
        p.Heartbeat(Guid.NewGuid(), Beat("x")).Should().BeFalse("unknown device");
    }

    [Fact]
    public void Reconnect_ReturnsOldConnection_AndStaleDisconnectIsIgnored()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        var first = Conn();
        var second = Conn();
        p.Connect(id, first);
        p.Connect(id, second).Should().BeSameAs(first);
        p.Disconnect(id, first).Should().BeFalse();
        p.Get(id)!.Online.Should().BeTrue();
        p.Disconnect(id, second).Should().BeTrue();
        p.Disconnect(Guid.NewGuid(), second).Should().BeFalse();
    }

    [Fact]
    public void Reconnect_ClearsStaleLoggedInUser_KeepsOtherHeartbeatFacts()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        p.Connect(id, Conn());
        var before = new Heartbeat { LoggedInUser = "operator", AgentVersion = "1.0.0" };
        p.Heartbeat(id, before);
        p.Disconnect(id, p.Get(id)!.Agent!);

        p.Connect(id, Conn()); // e.g. back after a reboot, before auto-logon finished

        var st = p.StatusOf(p.Get(id)!);
        st.LastHeartbeat.LoggedInUser.Should().BeEmpty();
        st.LastHeartbeat.AgentVersion.Should().Be("1.0.0");
        before.LoggedInUser.Should().Be("operator"); // already-pushed status objects are not mutated
    }

    [Fact]
    public void TakeDirty_ReturnsEachHeartbeatOnce()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        p.Connect(id, Conn());
        p.TakeDirty().Should().BeEmpty();
        p.Heartbeat(id, new Heartbeat { Os = "Win" });
        p.TakeDirty().Should().ContainSingle(x => x.Id == id && x.Heartbeat.Os == "Win");
        p.TakeDirty().Should().BeEmpty();
    }

    [Fact]
    public void StatusOf_CarriesSessionsAndHeartbeat_ButNoGroup()
    {
        var p = new Presence(_clock);
        var id = Guid.NewGuid();
        p.Connect(id, Conn());
        p.Heartbeat(id, new Heartbeat { CpuPercent = 12 });
        p.Get(id)!.ActiveSessions.Add("control:kim");
        var st = p.StatusOf(p.Get(id)!);
        st.ActiveSessions.Should().Equal("control:kim");
        st.LastHeartbeat.CpuPercent.Should().Be(12);
        st.LastSeenUnixMs.Should().BeGreaterThan(0);
        st.HasCustomerId.Should().BeFalse("only a move names the group: a stale copy would make consoles reload for ever");
        st.HasName.Should().BeFalse("same for the name");
        p.Forget(id);
        p.Get(id).Should().BeNull();
        p.All.Should().BeEmpty();
    }
}

public class LockoutAndCodeTests
{
    [Fact]
    public void Lock_LastsFifteenMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var u = new AdminUser { LockedUntil = now + Lockout.Duration };
        Lockout.IsLocked(u, now.AddMinutes(14)).Should().BeTrue();
        Lockout.IsLocked(u, now.AddMinutes(15)).Should().BeFalse();
        Lockout.RegisterSuccess(u);
        Lockout.IsLocked(u, now).Should().BeFalse();
    }

    [Fact]
    public void EnrollCode_FormatAndNormalization()
    {
        var code = EnrollCodes.Generate();
        code.Should().MatchRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        EnrollCodes.Normalize(" abcd-efgh ijkm ").Should().Be("ABCDEFGHIJKM");
        EnrollCodes.Generate().Should().NotBe(code);
    }
}

public class ThumbnailBrokerTests
{
    private static ConsoleClient Console(int id) =>
        new(id, "kim", false, [], "h", new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new() { IsServer = true })));

    [Fact]
    public async Task NoUpload_Within20s_YieldsTimeoutError_AndTokenIsDead()
    {
        var clock = new FakeTimeProvider();
        var broker = new ThumbnailBroker(clock);
        var device = Guid.NewGuid();
        var (pending, token) = broker.Join(device, "r1", Console(1));
        token.Should().NotBeNull();
        clock.Advance(TimeSpan.FromSeconds(21));
        await Task.Delay(100);
        broker.Take(token).Should().BeNull();
        pending.Complete().Should().BeNull("the timeout already answered the console");
        broker.Join(device, "r2", Console(1)).UploadToken.Should().NotBeNull("a new request may go out after the answer");
        broker.Sweep();
    }

    [Fact]
    public async Task ConcurrentRequests_ShareOneAgentRequest_AndAllGetTheAnswer()
    {
        var broker = new ThumbnailBroker(new FakeTimeProvider());
        var device = Guid.NewGuid();
        var (first, token) = broker.Join(device, "r1", Console(1));
        for (var i = 0; i < 50; i++)
        {
            var (shared, again) = broker.Join(device, "x" + i, Console(2));
            again.Should().BeNull();
            shared.Should().BeSameAs(first);
        }
        broker.Join(Guid.NewGuid(), "other", Console(1)).UploadToken.Should().NotBeNull("other devices are independent");
        broker.Take(token).Should().BeSameAs(first);
        (await broker.DeliverAsync(first, new ThumbnailResult())).Should().BeTrue();
        first.Answered.IsCancellationRequested.Should().BeTrue("the answer-deadline timer is stopped");
        (await broker.DeliverAsync(first, new ThumbnailResult())).Should().BeFalse();
    }
}
