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
        var vm = new LoginViewModel(new SettingsStore(path), s => new ApiClient(h, s.BaseUri))
        {
            ServerUrl = "https://srv:8443",
            Login = "admin",
            Password = "pw",
        };
        var results = new List<LoginResult>();
        vm.LoggedIn += results.Add;
        return (vm, h, results, path);
    }

    [Fact]
    public async Task Login_Success_RaisesLoggedIn_AndPersistsOnlyServerSettings()
    {
        var (vm, h, results, path) = Make();
        h.Respond = _ => FakeHandler.Json("""{"token":"T","login":"admin","role":"Admin","mustChangePassword":false}""");
        vm.CertPin = new string('a', 64);

        await vm.LoginCommand.ExecuteAsync(null);

        results.Should().ContainSingle();
        results[0].Api.Token.Should().Be("T");
        results[0].Role.Should().Be("Admin");
        var saved = File.ReadAllText(path);
        saved.Should().Contain("srv:8443").And.NotContain("pw").And.NotContain("\"T\"");
        vm.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_ValidationErrors()
    {
        var (vm, _, results, _) = Make();
        vm.Password = "";
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("입력");

        vm.Password = "pw";
        vm.ServerUrl = "http://insecure";
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("https");
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task Login_TotpRequired_And_BadCredentials_ShowKoreanMessages()
    {
        var (vm, h, _, _) = Make();
        h.Respond = _ => FakeHandler.Json("""{"error":"totp_required"}""", HttpStatusCode.Unauthorized);
        await vm.LoginCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("TOTP");
        vm.Step.Should().Be(LoginStep.Credentials);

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

    [Fact]
    public async Task TotpSetup_ShowsSecret_ThenConfirms()
    {
        var (vm, h, results, _) = Make();
        h.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("login")
            ? FakeHandler.Json("""{"totpSetupRequired":true,"totpSetupUri":"otpauth://totp/x?secret=ABC234&issuer=R","pendingToken":"P","login":"admin","role":"Admin"}""")
            : FakeHandler.Json("""{"token":"T2","login":"admin","role":"Admin"}""");

        await vm.LoginCommand.ExecuteAsync(null);
        vm.Step.Should().Be(LoginStep.TotpSetup);
        vm.IsTotpSetupStep.Should().BeTrue();
        vm.TotpSecret.Should().Be("ABC234");
        vm.TotpSetupUri.Should().Contain("otpauth://");

        await vm.ConfirmTotpCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("6자리");

        vm.TotpCode = "123456";
        await vm.ConfirmTotpCommand.ExecuteAsync(null);
        results.Should().ContainSingle().Which.Api.Token.Should().Be("T2");
    }

    [Fact]
    public async Task TotpSetup_BackReturnsToCredentials()
    {
        var (vm, h, _, _) = Make();
        h.Respond = _ => FakeHandler.Json("""{"totpSetupRequired":true,"totpSetupUri":"otpauth://x?secret=S","pendingToken":"P","login":"a","role":"User"}""");
        await vm.LoginCommand.ExecuteAsync(null);
        vm.BackCommand.Execute(null);
        vm.Step.Should().Be(LoginStep.Credentials);
        vm.IsCredentialsStep.Should().BeTrue();
    }

    [Fact]
    public async Task MustChangePassword_ForcesChangeBeforeCompleting()
    {
        var (vm, h, results, _) = Make();
        h.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("change-password")
            ? new HttpResponseMessage(HttpStatusCode.OK)
            : FakeHandler.Json("""{"token":"T","login":"admin","role":"Admin","mustChangePassword":true}""");

        await vm.LoginCommand.ExecuteAsync(null);
        vm.Step.Should().Be(LoginStep.ChangePassword);
        results.Should().BeEmpty();

        await vm.ChangePasswordCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("새 비밀번호");

        vm.NewPassword = "n1"; vm.ConfirmPassword = "n2";
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("일치");

        vm.ConfirmPassword = "n1"; vm.NewPassword = "n1"; vm.Password = "n1";
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Contain("달라야");

        vm.Password = "pw";
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        results.Should().ContainSingle();
        h.Bodies.Last().Should().Contain("\"currentPassword\":\"pw\"").And.Contain("\"newPassword\":\"n1\"");
        vm.Password.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangePassword_ServerRejects_ShowsServerMessage()
    {
        var (vm, h, results, _) = Make();
        h.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("change-password")
            ? FakeHandler.Json("""{"message":"너무 짧습니다"}""", HttpStatusCode.BadRequest)
            : FakeHandler.Json("""{"token":"T","login":"a","role":"User","mustChangePassword":true}""");
        await vm.LoginCommand.ExecuteAsync(null);
        vm.NewPassword = "x"; vm.ConfirmPassword = "x";
        await vm.ChangePasswordCommand.ExecuteAsync(null);
        vm.ErrorMessage.Should().Be("너무 짧습니다");
        results.Should().BeEmpty();
    }
}

public class MainViewModelTests
{
    private const string TreeJson = """[{"id":1,"name":"ACME","sites":[{"id":10,"name":"본사","lines":["L1","L2"]}]},{"id":2,"name":"Beta","sites":[{"id":20,"name":"공장","lines":[]}]}]""";
    private const string DevicesJson = """
        [{"id":"d1","name":"PC-A","siteId":10,"siteName":"본사","customerId":1,"customerName":"ACME","line":"L1","online":true,"permission":"control",
          "monitors":[{"index":0,"width":1920,"height":1080,"primary":true},{"index":1,"width":1280,"height":1024}]},
         {"id":"d2","name":"PC-B","siteId":20,"siteName":"공장","customerId":2,"customerName":"Beta","online":false,"permission":"view"},
         {"id":"d3","name":"PC-C","siteId":20,"siteName":"공장","customerId":2,"customerName":"Beta","online":true,"permission":"view"}]
        """;

    private static async Task<(Harness h, MainViewModel vm)> MakeAsync(string role = "Admin")
    {
        var h = new Harness(role);
        h.Http.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            "/api/tree" => FakeHandler.Json(TreeJson),
            "/api/devices" => FakeHandler.Json(DevicesJson),
            "/api/devices/d9" => FakeHandler.Json("""{"id":"d9","name":"NEW","siteId":10,"customerId":1,"online":true,"permission":"control"}"""),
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
        root.Children.Select(c => c.Name).Should().Equal("ACME", "Beta");
        root.Children[0].Children[0].Children.Select(c => c.Name).Should().Equal("L1", "L2");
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
        vm.OnlineOnly = true;
        vm.FilteredDevices.Select(d => d.Id).Should().BeEquivalentTo(new[] { "d1", "d3" });
        vm.OnlineOnly = false;

        vm.SelectTreeNode(vm.TreeRoots[0].Children[1]);          // Beta
        vm.FilteredDevices.Select(d => d.Id).Should().BeEquivalentTo(new[] { "d2", "d3" });
        vm.SelectTreeNode(vm.TreeRoots[0].Children[0].Children[0].Children[0]); // ACME/본사/L1
        vm.FilteredDevices.Select(d => d.Id).Should().Equal("d1");
        vm.SelectTreeNode(null);
        vm.FilteredDevices.Should().HaveCount(3);
    }

    [Fact]
    public async Task DeviceStatusPush_UpdatesRow_AndReappliesFilter()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OnlineOnly = true;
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
    public async Task DeviceStatus_ForUnknownDevice_LoadsIt()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OnDeviceStatus(new DeviceStatus { DeviceId = "d9", Online = true });
        await Harness.WaitUntil(() => vm.Devices.Any(d => d.Id == "d9"));
        vm.FilteredDevices.Should().Contain(d => d.Id == "d9");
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
    public async Task OpenControlAndView_RespectPermissionAndOnline()
    {
        var (h, vm) = await MakeAsync();
        using var _ = h;
        vm.OpenControlCommand.Execute(null);                                     // nothing selected
        h.Windows.Viewers.Should().BeEmpty();

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d1");
        var tile = vm.Tiles[1];
        vm.OpenControlCommand.Execute(tile);
        vm.OpenViewCommand.Execute(null);
        h.Windows.Viewers.Should().Equal(("d1", SessionMode.Control, 1), ("d1", SessionMode.View, 0));

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d3");                 // online, view only
        vm.OpenControlCommand.Execute(vm.Tiles[0]);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("보기 전용");

        vm.SelectedDevice = vm.Devices.First(d => d.Id == "d2");                 // offline
        vm.OpenViewCommand.Execute(vm.Tiles[0]);
        h.Dialogs.Errors.Should().HaveCount(2);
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
