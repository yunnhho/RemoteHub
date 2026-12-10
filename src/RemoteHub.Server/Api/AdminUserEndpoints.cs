using System.Net.WebSockets;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record CreateUserRequest(string? Login, string? Password, string? Role);
public sealed record UpdateUserRequest(string? Role, bool Disabled);
public sealed record ResetPasswordRequest(string? NewPassword);
public sealed record PermissionDto(string Scope, int ScopeId, string Level);

/// <summary>SV-07 / SV-02: admin accounts and their customer/site permissions. Admin role only.</summary>
public static partial class AdminUserEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9._@-]{2,100}$")]
    private static partial Regex LoginPattern();

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/users", async (AppDb db, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow();
            var users = await db.AdminUsers.AsNoTracking().OrderBy(u => u.Login).ToListAsync();
            return Results.Ok(users.Select(u => new
            {
                u.Id, u.Login, u.Role, u.Disabled, u.MustChangePassword, totpEnrolled = u.TotpSecretProtected != null,
                locked = Lockout.IsLocked(u, now), u.LockedUntil, u.CreatedAt,
            }));
        });
        admin.MapPost("/users", CreateAsync);
        admin.MapPut("/users/{id:int}", UpdateAsync);
        admin.MapPost("/users/{id:int}/reset-password", ResetPasswordAsync);
        admin.MapPost("/users/{id:int}/reset-totp", ResetTotpAsync);
        admin.MapPost("/users/{id:int}/unlock", UnlockAsync);
        admin.MapGet("/users/{id:int}/permissions", async (int id, AppDb db) =>
            await db.AdminUsers.AnyAsync(u => u.Id == id)
                ? Results.Ok(await db.Permissions.Where(p => p.AdminUserId == id)
                    .Select(p => new PermissionDto(p.Scope, p.ScopeId, p.Level)).ToListAsync())
                : Api.NotFound());
        admin.MapPut("/users/{id:int}/permissions", SetPermissionsAsync);
    }

    private static async Task<IResult> CreateAsync(CreateUserRequest req, CurrentAdmin me, AppDb db, Audit audit, TimeProvider clock)
    {
        if (req.Login is null || !LoginPattern().IsMatch(req.Login)) return Api.BadRequest("invalid_login");
        if (!Roles.IsValid(req.Role)) return Api.BadRequest("invalid_role");
        if (Passwords.Validate(req.Password) is { } err) return Api.BadRequest(err, $"비밀번호는 {Passwords.MinLength}자 이상이어야 합니다.");
        var u = new AdminUser
        {
            Login = req.Login, PasswordHash = Passwords.Hash(req.Password!), Role = req.Role!,
            MustChangePassword = true, CreatedAt = clock.GetUtcNow(),
        };
        db.AdminUsers.Add(u);
        if (await AdminOrgEndpoints.SaveOrConflictAsync(db, "login_taken") is { } conflict) return conflict;
        await audit.WriteAsync(me.Login, "admin.user.create", detail: new { u.Id, u.Login, u.Role });
        return Results.Created($"/api/admin/users/{u.Id}", new { u.Id, u.Login, u.Role });
    }

    private static async Task<IResult> UpdateAsync(int id, UpdateUserRequest req, CurrentAdmin me, AppDb db, Audit audit, UserKicker kicker)
    {
        if (!Roles.IsValid(req.Role)) return Api.BadRequest("invalid_role");
        if (id == me.Id) return Api.BadRequest("cannot_modify_self", "자기 계정의 역할·사용 여부는 바꿀 수 없습니다.");
        var u = await db.AdminUsers.Include(x => x.Permissions).FirstOrDefaultAsync(x => x.Id == id);
        if (u is null) return Api.NotFound();
        u.Role = req.Role!;
        u.Disabled = req.Disabled;
        await db.SaveChangesAsync();
        if (u.Disabled) await kicker.KickAsync(u.Id);
        else await kicker.RefreshAsync(u);
        await audit.WriteAsync(me.Login, "admin.user.update", detail: new { u.Id, u.Login, u.Role, u.Disabled });
        return Results.Ok(new { u.Id, u.Login, u.Role, u.Disabled });
    }

    private static async Task<IResult> ResetPasswordAsync(int id, ResetPasswordRequest req, CurrentAdmin me, AppDb db, Audit audit, UserKicker kicker)
    {
        if (Passwords.Validate(req.NewPassword) is { } err) return Api.BadRequest(err, $"비밀번호는 {Passwords.MinLength}자 이상이어야 합니다.");
        var u = await db.AdminUsers.FindAsync(id);
        if (u is null) return Api.NotFound();
        u.PasswordHash = Passwords.Hash(req.NewPassword!);
        u.MustChangePassword = true;
        Lockout.RegisterSuccess(u);
        await db.SaveChangesAsync();
        await kicker.KickAsync(u.Id);
        await audit.WriteAsync(me.Login, "admin.user.reset_password", detail: new { u.Id, u.Login });
        return Results.NoContent();
    }

    private static async Task<IResult> ResetTotpAsync(int id, CurrentAdmin me, AppDb db, Audit audit, UserKicker kicker)
    {
        var u = await db.AdminUsers.FindAsync(id);
        if (u is null) return Api.NotFound();
        u.TotpSecretProtected = null;
        u.TotpLastStep = 0;
        await db.SaveChangesAsync();
        await kicker.KickAsync(u.Id);
        await audit.WriteAsync(me.Login, "admin.user.reset_totp", detail: new { u.Id, u.Login });
        return Results.NoContent();
    }

    private static async Task<IResult> UnlockAsync(int id, CurrentAdmin me, AppDb db, Audit audit)
    {
        var u = await db.AdminUsers.FindAsync(id);
        if (u is null) return Api.NotFound();
        Lockout.RegisterSuccess(u);
        await db.SaveChangesAsync();
        await audit.WriteAsync(me.Login, "admin.user.unlock", detail: new { u.Id, u.Login });
        return Results.NoContent();
    }

    private static async Task<IResult> SetPermissionsAsync(
        int id, List<PermissionDto>? req, CurrentAdmin me, AppDb db, Audit audit, UserKicker kicker)
    {
        if (req is null || req.Count > 1000) return Api.BadRequest("invalid_request");
        var u = await db.AdminUsers.Include(x => x.Permissions).FirstOrDefaultAsync(x => x.Id == id);
        if (u is null) return Api.NotFound();
        var grants = req.Select(p => new Grant(p.Scope, p.ScopeId, p.Level)).Distinct().ToList();
        if (!grants.All(Rbac.IsValidGrant)) return Api.BadRequest("invalid_permission");
        var customerIds = grants.Where(g => g.Scope == Rbac.ScopeCustomer).Select(g => g.ScopeId).ToList();
        var siteIds = grants.Where(g => g.Scope == Rbac.ScopeSite).Select(g => g.ScopeId).ToList();
        if (await db.Customers.CountAsync(c => customerIds.Contains(c.Id)) != customerIds.Distinct().Count()
            || await db.Sites.CountAsync(s => siteIds.Contains(s.Id)) != siteIds.Distinct().Count())
            return Api.BadRequest("invalid_scope_id");

        u.Permissions.Clear();
        u.Permissions.AddRange(grants.Select(g => new Permission { Scope = g.Scope, ScopeId = g.ScopeId, Level = g.Level }));
        await db.SaveChangesAsync();
        await kicker.RefreshAsync(u);
        await audit.WriteAsync(me.Login, "admin.user.permissions", detail: new { u.Id, u.Login, permissions = grants });
        return Results.Ok(grants.Select(g => new PermissionDto(g.Scope, g.ScopeId, g.Level)));
    }
}

