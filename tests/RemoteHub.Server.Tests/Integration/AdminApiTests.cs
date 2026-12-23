using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AdminApiTests(ServerFixture f)
{
    private sealed record IdName(int Id, string Name);

    [Fact]
    public async Task Groups_Crud_WithConflicts()
    {
        var admin = f.Client((await f.CreateUserAsync(Roles.Admin)).Token);
        var name = ServerFixture.UniqueName("acme");
        var res = await admin.PostAsJsonAsync("/api/admin/customers", new { name });
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var customer = (await res.Content.ReadFromJsonAsync<IdName>())!;
        (await admin.PostAsJsonAsync("/api/admin/customers", new { name })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.PostAsJsonAsync("/api/admin/customers", new { name = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/customers/{customer.Id}", new { name = name + "x" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PutAsJsonAsync("/api/admin/customers/999999", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetFromJsonAsync<List<IdName>>("/api/admin/customers"))!.Should().Contain(c => c.Id == customer.Id);

        var (deviceId, _) = await f.EnrollDeviceAsync((await f.CreateUserAsync(Roles.Admin)).Token, customer.Id);
        (await admin.DeleteAsync($"/api/admin/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.DeleteAsync($"/api/admin/customers/{customer.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/customers/{customer.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var db = f.Db();
        (await db.AuditLogs.Where(a => a.Action.StartsWith("admin.customer.")).CountAsync()).Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task AdminEndpoints_RejectUserRole()
    {
        var user = f.Client((await f.CreateUserAsync(Roles.User)).Token);
        (await user.GetAsync("/api/admin/customers")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await user.GetAsync("/api/admin/audit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await f.Client().GetAsync("/api/admin/users")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Users_CreateUpdateResetAndPermissions()
    {
        var me = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(me.Token);
        var login = ServerFixture.UniqueName("new");
        (await admin.PostAsJsonAsync("/api/admin/users", new { login, password = "short", role = "User" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/admin/users", new { login, password = "long-enough-1", role = "Root" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/admin/users", new { login = "bad login!", password = "long-enough-1", role = "User" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var res = await admin.PostAsJsonAsync("/api/admin/users", new { login, password = "long-enough-1", role = "User" });
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        (await admin.PostAsJsonAsync("/api/admin/users", new { login, password = "long-enough-1", role = "User" })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/admin/users");
        list.EnumerateArray().Should().Contain(u => u.GetProperty("login").GetString() == login);

        (await admin.PutAsJsonAsync($"/api/admin/users/{me.Id}", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "Nope", disabled = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/admin/users/999999", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "Admin", disabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await admin.PostAsJsonAsync($"/api/admin/users/{id}/reset-password", new { newPassword = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync($"/api/admin/users/{id}/reset-password", new { newPassword = "brand-new-pass" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PostAsJsonAsync("/api/admin/users/999999/reset-password", new { newPassword = "brand-new-pass" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync("/api/admin/users/999999/unlock", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var customerId = await f.CreateCustomerAsync();
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "customer", scopeId = customerId, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "an Admin already controls every group");
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", Array.Empty<object>())).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "line", scopeId = 1, level = "control" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "customer", scopeId = 999999, level = "control" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/admin/users/999999/permissions", Array.Empty<object>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "site", scopeId = customerId, level = "control" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest); // per-group grants only
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "customer", scopeId = customerId, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "every account may view: only control is granted");
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions",
                new[] { new { scope = "customer", scopeId = customerId, level = "control" }, new { scope = "customer", scopeId = 0, level = "control" } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var perms = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/users/{id}/permissions");
        perms.Should().HaveCount(2);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/users/{id}/permissions")).Should().HaveCount(2, "the role did not change");
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "Admin", disabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/users/{id}/permissions")).Should().BeEmpty("an Admin holds no grants");
        (await admin.GetAsync("/api/admin/users/999999/permissions")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The reset password works as is: no forced change.
        var token = await f.LoginAsync(new TestUser(id, login, "brand-new-pass", ""));
        (await f.Client(token).GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EnrollCodes_ListAndDelete()
    {
        var admin = f.Client((await f.CreateUserAsync(Roles.Admin)).Token);
        var customerId = await f.CreateCustomerAsync();
        var deviceName = ServerFixture.UniqueName("dev");
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName, expiresHours = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId = 999999, deviceName, expiresHours = 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var code = (await (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName })).Content.ReadFromJsonAsync<EnrollCodeBody>())!;
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName })).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "an unused code already holds the name");
        code.Code.Should().MatchRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        var list = await admin.GetFromJsonAsync<List<JsonElement>>("/api/admin/enroll-codes");
        var row = list!.Single(e => e.GetProperty("id").GetInt32() == code.Id);
        row.TryGetProperty("code", out _).Should().BeFalse("plain codes are only shown once");
        row.GetProperty("deviceName").GetString().Should().Be(deviceName);
        (await admin.DeleteAsync($"/api/admin/enroll-codes/{code.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/enroll-codes/{code.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code = code.Code, machineName = "pc", os = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DeviceName_ComesFromTheCode_AndIsUnique()
    {
        var adminUser = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(adminUser.Token);
        var customerId = await f.CreateCustomerAsync();
        var name = ServerFixture.UniqueName("press");
        var (deviceId, _) = await f.EnrollDeviceAsync(adminUser.Token, customerId, name: name);
        var dto = await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        dto.GetProperty("name").GetString().Should().Be(name, "the PC name is not used");

        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName = name })).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "a device already has the name");
        var (other, _) = await f.EnrollDeviceAsync(adminUser.Token, customerId);
        (await admin.PutAsJsonAsync($"/api/admin/devices/{other}", new { name, customerId })).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "rename to a taken name");
    }

    [Fact]
    public async Task Device_WithoutGroup_CanGetOneLater()
    {
        var adminUser = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(adminUser.Token);
        var name = ServerFixture.UniqueName("free");
        var (deviceId, _) = await f.EnrollDeviceAsync(adminUser.Token, 0, name: name); // never connected
        async Task<JsonElement> Get() => await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        (await Get()).GetProperty("customerId").GetInt32().Should().Be(0);
        (await admin.GetFromJsonAsync<List<JsonElement>>("/api/admin/enroll-codes"))!
            .Single(c => c.GetProperty("deviceName").GetString() == name).GetProperty("customerName").GetString().Should().BeEmpty();

        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + adminUser.Token);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => s is { HasCustomerId: true, CustomerId: 0 } && s.Name == name);
        var customerId = await f.CreateCustomerAsync();
        (await admin.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name, customerId })).StatusCode.Should().Be(HttpStatusCode.OK);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => s.CustomerId == customerId);
        (await Get()).GetProperty("customerId").GetInt32().Should().Be(customerId);

        name = ServerFixture.UniqueName("renamed");
        (await admin.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name, customerId })).StatusCode.Should().Be(HttpStatusCode.OK);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => s.Name == name);

        (await admin.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name, customerId = 0 })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Get()).GetProperty("customerName").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task RevokedDevice_CodeForItsName_BringsTheSameDeviceBack()
    {
        var adminUser = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(adminUser.Token);
        var customerId = await f.CreateCustomerAsync();
        var newCustomer = await f.CreateCustomerAsync();
        var name = ServerFixture.UniqueName("press");
        var (deviceId, oldToken) = await f.EnrollDeviceAsync(adminUser.Token, customerId, name: name);
        await using (await f.ConnectAsync("/ws/agent", "Device " + oldToken, new string('a', 64))) { } // pins a hardware id
        (await admin.PostAsync($"/api/admin/devices/{deviceId}/revoke", null)).EnsureSuccessStatusCode();

        var (again, newToken) = await f.EnrollDeviceAsync(adminUser.Token, newCustomer, name: name);

        again.Should().Be(deviceId, "the revoked device is enrolled again, with its audit history");
        var dto = await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        dto.GetProperty("revoked").GetBoolean().Should().BeFalse();
        dto.GetProperty("customerId").GetInt32().Should().Be(newCustomer);
        (await f.ConnectFailureAsync("/ws/agent", "Device " + oldToken)).Should().Be(401, "the revoked token stays dead");
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + newToken, new string('b', 64)); // another PC may take the name over
        await agent.ExpectAsync(MsgType.AgentConfig);

        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName = name })).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "the device is active again");
    }

    [Fact]
    public async Task RevokedDevice_TwoCodesAtOnce_OnlyOneEnrolls()
    {
        var adminUser = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(adminUser.Token);
        var customerId = await f.CreateCustomerAsync();
        var name = ServerFixture.UniqueName("press");
        var (deviceId, _) = await f.EnrollDeviceAsync(adminUser.Token, customerId, name: name);
        (await admin.PostAsync($"/api/admin/devices/{deviceId}/revoke", null)).EnsureSuccessStatusCode();
        var codes = Enumerable.Range(0, 4).Select(_ => EnrollCodes.Generate()).ToList(); // as if admins raced the name check
        await using (var db = f.Db())
        {
            db.EnrollCodes.AddRange(codes.Select(c => new EnrollCode
            {
                CodeHash = Tokens.Hash(EnrollCodes.Normalize(c)), CustomerId = customerId, DeviceName = name,
                CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "test", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            }));
            await db.SaveChangesAsync();
        }

        var answers = await Task.WhenAll(codes.Select(code => f.Client().PostAsJsonAsync("/api/agent/enroll", new { code, machineName = "pc", os = "x" })));

        answers.Count(a => a.StatusCode == HttpStatusCode.OK).Should().Be(1);
        answers.Count(a => a.StatusCode == HttpStatusCode.Conflict).Should().Be(3);
        var token = (await answers.Single(a => a.IsSuccessStatusCode).Content.ReadFromJsonAsync<EnrollBody>())!.DeviceToken;
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
    }

    [Fact]
    public async Task DeletedDevice_IsReportedToConsoles_AndItsNameIsFree()
    {
        var adminUser = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(adminUser.Token);
        var customerId = await f.CreateCustomerAsync();
        var name = ServerFixture.UniqueName("press");
        var (deviceId, _) = await f.EnrollDeviceAsync(adminUser.Token, customerId, name: name); // never connected: no presence entry
        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + adminUser.Token);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => !s.Removed);

        (await admin.DeleteAsync($"/api/admin/devices/{deviceId}")).EnsureSuccessStatusCode();

        (await AgentTests.ExpectStatusAsync(console, deviceId, s => s.Removed)).Online.Should().BeFalse();
        (await f.EnrollDeviceAsync(adminUser.Token, customerId, name: name)).DeviceId.Should().NotBe(deviceId);
    }

    [Fact]
    public async Task Audit_FiltersAndPaging()
    {
        var me = await f.CreateUserAsync(Roles.Admin);
        var admin = f.Client(me.Token);
        (await admin.GetAsync("/api/admin/audit?take=501")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.GetAsync("/api/admin/audit?skip=-1")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var rows = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/audit?actor={me.Login}&action=auth.*&take=10");
        rows.Should().NotBeEmpty().And.OnlyContain(r => r.GetProperty("actor").GetString() == me.Login);
        (await admin.GetFromJsonAsync<JsonElement>($"/api/admin/audit/count?actor={me.Login}&action=auth.*")).GetProperty("total").GetInt32().Should().Be(rows!.Count);
        (await f.Client((await f.CreateUserAsync(Roles.User)).Token).GetAsync("/api/admin/audit/count")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("o"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("o"));
        (await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/audit?from={from}&to={to}&action=auth.login&deviceId={Guid.NewGuid()}"))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Audit_NamesTheDevice_AndFiltersByPartOfTheName()
    {
        var admin = f.Client((await f.CreateUserAsync(Roles.Admin)).Token);
        var id = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var name = "audit-" + id.ToString("N");
        await using (var db = f.Db())
        {
            var customer = new Customer { Name = "c-" + name };
            db.Devices.Add(new Device { Id = id, Customer = customer, Name = name, TokenHash = name, CreatedAt = DateTimeOffset.UtcNow });
            foreach (var device in new[] { id, gone })
                db.AuditLogs.Add(new AuditLog { At = DateTimeOffset.UtcNow, Actor = name, DeviceId = device, Action = "test.audit" });
            await db.SaveChangesAsync();
        }

        var all = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/audit?actor={name}");
        all!.ToDictionary(r => r.GetProperty("deviceId").GetGuid(), r => r.GetProperty("deviceName").GetString())
            .Should().BeEquivalentTo(new Dictionary<Guid, string?> { [id] = name, [gone] = null });
        var found = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/audit?deviceName={name[..20]}");
        found.Should().ContainSingle().Which.GetProperty("deviceId").GetGuid().Should().Be(id);
    }

    [Fact]
    public async Task Settings_StoreProtectionPasswordAsHash()
    {
        var admin = f.Client((await f.CreateUserAsync(Roles.Admin)).Token);
        (await admin.PutAsJsonAsync("/api/admin/settings", new { agentProtectionPassword = "short" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/admin/settings", new { agentProtectionPassword = (string?)null })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PutAsJsonAsync("/api/admin/settings", new { agentProtectionPassword = "uninstall-secret" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.GetFromJsonAsync<JsonElement>("/api/admin/settings")).GetProperty("agentProtectionPasswordSet").GetBoolean().Should().BeTrue();
        await using (var db = f.Db())
            Passwords.Verify("uninstall-secret", (await db.Settings.FindAsync("AgentProtectionPasswordHash"))!.Value).Should().BeTrue();
        (await admin.PutAsJsonAsync("/api/admin/settings", new { agentProtectionPassword = "" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.GetFromJsonAsync<JsonElement>("/api/admin/settings")).GetProperty("agentProtectionPasswordSet").GetBoolean().Should().BeFalse();
    }
}
