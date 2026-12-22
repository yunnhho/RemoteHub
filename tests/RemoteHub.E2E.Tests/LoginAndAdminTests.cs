using System.Net;
using System.Text.Json;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;

namespace RemoteHub.E2E.Tests;

[Collection(E2ECollection.Name)]
public sealed class LoginAndAdminTests(E2EServer server)
{
    [Fact]
    public async Task Bootstrap_admin_logs_in_with_id_and_password_only()
    {
        server.Login!.Role.Should().Be("Admin");
        server.Login.Login.Should().Be(E2EServer.BootstrapLogin);

        using var api = server.Api();
        var me = await api.GetAsync<JsonElement>("api/me");
        me.GetProperty("login").GetString().Should().Be(E2EServer.BootstrapLogin);
        me.GetProperty("role").GetString().Should().Be("Admin");
    }

    [Fact]
    public async Task Admin_created_user_can_use_the_api_right_after_login()
    {
        using var admin = server.Api();
        var login = E2EServer.Unique("new");
        await admin.SendAsync(HttpMethod.Post, "api/admin/users", new { login, password = "initial-pass-1", role = "User" });

        using var api = server.Api(token: "");
        api.Token = (await api.LoginAsync(login, "initial-pass-1")).Token;
        (await api.GetDevicesAsync()).Should().BeEmpty("a User without permissions sees no devices");
    }

