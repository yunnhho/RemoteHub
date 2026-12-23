using System.Net;
using RemoteHub.Console.Logic;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Tests;

public class AdminViewModelTests
{
    internal static (AdminViewModel vm, Harness h) Make()
    {
        var h = new Harness();
        h.Http.Respond = r => r.Method == HttpMethod.Get
            ? r.RequestUri!.AbsolutePath switch
            {
                "/api/admin/customers" => FakeHandler.Json("""[{"id":1,"name":"ACME"}]"""),
                "/api/devices" => FakeHandler.Json("""[{"id":"d1","name":"PC","customerId":1,"permission":"control"}]"""),
                "/api/admin/users" => FakeHandler.Json("""[{"id":5,"login":"kim","role":"User"}]"""),
                "/api/admin/users/5/permissions" => FakeHandler.Json("""[{"scope":"customer","scopeId":1,"level":"control"}]"""),
                "/api/admin/enroll-codes" => FakeHandler.Json("""[{"id":3,"customerId":1,"customerName":"ACME","deviceName":"PC"}]"""),
                "/api/admin/audit" => FakeHandler.Json("""[{"id":1,"at":"2026-01-01T00:00:00Z","actor":"admin","deviceId":null,"action":"session.start","detail":"x"}]"""),
                "/api/admin/audit/count" => FakeHandler.Json("""{"total":1234}"""),
                "/api/admin/releases" => FakeHandler.Json("""[{"id":1,"version":"0.9.0","allGroups":true,"groupIds":[]},{"id":2,"version":"1.0.0","allGroups":false,"groupIds":[0,99]}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK),
            }
            : r.RequestUri!.AbsolutePath == "/api/admin/enroll-codes"
                ? FakeHandler.Json("""{"code":"ABCD-1234","expiresAt":"2026-01-02T00:00:00Z"}""")
                : FakeHandler.Json("""{"id":9,"version":"2.0","allGroups":true,"groupIds":[]}""");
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
        vm.Releases.Select(r => (r.TargetText, r.IsLatest)).Should().Equal(("전체", false), ("그룹 없음", true));
        vm.Audit.Single().ActionText.Should().Be("원격 접속 시작");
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
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d1", CustomerId = 1, Name = "PC" });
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
    public async Task DeviceStatus_WithAnotherName_ReloadsTheList()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var requests = h.Http.Requests.Count;
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d1", CustomerId = 1, Name = "RENAMED" });
        h.Http.Requests.Count.Should().BeGreaterThan(requests);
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
    public async Task Groups_AddRenameDelete()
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
    public async Task Devices_RenameRevokeDelete()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        await vm.RenameDeviceCommand.ExecuteAsync(null);            // nothing selected
        h.Dialogs.Errors.Should().ContainSingle();

        vm.SelectedDevice = vm.Devices[0];
        h.Dialogs.Prompts.Enqueue("PC2");
        await vm.RenameDeviceCommand.ExecuteAsync(null);
        var puts = h.Http.Requests.Select((r, i) => (r, i)).Where(x => x.r.Method == HttpMethod.Put).Select(x => h.Http.Bodies[x.i]).ToList();
        puts.Should().ContainSingle().Which.Should().Contain("PC2").And.Contain("\"customerId\":1");

        await vm.RevokeDeviceCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.RequestUri!.AbsolutePath == "/api/admin/devices/d1/revoke");
        await vm.ResetHardwareCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/admin/devices/d1/reset-hardware");
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        h.Http.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath == "/api/admin/devices/d1");
        vm.RefreshDevicesCommand.Execute(null);
    }

    [Fact]
    public async Task Groups_PickedInTheList_AreSentOnSave_AndSurviveAReload()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.GroupChoices.Select(g => g.Name).Should().Equal("그룹 없음", "ACME");
        vm.SaveGroupsCommand.CanExecute(null).Should().BeFalse("nothing changed");

        vm.EditGroup(vm.Devices[0], 0);
        vm.SaveGroupsCommand.CanExecute(null).Should().BeTrue();
        vm.EditGroup(vm.Devices[0], 1);
        vm.SaveGroupsCommand.CanExecute(null).Should().BeFalse("back to the saved group");

        vm.EditGroup(vm.Devices[0], 0);
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "d1", Online = true }); // live reload of the list
        vm.Devices[0].GroupId.Should().Be(0, "a picked group is not lost");
        h.Http.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);

        var respond = h.Http.Respond;
        h.Http.Respond = r => r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : respond!(r);
        await vm.SaveGroupsCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().ContainSingle();
        vm.HasGroupEdits.Should().BeTrue("it can be saved again");

        h.Http.Respond = r => r.RequestUri!.AbsolutePath == "/api/devices" ? FakeHandler.Json("""[{"id":"d1","name":"PC","customerId":0}]""") : respond!(r);
        await vm.SaveGroupsCommand.ExecuteAsync(null);
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put)].Should().Contain("\"name\":\"PC\"").And.Contain("\"customerId\":0");
        vm.HasGroupEdits.Should().BeFalse();
        vm.StatusText.Should().Contain("저장");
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

        vm.PermTarget = NamedItem.NoGroup;
        vm.AddPermissionCommand.Execute(null);
        vm.SelectedPermission = vm.Permissions[0];
        vm.RemovePermissionCommand.Execute(null);
        vm.Permissions.Should().ContainSingle("neither added nor removed").Which.ScopeId.Should().Be(1);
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

        vm.PermTarget = vm.GroupChoices[1];
        vm.AddPermissionCommand.Execute(null);                       // already there
        vm.Permissions.Should().ContainSingle();
        vm.PermTarget = NamedItem.NoGroup;
        vm.AddPermissionCommand.Execute(null);
        vm.DescribeTarget(vm.Permissions[1]).Should().Be("그룹 없음");
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        var i = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Bodies[i].Should().Contain("\"scope\":\"customer\"").And.Contain("\"scopeId\":1").And.Contain("\"scopeId\":0").And.Contain("control").And.NotContain("view");

        vm.PermTarget = null;
        vm.AddPermissionCommand.Execute(null);
        vm.StatusText.Should().Contain("그룹");
    }

    [Fact]
    public async Task Permissions_ThatDidNotLoad_CannotBeSaved()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var respond = h.Http.Respond;
        h.Http.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("/permissions") && r.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : respond(r);
        vm.SelectedUser = vm.Users[0];
        await Harness.WaitUntil(() => h.Dialogs.Errors.Count == 1);
        vm.AddPermissionCommand.Execute(null);
        vm.Permissions.Should().BeEmpty();
        vm.StatusText.Should().Contain("불러오지 못해");
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        h.Http.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);
        h.Dialogs.Errors.Last().Should().Contain("다시 선택");

        h.Http.Respond = respond;
        vm.SelectedUser = null;
        vm.SelectedUser = vm.Users[0];
        await Harness.WaitUntil(() => vm.Permissions.Count == 1);
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        vm.StatusText.Should().Be("권한을 저장했습니다.");
    }

    [Fact]
    public async Task Permissions_ALateAnswer_DoesNotReachAnotherAccount()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var respond = h.Http.Respond;
        var late = new ManualResetEventSlim();
        var kim = vm.Users[0];
        h.Http.Respond = r =>
        {
            if (r.RequestUri!.AbsolutePath == "/api/admin/users/6/permissions") return FakeHandler.Json("""[{"scope":"customer","scopeId":0,"level":"control"}]""");
            if (r.RequestUri.AbsolutePath == "/api/admin/users/5/permissions") late.Wait(5000);
            return respond(r);
        };
        var first = Task.Run(() => vm.SelectedUser = kim);
        await Harness.WaitUntil(() => h.Http.Requests.Last().RequestUri!.AbsolutePath == "/api/admin/users/5/permissions");
        vm.SelectedUser = new UserDto { Id = 6, Login = "lee" };
        await Harness.WaitUntil(() => vm.Permissions.Count == 1);
        late.Set();
        await first;
        await Task.Delay(100);
        vm.Permissions.Single().ScopeId.Should().Be(0, "kim's grants came after lee was picked");
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        var put = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Requests[put].RequestUri!.AbsolutePath.Should().Be("/api/admin/users/6/permissions");
        h.Http.Bodies[put].Should().Contain("\"scopeId\":0").And.NotContain("\"scopeId\":1");
    }

    [Fact]
    public async Task EnrollCodes_ShowPlaintextOnce_CopyAndDelete()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.CodeCustomer.Should().Be(NamedItem.NoGroup, "a group is optional");
        await vm.CreateCodeCommand.ExecuteAsync(null);              // no device name
        h.Dialogs.Errors.Should().HaveCount(1);

        vm.CodeDeviceName = " PRESS-01 ";
        vm.CodeExpiresHours = 0;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        h.Dialogs.Errors.Should().HaveCount(2);

        vm.CodeExpiresHours = 12;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        vm.IssuedCode.Should().Be("ABCD-1234");
        vm.HasIssuedCode.Should().BeTrue();
        vm.IssuedCodeNote.Should().Contain("한 번만");
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post)].Should().Contain("\"expiresHours\":12").And.Contain("\"customerId\":0").And.Contain("\"deviceName\":\"PRESS-01\"");
        vm.CodeCustomer = vm.GroupChoices[1];
        vm.CodeDeviceName = "PRESS-02";
        await vm.CreateCodeCommand.ExecuteAsync(null);
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post)].Should().Contain("\"customerId\":1");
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
        q.Should().StartWith("?from=").And.Contain("deviceName=d%201").And.Contain("actor=admin").And.Contain("skip=100&take=100")
            .And.NotContain("action=");
        AdminViewModel.BuildAuditQuery(null, null, "", "", "", 0, 50).Should().Be("?skip=0&take=50");

        var (vm, h) = Make(); using var _ = h;
        vm.AuditActor = "admin";
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.AuditHasMore.Should().BeTrue();
        (vm.AuditTotalText, vm.AuditPageText).Should().Be(("총 1,234건 13페이지", "1 / 13"));
        await vm.NextAuditPageCommand.ExecuteAsync(null);
        Last(h).Should().Contain("skip=100");
        await vm.PrevAuditPageCommand.ExecuteAsync(null);
        Last(h).Should().Contain("skip=0");
        await vm.PrevAuditPageCommand.ExecuteAsync(null);
        vm.AuditPage.Should().Be(0);
        vm.AuditPage = 12;
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.AuditPage.Should().Be(0);
        vm.AuditPage = 11;
        await vm.NextAuditPageCommand.ExecuteAsync(null);
        vm.AuditHasMore.Should().BeFalse("page 13 is the last");
    }

    /// <summary>Every action the server writes needs a Korean name here, or the admin sees a bare code.</summary>
    [Fact]
    public void AuditActions_AllHaveAName()
    {
        var server = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "RemoteHub.Server");
        var codes = Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"((?:admin|auth|device|file|session|terminal)\\.[a-z_.]+)\""))
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        codes.Should().HaveCountGreaterThan(35);
        codes.Where(c => AuditActions.Label(c) == c).Should().BeEmpty();
        AuditActions.Label("new.code").Should().Be("new.code");
        AuditActions.Choices.Select(c => c.Name).Should().OnlyHaveUniqueItems();
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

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
        vm.ReleaseTargetText.Should().Be("전체");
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
        vm.ReleaseTarget = new(false, [0, 1]);
        await vm.UploadReleaseCommand.ExecuteAsync(null);
        var i = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Post);
        h.Http.Bodies[i].Should().Contain("name=version").And.Contain("name=package").And.Contain("name=signature").And.Contain("c2ln").And.Contain("name=allGroups").And.Contain("false").And.Contain("name=groupIds").And.Contain("0,1");
        vm.ReleaseVersion.Should().BeEmpty();
        vm.ReleaseSignaturePath.Should().BeEmpty();
        vm.ReleaseTarget.Should().Be(ReleaseTarget.Everyone, "the next release must not inherit this one's target");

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
    public async Task ReleaseTarget_IsChangedFromTheList_AfterAQuestion()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var release = vm.Releases[1];
        await vm.ChangeTargetCommand.ExecuteAsync(release);                // cancelled
        h.Dialogs.Target = new(false, [0]);
        await vm.ChangeTargetCommand.ExecuteAsync(release);                // the same as now
        h.Dialogs.Confirms.Should().BeEmpty();
        h.Dialogs.Target = new(false, [0, 1]);
        h.Dialogs.ConfirmResult = false;
        await vm.ChangeTargetCommand.ExecuteAsync(release);
        h.Http.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);
        h.Dialogs.ConfirmResult = true;
        await vm.ChangeTargetCommand.ExecuteAsync(release);
        var put = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Bodies[put].Should().Contain("\"allGroups\":false").And.Contain("\"groupIds\":[0,1]");
        h.Dialogs.Confirms.Last().Should().Contain(release.Version).And.Contain("그룹 없음, ACME");
    }

    [Fact]
    public async Task OlderRelease_CanBeStopped_AfterAQuestion()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        vm.Releases.Select(r => r.CanStop).Should().Equal(true, false);
        h.Dialogs.ConfirmResult = false;
        await vm.StopReleaseCommand.ExecuteAsync(vm.Releases[0]);
        h.Http.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);
        vm.StatusText.Should().BeEmpty();

        h.Dialogs.ConfirmResult = true;
        await vm.StopReleaseCommand.ExecuteAsync(vm.Releases[0]);
        var put = h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put);
        h.Http.Requests[put].RequestUri!.AbsolutePath.Should().Be("/api/admin/releases/1");
        h.Http.Bodies[put].Should().Be("""{"allGroups":false,"groupIds":[]}""");
        h.Dialogs.DefaultNo.Last().Should().Contain("0.9.0").And.Contain("전체").And.Contain("되돌릴 수 없습니다");
        vm.StatusText.Should().Be("이전 버전의 배포를 중지했습니다.");
        new ReleaseDto { GroupIds = [] }.CanStop.Should().BeFalse("nobody gets it");
    }

    [Fact]
    public async Task Rollout_CountsTargets_AndSaysWhyAPcIsNotUpdated()
    {
        var (vm, h) = Make(); using var _ = h;
        var respond = h.Http.Respond!;
        var c = """{"id":"c","name":"C","customerId":0,"online":true,"agentVersion":"0.9.0"}""";
        h.Http.Respond = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/api/devices"
            ? FakeHandler.Json("[" + string.Join(",",
                """{"id":"a","name":"A","customerId":0,"online":true,"agentVersion":"1.0.0"}""",
                """{"id":"b","name":"B","customerId":0,"agentVersion":"0.9.0"}""", c,
                """{"id":"d","name":"D","customerId":0,"agentVersion":"0.8.0","revoked":true}""",
                """{"id":"e","name":"E","customerId":1,"online":true,"agentVersion":"0.10.0"}""") + "]")
            : respond(r);
        await vm.LoadAllAsync();

        vm.Releases.Select(r => r.Rollout!.Text).Should().Equal("완료 4/4대", "완료 1/3대");
        vm.SelectedRelease.Should().Be(vm.Releases[1], "the newest is shown first");
        vm.Releases[1].Rollout!.Pending.Select(p => (p.Name, p.Reason)).Should().Equal(("B", "오프라인 (켜지면 업데이트)"), ("C", "업데이트 대기 중"));

        c = """{"id":"c","name":"C","customerId":0,"online":true,"agentVersion":"0.9.0","updateFailure":{"version":"1.0.0","stage":"install","code":1603,"attempts":5,"gaveUp":true,"atUnixMs":7}}""";
        var beat = new Heartbeat { AgentVersion = "0.9.0", UpdateFailure = new UpdateFailure { Version = "1.0.0", Stage = "install", Code = 1603, Attempts = 5, GaveUp = true, AtUnixMs = 7 } };
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "c", Online = true, LastHeartbeat = beat });
        vm.SelectedRelease!.Rollout!.Pending[1].Reason.Should().Be("1.0.0 설치 실패 (오류 1603), 5회, 재시도 중단");

        var requests = h.Http.Requests.Count;
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "c", Online = true, LastHeartbeat = beat });
        h.Http.Requests.Should().HaveCount(requests, "nothing new");

        c = """{"id":"c","name":"C","customerId":0,"online":true,"agentVersion":"1.0.0"}""";
        await vm.OnDeviceStatusAsync(new DeviceStatus { DeviceId = "c", Online = true, LastHeartbeat = new Heartbeat { AgentVersion = "1.0.0" } });
        vm.SelectedRelease.Rollout.Text.Should().Be("완료 2/3대");
    }

    /// <summary>Another admin adds a group called 전체 and targets it while this window is open.</summary>
    [Fact]
    public async Task ReleaseTarget_IsReadAgain_AndComparedById()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        var respond = h.Http.Respond;
        var release = """[{"id":2,"version":"1.0.0","allGroups":true,"groupIds":[]}]""";
        h.Http.Respond = r => r.Method != HttpMethod.Get ? respond(r) : r.RequestUri!.AbsolutePath switch
        {
            "/api/admin/customers" => FakeHandler.Json("""[{"id":1,"name":"ACME"},{"id":5,"name":"전체"}]"""),
            "/api/admin/releases" => FakeHandler.Json(release),
            _ => respond(r),
        };
        h.Dialogs.Target = new(false, [5]);
        await vm.ChangeTargetCommand.ExecuteAsync(vm.Releases[1]);
        h.Http.Bodies[h.Http.Requests.FindLastIndex(r => r.Method == HttpMethod.Put)].Should().Contain("\"groupIds\":[5]", "the group named 전체 is not everyone");

        release = """[{"id":2,"version":"1.0.0","allGroups":false,"groupIds":[1,5]}]""";
        h.Dialogs.Target = new(false, [1]);
        await vm.ChangeTargetCommand.ExecuteAsync(vm.Releases[0]);
        h.Dialogs.Confirms.Last().Should().Contain("현재: ACME, 전체");
    }

    [Fact]
    public async Task ReleaseTarget_ForAnUpload_DropsADeletedGroup()
    {
        var (vm, h) = Make(); using var _ = h;
        await vm.LoadAllAsync();
        h.Dialogs.Target = new(false, [1, 7]);
        await vm.PickUploadTargetCommand.ExecuteAsync(null);
        h.Dialogs.Target = null;
        await vm.PickUploadTargetCommand.ExecuteAsync(null);                          // cancelled: the pick stays
        vm.ReleaseTarget.GroupIds.Should().Equal([1], "the groups were read again: there is no 7");
        vm.ReleaseTargetText.Should().Be("ACME");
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
