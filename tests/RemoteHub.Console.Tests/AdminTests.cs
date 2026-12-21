using System.Net;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public class AdminViewModelTests
{
    private static (AdminViewModel vm, Harness h) Make()
    {
        var h = new Harness();
        h.Http.Respond = r => r.Method == HttpMethod.Get
            ? r.RequestUri!.AbsolutePath switch
            {
                "/api/admin/customers" => FakeHandler.Json("""[{"id":1,"name":"ACME"}]"""),
                "/api/devices" => FakeHandler.Json("""[{"id":"d1","name":"PC","customerId":1,"permission":"control"}]"""),
                "/api/admin/users" => FakeHandler.Json("""[{"id":5,"login":"kim","role":"User"}]"""),
                "/api/admin/users/5/permissions" => FakeHandler.Json("""[{"scope":"customer","scopeId":1,"level":"view"}]"""),
                "/api/admin/enroll-codes" => FakeHandler.Json("""[{"id":3,"customerId":1,"customerName":"ACME","deviceName":"PC"}]"""),
                "/api/admin/audit" => FakeHandler.Json("""[{"id":1,"at":"2026-01-01T00:00:00Z","actor":"admin","deviceId":null,"action":"session.start","detail":"x"}]"""),
                "/api/admin/releases" => FakeHandler.Json("""[{"id":2,"version":"1.0.0","rolloutPercent":50}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK),
            }
            : r.RequestUri!.AbsolutePath == "/api/admin/enroll-codes"
                ? FakeHandler.Json("""{"code":"ABCD-1234","expiresAt":"2026-01-02T00:00:00Z"}""")
                : FakeHandler.Json("""{"id":9,"version":"2.0","rolloutPercent":10}""");
        return (new AdminViewModel(h.Session, h.Dialogs), h);
    }

    private static string Last(Harness h) => h.Http.Requests.Last().Method + " " + h.Http.Requests.Last().RequestUri!.PathAndQuery;

    [Fact]
    public async Task LoadAll_PopulatesEveryTab()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.Customers.Should().ContainSingle();
        vm.Codes.Single().DeviceName.Should().Be("PC");
        vm.Devices.Should().ContainSingle();
        vm.Users.Should().ContainSingle();
        vm.Codes.Should().ContainSingle();
        vm.Releases.Single().RolloutPercent.Should().Be(50);
        vm.Audit.Single().Action.Should().Be("session.start");
        vm.Audit.Single().Detail.Should().Be("x");
        vm.Audit.Single().At.Should().NotBeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task DeviceStatus_ReloadsDevicesAndCodes_OnlyWhenTheListIsOutOfDate()
    {
        var (vm, h) = Make(); using var _ = h;
        await h.StartAsync();
        await vm.LoadAllAsync();
        vm.SelectedDevice = vm.Devices.Single();
        int Gets(string path) => h.Http.Requests.Count(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == path);
        var respond = h.Http.Respond;
        h.Http.Respond = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/api/devices"
            ? FakeHandler.Json("""[{"id":"d1","name":"PC","customerId":1},{"id":"d2","name":"NEW","customerId":1,"online":true}]""")
            : respond!(r);

        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d1", Online = false });
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "gone", Removed = true });
        Gets("/api/devices").Should().Be(1, "nothing the list does not show already");

        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d2", Online = true });
        await Harness.WaitUntil(() => vm.Devices.Count == 2 && Gets("/api/admin/enroll-codes") == 2);
        vm.SelectedDevice!.Id.Should().Be("d1", "a reload keeps the selected row");

        h.Http.Respond = respond;
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d2", Removed = true });
        vm.Devices.Should().ContainSingle();

        vm.Dispose();
        await h.Server.PushAsync(MsgType.DeviceStatus, new DeviceStatus { DeviceId = "d3", Online = true });
        await Task.Delay(100);
        Gets("/api/devices").Should().Be(3, "a closed window does not reload");
    }

    [Fact]
    public async Task DeviceStatus_ReloadFails_NoDialog()
    {
        var (vm, h) = Make(); using var _ = h;
        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d2", Online = true });
        h.Dialogs.Errors.Should().BeEmpty("nobody asked for this reload");
        vm.StatusText.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Customers_AddRenameDelete()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.AddCustomerCommand.ExecuteAsync(null);
        vm.StatusText.Should().Contain("이름");                       // validation message
        h.Dialogs.Errors.Should().HaveCount(1);

        vm.NewCustomerName = " New ";
        await vm.AddCustomerCommand.ExecuteAsync(null);
        h.Http.Requests.Any(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/admin/customers").Should().BeTrue();
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post)].Should().Contain("\"name\":\"New\"");

        await vm.LoadAllAsync();
        vm.SelectedCustomer = vm.Customers[0];
        h.Dialogs.Prompts.Enqueue("Renamed");
        await vm.RenameCustomerCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath == "/api/admin/customers/1");

        h.Dialogs.ConfirmResult = true;
        await vm.DeleteCustomerCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath == "/api/admin/customers/1");
    }

    [Fact]
    public async Task Devices_RenameLineMoveRevokeDelete()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        await vm.RenameDeviceCommand.ExecuteAsync(null);            // nothing selected
        h.Dialogs.Errors.Should().ContainSingle();

        vm.SelectedDevice = vm.Devices[0];
        h.Dialogs.Prompts.Enqueue("PC2");
        await vm.RenameDeviceCommand.ExecuteAsync(null);
        h.Dialogs.Prompts.Enqueue("L3");
        await vm.SetDeviceLineCommand.ExecuteAsync(null);
        vm.DeviceTargetCustomer = vm.Customers[0];
        await vm.MoveDeviceCommand.ExecuteAsync(null);
        var puts = h.Http.Requests.Select((r, i) => (r, i)).Where(x => x.r.Method == HttpMethod.Put).Select(x => h.Http.Bodies[x.i]).ToList();
        puts.Should().HaveCount(3);
        puts[0].Should().Contain("PC2").And.Contain("\"customerId\":1");
        puts[1].Should().Contain("L3");

        await vm.RevokeDeviceCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.RequestUri!.AbsolutePath == "/api/admin/devices/d1/revoke");
        await vm.ResetHardwareCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/admin/devices/d1/reset-hardware");
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath == "/api/admin/devices/d1");
        vm.RefreshDevicesCommand.Execute(null);
    }

    [Fact]
    public async Task Users_CreateAndManage()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.CreateUserCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle();

        vm.NewUserLogin = "lee"; vm.NewUserPassword = "Init1"; vm.NewUserRole = "Admin";
        await vm.CreateUserCommand.ExecuteAsync(null);
        h.Http.Bodies[h.Http.Requests.FindIndex(r => r.Method == HttpMethod.Post)].Should().Contain("\"login\":\"lee\"").And.Contain("\"role\":\"Admin\"");

        await vm.LoadAllAsync();
        vm.SelectedUser = vm.Users[0];
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        var putBodies = h.Http.Requests.Select((r, i) => (r, i)).Where(x => x.r.Method == HttpMethod.Put && x.r.RequestUri!.AbsolutePath == "/api/admin/users/5").Select(x => h.Http.Bodies[x.i]).ToList();
        putBodies[0].Should().Contain("\"role\":\"Admin\"");
        putBodies[1].Should().Contain("\"disabled\":true");

        h.Dialogs.Prompts.Enqueue("Temp1!");
        await vm.ResetPasswordCommand.ExecuteAsync(null);
        await vm.UnlockUserCommand.ExecuteAsync(null);
        var paths = h.Http.Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();
        paths.Should().Contain("/api/admin/users/5/reset-password").And.Contain("/api/admin/users/5/unlock");
        vm.RefreshUsersCommand.Execute(null);

        vm.SelectedUser = null;
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Count.Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task Permissions_OfAnAdminAccount_CannotBeEdited()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.SelectedUser = new UserDto { Id = 5, Login = "boss", Role = "Admin" };
        await Harness.WaitUntil(() => vm.Permissions.Count == 1);
        vm.CanEditPermissions.Should().BeFalse();
        vm.PermissionHeader.Should().Contain("boss").And.Contain("Admin 계정은");

        vm.PermLevel = "control";
        vm.AddPermissionCommand.Execute(null);
        vm.SelectedPermission = vm.Permissions[0];
        vm.RemovePermissionCommand.Execute(null);
        vm.Permissions.Should().ContainSingle().Which.Level.Should().Be("view", "neither added nor removed");
        vm.StatusText.Should().Contain("Admin 계정은");
    }

    [Fact]
    public async Task Permissions_LoadEditSave()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.CanEditPermissions.Should().BeFalse();
        vm.PermissionHeader.Should().Contain("먼저 선택");
        vm.AddPermissionCommand.Execute(null);                       // no account picked: nothing added
        vm.StatusText.Should().Contain("계정");
        vm.Permissions.Should().BeEmpty();

        vm.SelectedUser = vm.Users[0];
        vm.CanEditPermissions.Should().BeTrue();
        vm.PermissionHeader.Should().Contain("kim");
        await Harness.WaitUntil(() => vm.Permissions.Count == 1);
        vm.DescribeTarget(vm.Permissions[0]).Should().Be("ACME");
        new[] { "customer", "control", "view" }.Select(AdminViewModel.Label).Should().Equal("클라이언트", "제어", "보기");

        vm.PermTarget.Should().NotBeNull();
        vm.PermLevel = "control";
        vm.AddPermissionCommand.Execute(null);                       // same customer: replaces the view grant
        vm.Permissions.Should().ContainSingle().Which.Level.Should().Be("control");
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        var i = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Bodies[i].Should().Contain("\"scope\":\"customer\"").And.Contain("\"scopeId\":1").And.Contain("control");

        vm.PermTarget = null;
        vm.AddPermissionCommand.Execute(null);
        vm.StatusText.Should().Contain("클라이언트");
    }

    [Fact]
    public async Task EnrollCodes_ShowPlaintextOnce_CopyAndDelete()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        await vm.CreateCodeCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle();

        vm.CodeCustomer = vm.Customers[0];
        await vm.CreateCodeCommand.ExecuteAsync(null);              // no device name
        h.Dialogs.Errors.Should().HaveCount(2);

        vm.CodeDeviceName = " PRESS-01 ";
        vm.CodeExpiresHours = 0;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(3);

        vm.CodeExpiresHours = 12;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        vm.IssuedCode.Should().Be("ABCD-1234");
        vm.HasIssuedCode.Should().BeTrue();
        vm.IssuedCodeNote.Should().Contain("한 번만");
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post)].Should().Contain("\"expiresHours\":12").And.Contain("\"customerId\":1").And.Contain("\"deviceName\":\"PRESS-01\"");
        vm.CodeDeviceName.Should().BeEmpty("cleared for the next code");

        vm.CopyCodeCommand.Execute(null);
        h.Dialogs.Copied.Should().Equal("ABCD-1234");

        vm.SelectedCode = vm.Codes[0];
        await vm.DeleteCodeCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath == "/api/admin/enroll-codes/3");
    }

    [Fact]
    public async Task Audit_FiltersAndPaging()
    {
        var q = AdminViewModel.BuildAuditQuery(new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), "d 1", "admin", "", 100, 100);
        q.Should().StartWith("api/admin/audit?from=").And.Contain("deviceName=d%201").And.Contain("actor=admin").And.Contain("skip=100&take=100")
            .And.NotContain("action=");
        AdminViewModel.BuildAuditQuery(null, null, "", "", "", 0, 50).Should().Be("api/admin/audit?skip=0&take=50");

        var (vm, h) = Make(); using var _ = h;
        vm.AuditActor = "admin";
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.AuditHasMore.Should().BeFalse();
        await vm.NextAuditPageCommand.ExecuteAsync(null);
        Last(h).Should().Contain("skip=100");
        await vm.PrevAuditPageCommand.ExecuteAsync(null);
        Last(h).Should().Contain("skip=0");
        await vm.PrevAuditPageCommand.ExecuteAsync(null);
        vm.AuditPage.Should().Be(0);
    }

    [Fact]
    public void Audit_ShowsDeviceName_OrIdWhenTheDeviceIsGone()
    {
        new AuditEntryDto { DeviceId = "g1", DeviceName = "PC-A" }.DeviceText.Should().Be("PC-A");
        new AuditEntryDto { DeviceId = "g1" }.DeviceText.Should().Be("g1");
    }

    [Fact]
    public async Task Releases_UploadMultipart_WithASignatureFile()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.UploadReleaseCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(1);

        var msi = Path.Combine(Path.GetTempPath(), "rh-" + Guid.NewGuid().ToString("N") + ".msi");
        File.WriteAllBytes(msi, new byte[] { 1, 2, 3 });
        h.Dialogs.Files = new[] { msi };
        vm.ReleaseRollout.Should().Be(10, "a new release starts with a few PCs");
        vm.PickPackageCommand.Execute(null);
        vm.ReleasePackagePath.Should().Be(msi);

        vm.ReleaseVersion = "2.0";
        await vm.UploadReleaseCommand.ExecuteAsync(null);                  // no signature
        h.Dialogs.Errors.Should().HaveCount(2);
        var txt = Path.ChangeExtension(msi, ".txt");
        h.Dialogs.Files = new[] { txt };
        await vm.PickSignatureCommand.ExecuteAsync(null);                  // no such file
        File.WriteAllText(txt, "VERSION   : 2.1\r\nSHA256    : ab");
        await vm.PickSignatureCommand.ExecuteAsync(null);                  // no signature in it
        h.Dialogs.Errors.Should().HaveCount(4);
        vm.ReleaseSignaturePath.Should().BeEmpty();
        File.WriteAllText(txt, "VERSION   : 2.1\r\nSHA256    : ab\r\nSIGNATURE : c2ln\r\n");
        await vm.PickSignatureCommand.ExecuteAsync(null);
        (vm.ReleaseVersion, vm.ReleaseSignature, vm.ReleaseSignaturePath).Should().Be(("2.1", "c2ln", txt), "the signature is only valid for its version");
        File.Delete(txt);
        vm.ReleaseRollout = 50;
        await vm.UploadReleaseCommand.ExecuteAsync(null);
        var i = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post);
        h.Http.Bodies[i].Should().Contain("name=version").And.Contain("name=package").And.Contain("name=signature").And.Contain("c2ln").And.Contain("name=rolloutPercent");
        vm.ReleaseVersion.Should().BeEmpty();
        vm.ReleaseSignaturePath.Should().BeEmpty();
        vm.ReleaseRollout.Should().Be(10, "the next release must not inherit this one's rollout");

        File.Delete(msi);
    }

    [Theory]
    [InlineData("c2ln\n", null, "c2ln")]
    [InlineData("SIGNATURE:c2ln", null, "c2ln")]
    [InlineData("VERSION : 1.0\nSIGNATURE : not base64!", "1.0", null)]
    [InlineData("", null, null)]
    public void SignatureFile_IsParsed(string text, string? version, string? signature) =>
        AdminViewModel.ParseSignature(text).Should().Be((version, signature));

    [Fact]
    public async Task Rollout_IsChangedFromTheList_AfterAQuestion()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var release = vm.Releases[0];
        h.Dialogs.ConfirmResult = false;
        await vm.SetRolloutAsync(release, 70);
        h.Http.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);
        h.Dialogs.ConfirmResult = true;
        await vm.SetRolloutAsync(release, 70);
        var put = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Bodies[put].Should().Contain("\"rolloutPercent\":70");
        h.Dialogs.Confirms.Last().Should().Contain(release.Version).And.Contain("70%");
        new ReleaseDto { RolloutPercent = 55 }.RolloutChoices.Should().Contain([10, 55, 100]).And.BeInAscendingOrder();
    }

    [Fact]
    public async Task Settings_ProtectionPassword_ConfirmWhenEmpty()
    {
        var (vm, h) = Make(); using var _ = h;
        h.Dialogs.ConfirmResult = false;
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        h.Http.Requests.Should().BeEmpty();

        vm.ProtectionPassword = "Secret1!";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        h.Http.Bodies.Last().Should().Contain("agentProtectionPassword");
        Last(h).Should().Be("PUT /api/admin/settings");
        vm.ProtectionPassword.Should().BeEmpty();
    }

    [Fact]
    public async Task ServerError_IsShownInKorean_And401IsSilent()
    {
        var (vm, h) = Make(); using var _ = h;
        h.Http.Respond = _ => FakeHandler.Json("{}", HttpStatusCode.Forbidden);
        vm.NewCustomerName = "x";
        await vm.AddCustomerCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle().Which.Should().Contain("권한");

        h.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await vm.AddCustomerCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(1);
    }
}
