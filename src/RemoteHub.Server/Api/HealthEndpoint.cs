using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Api;

/// <summary>GET /health for a monitor on another PC (tools\monitor-server.ps1). No login, so it tells nothing but ok/failed. 503 = act.</summary>
public static class HealthEndpoint
{
    public const string RateLimitPolicy = "health";
    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(5);

    public static void Map(IEndpointRouteBuilder app) => app.MapGet("/health", CheckAsync).RequireRateLimiting(RateLimitPolicy);

    private static async Task<IResult> CheckAsync(IDbContextFactory<AppDb> dbFactory, WriteProbe writeProbe, Backups backups, ILoggerFactory lf, CancellationToken ct)
    {
        // The request itself writes nothing: anybody can call this.
        var database = writeProbe.Healthy && await DatabaseAnswersAsync(dbFactory, lf, ct);
        var backup = backups.Healthy();
        return Results.Json(new { database = Text(database), backup = backups.Enabled ? Text(backup) : "off" },
            statusCode: database && backup ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }

    private static string Text(bool ok) => ok ? "ok" : "failed";

    private static async Task<bool> DatabaseAnswersAsync(IDbContextFactory<AppDb> dbFactory, ILoggerFactory lf, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(timeout.Token);
            await db.AdminUsers.AnyAsync(timeout.Token);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lf.CreateLogger("RemoteHub.Health").LogError(ex, "Health check: the database does not answer");
            return false;
        }
    }
}
