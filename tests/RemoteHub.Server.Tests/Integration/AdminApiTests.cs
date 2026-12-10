using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AdminApiTests(ServerFixture f)
{
    private sealed record IdName(int Id, string Name);
    private sealed record SiteBody(int Id, int CustomerId, string Name);

    [Fact]
    public async Task CustomersAndSites_Crud_WithConflicts()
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

        var siteRes = await admin.PostAsJsonAsync("/api/admin/sites", new { customerId = customer.Id, name = "Plant 1" });
        siteRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var site = (await siteRes.Content.ReadFromJsonAsync<SiteBody>())!;
        (await admin.PostAsJsonAsync("/api/admin/sites", new { customerId = 999999, name = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/sites/{site.Id}", new { customerId = customer.Id, name = "Plant 2" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<List<SiteBody>>("/api/admin/sites"))!.Should().Contain(s => s.Id == site.Id && s.Name == "Plant 2");

        (await admin.DeleteAsync($"/api/admin/customers/{customer.Id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var (deviceId, _) = await f.EnrollDeviceAsync((await f.CreateUserAsync(Roles.Admin)).Token, site.Id);
        (await admin.DeleteAsync($"/api/admin/sites/{site.Id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.DeleteAsync($"/api/admin/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.DeleteAsync($"/api/admin/sites/{site.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/customers/{customer.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/customers/{customer.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.DeleteAsync($"/api/admin/sites/{site.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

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
        list.EnumerateArray().Should().Contain(u => u.GetProperty("login").GetString() == login && u.GetProperty("mustChangePassword").GetBoolean());

        (await admin.PutAsJsonAsync($"/api/admin/users/{me.Id}", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "Nope", disabled = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/admin/users/999999", new { role = "User", disabled = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}", new { role = "Admin", disabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await admin.PostAsJsonAsync($"/api/admin/users/{id}/reset-password", new { newPassword = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync($"/api/admin/users/{id}/reset-password", new { newPassword = "brand-new-pass" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PostAsJsonAsync("/api/admin/users/999999/reset-password", new { newPassword = "brand-new-pass" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync($"/api/admin/users/{id}/reset-totp", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PostAsync("/api/admin/users/999999/reset-totp", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync("/api/admin/users/999999/unlock", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var (customerId, siteId) = await f.CreateSiteAsync();
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "line", scopeId = 1, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions", new[] { new { scope = "site", scopeId = 999999, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/admin/users/999999/permissions", Array.Empty<object>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/permissions",
            new[] { new { scope = "site", scopeId = siteId, level = "control" }, new { scope = "customer", scopeId = customerId, level = "view" } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var perms = await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/users/{id}/permissions");
        perms.Should().HaveCount(2);
        (await admin.GetAsync("/api/admin/users/999999/permissions")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // New/reset users must change password before using the API.
        await using var db = f.Db();
        var stored = await db.AdminUsers.FindAsync(id);
        stored!.MustChangePassword.Should().BeTrue();
        stored.TotpSecretProtected.Should().BeNull();
    }

    [Fact]
    public async Task EnrollCodes_ListAndDelete()
    {
        var admin = f.Client((await f.CreateUserAsync(Roles.Admin)).Token);
        var (_, siteId) = await f.CreateSiteAsync();
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { siteId, expiresHours = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { siteId = 999999, expiresHours = 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var code = (await (await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { siteId })).Content.ReadFromJsonAsync<EnrollCodeBody>())!;
        code.Code.Should().MatchRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$");
        var list = await admin.GetFromJsonAsync<List<JsonElement>>("/api/admin/enroll-codes");
        var row = list!.Single(e => e.GetProperty("id").GetInt32() == code.Id);
        row.TryGetProperty("code", out _).Should().BeFalse("plain codes are only shown once");
        (await admin.DeleteAsync($"/api/admin/enroll-codes/{code.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"/api/admin/enroll-codes/{code.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code = code.Code, machineName = "pc", os = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("o"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("o"));
        (await admin.GetFromJsonAsync<List<JsonElement>>($"/api/admin/audit?from={from}&to={to}&action=auth.login&deviceId={Guid.NewGuid()}"))
            .Should().BeEmpty();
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
