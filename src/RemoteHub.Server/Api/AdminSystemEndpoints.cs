using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

/// <summary>Who gets a release. Both missing (an older Console) is refused, never read as "nobody" or "everybody".</summary>
/// <param name="GroupIds">0 = the devices without a group. Empty = nobody. Ignored when AllGroups is true.</param>
public sealed record RolloutRequest(bool? AllGroups, List<int>? GroupIds)
{
    /// <summary>Form fields allGroups ("true"/"false") and groupIds ("0,3"). Null = not readable.</summary>
    public static RolloutRequest? Parse(string? allGroups, string? groupIds)
    {
        if (!bool.TryParse(allGroups, out var all)) return null;
        var ids = new List<int>();
        foreach (var part in (groupIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var id)) return null;
            ids.Add(id);
        }
        return new RolloutRequest(all, ids);
    }
}

/// <summary>Query string of the audit list and its count. An action ending in * matches by prefix.</summary>
public sealed record AuditFilter(DateTimeOffset? From, DateTimeOffset? To, Guid? DeviceId, string? DeviceName, string? Actor, string? Action)
{
    public IQueryable<AuditLog> Apply(AppDb db)
    {
        var q = db.AuditLogs.AsNoTracking();
        if (From is not null) q = q.Where(a => a.At >= From);
        if (To is not null) q = q.Where(a => a.At < To);
        if (DeviceId is not null) q = q.Where(a => a.DeviceId == DeviceId);
        if (!string.IsNullOrEmpty(DeviceName)) q = q.Where(a => db.Devices.Any(d => d.Id == a.DeviceId && d.Name.Contains(DeviceName)));
        if (!string.IsNullOrEmpty(Actor)) q = q.Where(a => a.Actor == Actor);
        if (string.IsNullOrEmpty(Action)) return q;
        var prefix = Action.TrimEnd('*');
        return Action.EndsWith('*') ? q.Where(a => a.Action.StartsWith(prefix)) : q.Where(a => a.Action == Action);
    }
}

public sealed record SettingsRequest(string? AgentProtectionPassword);

