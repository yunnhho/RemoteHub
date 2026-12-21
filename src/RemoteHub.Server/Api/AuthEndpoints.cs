using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record LoginRequest(string? Login, string? Password);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record VerifyPasswordRequest(string? Password);
public sealed record LoginResponse(string Token, string Login, string Role);

/// <summary>SV-01: password login, lockout, logout, password change.</summary>
public static class AuthEndpoints
{
    public const string RateLimitPolicy = "login";
    private static readonly Lazy<string> DummyHash = new(() => Passwords.Hash("dummy-password-for-timing"));

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", LoginAsync).RequireRateLimiting(RateLimitPolicy);

        var authed = api.MapGroup("/auth").RequireAdminToken();
        authed.MapPost("/logout", async (CurrentAdmin me, AdminTokenStore tokens, UserKicker kicker, Audit audit) =>
        {
            tokens.Revoke(me.Token);
            await audit.WriteAsync(me.Login, "auth.logout");
            await kicker.DropInvalidTokensAsync(); // ends the relay sessions started with this token
            return Results.NoContent();
        });
        authed.MapPost("/change-password", ChangePasswordAsync).RequireRateLimiting(RateLimitPolicy);
        authed.MapPost("/verify-password", VerifyPasswordAsync).RequireRateLimiting(RateLimitPolicy);
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest req, AppDb db, AdminTokenStore tokens, Audit audit, TimeProvider clock)
    {
        if (string.IsNullOrWhiteSpace(req.Login) || string.IsNullOrEmpty(req.Password) || req.Login.Length > 100 || req.Password.Length > 256)
            return Api.BadRequest("invalid_request");
        var now = clock.GetUtcNow();
        var user = await db.AdminUsers.FirstOrDefaultAsync(u => u.Login == req.Login.Trim());
        if (user is null || user.Disabled)
        {
            Passwords.Verify(req.Password, DummyHash.Value); // equalize timing for unknown logins
            await audit.WriteAsync(req.Login.Trim(), "auth.login_failed", detail: new { reason = user is null ? "unknown_login" : "disabled" });
            return Api.Error(401, "invalid_credentials", "아이디 또는 비밀번호가 올바르지 않습니다.");
        }
        if (Lockout.IsLocked(user, now))
        {
            // Same answer and timing as a wrong password, so a locked account does not reveal that the login exists.
            Passwords.Verify(req.Password, DummyHash.Value);
            await audit.WriteAsync(user.Login, "auth.login_failed", detail: new { reason = "locked" });
            return Api.Error(401, "invalid_credentials", "아이디 또는 비밀번호가 올바르지 않습니다.");
        }
        if (!Passwords.Verify(req.Password, user.PasswordHash))
            return await FailAsync(db, audit, user, now);

        await db.AdminUsers.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedCount, 0).SetProperty(u => u.LockedUntil, (DateTimeOffset?)null));
        var token = tokens.Issue(user.Id);
        await audit.WriteAsync(user.Login, "auth.login");
        return Results.Ok(new LoginResponse(token, user.Login, user.Role));
    }

    /// <summary>Counts a failure atomically in the DB; the request whose failure reaches the limit locks the account (exactly once).</summary>
    private static async Task<IResult> FailAsync(AppDb db, Audit audit, AdminUser user, DateTimeOffset now)
    {
        await db.AdminUsers.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedCount, u => u.FailedCount + 1));
        var until = now + Lockout.Duration;
        var locked = await db.AdminUsers.Where(u => u.Id == user.Id && u.FailedCount >= Lockout.MaxFailures)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedCount, 0).SetProperty(u => u.LockedUntil, until)) > 0;
        await audit.WriteAsync(user.Login, "auth.login_failed", detail: new { reason = "bad_password" });
        if (locked) await audit.WriteAsync(user.Login, "auth.locked", detail: new { until });
        return Api.Error(401, "invalid_credentials", "아이디 또는 비밀번호가 올바르지 않습니다.");
    }

    private static IResult WrongPassword => Api.Error(400, "invalid_credentials", "현재 비밀번호가 올바르지 않습니다."); // 401 would log the Console out

    /// <summary>Lets the Console refuse a wrong current password before asking for the new one. Changing it checks again.</summary>
    private static async Task<IResult> VerifyPasswordAsync(VerifyPasswordRequest req, CurrentAdmin me, AppDb db)
    {
        var hash = await db.AdminUsers.Where(u => u.Id == me.Id).Select(u => u.PasswordHash).FirstAsync();
        return string.IsNullOrEmpty(req.Password) || req.Password.Length > 256 || !Passwords.Verify(req.Password, hash)
            ? WrongPassword : Results.NoContent();
    }

    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest req, CurrentAdmin me, AppDb db, Audit audit, AdminTokenStore tokens, UserKicker kicker)
    {
        var user = await db.AdminUsers.FirstAsync(u => u.Id == me.Id);
        if (string.IsNullOrEmpty(req.CurrentPassword) || !Passwords.Verify(req.CurrentPassword, user.PasswordHash))
            return WrongPassword;
        if (Passwords.Validate(req.NewPassword) is { } err) return Api.BadRequest(err, $"비밀번호는 {Passwords.MinLength}자 이상이어야 합니다.");
        if (req.NewPassword == req.CurrentPassword) return Api.BadRequest("same_password", "새 비밀번호가 현재 비밀번호와 같습니다.");
        user.PasswordHash = Passwords.Hash(req.NewPassword!);
        await db.SaveChangesAsync();
        tokens.RevokeUser(me.Id, exceptHash: Tokens.Hash(me.Token)); // other logins (possibly an attacker's) end here
        await kicker.DropInvalidTokensAsync();
        await audit.WriteAsync(me.Login, "auth.password_change");
        return Results.NoContent();
    }
}
