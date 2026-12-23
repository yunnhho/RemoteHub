using System.Net;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public class LoginViewModelTests
{
    private static (LoginViewModel vm, FakeHandler h, List<LoginResult> results, string settingsPath) Make()
    {
        var h = new FakeHandler();
        var path = Path.Combine(Path.GetTempPath(), "rh-login-" + Guid.NewGuid().ToString("N"), "console.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"serverUrl":"https://srv:8443"}""");
        var vm = new LoginViewModel(new SettingsStore(path), s => new ApiClient(h, s.BaseUri))
        {
            Login = "admin",
            Password = "pw",
        };
        var results = new List<LoginResult>();
        vm.LoggedIn += results.Add;
        return (vm, h, results, path);
    }

    [Fact]
    public async Task Login_Success_RaisesLoggedIn_AndClearsThePassword()
    {
        var (vm, h, results, _) = Make();
        h.Respond = _ => FakeHandler.Json("""{"token":"T","login":"admin","role":"Admin"}""");

        await vm.LoginCommand.ExecuteAsync(null);

        results.Should().ContainSingle();
        results[0].Api.Token.Should().Be("T");
        results[0].Role.Should().Be("Admin");
        h.Requests[0].RequestUri!.Host.Should().Be("srv", "the server comes from console.json");
        vm.Password.Should().BeEmpty();
        vm.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_ValidationErrors()
    {
        var (vm, h, results, path) = Make();
        vm.Password = "";
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("입력");

        vm.Password = "pw";
        File.WriteAllText(path, """{"serverUrl":"http://insecure"}""");
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("https");

        File.WriteAllText(path, "{broken");
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("console.json");
        vm.IsBusy.Should().BeFalse();
        h.Requests.Should().BeEmpty();
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_BadCredentials_And_ServerErrors_ShowKoreanMessages()
    {
        var (vm, h, _, _) = Make();
        h.Respond = _ => FakeHandler.Json("""{"error":"invalid"}""", HttpStatusCode.Unauthorized);
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("올바르지");

        h.Respond = _ => FakeHandler.Json("""{}""", HttpStatusCode.Locked);
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("잠겨");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Login_ResponseWithoutToken_ShowsError()
    {
        var (vm, h, results, _) = Make();
        h.Respond = _ => FakeHandler.Json("""{"login":"a","role":"User"}""");
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("토큰");
        results.Should().BeEmpty();
    }
}

public class MainViewModelTests
{
    private const string TreeJson = """[{"id":1,"name":"ACME"},{"id":2,"name":"Beta"}]""";
    private const string DevicesJson = """
        [{"id":"d1","name":"PC-A","customerId":1,"customerName":"ACME","online":true,"permission":"control",
          "monitors":[{"index":0,"width":1920,"height":1080,"primary":true},{"index":1,"width":1280,"height":1024}]},
         {"id":"d2","name":"PC-B","customerId":2,"customerName":"Beta","online":false,"permission":"view"},
         {"id":"d3","name":"PC-C","customerId":2,"customerName":"Beta","online":true,"permission":"view"}]
        """;

    private static async Task<(Harness h, MainViewModel vm)> MakeAsync(string role = "Admin")
    {
        var h = new Harness(role);
        h.Http.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/tree" => FakeHandler.Json(TreeJson),
            "/api/devices" => FakeHandler.Json(DevicesJson),
            "/api/devices/d9" => FakeHandler.Json("""{"id":"d9","name":"NEW","customerId":1,"online":true,"permission":"control"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        };
        await h.StartAsync();
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        await vm.LoadAsync();
        return (h, vm);
    }

    [Fact]
    public async Task Load_BuildsTreeAndDeviceList()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.Devices.Should().HaveCount(3);
        vm.FilteredDevices.Should().HaveCount(3);
        var root = vm.TreeRoots.Single();
        root.Children.Select(c => c.Name).Should().Equal("ACME", "Beta", "그룹 없음");
        root.Count.Should().Be(3);
        root.Children.Select(c => c.Count).Should().Equal(1, 2, 0);
        vm.IsAdmin.Should().BeTrue();
        vm.UserText.Should().Contain("Admin");
        vm.StatusText.Should().Contain("3");
    }

    [Fact]
    public async Task SearchOnlineAndTree_FilterTheList()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.SearchText = "pc-b";
        vm.FilteredDevices.Select(d => d.Id).Should().Equal("d2");
        vm.SearchText = "";
        vm.FilterOnline = true;
        vm.FilteredDevices.Select(d => d.Id).Should().BeEquivalentTo(new[] { "d1", "d3" });
        vm.FilterConnected = true;
        vm.FilteredDevices.Should().BeEmpty();
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d3", Online = true, ActiveSessions = { "kim(view)" } });
        vm.FilteredDevices.Select(d => d.Id).Should().Equal("d3");
        (vm.AllCount, vm.OnlineCount, vm.ConnectedCount).Should().Be((3, 2, 1));
        vm.FilterAll = true;
        vm.FilterConnected.Should().BeFalse();

        vm.SelectTreeNode(vm.TreeRoots[0].Children[1]);          // Beta
        vm.FilteredDevices.Select(d => d.Id).Should().BeEquivalentTo(new[] { "d2", "d3" });
        vm.SelectTreeNode(vm.TreeRoots[0].Children[0]);          // ACME
        vm.FilteredDevices.Select(d => d.Id).Should().Equal("d1");
        vm.SelectTreeNode(null);
        vm.FilteredDevices.Should().HaveCount(3);
    }

    [Fact]
    public async Task DeviceStatusPush_UpdatesRow_AndReappliesFilter()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.StatusFilter = StatusFilter.Online;
        vm.FilteredDevices.Should().HaveCount(2);

        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Online = false });
        vm.Devices.First(d => d.Id == "d1").Online.Should().BeFalse();
        vm.FilteredDevices.Select(d => d.Id).Should().Equal("d3");

        var hb = new Heartbeat { CpuPercent = 50, LoggedInUser = "kim" };
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d2", Online = true, LastHeartbeat = hb });
        vm.FilteredDevices.Select(d => d.Id).Should().BeEquivalentTo(new[] { "d2", "d3" });
        vm.Devices.First(d => d.Id == "d2").LoggedInUser.Should().Be("kim");
    }

    [Fact]
    public async Task DeviceStatus_Removed_DropsTheRow_AndNeverAsksForIt()
    {
        using var h = new Harness();
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        vm.Devices.Add(new DeviceRow(new DeviceDto { Id = "d1", Name = "PC" }));
        vm.ApplyFilter();
        vm.SelectedDevice = vm.Devices[0];

        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Removed = true });
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Removed = true });

        vm.Devices.Should().BeEmpty();
        vm.FilteredDevices.Should().BeEmpty();
        vm.SelectedDevice.Should().BeNull();
        vm.AllCount.Should().Be(0);
        await Task.Delay(50);
        h.Http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceStatus_ForUnknownDevice_LoadsIt()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d9", Online = true });
        await Harness.WaitUntil(() => vm.Devices.Any(d => d.Id == "d9"));
        vm.FilteredDevices.Should().Contain(d => d.Id == "d9");
    }

    [Fact]
    public async Task DeviceStatus_WithAnotherGroup_ReplacesTheRow_AndKeepsTheSelection()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        var respond = h.Http.Respond;
        h.Http.Respond = r => r.RequestUri!.AbsolutePath == "/api/devices/d1"
            ? FakeHandler.Json("""{"id":"d1","name":"PC-A","customerId":7,"customerName":"NEW","online":true,"permission":"view"}""")
            : respond!(r);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Online = true, CustomerId = 1 });
        h.Http.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath == "/api/devices/d1", "same group");

        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Online = true, CustomerId = 7 });
        await Harness.WaitUntil(() => vm.SelectedDevice?.CustomerId == 7);

        vm.Devices.Should().HaveCount(3);
        vm.SelectedDevice!.CanControl.Should().BeFalse("the right to control goes with the group");
        vm.TreeRoots[0].Children.Select(c => (c.Name, c.Count)).Should().Equal(("ACME", 0), ("Beta", 2), ("NEW", 1), ("그룹 없음", 0));
    }

    [Fact]
    public async Task DeviceStatus_WithAnotherName_LoadsThatDevice_AndKeepsTheSelection()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        var respond = h.Http.Respond;
        h.Http.Respond = r => r.RequestUri!.AbsolutePath == "/api/devices/d1"
            ? FakeHandler.Json("""{"id":"d1","name":"PC-A(구)","customerId":1,"customerName":"ACME","online":true,"permission":"control"}""")
            : respond!(r);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        var requests = h.Http.Requests.Count;
        foreach (var d in vm.Devices.ToList()) // the first messages of a connection
            vm.OnDeviceStatus(new DeviceStatus { DeviceId = d.Id, Online = d.Online, CustomerId = d.CustomerId, Name = d.Name });
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Online = true });
        h.Http.Requests.Should().HaveCount(requests, "nothing differs");

        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d1", Online = true, CustomerId = 1, Name = "PC-A(구)" });
        await Harness.WaitUntil(() => vm.SelectedDevice?.Name == "PC-A(구)");
        h.Http.Requests.Should().HaveCount(requests + 1);
        vm.FilteredDevices.Select(d => d.Name).Should().BeEquivalentTo("PC-A(구)", "PC-B", "PC-C");
    }

    /// <summary>Closes /ws/console and lets the Console connect again.</summary>
    private static async Task ReconnectAsync(Harness h, MainViewModel vm)
    {
        var up = 0;
        h.Session.Control.ConnectionChanged += x => { if (x) Interlocked.Increment(ref up); };
        h.Reconnect = MemoryTransport.CreatePair().A;
        await h.Server.Conn.CloseAsync(default);
        await Harness.WaitUntil(() => up == 1 && vm.ConnectionText == "서버 연결됨");
    }

    private static int ListReads(Harness h) => h.Http.Requests.ToList().Count(r => r.RequestUri!.AbsolutePath == "/api/devices");

    [Fact]
    public async Task Reconnect_DropsDevicesDeletedMeanwhile_AndKeepsTheRest()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var respond = h.Http.Respond!;
        h.Http.Respond = r => r.RequestUri!.AbsolutePath == "/api/devices" ? answer.Task.GetAwaiter().GetResult() : respond(r);
        var (selected, deleted) = (vm.Devices.First(d => d.Id == "d1"), vm.Devices.First(d => d.Id == "d2"));
        vm.SelectedDevice = selected;
        ListReads(h).Should().Be(1, "connecting the first time reads nothing extra");

        var reconnected = ReconnectAsync(h, vm); // done once the list was answered: this handler blocks
        await Harness.WaitUntil(() => ListReads(h) == 2);
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d9", Online = true }); // enrolled after the server made the list
        await Harness.WaitUntil(() => vm.Devices.Any(d => d.Id == "d9"));
        answer.SetResult(FakeHandler.Json("""[{"id":"d1","name":"PC-A","customerId":1},{"id":"d3","name":"PC-C","customerId":2}]"""));

        await Harness.WaitUntil(() => !vm.Devices.Contains(deleted));
        vm.Devices.Select(d => d.Id).Should().Equal("d1", "d3", "d9");
        vm.FilteredDevices.Should().NotContain(deleted);
        vm.SelectedDevice.Should().BeSameAs(selected);
        await reconnected;
    }

    [Fact]
    public async Task Reconnect_WhenTheListCannotBeRead_DropsNothing()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        h.Http.Respond = r => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await ReconnectAsync(h, vm);
        await Harness.WaitUntil(() => ListReads(h) == 2);
        await Task.Delay(100);
        vm.Devices.Should().HaveCount(3);
    }

    [Fact]
    public async Task ControlStatusPush_FromServer_ReachesViewModel()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d1", Online = false });
        await Harness.WaitUntil(() => !vm.Devices.First(d => d.Id == "d1").Online);
        vm.ConnectionText.Should().Contain("연결");
    }

    [Fact]
    public async Task SelectingOnlineDevice_LoadsThumbnails_AndShowsMonitorTiles()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        vm.Tiles.Should().HaveCount(2);
        vm.Tiles[0].CanControl.Should().BeTrue();
        await Harness.WaitUntil(() => vm.Tiles[0].Jpeg != null);
        vm.Tiles[0].Jpeg.Should().Equal(1, 2, 3);
        vm.Tiles[0].Resolution.Should().Be("1920x1080");
        vm.Tiles[0].Title.Should().Contain("(주)");
    }

    [Fact]
    public async Task Thumbnails_Offline_ErrorAndNoSelection()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");
        vm.Tiles.Should().ContainSingle();           // placeholder tile for devices without monitor info
        await vm.RefreshThumbnailsCommand.ExecuteAsync(null);
        vm.StatusText.Should().Contain("오프라인");

        h.Server.ThumbnailError = true;
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d3");
        await Harness.WaitUntil(() => vm.StatusText.Contains("응답하지"));

        vm.SelectedDevice = null;
        vm.Tiles.Should().BeEmpty();
        await vm.RefreshThumbnailsCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Open_UsesControlWhenPermitted_ElseView_AndRefusesOffline()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OpenCommand.Execute(null);                                            // nothing selected
        h.Windows.Viewers.Should().BeEmpty();

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");                 // control permission
        vm.OpenCommand.Execute(vm.Tiles[1]);                                     // the clicked monitor
        vm.OpenDeviceCommand.Execute(vm.Devices.First(d => d.Id == "d3"));      // a row's button: that row, not the selection
        h.Windows.Viewers.Should().Equal(("d1", SessionMode.Control, 1), ("d3", SessionMode.View, 0));

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");                 // offline
        vm.OpenCommand.Execute(vm.Tiles[0]);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("오프라인");
    }

    [Fact]
    public async Task OpenFiles_RequiresOnlineAndControl()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OpenFilesCommand.Execute(null);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");
        vm.OpenFilesCommand.Execute(null);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d3");
        vm.OpenFilesCommand.Execute(null);
        h.Windows.Files.Should().BeEmpty();
        h.Dialogs.Errors.Should().HaveCount(2);

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        vm.OpenFilesCommand.Execute(null);
        h.Windows.Files.Should().Equal("d1");
    }

    [Fact]
    public async Task OpenTerminal_IsAdminOnly_AndNeedsOnline()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");
        vm.OpenTerminalCommand.Execute(null);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        vm.OpenTerminalCommand.Execute(null);
        h.Windows.Terminals.Should().Equal("d1");

        var (u, uvm) = await MakeAsync("User");
        using var __ = u;
        uvm.SelectedDevice = uvm.Devices.First(d => d.Id == "d1");
        uvm.OpenTerminalCommand.Execute(null);
        u.Windows.Terminals.Should().BeEmpty();
        u.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("관리자");
    }

    [Fact]
    public async Task Reboot_AsksConfirmation_ThenSendsPowerCommand()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        await Harness.WaitUntil(() => vm.Tiles[0].Jpeg != null);   // let the auto thumbnail refresh finish first

        h.Dialogs.ConfirmResult = false;
        await vm.RebootCommand.ExecuteAsync(null);
        h.Server.Count(MsgType.PowerCommand).Should().Be(0);

        h.Dialogs.ConfirmResult = true;
        await vm.RebootCommand.ExecuteAsync(null);
        h.Server.Snapshot().Single(e => e.Type == MsgType.PowerCommand).Unpack(PowerCommand.Parser).Action.Should().Be(PowerAction.Reboot);
        vm.StatusText.Should().Contain("재부팅");

        await vm.LogoffCommand.ExecuteAsync(null);
        h.Server.Snapshot().Last(e => e.Type == MsgType.PowerCommand).Unpack(PowerCommand.Parser).Action.Should().Be(PowerAction.Logoff);
    }

    [Fact]
    public async Task Power_ShowsErrors_ForViewOnlyOfflineAndServerRefusal()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        await vm.RebootCommand.ExecuteAsync(null);                                // no selection: silently ignored
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");
        await vm.RebootCommand.ExecuteAsync(null);
        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d3");
        await vm.LogoffCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(2);

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        h.Server.PowerOk = false;
        await vm.RebootCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(3);
        h.Dialogs.Errors.Last().Should().Contain("권한");
    }

    [Fact]
    public async Task MonitoringMenu_OpensTheWall_WithTheLiveDeviceList()
    {
        var (h, vm) = await MakeAsync("User");
        using var _ = h;
        vm.OpenMonitoringCommand.Execute(null);
        h.Windows.Monitoring.Should().ContainSingle().Which.Should().BeSameAs(vm.Devices);
    }

    [Fact]
    public async Task ChangePassword_SendsCurrentAndNew()
    {
        using var h = new Harness("User");
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        foreach (var p in new[] { "old-password", "new-password", "new-password" }) h.Dialogs.Prompts.Enqueue(p);
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        h.Http.Requests.Select(r => r.RequestUri!.AbsolutePath).Should().Equal("/api/auth/verify-password", "/api/auth/change-password");
        h.Http.Bodies.Last().Should().Contain("\"currentPassword\":\"old-password\"").And.Contain("\"newPassword\":\"new-password\"");
        h.Dialogs.Infos.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePassword_AWrongEntry_IsAskedAgain_InTheSameDialog()
    {
        using var h = new Harness("User");
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        h.Http.Respond = _ => h.Http.Bodies.Last().Contains("wrong")
            ? FakeHandler.Json("""{"error":"invalid_credentials","message":"현재 비밀번호가 올바르지 않습니다."}""", HttpStatusCode.BadRequest)
            : new HttpResponseMessage(HttpStatusCode.NoContent);
        foreach (var p in new[] { "", "wrong", "old-password", "short", "new-password", "typo", "new-password" }) h.Dialogs.Prompts.Enqueue(p);
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(4);
        h.Dialogs.Errors[1].Should().Contain("현재 비밀번호가 올바르지");
        h.Http.Bodies.Last().Should().Contain("\"currentPassword\":\"old-password\"").And.Contain("\"newPassword\":\"new-password\"");
        h.Dialogs.Infos.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePassword_CancelOrExpiredLogin_ChangesNothing()
    {
        using var h = new Harness("User");
        var vm = new MainViewModel(h.Session, h.Dialogs, h.Windows);
        await vm.ChangePasswordCommand.ExecuteAsync(null); // cancelled
        h.Http.Requests.Should().BeEmpty();

        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        foreach (var p in new[] { "old-password", "new-password", "new-password" }) h.Dialogs.Prompts.Enqueue(p);
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        h.Http.Requests.Should().ContainSingle();
        h.Dialogs.Prompts.Should().HaveCount(2, "the new password is not asked");
        h.Dialogs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task AdminMenu_OnlyForAdmins_AndLogoutRaisesEvent()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OpenAdminCommand.Execute(null);
        h.Windows.AdminOpened.Should().Be(1);
        bool logout = false;
        vm.LogoutRequested += () => logout = true;
        await vm.LogoutCommand.ExecuteAsync(null);
        logout.Should().BeTrue();
        h.Http.Requests.Last().RequestUri!.AbsolutePath.Should().Be("/api/auth/logout");

        var (h2, user) = await MakeAsync("User");
        using var __ = h2;
        user.IsAdmin.Should().BeFalse();
        user.OpenAdminCommand.Execute(null);
        h2.Windows.AdminOpened.Should().Be(0);
    }

    [Fact]
    public async Task Load_ApiFailure_ShowsMessage_And401IsSilent()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.StatusText.Should().Contain("서버 오류");

        bool expired = false;
        h.Session.Expired += () => expired = true;
        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        vm.StatusText = "";
        await vm.RefreshCommand.ExecuteAsync(null);
        expired.Should().BeTrue();
        vm.StatusText.Should().BeEmpty();
    }
}

public class AppSessionTests
{
    [Fact]
    public void NotifyExpired_RaisesOnlyOnce_AndIsAdminChecksRole()
    {
        var api = new ApiClient(new FakeHandler(), new Uri("https://srv/"));
        using var s = new AppSession(new ConsoleSettings(), api, "u", "admin");
        s.IsAdmin.Should().BeTrue();
        int n = 0;
        s.Expired += () => n++;
        s.NotifyExpired();
        s.NotifyExpired();
        n.Should().Be(1);
    }

    [Fact]
    public async Task OpenRelay_401Handshake_MarksSessionExpired()
    {
        var api = new ApiClient(new FakeHandler(), new Uri("https://srv/"));
        using var s = new AppSession(new ConsoleSettings(), api, "u", "User");
        s.RelayOpener = (_, _, _) => throw new RemoteHub.Protocol.Transport.WsHandshakeException(401, "no");
        bool expired = false;
        s.Expired += () => expired = true;
        await Assert.ThrowsAsync<RemoteHub.Protocol.Transport.WsHandshakeException>(() => s.OpenRelayAsync("x", Channel.Stream, CancellationToken.None));
        expired.Should().BeTrue();
    }
}
