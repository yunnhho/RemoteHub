using Google.Protobuf;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Console.Views;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Console.Tests;

public class ViewerViewModelTests
{
    private sealed class SolidDecoder : ITileDecoder
    {
        public DecodedTile Decode(Tile t) => new(t.X, t.Y, t.Width, t.Height, Enumerable.Repeat((byte)7, t.Width * t.Height * 4).ToArray());
    }

    private static DeviceRow Device(string permission = "control") =>
        new(new DeviceDto { Id = "d1", Name = "PC-A", Permission = permission, Online = true });

    private static async Task<(Harness h, ViewerViewModel vm, DateTimeOffset[] clock)> MakeAsync(SessionMode mode = SessionMode.Control, string permission = "control")
    {
        var h = new Harness();
        await h.StartAsync();
        var clock = new[] { new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var vm = new ViewerViewModel(h.Session, Device(permission), mode, 0, h.Dialogs, new SolidDecoder(), () => clock[0], h.Windows);
        return (h, vm, clock);
    }

    [Fact]
    public async Task OpenFiles_FromTheRemoteWindow_NeedsControlPermission()
    {
        var (h, vm, _) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        vm.OpenFilesCommand.Execute(null);
        h.Windows.Files.Should().Equal("d1");

        var (h2, viewOnly, _) = await MakeAsync(SessionMode.View, "view");
        using var _h2 = h2;
        using var _v2 = viewOnly;
        viewOnly.OpenFilesCommand.Execute(null);
        h2.Windows.Files.Should().BeEmpty();
        h2.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("제어 권한");
    }

    /// <summary>Next envelope from the console, skipping the periodic keep-alive Ping.</summary>
    private static async Task<Envelope> NextAsync(EnvelopeConnection agent, CancellationToken ct)
    {
        while (true)
        {
            var e = (await agent.ReceiveAsync(ct))!;
            if (e.Type != MsgType.Ping) return e;
        }
    }

    private static async Task<List<MsgType>> ReadAsync(EnvelopeConnection agent, int count, CancellationToken ct)
    {
        var l = new List<MsgType>();
        for (int i = 0; i < count; i++) l.Add((await NextAsync(agent, ct)).Type);
        return l;
    }

    [Fact]
    public async Task Start_RequestsStreamSession_AndConnects()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();

        vm.IsConnected.Should().BeTrue();
        vm.StatusText.Should().Be("연결됨");
        vm.Title.Should().Contain("PC-A").And.Contain("제어");
        var req = h.Server.Snapshot().Single(e => e.Type == MsgType.SessionRequest).Unpack(SessionRequest.Parser);
        (req.Kind, req.Mode, req.DeviceId).Should().Be((SessionKind.Stream, SessionMode.Control, "d1"));
        h.Agents.Should().HaveCount(1);
        vm.Dispose();
    }

