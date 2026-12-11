using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record LoginRequest(string? Login, string? Password, string? Totp);
public sealed record TotpConfirmRequest(string? PendingToken, string? Code);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record LoginResponse(
    string? Token, bool TotpSetupRequired, string? TotpSetupUri, string? PendingToken, string Login, string Role, bool MustChangePassword);

/// <summary>SV-01: password + TOTP login, lockout, logout, password change.</summary>
public static class AuthEndpoints
{
    public const string RateLimitPolicy = "login";
    private const string Issuer = "RemoteHub";
    private static readonly Lazy<string> DummyHash = new(() => Passwords.Hash("dummy-password-for-timing"));

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", LoginAsync).RequireRateLimiting(RateLimitPolicy);
        api.MapPost("/auth/totp/confirm", ConfirmTotpAsync).RequireRateLimiting(RateLimitPolicy);

        var authed = api.MapGroup("/auth").RequireAdminToken();
        authed.MapPost("/logout", async (CurrentAdmin me, AdminTokenStore tokens, UserKicker kicker, Audit audit) =>
        {
            tokens.Revoke(me.Token);
            await audit.WriteAsync(me.Login, "auth.logout");
            await kicker.DropInvalidTokensAsync(); // ends the relay sessions started with this token
            return Results.NoContent();
        }).WithMetadata(AllowPendingPasswordChange.Instance);
        authed.MapPost("/change-password", ChangePasswordAsync).WithMetadata(AllowPendingPasswordChange.Instance);
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest req, AppDb db, AdminTokenStore tokens, OneTimeTokens<PendingTotp> pending,
        TotpProtector protector, Audit audit, TimeProvider clock)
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
            return await FailAsync(db, audit, user, now, "bad_password", "invalid_credentials");

        if (user.TotpSecretProtected is null)
        {
            Lockout.RegisterSuccess(user);
            await db.SaveChangesAsync();
            var secret = Totp.NewSecret();
            pending.RemoveWhere(p => p.UserId == user.Id);
            var pendingToken = pending.Issue(new PendingTotp(user.Id, secret));
            return Results.Ok(new LoginResponse(null, true, Totp.SetupUri(Issuer, user.Login, secret), pendingToken,
                user.Login, user.Role, user.MustChangePassword));
        }
        if (string.IsNullOrEmpty(req.Totp)) return Api.Error(401, "totp_required", "OTP 코드가 필요합니다.");

        var step = Totp.Verify(protector.Unprotect(user.TotpSecretProtected), req.Totp, now, user.TotpLastStep);
        if (step is null) return await FailAsync(db, audit, user, now, "bad_totp", "invalid_totp");
        return await SucceedAsync(db, tokens, audit, user, now, step.Value, totpEnrolled: false);
    }

    private static async Task<IResult> ConfirmTotpAsync(
        TotpConfirmRequest req, AppDb db, AdminTokenStore tokens, OneTimeTokens<PendingTotp> pending,
        TotpProtector protector, Audit audit, TimeProvider clock)
    {
        var p = pending.Peek(req.PendingToken);
        if (p is null) return Api.Error(401, "invalid_pending_token");
        var now = clock.GetUtcNow();
        var user = await db.AdminUsers.FirstOrDefaultAsync(u => u.Id == p.UserId);
        if (user is null || user.Disabled || user.TotpSecretProtected is not null) return Api.Error(401, "invalid_pending_token");
        if (Lockout.IsLocked(user, now)) return Api.Error(401, "locked");

        var step = Totp.Verify(p.Secret, req.Code, now, 0);
        if (step is null) return await FailAsync(db, audit, user, now, "bad_totp_setup", "invalid_totp");
        pending.Remove(req.PendingToken!);
        user.TotpSecretProtected = protector.Protect(p.Secret);
        return await SucceedAsync(db, tokens, audit, user, now, step.Value, totpEnrolled: true);
    }

    /// <summary>Counts a failure atomically in the DB; the request whose failure reaches the limit locks the account (exactly once).</summary>
    private static async Task<IResult> FailAsync(AppDb db, Audit audit, AdminUser user, DateTimeOffset now, string reason, string code)
    {
        await db.AdminUsers.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedCount, u => u.FailedCount + 1));
        var until = now + Lockout.Duration;
        var locked = await db.AdminUsers.Where(u => u.Id == user.Id && u.FailedCount >= Lockout.MaxFailures)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FailedCount, 0).SetProperty(u => u.LockedUntil, until)) > 0;
        await audit.WriteAsync(user.Login, "auth.login_failed", detail: new { reason });
        if (locked) await audit.WriteAsync(user.Login, "auth.locked", detail: new { until });
        return Api.Error(401, code, code == "invalid_totp" ? "OTP 코드가 올바르지 않습니다." : "아이디 또는 비밀번호가 올바르지 않습니다.");
    }

    private static async Task<IResult> SucceedAsync(
        AppDb db, AdminTokenStore tokens, Audit audit, AdminUser user, DateTimeOffset now, long step, bool totpEnrolled)
    {
        // Atomic replay guard: of concurrent logins with the same code only one moves TotpLastStep forward.
        var claimed = await db.AdminUsers.Where(u => u.Id == user.Id && u.TotpLastStep < step)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastStep, step).SetProperty(u => u.FailedCount, 0).SetProperty(u => u.LockedUntil, (DateTimeOffset?)null));
        if (claimed == 0) return await FailAsync(db, audit, user, now, "totp_replay", "invalid_totp");
        await db.SaveChangesAsync(); // TOTP enrollment (confirm) only
        var token = tokens.Issue(user.Id);
        await audit.WriteAsync(user.Login, "auth.login", detail: new { totpEnrolled });
        return Results.Ok(new LoginResponse(token, false, null, null, user.Login, user.Role, user.MustChangePassword));
    }

    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest req, CurrentAdmin me, AppDb db, Audit audit, AdminTokenStore tokens, UserKicker kicker)
    {
        var user = await db.AdminUsers.FirstAsync(u => u.Id == me.Id);
        if (string.IsNullOrEmpty(req.CurrentPassword) || !Passwords.Verify(req.CurrentPassword, user.PasswordHash))
            return Api.Error(400, "invalid_credentials", "현재 비밀번호가 올바르지 않습니다.");
        if (Passwords.Validate(req.NewPassword) is { } err) return Api.BadRequest(err, $"비밀번호는 {Passwords.MinLength}자 이상이어야 합니다.");
        if (req.NewPassword == req.CurrentPassword) return Api.BadRequest("same_password", "새 비밀번호가 현재 비밀번호와 같습니다.");
        user.PasswordHash = Passwords.Hash(req.NewPassword!);
        user.MustChangePassword = false;
        await db.SaveChangesAsync();
        tokens.RevokeUser(me.Id, exceptHash: Tokens.Hash(me.Token)); // other logins (possibly an attacker's) end here
        await kicker.DropInvalidTokensAsync();
        await audit.WriteAsync(me.Login, "auth.password_change");
        return Results.NoContent();
    }
}
