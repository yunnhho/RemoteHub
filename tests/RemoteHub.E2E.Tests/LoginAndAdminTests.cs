using System.Net;
using System.Text.Json;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol;
using RemoteHub.Server.Security;

namespace RemoteHub.E2E.Tests;

[Collection(E2ECollection.Name)]
public sealed class LoginAndAdminTests(E2EServer server)
{
    [Fact]
    public async Task Bootstrap_admin_goes_through_totp_setup_and_forced_password_change()
    {
        var f = server.Flow;
        f.AfterLoginStep.Should().Be(LoginStep.TotpSetup, f.AfterLoginError);
        f.TotpSetupUri.Should().StartWith("otpauth://totp/");
        f.AfterConfirmStep.Should().Be(LoginStep.ChangePassword, "bootstrap admin must change the password: " + f.AfterConfirmError);
        f.AfterChangeError.Should().BeEmpty();
        f.Result!.Role.Should().Be("Admin");
        f.Result.Login.Should().Be(E2EServer.BootstrapLogin);

        using var api = server.Api();
        var me = await api.GetAsync<JsonElement>("api/me");
        me.GetProperty("login").GetString().Should().Be(E2EServer.BootstrapLogin);
        me.GetProperty("role").GetString().Should().Be("Admin");
        me.GetProperty("mustChangePassword").GetBoolean().Should().BeFalse();

        // Second login: TOTP required → Console must recognise the server's {error:"totp_required"}.
        using var anon = server.Api(token: "");
        var ex = await FluentActions.Awaiting(() => anon.LoginAsync(E2EServer.BootstrapLogin, E2EServer.NewPassword, null))
            .Should().ThrowAsync<ApiException>();
        ex.Which.Code.Should().Be("totp_required");
        var step = Totp.StepAt(DateTimeOffset.UtcNow) + 1; // confirm consumed the current step (replay protection)
        var ok = await anon.LoginAsync(E2EServer.BootstrapLogin, E2EServer.NewPassword, Totp.Code(server.AdminTotpSecret, step));
        ok.Token.Should().NotBeNullOrEmpty();
        ok.MustChangePassword.Should().BeFalse();
    }

