using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record CustomerRequest(string? Name);
/// <param name="CustomerId">0 = no group.</param>
public sealed record DeviceUpdateRequest(string? Name, int CustomerId);
/// <inheritdoc cref="DeviceUpdateRequest"/>
public sealed record EnrollCodeRequest(int CustomerId, string? DeviceName, int? ExpiresHours);

/// <summary>SV-07 / SV-03: groups ("customers"), devices, enrollment codes. Admin role only.</summary>
public static class AdminOrgEndpoints
{
    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/customers", async (AppDb db) =>
            Results.Ok(await db.Customers.OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync()));
        admin.MapPost("/customers", CreateCustomerAsync);
        admin.MapPut("/customers/{id:int}", UpdateCustomerAsync);
        admin.MapDelete("/customers/{id:int}", DeleteCustomerAsync);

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

    /// <summary>Its devices and unused enroll codes stay, without a group.</summary>
    private static async Task<IResult> DeleteCustomerAsync(
        int id, CurrentAdmin me, AppDb db, Audit audit, Notifier notifier, SessionManager sessions, AgentPush push)
    {
        var c = await db.Customers.FindAsync(id);
        if (c is null) return Api.NotFound();
        var devices = await db.Devices.Where(d => d.CustomerId == id).Select(d => new { d.Id, d.Name }).ToListAsync();
        db.Customers.Remove(c); // the foreign keys set CustomerId to null
        await audit.SaveAuditedAsync(db, me.Login, "admin.customer.delete", null, () => new { c.Id, c.Name, devices = devices.Count },
            () => db.Permissions.Where(p => p.Scope == Rbac.ScopeCustomer && p.ScopeId == id).ExecuteDeleteAsync());
        await sessions.ReauthorizeAsync();
        foreach (var d in devices) notifier.DeviceMoved(d.Id, Rbac.NoGroup, d.Name);
        await push.OfferToAllAsync(); // a release may target the PCs without a group
        return Results.NoContent();
    }

    internal static IResult UnknownGroup => Api.BadRequest("invalid_customer", "그룹을 찾을 수 없습니다. 목록을 새로고침하세요.");
    private static async Task<bool> GroupExistsAsync(AppDb db, int id) => id == Rbac.NoGroup || await db.Customers.AnyAsync(c => c.Id == id);
    private static int? ToColumn(int groupId) => groupId == Rbac.NoGroup ? null : groupId;

    private static async Task<IResult> UpdateDeviceAsync(
        Guid id, DeviceUpdateRequest req, CurrentAdmin me, AppDb db, Audit audit, Notifier notifier, SessionManager sessions,
        Presence presence, AgentPush push)
    {
        if (!Api.IsValidName(req.Name)) return Api.BadRequest("invalid_name");
        var d = await db.Devices.FindAsync(id);
        if (d is null) return Api.NotFound();
        if (!await GroupExistsAsync(db, req.CustomerId)) return UnknownGroup;
        d.Name = req.Name!.Trim();
        var moved = d.CustomerId != ToColumn(req.CustomerId);
        d.CustomerId = ToColumn(req.CustomerId);
        if (await SaveOrConflictAsync(db, "name_taken", audit, me.Login, "admin.device.update", id, () => new { d.Name, d.CustomerId }) is { } err)
            return await GroupExistsAsync(db, req.CustomerId) ? err : UnknownGroup; // the group may have been deleted just now
        await sessions.ReauthorizeAsync();
        notifier.DeviceMoved(id, req.CustomerId, d.Name);
        if (moved && presence.Get(id) is { } state) await push.OfferLatestAsync(state); // a release may target the new group
        return Results.Ok(new { d.Id, d.Name, req.CustomerId });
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
        notifier.DeviceRemoved(id);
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
            e.Id, customerId = e.CustomerId ?? Rbac.NoGroup, customerName = e.Customer == null ? "" : e.Customer.Name, e.DeviceName,
            e.CreatedAt, e.CreatedBy, e.ExpiresAt, e.UsedAt, e.UsedByDeviceId,
        }).ToListAsync());

    private static async Task<IResult> CreateEnrollCodeAsync(EnrollCodeRequest req, CurrentAdmin me, AppDb db, Audit audit, TimeProvider clock)
    {
        var hours = req.ExpiresHours ?? 24;
        if (hours is < 1 or > 720) return Api.BadRequest("invalid_expiry", "유효 시간은 1~720시간입니다.");
        if (!Api.IsValidName(req.DeviceName)) return Api.BadRequest("invalid_name", "장비 이름을 입력하세요.");
        if (!await GroupExistsAsync(db, req.CustomerId)) return UnknownGroup;
        var name = req.DeviceName!.Trim();
        var now = clock.GetUtcNow();
        // ponytail: checked, not locked: two admins racing for one name both get a code; the second enrollment then fails with name_taken.
        // A revoked device does not hold its name: the new code enrolls that same device again (AgentEndpoints.EnrollAsync).
        if (await db.Devices.AnyAsync(d => d.Name == name && !d.Revoked))
            return Api.Conflict("name_taken", "이미 등록된 장비 이름입니다. 같은 이름으로 다시 등록하려면 먼저 그 장비의 인증을 폐기하거나 장비를 삭제하세요.");
        if (await db.EnrollCodes.AnyAsync(e => e.DeviceName == name && e.UsedAt == null && e.ExpiresAt > now))
            return Api.Conflict("name_taken", "이 장비 이름으로 발급한 미사용 등록 코드가 있습니다. 그 코드를 쓰거나, 삭제한 뒤 다시 발급하세요.");
        var code = EnrollCodes.Generate();
        var entity = new EnrollCode
        {
            CodeHash = Tokens.Hash(EnrollCodes.Normalize(code)), CustomerId = ToColumn(req.CustomerId), DeviceName = name,
            CreatedAt = now, CreatedBy = me.Login, ExpiresAt = now.AddHours(hours),
        };
        db.EnrollCodes.Add(entity);
        await audit.SaveAuditedAsync(db, me.Login, "admin.enroll_code.create", null,
            () => new { entity.Id, entity.CustomerId, entity.DeviceName, entity.ExpiresAt });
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
