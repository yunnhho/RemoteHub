using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;
using ProtoChannel = RemoteHub.Protocol.Channel;

namespace RemoteHub.E2E.Tests;

[Collection(E2ECollection.Name)]
public sealed class AgentFlowTests(E2EServer server) : IAsyncLifetime
{
    private AppSession _session = null!;
    private FakeAgent _agent = null!;
    private readonly ConcurrentQueue<DeviceStatus> _statuses = new();

    public async Task InitializeAsync()
    {
        _session = server.Session();
        var api = _session.Api;
        var c = await api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/customers", new { name = E2EServer.Unique("ac") });
        var code = await api.SendAsync<EnrollCodeDto>(HttpMethod.Post, "api/admin/enroll-codes",
            new { customerId = c.Id, deviceName = E2EServer.Unique("dev"), expiresHours = 1 });

        _agent = new FakeAgent(server.BaseUrl, server.Pin);
        await _agent.EnrollAsync(code.Code!, E2EServer.Unique("PC"), "Windows 10 Pro");
        Guid.TryParse(_agent.DeviceId, out _).Should().BeTrue("deviceId is a GUID string");
        await _agent.ConnectAsync();
        var config = await _agent.ExpectAsync(MsgType.AgentConfig, AgentConfig.Parser);
        config.HeartbeatIntervalSec.Should().Be(10);

        _session.Control.DeviceStatusReceived += _statuses.Enqueue;
        _session.StartControl();
        await TestUtil.Eventually(() => _session.Control.IsConnected, "console control connected");
        await _agent.HeartbeatAsync();
        await TestUtil.Eventually(() => _statuses.Any(x => x.DeviceId == _agent.DeviceId && x.Online && x.LastHeartbeat?.CpuPercent == 42.5),
            "DeviceStatus with heartbeat pushed to console");
    }

    public async Task DisposeAsync()
    {
        await _agent.DisposeAsync();
        _session.Dispose();
    }

    private async Task<int> AuditCountAsync(string action, string? deviceId = null)
    {
        var q = "api/admin/audit?action=" + action + (deviceId is null ? "" : "&deviceId=" + deviceId) + "&take=500";
        return (await _session.Api.GetAsync<List<AuditEntryDto>>(q)).Count;
    }

    [Fact]
    public async Task Heartbeat_metrics_reach_device_list_and_console_row()
    {
        var dev = await _session.Api.GetDeviceAsync(_agent.DeviceId);
        dev.Online.Should().BeTrue();
        dev.CpuPercent.Should().Be(42.5);
        dev.MemTotalBytes.Should().Be(16UL << 30);
        dev.Disks.Should().ContainSingle().Which.FreeBytes.Should().Be(200UL << 30);
        dev.Monitors.Should().ContainSingle().Which.Width.Should().Be(64);
        dev.IpAddresses.Should().Equal("192.168.0.10");
        dev.LoggedInUser.Should().Be("FACTORY\\operator");
        dev.AgentVersion.Should().Be("1.0.0");
        dev.Permission.Should().Be("control");
        dev.CustomerName.Should().NotBeEmpty();
        dev.LastSeen.Should().NotBeNull();
        (await _session.Api.GetDevicesAsync()).Should().Contain(d => d.Id == _agent.DeviceId);

        var row = new DeviceRow(dev);
        row.ApplyStatus(_statuses.Last(x => x.DeviceId == _agent.DeviceId));
        row.MemPercent.Should().Be(50);
        row.DiskUsedPercent.Should().Be(60);
    }

    [Fact]
    public async Task Stream_session_relays_frames_input_clipboard_ping_and_enforces_busy_and_view()
    {
        var control = _session.Control;
        var resp = await control.RequestSessionAsync(_agent.DeviceId, SessionKind.Stream, SessionMode.Control, 0);
        resp.Ok.Should().BeTrue(resp.Error?.Code);
        var start = await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser);
        (start.SessionId, start.Kind, start.Mode, start.AdminLogin).Should().Be((resp.SessionId, SessionKind.Stream, SessionMode.Control, E2EServer.BootstrapLogin));
        start.AgentToken.Should().NotBeEmpty();