    [Fact]
    public async Task Every_admin_endpoint_works_through_the_console_AdminViewModel()
    {
        using var session = server.Session();
        var dialogs = new FakeDialogs();
        var vm = new AdminViewModel(session, dialogs);
        await vm.LoadAllAsync();
        dialogs.Errors.Should().BeEmpty();

        // ---- customers ----
        var custName = E2EServer.Unique("cust");
        vm.NewCustomerName = custName;
        await vm.AddCustomerCommand.ExecuteAsync(null);
        var cust = vm.Customers.Single(c => c.Name == custName);
        cust.Id.Should().BePositive();
        vm.SelectedCustomer = cust;
        var custRenamed = custName + "-r";
        dialogs.Prompts.Enqueue(custRenamed);
        await vm.RenameCustomerCommand.ExecuteAsync(null);
        cust = vm.Customers.Single(c => c.Name == custRenamed);

        vm.NewCustomerName = custName + "-2";
        await vm.AddCustomerCommand.ExecuteAsync(null);
        var cust2 = vm.Customers.Single(c => c.Name == custName + "-2");

        // ---- enroll codes ----
        var deviceName = E2EServer.Unique("dev");
        vm.CodeCustomer = cust;
        vm.CodeDeviceName = deviceName;
        vm.CodeExpiresHours = 2;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        vm.IssuedCode.Should().MatchRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        vm.IssuedCodeNote.Should().Contain("만료: 20");
        await using var agent = new FakeAgent(server.BaseUrl, server.Pin);
        await agent.EnrollAsync(vm.IssuedCode, "PC-ADMIN", "Windows 11"); // exact Agent.Service request
        vm.CodeDeviceName = deviceName;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        dialogs.Errors.Should().ContainSingle("the enrolled device already has that name");
        dialogs.Errors.Clear();
        vm.CodeDeviceName = deviceName + "-2";
        await vm.CreateCodeCommand.ExecuteAsync(null);
        var codeRows = vm.Codes.Where(c => c.CustomerId == cust.Id).ToList();
        codeRows.Should().HaveCount(2);
        codeRows.Should().OnlyContain(c => c.Id > 0 && c.CustomerName == custRenamed && c.ExpiresAt > DateTimeOffset.UtcNow);
        codeRows.Count(c => c.Used).Should().Be(1, "the consumed code must show as used");
        vm.SelectedCode = codeRows.Single(c => !c.Used);
        await vm.DeleteCodeCommand.ExecuteAsync(null);
        vm.Codes.Where(c => c.CustomerId == cust.Id).Should().ContainSingle().Which.Used.Should().BeTrue();

        // ---- device ----
        await vm.RefreshDevicesCommand.ExecuteAsync(null);
        var dev = vm.Devices.Single(d => d.Id == agent.DeviceId);
        dev.Name.Should().Be(deviceName, "the name on the code, not the PC name");
        dev.CustomerName.Should().Be(custRenamed);
        vm.SelectedDevice = dev;
        dialogs.Prompts.Enqueue("PC-RENAMED");
        await vm.RenameDeviceCommand.ExecuteAsync(null);
        vm.SelectedDevice = vm.Devices.Single(d => d.Id == agent.DeviceId);
        vm.EditGroup(vm.SelectedDevice, NamedItem.NoGroup.Id);
        await vm.SaveGroupsCommand.ExecuteAsync(null);
        dev = vm.Devices.Single(d => d.Id == agent.DeviceId);
        (dev.CustomerId, dev.CustomerName).Should().Be((0, ""));
        vm.EditGroup(dev, cust2.Id);
        await vm.SaveGroupsCommand.ExecuteAsync(null);
        dev = vm.Devices.Single(d => d.Id == agent.DeviceId);
        (dev.Name, dev.CustomerId, vm.HasGroupEdits).Should().Be(("PC-RENAMED", cust2.Id, false));
        vm.SelectedDevice = dev;
        await vm.RevokeDeviceCommand.ExecuteAsync(null);
        vm.Devices.Single(d => d.Id == agent.DeviceId).Revoked.Should().BeTrue();
        vm.SelectedDevice = vm.Devices.Single(d => d.Id == agent.DeviceId);
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        vm.Devices.Should().NotContain(d => d.Id == agent.DeviceId);

        // ---- users ----
        var login = E2EServer.Unique("op");
        vm.NewUserLogin = login;
        vm.NewUserPassword = "operator-pass-1";
        vm.NewUserRole = "User";
        await vm.CreateUserCommand.ExecuteAsync(null);
        var user = vm.Users.Single(u => u.Login == login);
        user.Id.Should().BePositive();
        user.Role.Should().Be("User");

        vm.SelectedUser = user;
        await TestUtil.Eventually(() => !vm.IsBusy, "permissions load");
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Login == login).Role.Should().Be("Admin");
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Login == login).Disabled.Should().BeTrue();
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        user = vm.Users.Single(u => u.Login == login);
        (user.Role, user.Disabled).Should().Be(("User", false));

        // lockout → unlock
        using (var anon = server.Api(token: ""))
            for (var i = 0; i < 5; i++)
                await FluentActions.Awaiting(() => anon.LoginAsync(login, "wrong-password-x")).Should().ThrowAsync<ApiException>();
        await vm.RefreshUsersCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Login == login).Locked.Should().BeTrue();
        using (var anon = server.Api(token: ""))
        {
            var locked = await FluentActions.Awaiting(() => anon.LoginAsync(login, "operator-pass-1")).Should().ThrowAsync<ApiException>();
            // A locked account answers like a wrong password (no account enumeration); the list above shows the lock.
            locked.Which.Code.Should().Be("invalid_credentials");
        }
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await TestUtil.Eventually(() => !vm.IsBusy, "permissions load");
        await vm.UnlockUserCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Login == login).Locked.Should().BeFalse();

        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await TestUtil.Eventually(() => !vm.IsBusy, "permissions load");
        dialogs.Prompts.Enqueue("reset-pass-123");
        await vm.ResetPasswordCommand.ExecuteAsync(null);

        // permissions get + put
        vm.PermTarget = vm.Customers.Single(t => t.Id == cust.Id);
        vm.AddPermissionCommand.Execute(null);
        vm.PermTarget = NamedItem.NoGroup;
        vm.AddPermissionCommand.Execute(null);
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        vm.SelectedUser = null;
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await TestUtil.Eventually(() => vm.Permissions.Count == 2, "permissions reload");
        vm.Permissions.Should().ContainEquivalentOf(new PermissionDto { ScopeId = cust.Id });
        vm.Permissions.Select(vm.DescribeTarget).Should().BeEquivalentTo(cust.Name, "그룹 없음");

        // ---- releases ----
        var pkg = Path.Combine(server.WorkDir, "agent.msi");
        await File.WriteAllBytesAsync(pkg, new byte[] { 1, 2, 3, 4, 5 });
        var version = "0.9." + Random.Shared.Next(1000, 9999);
        vm.ReleaseVersion = version;
        vm.ReleasePackagePath = pkg;
        vm.ReleaseSignature = E2EServer.SignRelease(version, new byte[] { 1, 2, 3, 4, 5 });
        vm.ReleaseTarget = new(false, []);
        await vm.UploadReleaseCommand.ExecuteAsync(null);
        var rel = vm.Releases.Single(r => r.Version == version);
        rel.Id.Should().BePositive();
        rel.CreatedAt.Should().NotBeNull();
        rel.TargetText.Should().Be("대상 없음");
        dialogs.Target = new(false, [0, cust.Id]);
        await vm.ChangeTargetCommand.ExecuteAsync(rel);
        vm.Releases.Single(r => r.Version == version).GroupIds.Should().Equal(0, cust.Id);

        // ---- settings ----
        vm.ProtectionPassword = "protect-pass-123";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        (await session.Api.GetAsync<JsonElement>("api/admin/settings")).GetProperty("agentProtectionPasswordSet").GetBoolean().Should().BeTrue();
        vm.ProtectionPassword = "";
        await vm.SaveSettingsCommand.ExecuteAsync(null); // "" = clear
        (await session.Api.GetAsync<JsonElement>("api/admin/settings")).GetProperty("agentProtectionPasswordSet").GetBoolean().Should().BeFalse();

        // ---- audit (inclusive day range, filters) ----
        vm.AuditFrom = DateTime.Today;
        vm.AuditTo = DateTime.Today;
        vm.AuditActor = E2EServer.BootstrapLogin;
        vm.AuditAction = "admin.customer.*";
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.Audit.Should().Contain(a => a.Action == "admin.customer.create" && a.Detail!.Contains(custName));
        vm.AuditTotalText.Should().StartWith("총 " + vm.Audit.Count + "건 ");
        vm.Audit.Should().OnlyContain(a => a.Action!.StartsWith("admin.customer.") && a.Actor == E2EServer.BootstrapLogin && a.At != null && a.Id > 0);
        vm.AuditAction = "device.revoke";
        vm.AuditDevice = agent.DeviceId;
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.Audit.Should().ContainSingle().Which.DeviceId.Should().Be(agent.DeviceId);
        vm.AuditFrom = DateTime.Today.AddDays(-3);
        vm.AuditTo = DateTime.Today.AddDays(-2);
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.Audit.Should().BeEmpty();

        // ---- delete customers ----
        vm.SelectedCustomer = vm.Customers.Single(c => c.Id == cust2.Id);
        await vm.DeleteCustomerCommand.ExecuteAsync(null);
        vm.SelectedCustomer = vm.Customers.Single(c => c.Id == cust.Id);
        await vm.DeleteCustomerCommand.ExecuteAsync(null);
        vm.Customers.Should().NotContain(c => c.Id == cust.Id);

        dialogs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Console_tree_and_device_dtos_map_server_ids()
    {
        using var api = server.Api();
        var c = await api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/customers", new { name = E2EServer.Unique("tc") });
        var tree = await api.GetTreeAsync();
        tree.Should().ContainSingle(x => x.Id == c.Id && x.Name == c.Name);
    }
}