    [Fact]
    public async Task Regain_RefusedWithoutAudit_SaysWhy_AndCanBeTriedAgain()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var agent = h.Agents[0];
        await agent.SendAsync(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.View, Reason = "idle" }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.CanRegainControl);
        await vm.RegainControlCommand.ExecuteAsync(null);

        await agent.SendAsync(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.View, Reason = "audit_unavailable" }, h.Cts.Token);

        await Harness.WaitUntil(() => vm.StatusText.Contains("감사 기록을 남길 수 없어"));
        (vm.IsControl, vm.CanRegainControl).Should().Be((false, true));
        vm.Dispose();
    }

    [Fact]
    public async Task IdleDemotion_StopsInput_AndRegainRestoresControl()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var agent = h.Agents[0];

        await agent.SendAsync(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.View, Reason = "idle" }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.CanRegainControl);
        vm.IsControl.Should().BeFalse();
        vm.StatusText.Should().Be(ViewerViewModel.IdleDemotedText);
        vm.Title.Should().Contain("보기");

        vm.OnKey(0x41, true);                                   // dropped locally while in view
        await vm.RegainControlCommand.ExecuteAsync(null);
        (await NextAsync(agent, h.Cts.Token)).Type.Should().Be(MsgType.ControlRequest);

        await agent.SendAsync(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.View, Reason = "busy", Holder = "lee" }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.StatusText.Contains("lee"));
        vm.CanRegainControl.Should().BeTrue();

        await agent.SendAsync(MsgType.SessionMode, new SessionModeChanged { Mode = SessionMode.Control, Reason = "regained" }, h.Cts.Token);
        await Harness.WaitUntil(() => vm.IsControl);
        vm.CanRegainControl.Should().BeFalse();
        vm.OnKey(0x42, true);
        (await NextAsync(agent, h.Cts.Token)).Unpack(KeyEvent.Parser).VirtualKey.Should().Be(0x42);
        vm.Dispose();
    }

    [Fact]
    public async Task Start_ServerRefuses_ShowsKoreanReason()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        h.Server.OnSession = r => new SessionResponse { RequestId = r.RequestId, Ok = false, Error = new Error { Code = "busy" } };
        await vm.StartAsync();
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("제어 세션");
        h.Agents.Should().BeEmpty();
        vm.Dispose();
    }

    [Fact]
    public async Task RelayFailure_IsReportedNotThrown()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        h.Session.RelayOpener = (_, _, _) => throw new IOException("boom");
        await vm.StartAsync();
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("중계 서버");
        vm.Dispose();
    }

    [Fact]
    public async Task AgentMessages_FlowToViewModel_AndInputFlowsBack()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        var frames = new List<(PixelRect, bool)>();
        var clip = new List<string>();
        vm.FrameApplied += (r, resized) => frames.Add((r, resized));
        vm.ApplyClipboardText += clip.Add;
        await vm.StartAsync();
        var agent = h.Agents[0];

        var list = new MonitorList { Current = 0 };
        list.Monitors.Add(new MonitorInfo { Index = 0, Width = 100, Height = 50 });
        list.Monitors.Add(new MonitorInfo { Index = 1, Width = 80, Height = 40 });
        await agent.SendAsync(MsgType.MonitorList, list, h.Cts.Token);
        var f = new Frame { Codec = "jpeg-tiles", Width = 100, Height = 50, KeyFrame = true, Quality = 70 };
        f.Tiles.Add(new Tile { X = 0, Y = 0, Width = 100, Height = 50, Data = ByteString.CopyFrom(1) });
        await agent.SendAsync(MsgType.Frame, f, h.Cts.Token);
        await agent.SendAsync(MsgType.Clipboard, new RemoteHub.Protocol.Clipboard { Text = "from-remote" }, h.Cts.Token);
        await Harness.WaitUntil(() => frames.Count == 1 && clip.Count == 1 && vm.Monitors.Count == 2);
        vm.SelectedMonitor!.Index.Should().Be(0);
        vm.RemoteWidth.Should().Be(100);
        vm.RemoteHeight.Should().Be(50);
        vm.Buffer.Should().NotBeNull();
        clip.Single().Should().Be("from-remote");

        // input (view 100x50 shown at 2x -> remote coords halve)
        vm.OnMouseMove(100, 50, 200, 100);
        vm.OnMouseButton(true, 0, 100, 50, 200, 100);
        vm.OnMouseButton(false, 2, 100, 50, 200, 100);
        vm.OnWheel(120, 100, 50, 200, 100);
        vm.OnKey(0x41, true);
        vm.OnKey(0, true);                       // unknown key ignored
        vm.OnLocalClipboard("from-local");
        vm.OnLocalClipboard("from-remote");      // echo of what we just applied: not sent back
        vm.OnLocalClipboard("from-local");       // unchanged
        var got = new List<Envelope>();
        for (int i = 0; i < 5; i++) got.Add(await NextAsync(agent, h.Cts.Token));
        got.Select(e => e.Type).Should().Equal(MsgType.MouseEvent, MsgType.MouseEvent, MsgType.MouseEvent, MsgType.MouseEvent, MsgType.KeyEvent);
        var move = got[0].Unpack(MouseEvent.Parser);
        (move.X, move.Y, move.Action).Should().Be((50, 25, MouseAction.Move));
        got[1].Unpack(MouseEvent.Parser).Button.Should().Be(MouseButton.Left);
        got[2].Unpack(MouseEvent.Parser).Button.Should().Be(MouseButton.Right);
        got[3].Unpack(MouseEvent.Parser).Delta.Should().Be(120);
        got[4].Unpack(KeyEvent.Parser).VirtualKey.Should().Be(0x41);
        (await NextAsync(agent, h.Cts.Token)).Type.Should().Be(MsgType.Clipboard);

        vm.UpdateStats();
        vm.StatsText.Should().Contain("jpeg-tiles").And.Contain("100x50");
        vm.Dispose();
    }

    [Fact]
    public async Task MonitorQualityAndSpecialKeys_SendMessages()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var agent = h.Agents[0];
        var list = new MonitorList { Current = 0 };
        list.Monitors.Add(new MonitorInfo { Index = 0 });
        list.Monitors.Add(new MonitorInfo { Index = 1 });
        await agent.SendAsync(MsgType.MonitorList, list, h.Cts.Token);
        // agent-side connection is the peer: messages the console sends arrive on h.Agents[0]
        await Harness.WaitUntil(() => vm.Monitors.Count == 2);

        vm.SelectedMonitor = vm.Monitors[1];
        vm.QualityIndex = 2;
        await vm.SendWinKeyCommand.ExecuteAsync(null);
        await vm.SendAltTabCommand.ExecuteAsync(null);
        await vm.SendCtrlAltDelCommand.ExecuteAsync(null);

        var types = await ReadAsync(agent, 8, h.Cts.Token);
        types.Take(2).Should().Equal(MsgType.StreamSettings, MsgType.StreamSettings);
        types.Skip(2).Should().OnlyContain(t => t == MsgType.KeyEvent);
        h.Server.Count(MsgType.SasRequest).Should().Be(1);
        vm.Dispose();
    }

    [Fact]
    public async Task ViewMode_BlocksInput_AndToggleReconnectsInOtherMode()
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View);
        using var _ = h;
        await vm.StartAsync();
        vm.IsControl.Should().BeFalse();
        vm.OnKey(0x41, true);
        vm.OnMouseMove(1, 1, 10, 10);
        vm.OnLocalClipboard("x");
        await vm.SendCtrlAltDelCommand.ExecuteAsync(null);
        h.Server.Count(MsgType.SasRequest).Should().Be(0);

        await vm.ToggleModeCommand.ExecuteAsync(null);
        vm.IsControl.Should().BeTrue();
        vm.ModeButtonText.Should().Contain("보기");
        vm.BannerText.Should().Be("원격 접속 중 – admin (제어)"); // same text as the Agent banner it lies over
        var modes = h.Server.Snapshot().Where(e => e.Type == MsgType.SessionRequest).Select(e => e.Unpack(SessionRequest.Parser).Mode).ToList();
        modes.Should().Equal(SessionMode.View, SessionMode.Control);
        h.Agents.Should().HaveCount(2);
        vm.Dispose();
    }

    private static List<SessionMode> Requested(Harness h) =>
        h.Server.Snapshot().Where(e => e.Type == MsgType.SessionRequest).Select(e => e.Unpack(SessionRequest.Parser).Mode).ToList();

    private static void RefuseControl(Harness h, Func<bool>? refuseView = null, string message = "kim 님이 제어 중입니다.")
    {
        var ok = h.Server.OnSession;
        h.Server.OnSession = r => r.Mode == SessionMode.Control || refuseView?.Invoke() == true
            ? new SessionResponse { RequestId = r.RequestId, Error = new Error { Code = "busy", Message = message } } : ok(r);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an Admin who answers 아니요 to the takeover
    public async Task ControlRefused_GoesBackToTheView_AndKeepsTheReason(bool admin)
    {
        var h = new Harness(admin ? "Admin" : "User");
        using var _ = h;
        await h.StartAsync();
        using var vm = new ViewerViewModel(h.Session, Device(), SessionMode.View, 0, h.Dialogs, new SolidDecoder());
        h.Dialogs.ConfirmResult = false;
        await vm.StartAsync();
        RefuseControl(h);

        await vm.SetModeCommand.ExecuteAsync("control");
        Requested(h).Should().Equal(SessionMode.View, SessionMode.Control, SessionMode.View);
        (vm.IsConnected, vm.IsControl).Should().Be((true, false));
        vm.StatusText.Should().Contain("kim 님이 제어 중").And.Contain("보기").And.NotContain("보기 모드로 접속하거나");
        h.Dialogs.Confirms.Should().HaveCount(admin ? 1 : 0);
    }

    [Fact]
    public async Task ControlRefused_ViewCannotBeReopened_TriesOnce_AndTheViewButtonStillWorks()
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View);
        using var _h = h;
        using var _vm = vm;
        h.Dialogs.ConfirmResult = false;
        await vm.StartAsync();
        var refuse = true;
        RefuseControl(h, () => refuse);

        await vm.SetModeCommand.ExecuteAsync("control");
        Requested(h).Should().HaveCount(3);
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("kim 님이 제어 중");

        refuse = false;
        await vm.SetModeCommand.ExecuteAsync("view");
        vm.IsConnected.Should().BeTrue("보기 is the current mode, but nothing is connected");
        await vm.SetModeCommand.ExecuteAsync("view");
        Requested(h).Should().HaveCount(4, "already viewing");
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("reconnected")]
    public async Task ControlRefused_WindowClosedOrNewerConnect_DoesNotReopen(string meanwhile)
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View);
        using var _h = h;
        using var _vm = vm;
        await vm.StartAsync();
        Task? newer = null;
        RefuseControl(h);
        h.Dialogs.OnConfirm = () => // while the takeover question is open
        {
            if (meanwhile == "closed") vm.Dispose();
            else newer = vm.ReconnectCommand.ExecuteAsync(null);
        };
        h.Dialogs.ConfirmResult = false;
        await vm.SetModeCommand.ExecuteAsync("control");
        if (newer != null) await newer;
        await Task.Delay(100);
        Requested(h).Should().Equal(meanwhile == "closed"
            ? [SessionMode.View, SessionMode.Control] : [SessionMode.View, SessionMode.Control, SessionMode.View]);
    }

    [Fact]
    public async Task ViewLimit_IsNotCalledAControlSession()
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View);
        using var _h = h;
        using var _vm = vm;
        RefuseControl(h, () => true, "다른 관리자가 이미 제어 중이거나 동시 세션 수 제한에 도달했습니다.");
        await vm.StartAsync();
        vm.StatusText.Should().Contain("보기").And.Contain("한도").And.NotContain("제어");
    }

    /// <summary>Someone on the phone with the site must read the same number in both windows.</summary>
    [Theory]
    [InlineData(0, true, "모니터 1 (주)")]
    [InlineData(1, false, "모니터 2")]
    public void MonitorNumber_IsTheSameInTheMainWindowAndTheViewer(int index, bool primary, string name)
    {
        new MonitorTile(new MonitorDto { Index = index, Primary = primary, Width = 1920, Height = 1080 }, true).Title.Should().Be(name);
        new MonitorNameConverter().Convert(new MonitorInfo { Index = index, Primary = primary, Width = 1920, Height = 1080 }, typeof(string), null!, null!)
            .Should().Be(name + " 1920x1080");
    }

    [Theory]
    [InlineData(1093, false)] [InlineData(1093, true)] [InlineData(1280, true)] [InlineData(1536, true)]
    public void FullScreenBar_ShowsEveryButton_OnANarrowScreen(double width, bool idle) => LocalTimeTests.RunSta(() =>
    {
        using var h = new Harness();
        using var vm = new ViewerViewModel(h.Session, Device(), SessionMode.Control, 0, h.Dialogs, new SolidDecoder()) { CanRegainControl = idle };
        vm.StatusText = ViewerViewModel.IdleDemotedText;
        var window = new ViewerWindow(vm);
        var root = (System.Windows.FrameworkElement)window.Content;
        root.DataContext = vm;
        var bar = (System.Windows.FrameworkElement)window.FindName("FullScreenBar");
        bar.Visibility = System.Windows.Visibility.Visible;
        root.Measure(new System.Windows.Size(width, 720));
        root.Arrange(new System.Windows.Rect(0, 0, width, 720));
        root.UpdateLayout();
        var buttons = LocalTimeTests.Visuals(bar).OfType<System.Windows.Controls.Button>().Where(b => b.Visibility == System.Windows.Visibility.Visible).ToList();
        buttons.Should().HaveCount(idle ? 9 : 8);
        foreach (var b in buttons)
        {
            var area = b.TransformToAncestor(root).TransformBounds(new System.Windows.Rect(b.RenderSize));
            (area.Left >= 0 && area.Right <= width && area.Width > 0).Should().BeTrue($"{b.Content} is at {area}");
        }
        var middle = LocalTimeTests.Visuals(bar).OfType<System.Windows.Controls.TextBlock>().Single(t => t.Text == vm.BannerText);
        var centre = middle.TransformToAncestor(root).Transform(new System.Windows.Point(middle.ActualWidth / 2, 0)).X;
        centre.Should().BeApproximately(width / 2, 2, "it lies over the Agent banner");
    });

    /// <summary>Before, while and after connecting the picture is covered and says so; the title does not claim 제어 either.</summary>
    [Fact]
    public void NotConnected_CoversThePicture() => TransferQueueTests.RunUi(async () =>
    {
        var (h, vm, _) = await MakeAsync();
        using var _h = h;
        using var _vm = vm;
        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        h.Session.Post = a => ui.BeginInvoke(a);
        var window = new ViewerWindow(vm);
        var root = (System.Windows.FrameworkElement)window.Content;
        root.DataContext = vm;
        (bool Shown, string Text) Cover()
        {
            root.Measure(new System.Windows.Size(1280, 800));
            root.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            root.UpdateLayout();
            var cover = (System.Windows.Controls.Border)window.FindName("NotConnected");
            return (cover.Visibility == System.Windows.Visibility.Visible, ((System.Windows.Controls.TextBlock)cover.Child).Text);
        }
        vm.StatusText = "접속 요청 중…";
        Cover().Should().Be((true, "접속 요청 중…"));
        await vm.StartAsync();
        Cover().Shown.Should().BeFalse();
        vm.Title.Should().EndWith("제어");
        await h.Agents[0].CloseAsync(h.Cts.Token);
        await Harness.WaitUntil(() => !vm.IsConnected);
        Cover().Should().Be((true, vm.StatusText));
        vm.StatusText.Should().NotBeEmpty();
        vm.Title.Should().NotContain("제어").And.Contain("연결 안 됨");
    });

    [Fact]
    public async Task ToggleToControl_WithoutPermission_IsRefused()
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View, "view");
        using var _ = h;
        await vm.StartAsync();
        vm.CanSwitchToControl.Should().BeFalse();
        await vm.ToggleModeCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle();
        vm.IsControl.Should().BeFalse();
        vm.Dispose();
    }

    [Fact]
    public async Task PeerDisconnect_ShowsReason_AndReconnectWorks()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Agents[0].CloseAsync(h.Cts.Token);
        await Harness.WaitUntil(() => !vm.IsConnected);
        vm.StatusText.Should().NotBeEmpty();

        await vm.ReconnectCommand.ExecuteAsync(null);
        vm.IsConnected.Should().BeTrue();
        vm.Dispose();
    }

    [Fact]
    public async Task ControlSessionEnd_Notice_ShowsReason()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        var sid = h.Server.Snapshot().Count; // session id is the one the server generated
        var resp = h.Server.OnSession(new SessionRequest { RequestId = "x" }); // different id: must be ignored
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = resp.SessionId, Reason = "no_user_session" });
        await Task.Delay(100);
        vm.IsConnected.Should().BeTrue();
        var realId = vm.GetType().GetField("_sessionId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm) as string;
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = realId!, Reason = "helper_failed" });
        await Harness.WaitUntil(() => !vm.IsConnected);
        vm.StatusText.Should().Contain("캡처");
        vm.Dispose();
    }

    [Fact]
    public async Task Reboot_WaitsForOfflineThenOnline_AndReconnectsSameMode()
    {
        var (h, vm, clock) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();

        h.Dialogs.ConfirmResult = false;
        await vm.RebootCommand.ExecuteAsync(null);
        h.Server.Count(MsgType.PowerCommand).Should().Be(0);
        h.Dialogs.ConfirmResult = true;
        await vm.RebootCommand.ExecuteAsync(null);
        h.Server.Count(MsgType.PowerCommand).Should().Be(1);

        await h.Agents[0].CloseAsync(h.Cts.Token);          // reboot kills the relay
        await Harness.WaitUntil(() => vm.StatusText == "재부팅 대기 중…");
        vm.IsConnected.Should().BeFalse();

        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "other", Online = true });   // other device ignored
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = false });
        clock[0] = clock[0].AddMinutes(2);
        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));

        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 2);
        h.Server.Count(MsgType.SessionRequest).Should().Be(2);
        vm.IsControl.Should().BeTrue();
        vm.Dispose();
    }

    private static DeviceStatus Online(string user) =>
        new() { DeviceId = "d1", Online = true, LastHeartbeat = new Heartbeat { LoggedInUser = user } };

    private static string? SessionIdOf(ViewerViewModel vm) =>
        vm.GetType().GetField("_sessionId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm) as string;

    [Fact]
    public async Task Reboot_WaitsForLogon_AndRetriesAfterNoUserSession()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        h.Dialogs.ConfirmResult = true;
        await vm.RebootCommand.ExecuteAsync(null);
        await h.Agents[0].CloseAsync(h.Cts.Token);
        await Harness.WaitUntil(() => vm.StatusText == "재부팅 대기 중…");
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = false });

        // Agent back before anybody logged on: connects to the logon screen.
        await h.Server.PushAsync(MsgType.DeviceStatus, Online(""));
        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 2);

        // The agent answers no_user_session (no console session yet, or an older agent): wait for a logon.
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "no_user_session" });
        await Harness.WaitUntil(() => !vm.IsConnected && vm.StatusText.Contains("로그인 대기"));
        await h.Server.PushAsync(MsgType.DeviceStatus, Online(""));
        await Task.Delay(100);
        h.Server.Count(MsgType.SessionRequest).Should().Be(2);

        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 3);
        h.Server.Count(MsgType.SessionRequest).Should().Be(3);

        // Helper's monitor list = stream really started: the watcher is done.
        var list = new MonitorList { Current = 0 };
        list.Monitors.Add(new MonitorInfo { Index = 0, Width = 100, Height = 50 });
        await h.Agents[2].SendAsync(MsgType.MonitorList, list, h.Cts.Token);
        await Harness.WaitUntil(() => vm.Monitors.Count == 1);
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "closed" });
        await Harness.WaitUntil(() => !vm.IsConnected);
        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await Task.Delay(100);
        h.Server.Count(MsgType.SessionRequest).Should().Be(3);
        vm.Dispose();
    }

    /// <summary>The agent ends the session while the console is still opening the relay (rejected = the server answers 404).</summary>
    private static void EndWhileOpeningRelay(Harness h, ViewerViewModel vm, bool rejected, Func<bool> when)
    {
        var inner = h.Session.RelayOpener;
        h.Session.RelayOpener = async (sid, ch, ct) =>
        {
            if (!when()) return await inner(sid, ch, ct);
            await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = sid, Reason = "no_user_session" });
            await Harness.WaitUntil(() => vm.StatusText.Contains("로그인"));
            if (rejected) throw new RemoteHub.Protocol.Transport.WsHandshakeException(404, "gone");
            return await inner(sid, ch, ct);
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionEndedWhileOpeningRelay_ShowsReason_AndStaysLoggedIn(bool rejected)
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        var expired = false;
        h.Session.Expired += () => expired = true;
        EndWhileOpeningRelay(h, vm, rejected, () => true);

        await vm.StartAsync();

        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("로그인한 사용자가 없어");
        expired.Should().BeFalse();
        vm.Dispose();
    }

    [Fact]
    public async Task RelayNotFound_BeforeTheEndNotice_ShowsTheReasonWhenItArrives()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        string? id = null;
        h.Session.RelayOpener = (sid, _, _) => { id = sid; throw new RemoteHub.Protocol.Transport.WsHandshakeException(404, "gone"); };
        await vm.StartAsync();
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("세션이 종료");

        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = id!, Reason = "helper_failed" });
        await Harness.WaitUntil(() => vm.StatusText.Contains("캡처"));
        vm.Dispose();
    }

    [Fact]
    public async Task Reboot_NoUserSessionWhileOpeningRelay_KeepsWaitingForLogon()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        h.Dialogs.ConfirmResult = true;
        await vm.RebootCommand.ExecuteAsync(null);
        await h.Agents[0].CloseAsync(h.Cts.Token);
        await Harness.WaitUntil(() => vm.StatusText == "재부팅 대기 중…");
        EndWhileOpeningRelay(h, vm, rejected: true, () => h.Server.Count(MsgType.SessionRequest) == 2);
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = false });
        await h.Server.PushAsync(MsgType.DeviceStatus, Online(""));
        await Harness.WaitUntil(() => vm.StatusText.Contains("로그인 대기"));
        await Task.Delay(100);
        vm.StatusText.Should().Contain("로그인 대기");

        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 2);
        vm.Dispose();
    }

    private static Func<SessionRequest, SessionResponse> BusyUnlessTakeover() => r => r.Takeover
        ? new SessionResponse { RequestId = r.RequestId, Ok = true, SessionId = "S" + Guid.NewGuid().ToString("N")[..6] }
        : new SessionResponse { RequestId = r.RequestId, Error = new Error { Code = "busy", Message = "kim 님이 제어 중입니다." } };

    [Fact]
    public async Task Busy_Admin_ConfirmsTakeover_AndConnects()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        h.Server.OnSession = BusyUnlessTakeover();
        await vm.StartAsync();

        h.Dialogs.Confirms.Should().ContainSingle().Which.Should().Contain("kim");
        vm.IsConnected.Should().BeTrue();
        h.Server.Snapshot().Where(e => e.Type == MsgType.SessionRequest)
            .Select(e => e.Unpack(SessionRequest.Parser).Takeover).Should().Equal(false, true);
        vm.Dispose();
    }

    [Fact]
    public async Task Busy_AdminDeclines_OrNonAdmin_ShowsHolder()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        h.Server.OnSession = BusyUnlessTakeover();
        h.Dialogs.ConfirmResult = false;
        await vm.StartAsync();
        vm.IsConnected.Should().BeFalse();
        vm.StatusText.Should().Contain("kim");
        h.Server.Count(MsgType.SessionRequest).Should().Be(1);
        vm.Dispose();

        using var h2 = new Harness("User");
        await h2.StartAsync();
        h2.Server.OnSession = BusyUnlessTakeover();
        var vm2 = new ViewerViewModel(h2.Session, Device(), SessionMode.Control, 0, h2.Dialogs, new SolidDecoder());
        await vm2.StartAsync();
        h2.Dialogs.Confirms.Should().BeEmpty();
        vm2.StatusText.Should().Contain("kim");
        vm2.Dispose();
    }

    [Fact]
    public async Task TakenOverOrIdle_ShowsReason()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "taken_over" });
        await Harness.WaitUntil(() => !vm.IsConnected && vm.StatusText.Contains("제어권"));
        ErrorText.SessionEndReason("agent_offline").Should().Contain("30초");
        vm.Dispose();
    }

    [Fact]
    public async Task DeviceLost_ReconnectsByItself_WhenItIsBack()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "agent_offline" });
        await Harness.WaitUntil(() => !vm.IsConnected && vm.StatusText.Contains("자동으로 다시 접속"));

        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 2);
        vm.IsControl.Should().BeTrue();
        vm.Dispose();
    }

    [Fact]
    public async Task DeviceBack_BeforeTheEndNotice_ReconnectsWithoutAnotherStatus()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = false });
        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "peer_disconnected" });
        await Harness.WaitUntil(() => vm.IsConnected && h.Agents.Count == 2);
        vm.Dispose();
    }

    [Fact]
    public async Task DeviceLost_ManualReconnect_StopsTheAutomaticOne()
    {
        var (h, vm, _) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "agent_offline" });
        await Harness.WaitUntil(() => !vm.IsConnected);
        await vm.ReconnectCommand.ExecuteAsync(null);
        vm.IsConnected.Should().BeTrue();

        await h.Server.PushAsync(MsgType.DeviceStatus, Online("operator"));
        await Task.Delay(100);
        h.Server.Count(MsgType.SessionRequest).Should().Be(2);
        vm.Dispose();
    }

    [Fact]
    public async Task DeviceLost_WaitTimesOut_AndSaysSo()
    {
        var (h, vm, clock) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await h.Server.PushAsync(MsgType.SessionEnd, new SessionEnd { SessionId = SessionIdOf(vm)!, Reason = "agent_offline" });
        await Harness.WaitUntil(() => !vm.IsConnected);
        clock[0] = clock[0].AddMinutes(11);
        vm.UpdateStats();
        vm.StatusText.Should().Contain("10분").And.NotContain("재부팅");
        vm.Dispose();
    }

    [Fact]
    public async Task Reboot_WaitTimesOutAfterTenMinutes()
    {
        var (h, vm, clock) = await MakeAsync();
        using var _ = h;
        await vm.StartAsync();
        await vm.RebootCommand.ExecuteAsync(null);
        clock[0] = clock[0].AddMinutes(11);
        vm.UpdateStats();
        vm.StatusText.Should().Contain("10분");
        vm.Dispose();
    }

    [Fact]
    public async Task Reboot_NotAllowedInViewMode_AndServerFailureShown()
    {
        var (h, vm, _) = await MakeAsync(SessionMode.View);
        using var _ = h;
        await vm.StartAsync();
        await vm.RebootCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle();

        var (h2, vm2, _) = await MakeAsync();
        using var __ = h2;
        await vm2.StartAsync();
        h2.Server.PowerOk = false;
        await vm2.RebootCommand.ExecuteAsync(null);
        h2.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("권한");
        vm.Dispose(); vm2.Dispose();
    }
}

