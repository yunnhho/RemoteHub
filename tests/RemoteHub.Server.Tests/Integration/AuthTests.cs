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
    public async Task BootstrapAdmin_EnrollsTotp_ThenMustChangePassword()
    {
        var client = f.Client();
        var res = await client.PostAsJsonAsync("/api/auth/login", new { login = ServerFixture.BootstrapLogin, password = ServerFixture.BootstrapPassword });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await res.Content.ReadFromJsonAsync<LoginBody>())!;
        body.Token.Should().BeNull();
        body.TotpSetupRequired.Should().BeTrue();
        body.MustChangePassword.Should().BeTrue();
        body.Role.Should().Be("Admin");
        var secretB32 = body.TotpSetupUri!.Split("secret=")[1].Split('&')[0];
        var secret = FromBase32(secretB32);

        var wrong = await client.PostAsJsonAsync("/api/auth/totp/confirm", new { pendingToken = body.PendingToken, code = "000000" });
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));
        var confirm = await client.PostAsJsonAsync("/api/auth/totp/confirm", new { pendingToken = body.PendingToken, code });
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await confirm.Content.ReadFromJsonAsync<LoginBody>())!.Token!;

        var authed = f.Client(token);
        (await authed.GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await authed.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = "nope-nope-nope", newPassword = "new-password-123" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = ServerFixture.BootstrapPassword, newPassword = "short" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = ServerFixture.BootstrapPassword, newPassword = ServerFixture.BootstrapPassword }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await authed.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = ServerFixture.BootstrapPassword, newPassword = "new-password-123" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await authed.GetAsync("/api/devices")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Replay of the same TOTP code is rejected even with the right password.
        var replay = await f.Client().PostAsJsonAsync("/api/auth/login", new { login = ServerFixture.BootstrapLogin, password = "new-password-123", totp = code });
        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_RequiresTotp_WhenEnrolled()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var res = await f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password });
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await res.Content.ReadFromJsonAsync<ErrorBody>())!.Error.Should().Be("totp_required");
    }

    [Fact]
    public async Task FiveFailures_LockTheAccount_AndAreAudited()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var client = f.Client();
        for (var i = 0; i < 5; i++)
            (await client.PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = "wrong-password" }))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var res = await client.PostAsJsonAsync("/api/auth/login",
            new { login = u.Login, password = u.Password, totp = Totp.Code(u.Secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1) });
        // L2: a locked account answers like a wrong password (no account enumeration); the lock is in the audit log.
        (await res.Content.ReadFromJsonAsync<ErrorBody>())!.Error.Should().Be("invalid_credentials");

        await using var db = f.Db();
        (await db.AuditLogs.CountAsync(a => a.Actor == u.Login && a.Action == "auth.locked")).Should().Be(1);
        (await db.AuditLogs.CountAsync(a => a.Actor == u.Login && a.Action == "auth.login_failed")).Should().BeGreaterThanOrEqualTo(6);

        var admin = await f.CreateUserAsync(Roles.Admin);
        (await f.Client(admin.Token).PostAsync($"/api/admin/users/{u.Id}/unlock", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await f.LoginAsync(u, stepOffset: 1);
    }

    [Fact]
    public async Task ConcurrentLogins_WithSameTotpCode_OnlyOneSucceeds()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var code = Totp.Code(u.Secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password, totp = code })));
        results.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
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
    public async Task WrongTotp_CountsAsFailure()
    {
        var u = await f.CreateUserAsync(Roles.User);
        var res = await f.Client().PostAsJsonAsync("/api/auth/login", new { login = u.Login, password = u.Password, totp = "123456x" });
        (await res.Content.ReadFromJsonAsync<ErrorBody>())!.Error.Should().Be("invalid_totp");
        await using var db = f.Db();
        (await db.AdminUsers.FindAsync(u.Id))!.FailedCount.Should().Be(1);
    }

    [Fact]
    public async Task UnknownLogin_AndBadInput_AreRejected()
    {
        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = "ghost", password = "whatever-123" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client().PostAsJsonAsync("/api/auth/login", new { login = "", password = "" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await f.Client().PostAsJsonAsync("/api/auth/totp/confirm", new { pendingToken = "nope", code = "123456" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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

    private static byte[] FromBase32(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }
        return [.. bytes];
    }
}