        // Fake Helper: MonitorList first, then a key frame of real JPEG tiles.
        using var helper = await _agent.ConnectRelayAsync(start, ProtoChannel.Stream);
        await helper.SendAsync(MsgType.MonitorList, new MonitorList
        {
            Monitors = { new MonitorInfo { Index = 0, Name = "\\\\.\\DISPLAY1", Width = 64, Height = 32, Primary = true } },
        }, default);
        var frame = new Frame { Codec = "jpeg-tiles", Width = 64, Height = 32, KeyFrame = true, FrameNo = 1, Quality = 90 };
        frame.Tiles.Add(new Tile { X = 0, Y = 0, Width = 32, Height = 32, Data = ByteString.CopyFrom(TestUtil.Jpeg(32, 32, 255, 0, 0)) });
        frame.Tiles.Add(new Tile { X = 32, Y = 0, Width = 32, Height = 32, Data = ByteString.CopyFrom(TestUtil.Jpeg(32, 32, 0, 0, 255)) });
        await helper.SendAsync(MsgType.Frame, frame, default);

        // Real Console viewer.
        var conn = await _session.OpenRelayAsync(resp.SessionId, ProtoChannel.Stream, default);
        using var viewer = new ViewerSession(conn, isControl: true, new JpegTileDecoder());
        var monitors = new TaskCompletionSource<MonitorList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.MonitorsReceived += m => monitors.TrySetResult(m);
        viewer.FrameApplied += (_, _) => frameApplied.TrySetResult();
        viewer.ClipboardReceived += t => clipboard.TrySetResult(t);
        viewer.Closed += r => closed.TrySetResult(r);
        var run = viewer.RunAsync(CancellationToken.None);

        (await monitors.Task.WithTimeout()).Monitors.Should().ContainSingle().Which.Primary.Should().BeTrue();
        await frameApplied.Task.WaitAsync(FakeAgent.Wait);
        var px = viewer.Buffer.Snapshot();
        viewer.Buffer.Width.Should().Be(64);
        px[2].Should().BeGreaterThan(200, "left tile is red (BGRA)");
        px[(40 * 4) + 0].Should().BeGreaterThan(200, "right tile is blue");
        viewer.Stats.Codec.Should().Be("jpeg-tiles");

        // Console → agent input (control mode).
        (await viewer.SendMouseAsync(new MouseEvent { Action = MouseAction.Down, X = 10, Y = 5, Button = MouseButton.Left })).Should().BeTrue();
        (await viewer.SendKeyAsync(new KeyEvent { VirtualKey = 0x41, Down = true })).Should().BeTrue();
        (await viewer.SendClipboardAsync("hello from console")).Should().BeTrue();
        (await viewer.SendPingAsync()).Should().BeTrue();
        var got = new List<Envelope>();
        while (got.Count < 4) got.Add((await helper.ReceiveAsync(default).WithTimeout<Envelope?>())!);
        got.Select(e => e.Type).Should().Equal(MsgType.MouseEvent, MsgType.KeyEvent, MsgType.Clipboard, MsgType.Ping);
        got[0].Unpack(MouseEvent.Parser).X.Should().Be(10);
        got[0].SessionId.Should().Be(resp.SessionId);
        // Helper echoes Ping as Pong and pushes its clipboard.
        await helper.SendAsync(MsgType.Pong, got[3].Unpack(Ping.Parser), default);
        await helper.SendAsync(MsgType.Clipboard, new RemoteHub.Protocol.Clipboard { Text = "hello from agent" }, default);
        (await clipboard.Task.WithTimeout()).Should().Be("hello from agent");
        await TestUtil.Eventually(() => viewer.Stats.LatencyMs != null, "pong measured");

        // Second control request → busy.
        var busy = await control.RequestSessionAsync(_agent.DeviceId, SessionKind.Stream, SessionMode.Control, 0);
        busy.Ok.Should().BeFalse();
        busy.Error.Code.Should().Be("busy");