public class FileTransferViewModelTests : IDisposable
{
    private readonly string _local = Path.Combine(Path.GetTempPath(), "rh-ftvm-" + Guid.NewGuid().ToString("N"));
    public FileTransferViewModelTests() => Directory.CreateDirectory(_local);
    public void Dispose() { try { Directory.Delete(_local, true); } catch (IOException) { } }

    private (FileTransferViewModel vm, FakeFileAgent agent, FakeDialogs dialogs, Harness h) Make()
    {
        var h = new Harness();
        var (c, a) = MemoryTransport.CreatePair();
        var session = new FileSession(new EnvelopeConnection(c, Channel.File, "F"));
        session.Start(h.Cts.Token);
        var agent = new FakeFileAgent(a);
        agent.Start(h.Cts.Token);
        var svc = new FileTransferService(_ => Task.FromResult(session), 2, _ => TimeSpan.Zero);
        var vm = new FileTransferViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs, svc, maxParallel: 1) { LocalPath = _local };
        return (vm, agent, h.Dialogs, h);
    }

    [Fact]
    public async Task OfflineDevice_TransferShowsWaiting_ListShowsError_ClosingCancels()
    {
        using var h = new Harness();
        h.Server.OnSession = r => new SessionResponse { RequestId = r.RequestId, Ok = false, Error = new Error { Code = "offline" } };
        await h.StartAsync();
        var vm = new FileTransferViewModel(h.Session, new DeviceRow(new DeviceDto { Id = "d1", Name = "PC-A" }), h.Dialogs) { RemoteDir = @"C:\x" };
        var file = Path.Combine(_local, "a.txt");
        File.WriteAllText(file, "x");

        await vm.RefreshRemoteAsync();
        vm.StatusText.Should().Be("장비가 오프라인입니다.");

        var upload = vm.UploadCommand.ExecuteAsync(new List<FileItem> { new() { Name = "a.txt", FullPath = file } });
        await Harness.WaitUntil(() => vm.Transfers.SingleOrDefault()?.Status == TransferItem.DeviceWaitText);
        vm.Transfers.Single().IsFailed.Should().BeFalse();

        vm.Dispose();
        await upload.WaitAsync(TimeSpan.FromSeconds(5));
        vm.Transfers.Single().Status.Should().Be("취소됨");
    }

    [Fact]
    public async Task Init_ListsLocalAndRemote_SortedDirsFirst()
    {
        var (vm, agent, _, h) = Make();
        using var _ = h;
        File.WriteAllText(Path.Combine(_local, "b.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_local, "sub"));
        agent.ListEntries.Add(new FileEntry { Name = "z.txt", FullPath = @"C:\z.txt", Size = 2048, ModifiedUnixMs = 1_700_000_000_000 });
        agent.ListEntries.Add(new FileEntry { Name = "dir", FullPath = @"C:\dir", IsDirectory = true });

        await vm.InitAsync();

        vm.LocalItems.Select(i => i.Name).Should().Equal("sub", "b.txt");
        vm.RemoteItems.Select(i => i.Name).Should().Equal("dir", "z.txt");
        vm.RemoteItems[1].SizeText.Should().Be("2 KB");
        vm.RemoteItems[1].Modified.Should().NotBeNull();
        vm.Title.Should().Contain("PC-A");
    }

    [Fact]
    public async Task Navigation_LocalAndRemote()
    {
        var (vm, agent, _, h) = Make();
        using var _ = h;
        Directory.CreateDirectory(Path.Combine(_local, "sub"));
        vm.RefreshLocalCommand.Execute(null);
        vm.OpenLocal(vm.LocalItems[0]);
        vm.LocalPath.Should().EndWith("sub");
        vm.LocalUpCommand.Execute(null);
        vm.LocalPath.Should().Be(_local);
        vm.OpenLocal(null);

        agent.ListEntries.Add(new FileEntry { Name = "dir", FullPath = @"C:\dir", IsDirectory = true });
        await vm.OpenRemoteAsync(vm.RemoteItems.FirstOrDefault());
        await vm.RefreshRemoteAsync();
        await vm.OpenRemoteAsync(vm.RemoteItems[0]);
        vm.RemoteDir.Should().Be(@"C:\dir");
        await vm.RemoteUpCommand.ExecuteAsync(null);
        vm.RemoteDir.Should().Be(@"C:\");
        await vm.RemoteUpCommand.ExecuteAsync(null);
        vm.RemoteDir.Should().BeEmpty();
        await vm.RemoteUpCommand.ExecuteAsync(null);

        vm.LocalPath = "";
        vm.RefreshLocalCommand.Execute(null);
        vm.LocalItems.Should().NotBeEmpty();             // drive list
        vm.LocalPath = Path.Combine(_local, "does-not-exist");
        vm.RefreshLocalCommand.Execute(null);
        vm.StatusText.Should().Contain("로컬 폴더");
    }

    [Theory]
    [InlineData(@"C:\", "")]
    [InlineData(@"D:\", "")]
    [InlineData("", "")]
    [InlineData(@"C:\Users", @"C:\")]
    [InlineData(@"C:\Users\", @"C:\")]
    [InlineData(@"\\127.0.0.1\share", "")]
    [InlineData(@"\\127.0.0.1\share\", "")]
    [InlineData(@"\\127.0.0.1\share\a", @"\\127.0.0.1\share")]
    public void LocalUp_GoesToTheParent_OrToTheDriveList(string from, string to)
    {
        var (vm, _, _, h) = Make();
        using var _ = h;
        vm.LocalPath = from;
        vm.LocalUpCommand.Execute(null);
        vm.LocalPath.Should().Be(to);
    }

    [Fact]
    public async Task RemoteFolderThatFails_LeavesThePathAtTheShownList()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        agent.ListEntries.Add(new FileEntry { Name = "denied", FullPath = @"C:\denied", IsDirectory = true });
        vm.RemoteDir = @"C:\inbox";
        await vm.RefreshRemoteAsync();

        await vm.OpenRemoteAsync(vm.RemoteItems[0]);
        vm.RemoteDir.Should().Be(@"C:\inbox");
        vm.RemoteItems.Should().ContainSingle("the list did not change");
        vm.StatusText.Should().Contain(@"C:\denied").And.Contain("권한");

        vm.RemoteDir = @"C:\denied";                             // typed
        await vm.RefreshRemoteAsync();
        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("a", "new") });
        dialogs.Prompts.Enqueue("n");
        await vm.RemoteMkdirCommand.ExecuteAsync(null);
        agent.Files.Keys.Should().Equal(@"C:\inbox\a");
        agent.Dirs.Should().Equal(@"C:\inbox\n");
    }

    [Theory]
    [InlineData("upload")] [InlineData("mkdir")] [InlineData("rename")] [InlineData("delete")]
    public async Task ReloadAfterAnAction_KeepsWhatIsTypedInThePathBox(string action)
    {
        foreach (var typed in new[] { @"C:\denied", @"C:\other" })
        {
            var (vm, agent, dialogs, h) = Make();
            using var _ = h;
            vm.RemoteDir = @"C:\inbox";
            await vm.RefreshRemoteAsync();
            agent.Listed.Clear();
            vm.RemoteDir = typed;                                  // Enter not pressed yet
            dialogs.Prompts.Enqueue("n");
            vm.SelectedRemote = new FileItem { Name = "a", FullPath = @"C:\inbox\a" };

            await (action switch
            {
                "upload" => vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("a", "new") }),
                "mkdir" => vm.RemoteMkdirCommand.ExecuteAsync(null),
                "rename" => vm.RemoteRenameCommand.ExecuteAsync(null),
                _ => vm.RemoteDeleteCommand.ExecuteAsync(null),
            });

            agent.Listed.Should().Equal(@"C:\inbox");
            vm.RemoteDir.Should().Be(typed);
            vm.StatusText.Should().BeEmpty();
            agent.Files.Keys.Concat(agent.Dirs).Should().NotContain(p => !p.StartsWith(@"C:\inbox\"), "it goes to the folder on screen");

            await vm.RefreshRemoteCommand.ExecuteAsync(null);      // the button and Enter open what is typed
            agent.Listed.Last().Should().Be(typed);
        }
    }

    [Fact]
    public async Task ReloadAfterATransfer_DoesNotUndoAFolderBeingOpened()
    {
        var (vm, agent, _, h) = Make();
        using var _h = h;
        vm.RemoteDir = @"C:\inbox";
        await vm.RefreshRemoteAsync();
        agent.Listed.Clear();
        var answer = new TaskCompletionSource();
        agent.HoldList = () => answer.Task;
        var opening = vm.OpenRemoteAsync(new FileItem { Name = "sub", FullPath = @"C:\inbox\sub", IsDirectory = true });
        var delete = vm.RemoteDeleteCommand.ExecuteAsync(new List<FileItem> { new() { Name = "a", FullPath = @"C:\inbox\a" } });
        answer.SetResult();
        await opening;
        await delete;
        agent.Listed.Should().Equal(@"C:\inbox\sub", @"C:\inbox\sub");
        vm.RemoteDir.Should().Be(@"C:\inbox\sub");
    }

    [Fact]
    public async Task RemoteDelete_SaysWhereAndForGood_AndDefaultsToNo()
    {
        var (vm, _, dialogs, h) = Make();
        using var _h = h;
        dialogs.ConfirmResult = false;
        var a = new FileItem { Name = "a.txt", FullPath = @"C:\A\a.txt" };
        await vm.RemoteDeleteCommand.ExecuteAsync(new List<FileItem> { a });
        await vm.RemoteDeleteCommand.ExecuteAsync(new List<FileItem> { a, new() { Name = "sub", FullPath = @"C:\A\sub", IsDirectory = true } });
        dialogs.Confirms.Should().HaveCount(2).And.OnlyContain(m => m.Contains(@"C:\A") && m.Contains("영구 삭제") && m.Contains("되돌릴 수 없"));
        dialogs.DefaultNo.Should().Equal(dialogs.Confirms);

        dialogs.DefaultNo.Clear();
        vm.LocalDeleteCommand.Execute(new List<FileItem> { Local("b", "x") });
        dialogs.Confirms.Last().Should().Contain("휴지통으로");
        dialogs.DefaultNo.Should().BeEmpty();
    }

    [Fact]
    public async Task Upload_And_Download_ShowProgressAndVerify()
    {
        var (vm, agent, _, h) = Make();
        using var _ = h;
        var data = new byte[3000];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(_local, "up.bin"), data);
        vm.RemoteDir = @"C:\inbox";
        vm.RefreshLocalCommand.Execute(null);

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { vm.LocalItems.First(i => i.Name == "up.bin") });
        agent.Files[@"C:\inbox\up.bin"].Should().Equal(data);
        vm.Transfers.Should().ContainSingle();
        vm.Transfers[0].Percent.Should().Be(100);
        vm.Transfers[0].Status.Should().Contain("완료");

        agent.Files[@"C:\inbox\down.bin"] = data;
        var remoteItem = new FileItem { Name = "down.bin", FullPath = @"C:\inbox\down.bin" };
        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { remoteItem });
        File.ReadAllBytes(Path.Combine(_local, "down.bin")).Should().Equal(data);

        vm.ClearFinishedCommand.Execute(null);
        vm.Transfers.Should().BeEmpty();
    }

    [Fact]
    public async Task Upload_Folder_AndFailedTransfer_AreReported()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        var folder = Path.Combine(_local, "proj");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "hello");
        vm.RemoteDir = @"C:\d";
        vm.RefreshLocalCommand.Execute(null);
        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { vm.LocalItems.First(i => i.Name == "proj") });
        agent.Files.Keys.Should().Contain(@"C:\d\proj\a.txt");

        vm.RemoteDir = "";
        await vm.RefreshRemoteAsync();
        await vm.UploadCommand.ExecuteAsync(null);
        dialogs.Errors.Should().ContainSingle().Which.Should().Contain("원격 폴더");

        agent.CorruptHash = true;
        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { new() { Name = "x", FullPath = @"C:\d\proj\a.txt" } });
        vm.Transfers.Last().IsFailed.Should().BeTrue();
        vm.Transfers.Last().Status.Should().Contain("무결성");

        vm.LocalPath = "";
        await vm.DownloadCommand.ExecuteAsync(null);
        dialogs.Errors.Should().HaveCount(2);
    }

    private FileItem Local(string name, string text)
    {
        var path = Path.Combine(_local, name);
        File.WriteAllText(path, text);
        return new FileItem { Name = name, FullPath = path };
    }

    private static byte[] Bytes(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Fact]
    public async Task Upload_ExistingFile_Asks_ThenOverwritesOrSkips()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        vm.RemoteDir = @"C:\d";
        foreach (var n in new[] { "a", "b" }) agent.Files[@"C:\d\" + n] = Bytes("old");
        dialogs.ConflictAnswers.Enqueue((ConflictChoice.Overwrite, false));
        dialogs.ConflictAnswers.Enqueue((ConflictChoice.Skip, false));

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("a", "new"), Local("b", "new"), Local("c", "new") });

        agent.Files[@"C:\d\a"].Should().Equal(Bytes("new"));
        agent.Files[@"C:\d\b"].Should().Equal(Bytes("old"));
        agent.Files[@"C:\d\c"].Should().Equal(Bytes("new"));
        dialogs.Conflicts.Should().Equal((@"C:\d\a", true), (@"C:\d\b", true));
        vm.Transfers.Select(t => t.Status).Should().Equal("완료", "완료 (이미 있는 파일 1개 건너뜀)", "완료");
        vm.IsTransferring.Should().BeFalse();
    }

    [Fact]
    public async Task Download_ExistingFiles_ForAll_AsksOnce_SingleFileOffersNoForAll()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        foreach (var n in new[] { "a", "b" })
        {
            Local(n, "mine");
            agent.Files[@"C:\d\" + n] = Bytes("remote");
        }
        FileItem Remote(string n) => new() { Name = n, FullPath = @"C:\d\" + n };

        dialogs.ConflictAnswers.Enqueue((ConflictChoice.Skip, true));
        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { Remote("a"), Remote("b") });
        dialogs.Conflicts.Should().ContainSingle();
        File.ReadAllText(Path.Combine(_local, "a")).Should().Be("mine");
        File.ReadAllText(Path.Combine(_local, "b")).Should().Be("mine");

        dialogs.ConflictAnswers.Enqueue((ConflictChoice.Overwrite, false));
        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { Remote("a") });
        dialogs.Conflicts.Last().Several.Should().BeFalse();
        File.ReadAllText(Path.Combine(_local, "a")).Should().Be("remote");
    }

    [Fact]
    public async Task Conflict_Cancel_StopsTheRestOfTheBatch()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        vm.RemoteDir = @"C:\d";
        agent.Files[@"C:\d\a"] = Bytes("old");
        dialogs.ConflictAnswers.Enqueue((ConflictChoice.Cancel, false));

        await vm.UploadCommand.ExecuteAsync(new List<FileItem> { Local("a", "new"), Local("b", "new") });

        vm.Transfers.Select(t => t.Status).Should().Equal("취소됨", "취소됨");
        agent.Files[@"C:\d\a"].Should().Equal(Bytes("old"));
        agent.Files.Keys.Should().NotContain(@"C:\d\b");
        vm.IsTransferring.Should().BeFalse();
    }

    [Fact]
    public void Buttons_NeedASelection()
    {
        var (vm, _, _, h) = Make();
        using var _ = h;
        int changes = 0;
        vm.UploadCommand.CanExecuteChanged += (_, _) => changes++;
        vm.UploadCommand.CanExecute(null).Should().BeFalse();
        vm.DownloadCommand.CanExecute(null).Should().BeFalse();
        vm.SelectedLocal = new FileItem { Name = "a" };
        vm.UploadCommand.CanExecute(null).Should().BeTrue();
        vm.DownloadCommand.CanExecute(null).Should().BeFalse();
        vm.SelectedRemote = new FileItem { Name = "b" };
        vm.DownloadCommand.CanExecute(null).Should().BeTrue();
        vm.SelectedLocal = null;
        vm.UploadCommand.CanExecute(null).Should().BeFalse();
        changes.Should().Be(2);
    }

    [Fact]
    public void TransferItem_ShowsChecks_Rate_AndKeepsTheResult()
    {
        var t = new TransferItem();
        var (run, _) = t.Start(CancellationToken.None);
        t.Apply(new TransferProgress("a", 0, 0, TransferStage.CheckingRemote), run);
        t.IsIndeterminate.Should().BeTrue();
        t.Percent.Should().Be(0);
        t.Status.Should().Contain("검사 중");
        t.Apply(new TransferProgress("a", 50, 200), run);
        t.IsIndeterminate.Should().BeFalse();
        t.Percent.Should().Be(25);
        t.Finish(TransferPhase.Done, "완료");
        t.Apply(new TransferProgress("a", 60, 200), run); // late update
        t.Status.Should().Be("완료");
        t.Percent.Should().Be(100);

        TransferItem.RateText(10 * 1024 * 1024, 100 * 1024 * 1024, TimeSpan.FromSeconds(10)).Should().Be("1 MB/s · 약 2분 남음");
        TransferItem.RateText(1024, 1024, TimeSpan.FromSeconds(2)).Should().EndWith("1분 미만 남음");
        TransferItem.RateText(1024, 1024 * 5400, TimeSpan.FromSeconds(1)).Should().EndWith("약 1시간 30분 남음");
        TransferItem.RateText(1024, 1024, TimeSpan.Zero).Should().BeEmpty();
    }

    [Theory]
    [InlineData(@"C:\evil\Startup\x.bat")]
    [InlineData(@"..\..\x.txt")]
    [InlineData("..")]
    [InlineData("CON")]
    [InlineData("a:b")]
    [InlineData("")]
    public async Task Download_HostileAgentFileName_IsRejectedWithKoreanError(string name)
    {
        var (vm, agent, _, h) = Make();
        using var _ = h;
        agent.Files[@"C:\d\f.bin"] = new byte[] { 1, 2, 3 };
        var outside = Path.Combine(Path.GetDirectoryName(_local)!, "x.txt");

        await vm.DownloadCommand.ExecuteAsync(new List<FileItem> { new() { Name = name, FullPath = @"C:\d\f.bin" } });

        vm.Transfers.Last().IsFailed.Should().BeTrue();
        vm.Transfers.Last().Status.Should().StartWith("실패").And.Contain("원격");
        File.Exists(outside).Should().BeFalse();
        Directory.GetFileSystemEntries(_local).Should().BeEmpty();
    }

    [Fact]
    public async Task RemoteOps_Mkdir_Rename_Delete()
    {
        var (vm, agent, dialogs, h) = Make();
        using var _ = h;
        await vm.RemoteMkdirCommand.ExecuteAsync(null);                  // at drive list
        dialogs.Errors.Should().ContainSingle();

        vm.RemoteDir = @"C:\w";
        dialogs.Prompts.Enqueue("new");
        await vm.RemoteMkdirCommand.ExecuteAsync(null);
        agent.Dirs.Should().Contain(@"C:\w\new");

        vm.SelectedRemote = new FileItem { Name = "old.txt", FullPath = @"C:\w\old.txt" };
        dialogs.Prompts.Enqueue("renamed.txt");
        await vm.RemoteRenameCommand.ExecuteAsync(null);
        dialogs.Errors.Should().ContainSingle();                         // fake agent only knows mkdir/bad; rename is ok but nothing listed

        dialogs.ConfirmResult = false;
        await vm.RemoteDeleteCommand.ExecuteAsync(null);
        dialogs.ConfirmResult = true;
        vm.SelectedRemote = new FileItem { Name = "bad", FullPath = @"C:\bad" };
        await vm.RemoteDeleteCommand.ExecuteAsync(null);
        dialogs.Errors.Should().HaveCount(2).And.Contain(e => e.Contains("권한"));
        vm.SelectedRemote = null;
        await vm.RemoteRenameCommand.ExecuteAsync(null);
        await vm.RemoteDeleteCommand.ExecuteAsync(null);
    }

    [Fact]
    public void FormatMb_NeverShowsKb()
    {
        TransferItem.FormatMb(0).Should().Be("0 MB");
        TransferItem.FormatMb(10).Should().Be("0.1 MB", "not 0: something was sent");
        TransferItem.FormatMb(300 * 1024).Should().Be("0.3 MB");
        TransferItem.FormatMb(1024 * 1024 - 1).Should().Be("1 MB");
        TransferItem.FormatMb(5L * 1024 * 1024 * 1024).Should().Be("5 GB");
        TransferItem.RateText(300 * 1024, 1, TimeSpan.FromSeconds(1)).Should().StartWith("0.3 MB/s");
    }

    [Fact]
    public void FormatSize_Units()
    {
        FileItem.FormatSize(10).Should().Be("10 B");
        FileItem.FormatSize(1536).Should().Be("1.5 KB");
        FileItem.FormatSize(5L * 1024 * 1024 * 1024).Should().Be("5 GB");
    }
}
