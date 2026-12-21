using System.Data;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Protocol;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Api;

public sealed record EnrollRequest(string? Code, string? MachineName, string? Os);
public sealed record EnrollResponse(Guid DeviceId, string DeviceToken);

/// <summary>Agent REST: enrollment (AG-05/SV-03), update package download (AG-06), thumbnail upload (CO-02).</summary>
public static class AgentEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/agent/enroll", EnrollAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        api.MapGet("/agent/releases/{version}/package", DownloadPackageAsync);
        api.MapPost("/agent/thumbnails", UploadThumbnailsAsync);
    }

    private static async Task<IResult> EnrollAsync(EnrollRequest req, AppDb db, Audit audit, TimeProvider clock, Presence presence, Notifier notifier)
    {
        if (string.IsNullOrWhiteSpace(req.Code) || req.Code.Length > 64 || !Api.IsValidName(req.MachineName) || (req.Os?.Length ?? 0) > 300)
            return Api.BadRequest("invalid_request");
        var hash = Tokens.Hash(EnrollCodes.Normalize(req.Code));
        var now = clock.GetUtcNow();
        var code = await db.EnrollCodes.AsNoTracking().FirstOrDefaultAsync(e => e.CodeHash == hash);
        if (code is null || code.UsedAt is not null || code.ExpiresAt <= now)
        {
            await audit.WriteAsync("agent:" + req.MachineName!.Trim(), "device.enroll_failed",
                detail: new { reason = code is null ? "unknown_code" : code.UsedAt is not null ? "used" : "expired" });
            return Api.Error(401, "invalid_code", "등록 코드가 올바르지 않거나 만료되었습니다.");
        }

        var token = Tokens.New();
        // A code for a revoked device's name brings that device back, keeping its line and audit history.
        var revoked = await db.Devices.FirstOrDefaultAsync(d => d.Name == code.DeviceName && d.Revoked);
        var device = revoked ?? new Device { Id = Guid.NewGuid(), Name = code.DeviceName, CreatedAt = now };
        var oldCustomerId = device.CustomerId;
        device.CustomerId = code.CustomerId;
        device.MachineName = req.MachineName!.Trim();
        device.Os = req.Os?.Trim() ?? "";
        device.TokenHash = Tokens.Hash(token);
        device.Revoked = false;
        device.HardwareId = null; // may be another PC: the first connection pins it
        await using var tx = await db.Database.BeginTransactionAsync();
        // Single-use guarantee: only one concurrent request can flip UsedAt from NULL.
        var claimed = await db.EnrollCodes.Where(e => e.Id == code.Id && e.UsedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.UsedAt, now).SetProperty(e => e.UsedByDeviceId, device.Id));
        if (claimed == 0) return Api.Error(401, "invalid_code", "등록 코드가 이미 사용되었습니다.");
        if (revoked is null) db.Devices.Add(device);
        try
        {
            // Two codes for one revoked device: only the first may flip Revoked, or it would hold a token the second overwrote.
            if (revoked is not null && await db.Devices.Where(d => d.Id == device.Id && d.Revoked)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.Revoked, false)) == 0)
                throw new DbUpdateException("the revoked device was enrolled or deleted just now");
            await db.SaveChangesAsync();
        }
        // Unique Name: another device took this name after the code was issued, or the revoked device was deleted just now (the claim rolls back with tx).
        catch (DbUpdateException)
        {
            await audit.WriteAsync("agent:" + device.MachineName, "device.enroll_failed", detail: new { reason = "name_taken", device.Name });
            return Api.Error(409, "name_taken", "이 등록 코드의 장비 이름을 다른 장비가 이미 쓰고 있습니다. 새 등록 코드를 받으세요.");
        }
        await tx.CommitAsync();
        if (revoked is not null)
        {
            presence.ClearHardwareConflict(device.Id);
            // Consoles listing it under the old customer drop it; the agent's first connection adds it under the new one.
            if (oldCustomerId != device.CustomerId) notifier.DeviceRemoved(device.Id, oldCustomerId);
        }
        await audit.WriteAsync("agent:" + device.Name, "device.enroll", device.Id,
            new { device.CustomerId, device.MachineName, device.Os, enrollCodeId = code.Id, reenrolled = revoked is not null });
        return Results.Ok(new EnrollResponse(device.Id, token));
    }

    /// <summary>Streams the MSI straight from the varbinary column (SequentialAccess) instead of loading it into memory.</summary>
    private static async Task<IResult> DownloadPackageAsync(string version, HttpContext ctx, AppDb db)
    {
        if (await DeviceAuth.FindAsync(db, ctx) is null) return Api.Error(401, "unauthorized");
        var release = await db.AgentReleases.Where(r => r.Version == version).Select(r => new { r.Id, r.Size }).FirstOrDefaultAsync();
        if (release is null) return Api.NotFound();
        ctx.Response.ContentLength = release.Size;
        return Results.Stream(async body =>
        {
            var conn = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ctx.RequestAborted);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Package FROM AgentReleases WHERE Id = @id";
                var p = cmd.CreateParameter();
                p.ParameterName = "@id";
                p.Value = release.Id;
                cmd.Parameters.Add(p);
                await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, ctx.RequestAborted);
                if (!await reader.ReadAsync(ctx.RequestAborted)) return;
                await using var package = reader.GetStream(0);
                await package.CopyToAsync(body, ctx.RequestAborted);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }, "application/x-msi", $"RemoteHub.Agent-{version}.msi");
    }

    private static async Task<IResult> UploadThumbnailsAsync(HttpContext ctx, ThumbnailBroker broker)
    {
        var pending = broker.Take(Tokens.FromHeader(ctx.Request.Headers.Authorization, "Session"));
        if (pending is null) return Api.Error(401, "unauthorized");
        if (ctx.Request.ContentLength is > ProtocolInfo.MaxMessageSize) return Api.Error(413, "too_large");

        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
        {
            if (ms.Length + read > ProtocolInfo.MaxMessageSize) return Api.Error(413, "too_large");
            ms.Write(buffer, 0, read);
        }
        ThumbnailResult result;
        try
        {
            result = ThumbnailResult.Parser.ParseFrom(ms.ToArray());
        }
        catch (InvalidProtocolBufferException)
        {
            await broker.DeliverAsync(pending, new ThumbnailResult { Error = new Error { Code = "bad_upload", Message = "썸네일 형식 오류" } });
            return Api.BadRequest("invalid_payload");
        }
        await broker.DeliverAsync(pending, result);
        return Results.NoContent();
    }
}
