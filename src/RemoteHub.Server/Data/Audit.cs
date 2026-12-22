using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace RemoteHub.Server.Data;

/// <summary>The audit row of an action that must be audited could not be written: the action was not performed.</summary>
public sealed class AuditUnavailableException(string action, Exception inner)
    : Exception("Audit write failed for " + action, inner);

/// <summary>Append-only audit trail. The DB trigger rejects UPDATE, and DELETE unless issued by <see cref="PurgeAsync"/>.</summary>
/// <remarks>Rows written while handling a request also record the caller's address as <c>ip</c> in Detail.</remarks>
public sealed class Audit(IDbContextFactory<AppDb> dbFactory, TimeProvider clock, ILogger<Audit> log, IHttpContextAccessor http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // Shown as is in the admin window: Korean file names must stay readable, not \uXXXX.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Best-effort: a failure is logged and the caller carries on (logins, session ends, telemetry-like rows).</summary>
    public async Task WriteAsync(string actor, string action, Guid? deviceId = null, object? detail = null) =>
        await TryWriteAsync(actor, action, deviceId, detail);

    /// <summary>
    /// For actions that must not happen unaudited (session start, power, SAS, file writes): false when the row could
    /// not be written, and the caller refuses the action ("audit_unavailable").
    /// </summary>
    public async Task<bool> TryWriteAsync(string actor, string action, Guid? deviceId = null, object? detail = null)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.AuditLogs.Add(Entry(actor, action, deviceId, detail));
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Audit write failed: {Action} by {Actor} device {DeviceId}", action, actor, deviceId);
            return false;
        }
    }

    /// <summary>
    /// Admin changes: saves <paramref name="db"/>'s pending changes, runs <paramref name="alsoInTransaction"/> (bulk
    /// updates/deletes) and writes the audit row in one transaction, so a change never commits without its audit row.
    /// <paramref name="detail"/> is evaluated after the save (generated ids are set).
    /// A failing save throws as usual (callers map unique-key conflicts); a failing audit write rolls everything back
    /// and throws <see cref="AuditUnavailableException"/> (HTTP 503 "audit_unavailable").
    /// </summary>
    public async Task SaveAuditedAsync(
        AppDb db, string actor, string action, Guid? deviceId, Func<object?> detail, Func<Task>? alsoInTransaction = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        if (alsoInTransaction is not null) await alsoInTransaction();
        try
        {
            db.AuditLogs.Add(Entry(actor, action, deviceId, detail()));
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Audit write failed, change rolled back: {Action} by {Actor} device {DeviceId}", action, actor, deviceId);
            throw new AuditUnavailableException(action, ex);
        }
        await tx.CommitAsync();
    }

    /// <summary>Whether a row of this device has <paramref name="detailPart"/> in its Detail JSON.</summary>
    public async Task<bool> ExistsAsync(Guid deviceId, string action, string detailPart)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.AuditLogs.AnyAsync(a => a.DeviceId == deviceId && a.Action == action && a.Detail.Contains(detailPart));
    }

    private AuditLog Entry(string actor, string action, Guid? deviceId, object? detail) => new()
    {
        At = clock.GetUtcNow(),
        Actor = actor.Length <= 100 ? actor : actor[..100],
        Action = action,
        DeviceId = deviceId,
        Detail = DetailJson(detail),
    };

    private string DetailJson(object? detail)
    {
        var ip = http.HttpContext?.Connection.RemoteIpAddress;
        if (ip is null) return detail is null ? "{}" : JsonSerializer.Serialize(detail, Json);
        var node = detail is null ? new JsonObject() : JsonSerializer.SerializeToNode(detail, Json) as JsonObject ?? new JsonObject { ["value"] = JsonSerializer.SerializeToNode(detail, Json) };
        node["ip"] = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        return node.ToJsonString(Json);
    }

    /// <summary>Deletes rows older than <paramref name="retentionDays"/> (0 = keep forever). Returns deleted rows.</summary>
    public async Task<int> PurgeAsync(int retentionDays)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = clock.GetUtcNow().AddDays(-retentionDays);
        await using var db = await dbFactory.CreateDbContextAsync();
        // One batch on one connection: the session-context flag the trigger checks only covers this purge.
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC sp_set_session_context N'audit_purge_before', {cutoff};
            DELETE FROM AuditLogs WHERE At < {cutoff};
            EXEC sp_set_session_context N'audit_purge_before', NULL;
            """);
    }
}
