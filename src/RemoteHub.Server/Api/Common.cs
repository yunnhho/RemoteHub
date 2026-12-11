using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public static class Api
{
    /// <summary>All errors: <c>{ "error": "&lt;code&gt;", "message": "..." }</c>. Never includes exception details.</summary>
    public static IResult Error(int status, string code, string? message = null) =>
        Results.Json(new { error = code, message = message ?? code }, statusCode: status);

    public static IResult BadRequest(string code, string? message = null) => Error(400, code, message);
    public static IResult NotFound() => Error(404, "not_found");
    public static IResult Conflict(string code, string? message = null) => Error(409, code, message);

    public static bool IsValidName(string? name, int max = 200) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= max;
}

/// <summary>The authenticated admin of the current request. Bound from HttpContext.Items by the auth filter.</summary>
public sealed record CurrentAdmin(int Id, string Login, string Role, bool MustChangePassword, IReadOnlyList<Grant> Grants, string Token)
{
    private const string ItemKey = "RemoteHub.CurrentAdmin";

    public bool IsAdmin => Role == Roles.Admin;
    public AccessLevel LevelFor(int siteId, int customerId) => Rbac.Resolve(IsAdmin, Grants, siteId, customerId);

    public static ValueTask<CurrentAdmin?> BindAsync(HttpContext ctx) =>
        ValueTask.FromResult(ctx.Items[ItemKey] as CurrentAdmin);

    /// <summary>Validates the bearer token (sliding) and reloads the user so disable/role changes apply immediately.</summary>
    public static async Task<CurrentAdmin?> AuthenticateAsync(HttpContext ctx, bool touch = true)
    {
        var token = Tokens.FromHeader(ctx.Request.Headers.Authorization, "Bearer");
        var tokens = ctx.RequestServices.GetRequiredService<AdminTokenStore>();
        var userId = tokens.Validate(token, touch);
        if (userId is null || token is null) return null;
        var db = ctx.RequestServices.GetRequiredService<AppDb>();
        var user = await db.AdminUsers.AsNoTracking().Include(u => u.Permissions).FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null || user.Disabled)
        {
            tokens.Revoke(token);
            return null;
        }
        var me = new CurrentAdmin(user.Id, user.Login, user.Role, user.MustChangePassword,
            user.Permissions.Select(p => new Grant(p.Scope, p.ScopeId, p.Level)).ToList(), token);
        ctx.Items[ItemKey] = me;
        return me;
    }
}

/// <summary>Marks endpoints usable while a password change is still pending.</summary>
public sealed class AllowPendingPasswordChange
{
    public static readonly AllowPendingPasswordChange Instance = new();
}

public sealed class RequireAdminTokenMetadata
{
    public static readonly RequireAdminTokenMetadata Instance = new();
}

public sealed class RequireAdminRoleMetadata
{
    public static readonly RequireAdminRoleMetadata Instance = new();
}

/// <summary>
/// Bearer auth for endpoints tagged by <see cref="AuthFilters.RequireAdminToken"/>. Runs as middleware (after routing,
/// before parameter binding) so handlers can take a non-null <see cref="CurrentAdmin"/>.
/// </summary>
public static class AuthFilters
{
    public static RouteGroupBuilder RequireAdminToken(this RouteGroupBuilder group) =>
        group.WithMetadata(RequireAdminTokenMetadata.Instance);

    public static RouteGroupBuilder RequireAdminRole(this RouteGroupBuilder group) =>
        group.WithMetadata(RequireAdminRoleMetadata.Instance);

    public static IApplicationBuilder UseAdminAuth(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var metadata = ctx.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<RequireAdminTokenMetadata>() is null)
        {
            await next(ctx);
            return;
        }
        var me = await CurrentAdmin.AuthenticateAsync(ctx);
        IResult? denied =
            me is null ? Api.Error(401, "unauthorized")
            : me.MustChangePassword && metadata.GetMetadata<AllowPendingPasswordChange>() is null ? Api.Error(403, "password_change_required")
            : metadata.GetMetadata<RequireAdminRoleMetadata>() is not null && !me.IsAdmin ? Api.Error(403, "forbidden")
            : null;
        if (denied is not null) await denied.ExecuteAsync(ctx);
        else await next(ctx);
    });
}

/// <summary>
/// Cloned-PC detection (#7): the agent sends a hardware fingerprint (SHA-256 hex of SMBIOS UUID + BIOS serial) with
/// its /ws/agent handshake. The first one seen is pinned to the device; a different one is refused.
/// </summary>
public static class HardwareIds
{
    public const string Header = "X-RemoteHub-Hardware-Id";

    /// <summary>Upper-case 64-hex fingerprint, or null when absent/malformed (older agent, unreadable firmware: no check).</summary>
    public static string? FromHeader(HttpContext ctx)
    {
        var v = ctx.Request.Headers[Header].ToString().Trim();
        return v.Length == 64 && v.All(Uri.IsHexDigit) ? v.ToUpperInvariant() : null;
    }

    /// <summary>Pins <paramref name="hardwareId"/> when the device has none yet; true when it matches the pinned value.</summary>
    public static async Task<bool> PinOrMatchAsync(AppDb db, Device device, string hardwareId)
    {
        if (device.HardwareId is null)
        {
            // Conditional: two clones connecting at once must not both pin.
            if (await db.Devices.Where(d => d.Id == device.Id && d.HardwareId == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.HardwareId, hardwareId)) == 1)
                return true;
            device.HardwareId = await db.Devices.Where(d => d.Id == device.Id).Select(d => d.HardwareId).SingleAsync();
        }
        return string.Equals(device.HardwareId, hardwareId, StringComparison.OrdinalIgnoreCase);
    }
}

public static class DeviceAuth
{
    /// <summary>The non-revoked device owning the "Authorization: Device &lt;token&gt;" header, with Site loaded.</summary>
    public static async Task<Device?> FindAsync(AppDb db, HttpContext ctx)
    {
        var token = Tokens.FromHeader(ctx.Request.Headers.Authorization, "Device");
        if (token is null) return null;
        var hash = Tokens.Hash(token);
        return await db.Devices.Include(d => d.Site).FirstOrDefaultAsync(d => d.TokenHash == hash && !d.Revoked);
    }
}
