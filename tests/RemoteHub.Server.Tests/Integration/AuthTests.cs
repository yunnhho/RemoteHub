using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AuthTests(ServerFixture f)
{
    [Fact]
    public async Task BootstrapAdmin_LogsInWithPasswordOnly_AndCanUseTheApi()
    {
        var res = await f.Client().PostAsJsonAsync("/api/auth/login", new { login = ServerFixture.BootstrapLogin, password = ServerFixture.BootstrapPassword });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await res.Content.ReadFromJsonAsync<LoginBody>())!;
        body.Role.Should().Be("Admin");
        (await f.Client(body.Token).GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChangePassword_ValidatesInput_AndReplacesThePassword()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var authed = f.Client(u.Token);
        foreach (var wrong in new[] { "nope-nope-nope", "", null })
            (await authed.PostAsJsonAsync("/api/auth/verify-password", new { password = wrong })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await authed.PostAsJsonAsync("/api/auth/verify-password", new { password = u.Password })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await f.Client().PostAsJsonAsync("/api/auth/verify-password", new { password = u.Password })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var (current, next) in new[] { ("nope-nope-nope", "new-password-123"), (u.Password, "short"), (u.Password, u.Password) })
            (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = current, newPassword = next }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = u.Password, newPassword = "new-password-123" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await f.LoginAsync(u with { Password = "new-password-123" });
    }

    [Fact]
    public async Task SuccessfulLogin_ResetsTheFailureCount()
    {
        var u = await f.CreateUserAsync(Roles.User);
        await f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = "wrong-password" });
        await using (var db = f.Db()) (await db.AdminUsers.FindAsync(u.Id))!.FailedCount.Should().Be(1);
        await f.LoginAsync(u);
        await using (var db = f.Db()) (await db.AdminUsers.FindAsync(u.Id))!.FailedCount.Should().Be(0);
    }

    [Fact]
    public async Task FiveFailures_LockTheAccount_AndAreAudited()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var client = f.Client();
        for (var i = 0; i < 5; i++)
            (await client.PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = "wrong-password" }))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var res = await client.PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password });
        // L2: a locked account answers like a wrong password (no account enumeration); the lock is in the audit log.
        (await res.Content.ReadFromJsonAsync<ErrorBody>())!.Error.Should().Be("invalid_credentials");

        await using var db = f.Db();
        (await db.AuditLogs.CountAsync(a => a.Actor == u.Login && a.Action == "auth.locked")).Should().Be(1);
        (await db.AuditLogs.CountAsync(a => a.Actor == u.Login && a.Action == "auth.login_failed")).Should().BeGreaterThanOrEqualTo(6);

        var admin = await f.CreateUserAsync(Roles.Admin);
        (await f.Client(admin.Token).PostAsync($"/api/admin/users/{u.Id}/unlock", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await f.LoginAsync(u);
    }

    [Fact]
    public async Task ConcurrentFailures_AreAllCounted_AndLockExactlyOnce()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var client = f.Client();
        await Task.WhenAll(Enumerable.Range(0, Lockout.MaxFailures).Select(_ =>
            client.PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = "wrong-password" })));
        await using var db = f.Db();
        (await db.AdminUsers.FindAsync(u.Id))!.LockedUntil.Should().NotBeNull();
        (await db.AuditLogs.CountAsync(a => a.Actor == u.Login && a.Action == "auth.locked")).Should().Be(1);
    }

    [Fact]
    public async Task UnknownLogin_AndBadInput_AreRejected()
    {
        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = "ghost", password = "whatever-123" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = "", password = "" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LoginEndpoint_IsRateLimitedPerIp()
    {
        var client = f.Client(ip: ServerFixture.NextIp());
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
            codes.Add((await client.PostAsJsonAsync("/api/auth/login", new { login = "", password = "" })).StatusCode);
        codes.Take(10).Should().AllBeEquivalentTo(HttpStatusCode.BadRequest);
        codes[10].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Logout_InvalidatesToken_AndMissingTokenIs401()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var client = f.Client(u.Token);
        (await client.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/api/auth/logout", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client().GetAsync("/api/tree")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DisabledUser_LosesAccessImmediately()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var u = await f.CreateUserAsync(Roles.User);
        (await f.Client(admin.Token).PutAsJsonAsync($"/api/admin/users/{u.Id}", new { role = "User", disabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await f.Client(u.Token).GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