/// <summary>Applies account changes to live connections: revoke tokens, close consoles, end sessions, refresh grants.</summary>
public sealed class UserKicker(AdminTokenStore tokens, ConsoleRegistry consoles, SessionManager sessions)
{
    public async Task KickAsync(int userId)
    {
        tokens.RevokeUser(userId);
        await sessions.EndForUserAsync(userId, "revoked");
        await Task.WhenAll(consoles.ForUser(userId).Select(c => c.Conn.CloseAsync(WebSocketCloseStatus.PolicyViolation, "revoked")));
    }

    /// <summary>Applies new role/grants to open consoles and ends relay sessions they no longer allow.</summary>
    public async Task RefreshAsync(AdminUser u)
    {
        var grants = u.Permissions.Select(p => new Grant(p.Scope, p.ScopeId, p.Level)).ToList();
        foreach (var c in consoles.ForUser(u.Id))
        {
            c.IsAdmin = u.Role == Roles.Admin;
            c.Grants = grants;
        }
        await sessions.ReauthorizeAsync();
    }

    /// <summary>Ends relay sessions and closes consoles whose admin token is no longer valid (logout, password change, expiry).</summary>
    public async Task DropInvalidTokensAsync()
    {
        await sessions.EndWithInvalidTokenAsync(tokens);
        await Task.WhenAll(consoles.All.Where(c => tokens.ValidateHash(c.TokenHash, touch: false) is null)
            .Select(c => c.Conn.CloseAsync(WebSocketCloseStatus.PolicyViolation, "token_expired")));
    }
}