        // View session: input and file messages are dropped by the relay, ping passes.
        var view = await control.RequestSessionAsync(_agent.DeviceId, SessionKind.Stream, SessionMode.View, 0);
        view.Ok.Should().BeTrue(view.Error?.Code);
        var viewStart = await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser);
        viewStart.Mode.Should().Be(SessionMode.View);
        using var viewHelper = await _agent.ConnectRelayAsync(viewStart, ProtoChannel.Stream);
        using var viewConn = await _session.OpenRelayAsync(view.SessionId, ProtoChannel.Stream, default);
        await viewConn.SendAsync(MsgType.MouseEvent, new MouseEvent { Action = MouseAction.Move, X = 1, Y = 1 }, default);
        await viewConn.SendAsync(MsgType.KeyEvent, new KeyEvent { VirtualKey = 0x41, Down = true }, default);
        await viewConn.SendAsync(MsgType.Clipboard, new RemoteHub.Protocol.Clipboard { Text = "x" }, default);
        await viewConn.SendAsync(MsgType.FileListRequest, new FileListRequest { RequestId = "r", Path = "C:\\" }, default);
        await viewConn.SendAsync(MsgType.Ping, new Ping { TimestampMs = 7 }, default);
        var first = await viewHelper.ReceiveAsync(default).WithTimeout<Envelope?>();
        first!.Type.Should().Be(MsgType.Ping, "everything before the ping was input/file and must be dropped in view mode");

        // Console closes its viewer → session ends on the agent side.
        await viewer.CloseAsync();
        await closed.Task.WithTimeout();
        var end = await _agent.ExpectAsync(MsgType.SessionEnd, SessionEnd.Parser);
        end.SessionId.Should().BeOneOf(resp.SessionId, view.SessionId);
        await run;
        await viewConn.CloseAsync(default);

        await TestUtil.Eventually(async () => await AuditCountAsync("session.end", _agent.DeviceId) >= 2, "session.end audited");
        (await AuditCountAsync("session.start", _agent.DeviceId)).Should().Be(2);
    }

    [Fact]
    public async Task Thumbnail_request_is_answered_by_the_helper_upload()
    {
        var pending = _session.Control.ThumbnailsAsync(_agent.DeviceId, 200);
        var req = await _agent.ExpectAsync(MsgType.ThumbnailRequest, ThumbnailRequest.Parser);
        req.UploadToken.Should().NotBeEmpty();
        req.MaxWidth.Should().Be(200);
        var jpeg = TestUtil.Jpeg(16, 8, 0, 255, 0);
        (await _agent.PostThumbnailsAsync(req, jpeg)).Should().Be(204);
        var result = await pending.WithTimeout();
        result.Error.Should().BeNull();
        result.DeviceId.Should().Be(_agent.DeviceId);
        result.Thumbnails.Should().ContainSingle().Which.Jpeg.ToByteArray().Should().Equal(jpeg);
        (await _agent.PostThumbnailsAsync(req, jpeg)).Should().Be(401, "upload token is one-time");
    }

    /// <summary>The fake agent serves every FILE session from now on.</summary>
    private List<FakeFileHandler> AnswerFileSessions()
    {
        var handlers = new List<FakeFileHandler>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                SessionStart start;
                try { start = await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser); }
                catch (OperationCanceledException) { return; }
                if (start.Kind != SessionKind.File) continue;
                var conn = await _agent.ConnectRelayAsync(start, ProtoChannel.File);
                var h = new FakeFileHandler(conn);
                lock (handlers) handlers.Add(h);
                _ = h.RunAsync();
            }
        });
        return handlers;
    }

    [Fact]
    public async Task Files_sent_with_one_click_are_audited_as_one_start_and_one_end()
    {
        AnswerFileSessions();
        var dir = Path.Combine(server.WorkDir, "job-" + Guid.NewGuid().ToString("N")[..6]);
        var remote = Path.Combine(dir, "remote");
        Directory.CreateDirectory(remote);
        var items = new[] { "가", "b", "c", "d" }.Select(n => new FileItem { Name = n, FullPath = Path.Combine(dir, n) }).ToList();
        foreach (var i in items) await File.WriteAllTextAsync(i.FullPath, i.Name);

        using var vm = new FileTransferViewModel(_session, new DeviceRow(await _session.Api.GetDeviceAsync(_agent.DeviceId)), new FakeDialogs()) { RemoteDir = remote };
        await vm.UploadCommand.ExecuteAsync(items);
        Directory.GetFiles(remote).Should().HaveCount(4);

        List<AuditEntryDto> rows = [];
        await TestUtil.Eventually(async () =>
            (rows = await _session.Api.GetAsync<List<AuditEntryDto>>("api/admin/audit?action=file.*&deviceId=" + _agent.DeviceId)).Count >= 2, "job end audited");
        rows.OrderBy(r => r.Id).Select(r => r.Action).Should().Equal("file.job_start", "file.job_end");
        rows.Single(r => r.Action == "file.job_start").Detail.Should().Contain("가");
        rows.Single(r => r.Action == "file.job_end").Detail.Should().Contain("정상완료").And.Contain("\"done\":4");
    }

    [Fact]
    public async Task File_upload_and_download_of_3MB_through_relay_with_sha256_and_audit()
    {
        var handlers = AnswerFileSessions();

        using var service = new FileTransferService(async ct =>
        {
            // FileTransferViewModel.OpenSessionAsync
            var resp = await _session.Control.RequestSessionAsync(_agent.DeviceId, SessionKind.File, SessionMode.Control, 0, ct);
            if (!resp.Ok) throw new FileTransferException(ErrorText.ToKorean(resp.Error));
            var conn = await _session.OpenRelayAsync(resp.SessionId, ProtoChannel.File, ct);
            var fs = new FileSession(conn);
            fs.Start(CancellationToken.None);
            return fs;
        });

        var dir = Path.Combine(server.WorkDir, "files-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 12345);
        var local = Path.Combine(dir, "local.bin");
        await File.WriteAllBytesAsync(local, data);
        var remote = Path.Combine(dir, "remote", "uploaded.bin");

        await service.UploadAsync(local, remote, null, null, CancellationToken.None);
        File.ReadAllBytes(remote).Should().Equal(data);

        var back = Path.Combine(dir, "down", "downloaded.bin");
        await service.DownloadAsync(remote, back, null, null, CancellationToken.None);
        SHA256.HashData(File.ReadAllBytes(back)).Should().Equal(SHA256.HashData(data));
        lock (handlers) handlers.Sum(h => h.ChunksAfterInfo).Should().Be(4);

        var entries = await service.ListAsync(Path.GetDirectoryName(remote)!, false, CancellationToken.None);
        entries.Should().ContainSingle(e => e.Name == "uploaded.bin");

        var shaHex = Convert.ToHexStringLower(SHA256.HashData(data));
        var rows = await _session.Api.GetAsync<List<AuditEntryDto>>("api/admin/audit?action=file.*&deviceId=" + _agent.DeviceId);
        rows.Should().Contain(r => r.Action == "file.upload" && r.Detail!.Contains(shaHex));
        rows.Should().Contain(r => r.Action == "file.download");
        rows.Count(r => r.Action == "file.complete" && r.Detail!.Contains("\"ok\":true")).Should().Be(2, "upload (agent) + download (console)");
    }

    [Fact]
    public async Task Console_closing_a_file_session_ends_the_agent_relay_cleanly_not_with_a_reset()
    {
        var resp = await _session.Control.RequestSessionAsync(_agent.DeviceId, SessionKind.File, SessionMode.Control, 0);
        resp.Ok.Should().BeTrue(resp.Error?.Code);
        var start = await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser);
        using var agentSide = await _agent.ConnectRelayAsync(start, ProtoChannel.File);
        var consoleSide = await _session.OpenRelayAsync(resp.SessionId, ProtoChannel.File, default);
        await consoleSide.SendAsync(MsgType.Ping, new Ping { TimestampMs = 1 }, default);
        (await agentSide.ReceiveAsync(default).WithTimeout<Envelope?>())!.Type.Should().Be(MsgType.Ping);

        await consoleSide.CloseAsync(default);
        consoleSide.Dispose();

        // Real agent: an IOException here is logged as "file session failed" on every normal close.
        var next = await agentSide.ReceiveAsync(default).WithTimeout<Envelope?>();
        next.Should().BeNull("the server closes the agent side with a close frame");
    }

    [Fact]
    public async Task Takeover_tells_the_file_session_why_it_was_closed()
    {
        (await _session.Control.RequestSessionAsync(_agent.DeviceId, SessionKind.Stream, SessionMode.Control, 0)).Ok.Should().BeTrue();
        await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser);
        var file = await _session.Control.RequestSessionAsync(_agent.DeviceId, SessionKind.File, SessionMode.Control, 0);
        using var agentSide = await _agent.ConnectRelayAsync(await _agent.ExpectAsync(MsgType.SessionStart, SessionStart.Parser), ProtoChannel.File);
        using var consoleSide = await _session.OpenRelayAsync(file.SessionId, ProtoChannel.File, default);
        await consoleSide.SendAsync(MsgType.Ping, new Ping { TimestampMs = 1 }, default);
        (await agentSide.ReceiveAsync(default).WithTimeout<Envelope?>())!.Type.Should().Be(MsgType.Ping);

        (await _session.Control.RequestSessionAsync(_agent.DeviceId, SessionKind.Stream, SessionMode.Control, 0, takeover: true)).Ok.Should().BeTrue();
        (await consoleSide.ReceiveAsync(default).WithTimeout<Envelope?>()).Should().BeNull();
        consoleSide.Transport.CloseReason.Should().Be("taken_over");
    }

    [Fact]
    public async Task Power_and_sas_reach_the_agent_and_are_audited_then_revoke_disconnects()
    {
        var power = await _session.Control.PowerAsync(_agent.DeviceId, PowerAction.Reboot);
        power.Ok.Should().BeTrue(power.Error?.Code);
        (await _agent.ExpectAsync(MsgType.PowerCommand, PowerCommand.Parser)).Action.Should().Be(PowerAction.Reboot);
        var sas = await _session.Control.SasAsync(_agent.DeviceId);
        sas.Ok.Should().BeTrue(sas.Error?.Code);
        await _agent.ExpectAsync(MsgType.SasRequest, SasRequest.Parser);
        (await AuditCountAsync("device.power", _agent.DeviceId)).Should().Be(1);
        (await AuditCountAsync("device.sas", _agent.DeviceId)).Should().Be(1);

        await _session.Api.SendAsync(HttpMethod.Post, "api/admin/devices/" + _agent.DeviceId + "/revoke", null);
        await _agent.Closed.Task.WaitAsync(FakeAgent.Wait);
        (await _agent.TryReconnectAsync()).Should().Be(401);
        await TestUtil.Eventually(() => _statuses.Any(x => x.DeviceId == _agent.DeviceId && !x.Online), "offline pushed");
        var offline = await _session.Control.PowerAsync(_agent.DeviceId, PowerAction.Logoff);
        offline.Ok.Should().BeFalse();
    }

    [Fact]
    public async Task Release_and_settings_are_pushed_to_the_agent_which_downloads_with_device_auth()
    {
        using var form = new MultipartFormDataContent();
        var version = "5." + Random.Shared.Next(1000, 9999) + ".0";
        var pkg = new byte[] { 7, 7, 7, 1 };
        form.Add(new StringContent(version), "version");
        form.Add(new ByteArrayContent(pkg), "package", "a.msi");
        form.Add(new StringContent(E2EServer.SignRelease(version, pkg)), "signature");
        form.Add(new StringContent("true"), "allGroups");
        var rel = await _session.Api.SendMultipartAsync<ReleaseDto>("api/admin/releases", form);
        rel.Version.Should().Be(version);

        UpdateAvailable upd;
        do upd = await _agent.ExpectAsync(MsgType.UpdateAvailable, UpdateAvailable.Parser);
        while (upd.Version != version);
        var bytes = await _agent.DownloadAsync(upd.DownloadPath);
        bytes.Should().Equal(pkg);
        string.Equals(upd.Sha256Hex, FakeAgent.Sha256Upper(pkg), StringComparison.OrdinalIgnoreCase).Should().BeTrue();
        await _session.Api.SendAsync(HttpMethod.Put, "api/admin/releases/" + rel.Id, new { allGroups = false, groupIds = Array.Empty<int>() });

        await _session.Api.SendAsync(HttpMethod.Put, "api/admin/settings", new { agentProtectionPassword = "agent-protect-1" });
        AgentConfig cfg;
        do cfg = await _agent.ExpectAsync(MsgType.AgentConfig, AgentConfig.Parser);
        while (cfg.ProtectionPasswordHash.Length == 0);
        cfg.ProtectionPasswordHash.Should().StartWith("pbkdf2-sha256$");
        await _session.Api.SendAsync(HttpMethod.Put, "api/admin/settings", new { agentProtectionPassword = "" });
        (await _agent.ExpectAsync(MsgType.AgentConfig, AgentConfig.Parser)).ProtectionPasswordHash.Should().BeEmpty();
    }
}
