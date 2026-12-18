using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record RolloutRequest(int RolloutPercent);
public sealed record SettingsRequest(string? AgentProtectionPassword);

/// <summary>Audit query, agent releases (AG-06), global settings (AG-07). Admin role only.</summary>
public static class AdminSystemEndpoints
{
    public const long MaxPackageBytes = 256L * 1024 * 1024;

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/audit", QueryAuditAsync);
        admin.MapGet("/releases", async (AppDb db) => Results.Ok(await db.AgentReleases.OrderByDescending(r => r.CreatedAt)
            .Select(r => new { r.Id, r.Version, r.Size, r.Sha256, r.RolloutPercent, r.CreatedAt }).ToListAsync()));
        admin.MapPost("/releases", CreateReleaseAsync);
        admin.MapPut("/releases/{id:int}", UpdateReleaseAsync);
        admin.MapGet("/settings", async (AppDb db) => Results.Ok(new
        {
            agentProtectionPasswordSet = await db.Settings.AnyAsync(s => s.Key == AgentPush.ProtectionHashKey && s.Value != ""),
        }));
        admin.MapPut("/settings", UpdateSettingsAsync);
    }

    private static async Task<IResult> QueryAuditAsync(
        AppDb db, DateTimeOffset? from, DateTimeOffset? to, Guid? deviceId, string? deviceName, string? actor, string? action, int? skip, int? take)
    {
        var size = take ?? 100;
        if (size is < 1 or > 500 || skip is < 0) return Api.BadRequest("invalid_paging", "take는 1~500입니다.");
        var q = db.AuditLogs.AsNoTracking();
        if (from is not null) q = q.Where(a => a.At >= from);
        if (to is not null) q = q.Where(a => a.At < to);
        if (deviceId is not null) q = q.Where(a => a.DeviceId == deviceId);
        if (!string.IsNullOrEmpty(deviceName)) q = q.Where(a => db.Devices.Any(d => d.Id == a.DeviceId && d.Name.Contains(deviceName)));
        if (!string.IsNullOrEmpty(actor)) q = q.Where(a => a.Actor == actor);
        if (!string.IsNullOrEmpty(action))
            q = action.EndsWith('*') ? q.Where(a => a.Action.StartsWith(action.TrimEnd('*'))) : q.Where(a => a.Action == action);
        var rows = await q.OrderByDescending(a => a.Id).Skip(skip ?? 0).Take(size)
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
        if (!int.TryParse(form["rolloutPercent"], out var percent) || percent is < 0 or > 100) return Api.BadRequest("invalid_rollout");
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
            Signature = signature, RolloutPercent = percent, CreatedAt = clock.GetUtcNow(),
        };
        db.AgentReleases.Add(release);
        if (await AdminOrgEndpoints.SaveOrConflictAsync(db, "version_exists", audit, me.Login, "admin.release.create", null,
                () => new { release.Id, release.Version, release.Sha256, release.RolloutPercent }) is { } err)
            return err;
        await push.OfferToAllAsync();
        return Results.Created($"/api/admin/releases/{release.Id}",
            new { release.Id, release.Version, release.Size, release.Sha256, release.RolloutPercent, release.CreatedAt });
    }

    private static bool IsBase64(string s)
    {
        if (s.Length == 0) return false;
        var buffer = new byte[s.Length];
        return Convert.TryFromBase64String(s, buffer, out var n) && n > 0;
    }

    private static async Task<IResult> UpdateReleaseAsync(int id, RolloutRequest req, CurrentAdmin me, AppDb db, Audit audit, AgentPush push)
    {
        if (req.RolloutPercent is < 0 or > 100) return Api.BadRequest("invalid_rollout");
        if (!await db.AgentReleases.AnyAsync(r => r.Id == id)) return Api.NotFound();
        await audit.SaveAuditedAsync(db, me.Login, "admin.release.update", null, () => new { id, req.RolloutPercent },
            () => db.AgentReleases.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.RolloutPercent, req.RolloutPercent)));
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