/// <summary>Audit query, agent releases (AG-06), global settings (AG-07). Admin role only.</summary>
public static class AdminSystemEndpoints
{
    public const long MaxPackageBytes = 256L * 1024 * 1024;

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/audit", QueryAuditAsync);
        admin.MapGet("/audit/count", async (AppDb db, [AsParameters] AuditFilter filter) => Results.Ok(new { total = await filter.Apply(db).CountAsync() }));
        admin.MapGet("/releases", async (AppDb db) => Results.Ok(await db.AgentReleases.OrderByDescending(r => r.CreatedAt)
            .Select(r => new { r.Id, r.Version, r.Size, r.Sha256, r.AllGroups, r.GroupIds, r.CreatedAt }).ToListAsync()));
        admin.MapPost("/releases", CreateReleaseAsync);
        admin.MapPut("/releases/{id:int}", UpdateReleaseAsync);
        admin.MapGet("/settings", async (AppDb db) => Results.Ok(new
        {
            agentProtectionPasswordSet = await db.Settings.AnyAsync(s => s.Key == AgentPush.ProtectionHashKey && s.Value != ""),
        }));
        admin.MapPut("/settings", UpdateSettingsAsync);
    }

    private static async Task<IResult> QueryAuditAsync(
        AppDb db, [AsParameters] AuditFilter filter, int? skip, int? take)
    {
        var size = take ?? 100;
        if (size is < 1 or > 500 || skip is < 0) return Api.BadRequest("invalid_paging", "take는 1~500입니다.");
        var rows = await filter.Apply(db).OrderByDescending(a => a.Id).Skip(skip ?? 0).Take(size)
            .Select(a => new
            {
                a.Id, a.At, a.Actor, a.DeviceId,
                deviceName = db.Devices.Where(d => d.Id == a.DeviceId).Select(d => d.Name).FirstOrDefault(), // null once deleted
                a.Action, a.Detail,
            }).ToListAsync();
        return Results.Ok(rows);
    }

    private static async Task<IResult> CreateReleaseAsync(
        HttpContext ctx, CurrentAdmin me, AppDb db, Audit audit, AgentPush push, TimeProvider clock, IConfiguration config)
    {
        if (!ctx.Request.HasFormContentType) return Api.BadRequest("invalid_request", "multipart/form-data가 필요합니다.");
        var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = MaxPackageBytes + 1024 * 1024;
        ctx.Features.Set<IFormFeature>(new FormFeature(ctx.Request, new FormOptions { MultipartBodyLengthLimit = MaxPackageBytes }));
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);

        var version = form["version"].ToString().Trim();
        if (!Version.TryParse(version, out _) || version.Length > 50) return Api.BadRequest("invalid_version");
        var (target, targetError) = await ReadTargetAsync(db, RolloutRequest.Parse(form["allGroups"], form["groupIds"]));
        if (targetError is not null) return targetError;
        var signature = form["signature"].ToString().Trim();
        if (!IsBase64(signature)) return Api.BadRequest("invalid_signature");
        var file = form.Files["package"];
        if (file is null || file.Length == 0) return Api.BadRequest("invalid_package");

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ctx.RequestAborted);
        var bytes = ms.ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        // The signature covers "<version>|<sha256>": a signed package cannot be registered under another version label.
        var publicKey = config["Updates:PublicKeyXml"] is { Length: > 0 } key ? key : ReleaseSignature.PublicKeyXml;
        if (!ReleaseSignature.Verify(version, sha256, signature, publicKey))
            return Api.BadRequest("invalid_signature", "서명이 이 버전·패키지와 맞지 않습니다. sign-package.ps1로 같은 버전을 다시 서명하세요.");
        var release = new AgentRelease
        {
            Version = version, Package = bytes, Size = bytes.Length, Sha256 = sha256,
            Signature = signature, AllGroups = target.All, GroupIds = target.GroupIds, CreatedAt = clock.GetUtcNow(),
        };
        db.AgentReleases.Add(release);
        if (await AdminOrgEndpoints.SaveOrConflictAsync(db, "version_exists", audit, me.Login, "admin.release.create", null,
                () => new { release.Id, release.Version, release.Sha256, release.AllGroups, release.GroupIds }) is { } err)
            return err;
        await push.OfferToAllAsync();
        return Results.Created($"/api/admin/releases/{release.Id}",
            new { release.Id, release.Version, release.Size, release.Sha256, release.AllGroups, release.GroupIds, release.CreatedAt });
    }

    /// <summary>Error is set when the target is missing or names a group that does not exist.</summary>
    private static async Task<((bool All, List<int> GroupIds) Target, IResult? Error)> ReadTargetAsync(AppDb db, RolloutRequest? req)
    {
        if (req is { AllGroups: true }) return ((true, []), null);
        if (req?.GroupIds is null) return ((false, []), Api.BadRequest("invalid_rollout", "배포 대상을 읽을 수 없습니다."));
        var ids = req.GroupIds.Distinct().Order().ToList();
        var groups = ids.Where(i => i != Rbac.NoGroup).ToList();
        var known = await db.Customers.CountAsync(c => groups.Contains(c.Id));
        return ((false, ids), known == groups.Count ? null : AdminOrgEndpoints.UnknownGroup);
    }

    private static bool IsBase64(string s)
    {
        if (s.Length == 0) return false;
        var buffer = new byte[s.Length];
        return Convert.TryFromBase64String(s, buffer, out var n) && n > 0;
    }

    private static async Task<IResult> UpdateReleaseAsync(int id, RolloutRequest req, CurrentAdmin me, AppDb db, Audit audit, AgentPush push)
    {
        var (target, targetError) = await ReadTargetAsync(db, req);
        if (targetError is not null) return targetError;
        if (!await db.AgentReleases.AnyAsync(r => r.Id == id)) return Api.NotFound();
        // An older release can only be stopped, e.g. a faulty one while its fix goes to a pilot group first.
        var stops = target is { All: false, GroupIds.Count: 0 };
        if (!stops && await db.AgentReleases.AnyAsync(r => r.Id > id)) return Api.Conflict("not_latest", "이전 버전은 배포를 중지하는 것만 할 수 있습니다. 대상은 가장 최근에 올린 버전만 바꿀 수 있습니다.");
        await audit.SaveAuditedAsync(db, me.Login, "admin.release.update", null, () => new { id, allGroups = target.All, target.GroupIds },
            () => db.AgentReleases.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.AllGroups, target.All).SetProperty(r => r.GroupIds, target.GroupIds)));
        await push.OfferToAllAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateSettingsAsync(SettingsRequest req, CurrentAdmin me, AppDb db, Audit audit, AgentPush push)
    {
        if (req.AgentProtectionPassword is null) return Results.NoContent();
        var clear = req.AgentProtectionPassword.Length == 0;
        if (!clear && Passwords.Validate(req.AgentProtectionPassword) is { } err)
            return Api.BadRequest(err, $"비밀번호는 {Passwords.MinLength}자 이상이어야 합니다.");
        var setting = await db.Settings.FindAsync(AgentPush.ProtectionHashKey);
        if (setting is null) db.Settings.Add(setting = new Setting { Key = AgentPush.ProtectionHashKey });
        setting.Value = clear ? "" : Passwords.Hash(req.AgentProtectionPassword);
        await audit.SaveAuditedAsync(db, me.Login, "admin.settings.update", null, () => new { agentProtectionPassword = clear ? "cleared" : "set" });
        await push.PushConfigToAllAsync();
        return Results.NoContent();
    }
}
