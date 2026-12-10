using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace RemoteHub.Server.Data;

/// <summary>Append-only audit trail. The DB trigger rejects UPDATE, and DELETE unless issued by <see cref="PurgeAsync"/>.</summary>
public sealed class Audit(IDbContextFactory<AppDb> dbFactory, TimeProvider clock, ILogger<Audit> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task WriteAsync(string actor, string action, Guid? deviceId = null, object? detail = null)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.AuditLogs.Add(new AuditLog
            {
                At = clock.GetUtcNow(),
                Actor = actor.Length <= 100 ? actor : actor[..100],
                Action = action,
                DeviceId = deviceId,
                Detail = detail is null ? "{}" : JsonSerializer.Serialize(detail, Json),
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Never break the user-facing flow, but make the gap visible.
            log.LogError(ex, "Audit write failed: {Action} by {Actor} device {DeviceId}", action, actor, deviceId);
        }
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