    [Fact]
    public async Task Admin_created_user_must_set_up_totp_and_change_password_before_using_the_api()
    {
        using var admin = server.Api();
        var login = E2EServer.Unique("new");
        await admin.SendAsync(HttpMethod.Post, "api/admin/users", new { login, password = "initial-pass-1", role = "User" });

        using var api = server.Api(token: "");
        var r = await api.LoginAsync(login, "initial-pass-1", null);
        r.TotpSetupRequired.Should().BeTrue();
        r.MustChangePassword.Should().BeTrue();
        var secret = Base32.Decode(RemoteHub.Console.Logic.OtpAuth.GetSecret(r.TotpSetupUri)!);
        var confirmed = await api.ConfirmTotpAsync(r.PendingToken!, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)));
        confirmed.Token.Should().NotBeNullOrEmpty();
        confirmed.MustChangePassword.Should().BeTrue();
        api.Token = confirmed.Token;

        var denied = await FluentActions.Awaiting(() => api.GetDevicesAsync()).Should().ThrowAsync<ApiException>();
        denied.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        denied.Which.Code.Should().Be("password_change_required");
        denied.Which.Message.Should().Contain("비밀번호");
        (await api.GetAsync<JsonElement>("api/me")).GetProperty("mustChangePassword").GetBoolean().Should().BeTrue();

        var weak = await FluentActions.Awaiting(() => api.ChangePasswordAsync("initial-pass-1", "short")).Should().ThrowAsync<ApiException>();
        weak.Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await api.ChangePasswordAsync("initial-pass-1", "second-pass-22");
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
        cust.Id.Should().NotBeNullOrEmpty();
        vm.SelectedCustomer = cust;
        var custRenamed = custName + "-r";
        dialogs.Prompts.Enqueue(custRenamed);
        await vm.RenameCustomerCommand.ExecuteAsync(null);
        cust = vm.Customers.Single(c => c.Name == custRenamed);

        // ---- sites ----
        var siteName = E2EServer.Unique("site");
        vm.NewSiteCustomer = cust;
        vm.NewSiteName = siteName;
        await vm.AddSiteCommand.ExecuteAsync(null);
        var site = vm.Sites.Single(s => s.Name == siteName);
        site.CustomerId.Should().Be(cust.Id);
        site.CustomerName.Should().Be(custRenamed);
        vm.SelectedSite = site;
        dialogs.Prompts.Enqueue(siteName + "-r");
        await vm.RenameSiteCommand.ExecuteAsync(null);
        site = vm.Sites.Single(s => s.Name == siteName + "-r");
        vm.NewSiteCustomer = cust;
        vm.NewSiteName = siteName + "-2";
        await vm.AddSiteCommand.ExecuteAsync(null);
        var site2 = vm.Sites.Single(s => s.Name == siteName + "-2");

        // ---- enroll codes ----
        vm.CodeSite = site;
        vm.CodeExpiresHours = 2;
        await vm.CreateCodeCommand.ExecuteAsync(null);
        vm.IssuedCode.Should().MatchRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        vm.IssuedCodeNote.Should().Contain("만료: 20");
        await using var agent = new FakeAgent(server.BaseUrl, server.Pin);
        await agent.EnrollAsync(vm.IssuedCode, "PC-ADMIN", "Windows 11"); // exact Agent.Service request
        await vm.CreateCodeCommand.ExecuteAsync(null);
        var codeRows = vm.Codes.Where(c => c.SiteId == site.Id).ToList();
        codeRows.Should().HaveCount(2);
        codeRows.Should().OnlyContain(c => c.Id.Length > 0 && c.SiteName == site.Name && c.ExpiresAt > DateTimeOffset.UtcNow);
        codeRows.Count(c => c.Used).Should().Be(1, "the consumed code must show as used");
        vm.SelectedCode = codeRows.Single(c => !c.Used);
        await vm.DeleteCodeCommand.ExecuteAsync(null);
        vm.Codes.Where(c => c.SiteId == site.Id).Should().ContainSingle().Which.Used.Should().BeTrue();

        // ---- device ----
        await vm.RefreshDevicesCommand.ExecuteAsync(null);
        var dev = vm.Devices.Single(d => d.Id == agent.DeviceId);
        dev.SiteId.Should().Be(site.Id);
        dev.CustomerName.Should().Be(custRenamed);
        vm.SelectedDevice = dev;
        dialogs.Prompts.Enqueue("PC-RENAMED");
        await vm.RenameDeviceCommand.ExecuteAsync(null);
        vm.SelectedDevice = vm.Devices.Single(d => d.Id == agent.DeviceId);
        dialogs.Prompts.Enqueue("LINE-1");
        await vm.SetDeviceLineCommand.ExecuteAsync(null);
        vm.SelectedDevice = vm.Devices.Single(d => d.Id == agent.DeviceId);
        vm.DeviceTargetSite = site2;
        await vm.MoveDeviceCommand.ExecuteAsync(null);
        dev = vm.Devices.Single(d => d.Id == agent.DeviceId);
        (dev.Name, dev.Line, dev.SiteId).Should().Be(("PC-RENAMED", "LINE-1", site2.Id));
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
        user.Id.Should().NotBeNullOrEmpty();
        user.Role.Should().Be("User");
        user.TotpEnrolled.Should().BeFalse();
        vm.Users.Single(u => u.Login == E2EServer.BootstrapLogin).TotpEnrolled.Should().BeTrue("root enrolled TOTP");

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
                await FluentActions.Awaiting(() => anon.LoginAsync(login, "wrong-password-x", null)).Should().ThrowAsync<ApiException>();
        await vm.RefreshUsersCommand.ExecuteAsync(null);
        vm.Users.Single(u => u.Login == login).Locked.Should().BeTrue();
        using (var anon = server.Api(token: ""))
        {
            var locked = await FluentActions.Awaiting(() => anon.LoginAsync(login, "operator-pass-1", null)).Should().ThrowAsync<ApiException>();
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
        await vm.ResetTotpCommand.ExecuteAsync(null);

        // permissions get + put
        vm.PermScope = "site";
        vm.PermTarget = vm.PermissionTargets.Single(t => t.Id == site.Id);
        vm.PermLevel = "control";
        vm.AddPermissionCommand.Execute(null);
        vm.PermScope = "customer";
        vm.PermTarget = vm.PermissionTargets.Single(t => t.Id == cust.Id);
        vm.PermLevel = "view";
        vm.AddPermissionCommand.Execute(null);
        await vm.SavePermissionsCommand.ExecuteAsync(null);
        vm.SelectedUser = null;
        vm.SelectedUser = vm.Users.Single(u => u.Login == login);
        await TestUtil.Eventually(() => vm.Permissions.Count == 2, "permissions reload");
        vm.Permissions.Should().ContainEquivalentOf(new PermissionDto { Scope = "site", ScopeId = site.Id, Level = "control" });
        vm.Permissions.Should().ContainEquivalentOf(new PermissionDto { Scope = "customer", ScopeId = cust.Id, Level = "view" });
        vm.DescribeTarget(vm.Permissions.First(p => p.Scope == "site")).Should().Be(site.Name);

        // ---- releases ----
        var pkg = Path.Combine(server.WorkDir, "agent.msi");
        await File.WriteAllBytesAsync(pkg, new byte[] { 1, 2, 3, 4, 5 });
        var version = "0.9." + Random.Shared.Next(1000, 9999);
        vm.ReleaseVersion = version;
        vm.ReleasePackagePath = pkg;
        vm.ReleaseSignature = E2EServer.SignRelease(version, new byte[] { 1, 2, 3, 4, 5 });
        vm.ReleaseRollout = 0;
        await vm.UploadReleaseCommand.ExecuteAsync(null);
        var rel = vm.Releases.Single(r => r.Version == version);
        rel.Id.Should().NotBeNullOrEmpty();
        rel.CreatedAt.Should().NotBeNull();
        rel.RolloutPercent.Should().Be(0);
        vm.SelectedRelease = rel;
        dialogs.Prompts.Enqueue("30");
        await vm.EditRolloutCommand.ExecuteAsync(null);
        vm.Releases.Single(r => r.Version == version).RolloutPercent.Should().Be(30);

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
        vm.Audit.Should().OnlyContain(a => a.Action!.StartsWith("admin.customer.") && a.Actor == E2EServer.BootstrapLogin && a.At != null && a.Id != null);
        vm.AuditAction = "device.revoke";
        vm.AuditDevice = agent.DeviceId;
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.Audit.Should().ContainSingle().Which.DeviceId.Should().Be(agent.DeviceId);
        vm.AuditFrom = DateTime.Today.AddDays(-3);
        vm.AuditTo = DateTime.Today.AddDays(-2);
        await vm.SearchAuditCommand.ExecuteAsync(null);
        vm.Audit.Should().BeEmpty();

        // ---- delete site / customer ----
        vm.SelectedSite = vm.Sites.Single(s => s.Id == site2.Id);
        await vm.DeleteSiteCommand.ExecuteAsync(null);
        vm.SelectedSite = vm.Sites.Single(s => s.Id == site.Id);
        await vm.DeleteSiteCommand.ExecuteAsync(null);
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
        var s = await api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/sites", new { customerId = Json.IdValue(c.Id), name = E2EServer.Unique("ts") });
        s.CustomerId.Should().Be(c.Id);
        var tree = await api.GetTreeAsync();
        tree.Single(x => x.Id == c.Id).Sites.Single().Id.Should().Be(s.Id);
    }
}
