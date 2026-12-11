using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record CustomerRequest(string? Name);
public sealed record SiteRequest(int CustomerId, string? Name);
public sealed record DeviceUpdateRequest(string? Name, int SiteId, string? Line);
public sealed record EnrollCodeRequest(int SiteId, int? ExpiresHours);

/// <summary>SV-07 / SV-03: customers, sites, devices, enrollment codes. Admin role only.</summary>
public static class AdminOrgEndpoints
{
    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/customers", async (AppDb db) =>
            Results.Ok(await db.Customers.OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync()));
        admin.MapPost("/customers", CreateCustomerAsync);
        admin.MapPut("/customers/{id:int}", UpdateCustomerAsync);
        admin.MapDelete("/customers/{id:int}", DeleteCustomerAsync);

        admin.MapGet("/sites", async (AppDb db) =>
            Results.Ok(await db.Sites.OrderBy(s => s.Name).Select(s => new { s.Id, s.CustomerId, s.Name }).ToListAsync()));
        admin.MapPost("/sites", CreateSiteAsync);
        admin.MapPut("/sites/{id:int}", UpdateSiteAsync);
        admin.MapDelete("/sites/{id:int}", DeleteSiteAsync);

        admin.MapPut("/devices/{id:guid}", UpdateDeviceAsync);
        admin.MapPost("/devices/{id:guid}/revoke", RevokeDeviceAsync);
        admin.MapPost("/devices/{id:guid}/reset-hardware", ResetHardwareAsync);
        admin.MapDelete("/devices/{id:guid}", DeleteDeviceAsync);

        admin.MapGet("/enroll-codes", ListEnrollCodesAsync);
        admin.MapPost("/enroll-codes", CreateEnrollCodeAsync);
        admin.MapDelete("/enroll-codes/{id:int}", DeleteEnrollCodeAsync);
    }

    /// <summary>Saves with its audit row in one transaction (fail-closed); a unique-key/FK violation → 409 <paramref name="code"/>.</summary>
    internal static async Task<IResult?> SaveOrConflictAsync(
        AppDb db, string code, Audit audit, string actor, string action, Guid? deviceId, Func<object?> detail, Func<Task>? alsoInTransaction = null)
    {
        try
        {
            await audit.SaveAuditedAsync(db, actor, action, deviceId, detail, alsoInTransaction);
            return null;
        }
        catch (DbUpdateException)
        {
            return Api.Conflict(code);
        }
    }

    private static async Task<IResult> CreateCustomerAsync(CustomerRequest req, CurrentAdmin me, AppDb db, Audit audit)
    {
        if (!Api.IsValidName(req.Name)) return Api.BadRequest("invalid_name");
        var c = new Customer { Name = req.Name!.Trim() };
        db.Customers.Add(c);
        if (await SaveOrConflictAsync(db, "name_taken", audit, me.Login, "admin.customer.create", null, () => new { c.Id, c.Name }) is { } err) return err;
        return Results.Created($"/api/admin/customers/{c.Id}", new { c.Id, c.Name });
    }

    private static async Task<IResult> UpdateCustomerAsync(int id, CustomerRequest req, CurrentAdmin me, AppDb db, Audit audit)
    {
        if (!Api.IsValidName(req.Name)) return Api.BadRequest("invalid_name");
        var c = await db.Customers.FindAsync(id);
        if (c is null) return Api.NotFound();
        c.Name = req.Name!.Trim();
        if (await SaveOrConflictAsync(db, "name_taken", audit, me.Login, "admin.customer.update", null, () => new { c.Id, c.Name }) is { } err) return err;
        return Results.Ok(new { c.Id, c.Name });
    }

    private static async Task<IResult> DeleteCustomerAsync(int id, CurrentAdmin me, AppDb db, Audit audit)
    {
        var c = await db.Customers.FindAsync(id);
        if (c is null) return Api.NotFound();
        if (await db.Sites.AnyAsync(s => s.CustomerId == id)) return Api.Conflict("has_children", "사이트가 남아 있어 삭제할 수 없습니다.");
        db.Customers.Remove(c);
        if (await SaveOrConflictAsync(db, "has_children", audit, me.Login, "admin.customer.delete", null, () => new { c.Id, c.Name },
                () => db.Permissions.Where(p => p.Scope == Rbac.ScopeCustomer && p.ScopeId == id).ExecuteDeleteAsync()) is { } err)
            return err;
        return Results.NoContent();
    }

    private static async Task<IResult> CreateSiteAsync(SiteRequest req, CurrentAdmin me, AppDb db, Audit audit)
    {
        if (!Api.IsValidName(req.Name)) return Api.BadRequest("invalid_name");
        if (!await db.Customers.AnyAsync(c => c.Id == req.CustomerId)) return Api.BadRequest("invalid_customer");
        var s = new Site { CustomerId = req.CustomerId, Name = req.Name!.Trim() };
        db.Sites.Add(s);
        if (await SaveOrConflictAsync(db, "name_taken", audit, me.Login, "admin.site.create", null, () => new { s.Id, s.CustomerId, s.Name }) is { } err)
            return err;
        return Results.Created($"/api/admin/sites/{s.Id}", new { s.Id, s.CustomerId, s.Name });
    }

    private static async Task<IResult> UpdateSiteAsync(
        int id, SiteRequest req, CurrentAdmin me, AppDb db, Audit audit, Presence presence, SessionManager sessions)
    {
        if (!Api.IsValidName(req.Name)) return Api.BadRequest("invalid_name");
        var s = await db.Sites.FindAsync(id);
        if (s is null) return Api.NotFound();
        if (!await db.Customers.AnyAsync(c => c.Id == req.CustomerId)) return Api.BadRequest("invalid_customer");
        s.CustomerId = req.CustomerId;
        s.Name = req.Name!.Trim();
        if (await SaveOrConflictAsync(db, "name_taken", audit, me.Login, "admin.site.update", null, () => new { s.Id, s.CustomerId, s.Name }) is { } err)
            return err;
        foreach (var deviceId in await db.Devices.Where(d => d.SiteId == id).Select(d => d.Id).ToListAsync())
            presence.UpdatePlacement(deviceId, id, s.CustomerId);
        await sessions.ReauthorizeAsync();
        return Results.Ok(new { s.Id, s.CustomerId, s.Name });
    }

    private static async Task<IResult> DeleteSiteAsync(int id, CurrentAdmin me, AppDb db, Audit audit)
    {
        var s = await db.Sites.FindAsync(id);
        if (s is null) return Api.NotFound();
        if (await db.Devices.AnyAsync(d => d.SiteId == id)) return Api.Conflict("has_children", "장비가 남아 있어 삭제할 수 없습니다.");
        db.Sites.Remove(s);
        if (await SaveOrConflictAsync(db, "has_children", audit, me.Login, "admin.site.delete", null, () => new { s.Id, s.Name },
                () => db.Permissions.Where(p => p.Scope == Rbac.ScopeSite && p.ScopeId == id).ExecuteDeleteAsync()) is { } err)
            return err;
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateDeviceAsync(
        Guid id, DeviceUpdateRequest req, CurrentAdmin me, AppDb db, Audit audit, Presence presence, Notifier notifier, SessionManager sessions)
    {
        if (!Api.IsValidName(req.Name) || (req.Line?.Length ?? 0) > 100) return Api.BadRequest("invalid_name");
        var d = await db.Devices.FindAsync(id);
        if (d is null) return Api.NotFound();
        var site = await db.Sites.FindAsync(req.SiteId);
        if (site is null) return Api.BadRequest("invalid_site");
        d.Name = req.Name!.Trim();
        d.SiteId = site.Id;
        d.Line = req.Line?.Trim() ?? "";
        await audit.SaveAuditedAsync(db, me.Login, "admin.device.update", id, () => new { d.Name, d.SiteId, d.Line });
        presence.UpdatePlacement(id, site.Id, site.CustomerId);
        await sessions.ReauthorizeAsync();
        notifier.DeviceChanged(id);
        return Results.Ok(new { d.Id, d.Name, d.SiteId, d.Line });
    }

    private static async Task<IResult> RevokeDeviceAsync(
        Guid id, CurrentAdmin me, AppDb db, Audit audit, Presence presence, SessionManager sessions, Notifier notifier)
    {
        var d = await db.Devices.FindAsync(id);
        if (d is null) return Api.NotFound();
        d.Revoked = true;
        d.TokenHash = "";
        await audit.SaveAuditedAsync(db, me.Login, "device.revoke", id, () => new { d.Name });
        await DisconnectAsync(id, presence, sessions, notifier);
        return Results.NoContent();
    }

    /// <summary>
    /// Forgets the pinned hardware id (legitimate mainboard replacement) and clears the conflict flag: the next agent
    /// that connects pins its own. The clone shares the device token (revoking it revokes both), so power it off or
    /// uninstall its agent first, or the clone may win the race.
    /// </summary>
    private static async Task<IResult> ResetHardwareAsync(Guid id, CurrentAdmin me, AppDb db, Audit audit, Presence presence, Notifier notifier)
    {
        var d = await db.Devices.FindAsync(id);
        if (d is null) return Api.NotFound();
        var previous = d.HardwareId;
        d.HardwareId = null;
        await audit.SaveAuditedAsync(db, me.Login, "admin.device.reset_hardware", id, () => new { d.Name, previous });
        presence.ClearHardwareConflict(id);
        notifier.DeviceChanged(id);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteDeviceAsync(
        Guid id, CurrentAdmin me, AppDb db, Audit audit, Presence presence, SessionManager sessions, Notifier notifier)
    {
        var d = await db.Devices.FindAsync(id);
        if (d is null) return Api.NotFound();
        db.Devices.Remove(d);
        await audit.SaveAuditedAsync(db, me.Login, "admin.device.delete", id, () => new { d.Name });
        await DisconnectAsync(id, presence, sessions, notifier);
        presence.Forget(id);
        return Results.NoContent();
    }

    private static async Task DisconnectAsync(Guid id, Presence presence, SessionManager sessions, Notifier notifier)
    {
        await sessions.EndForDeviceAsync(id, "revoked");
        var agent = presence.Get(id)?.Agent;
        if (agent is not null)
        {
            presence.Disconnect(id, agent);
            await agent.CloseAsync(WebSocketCloseStatus.PolicyViolation, "revoked");
            agent.Abort(); // do not keep reading from an agent that ignores the close frame
        }
        notifier.DeviceChanged(id);
    }

    private static async Task<IResult> ListEnrollCodesAsync(AppDb db) =>
        Results.Ok(await db.EnrollCodes.OrderByDescending(e => e.CreatedAt).Select(e => new
        {
            e.Id, e.SiteId, siteName = e.Site!.Name, customerName = e.Site.Customer!.Name,
            e.CreatedAt, e.CreatedBy, e.ExpiresAt, e.UsedAt, e.UsedByDeviceId,
        }).ToListAsync());

    private static async Task<IResult> CreateEnrollCodeAsync(EnrollCodeRequest req, CurrentAdmin me, AppDb db, Audit audit, TimeProvider clock)
    {
        var hours = req.ExpiresHours ?? 24;
        if (hours is < 1 or > 720) return Api.BadRequest("invalid_expiry", "유효 시간은 1~720시간입니다.");
        if (!await db.Sites.AnyAsync(s => s.Id == req.SiteId)) return Api.BadRequest("invalid_site");
        var code = EnrollCodes.Generate();
        var now = clock.GetUtcNow();
        var entity = new EnrollCode
        {
            CodeHash = Tokens.Hash(EnrollCodes.Normalize(code)), SiteId = req.SiteId,
            CreatedAt = now, CreatedBy = me.Login, ExpiresAt = now.AddHours(hours),
        };
        db.EnrollCodes.Add(entity);
        await audit.SaveAuditedAsync(db, me.Login, "admin.enroll_code.create", null, () => new { entity.Id, entity.SiteId, entity.ExpiresAt });
        return Results.Ok(new { entity.Id, code, entity.ExpiresAt });
    }

    private static async Task<IResult> DeleteEnrollCodeAsync(int id, CurrentAdmin me, AppDb db, Audit audit)
    {
        var code = await db.EnrollCodes.FindAsync(id);
        if (code is null) return Api.NotFound();
        db.EnrollCodes.Remove(code);
        await audit.SaveAuditedAsync(db, me.Login, "admin.enroll_code.delete", null, () => new { id });
        return Results.NoContent();
    }
}

public static class EnrollCodes
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O/1/I

    /// <summary>12 random symbols (60 bits) shown as XXXX-XXXX-XXXX.</summary>
    public static string Generate()
    {
        var chars = Enumerable.Range(0, 12).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray();
        var s = new string(chars);
        return $"{s[..4]}-{s[4..8]}-{s[8..]}";
    }

    public static string Normalize(string code) =>
        new(code.Where(c => c != '-' && !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant).ToArray());
}
