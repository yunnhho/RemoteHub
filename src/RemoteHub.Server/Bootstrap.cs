using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server;

public static class Bootstrap
{
    public const string ServerRestartReason = "server_restart";

    /// <summary>
    /// Sessions live in memory: rows still open at startup belong to a previous run that stopped while they were active.
    /// Closes them with <see cref="ServerRestartReason"/> and writes the missing session.end audit entries.
    /// </summary>
    public static async Task CloseOrphanSessionsAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var audit = scope.ServiceProvider.GetRequiredService<Audit>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        var open = await db.Sessions.AsNoTracking().Where(s => s.EndedAt == null)
            .Join(db.AdminUsers, s => s.AdminUserId, u => u.Id, (s, u) => new { s.Id, s.DeviceId, u.Login })
            .ToListAsync();
        if (open.Count == 0) return;
        var ids = open.Select(s => s.Id).ToList();
        await db.Sessions.Where(s => ids.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndedAt, now).SetProperty(s => s.EndReason, ServerRestartReason));
        foreach (var s in open)
            await audit.WriteAsync(s.Login, "session.end", s.DeviceId, new { sessionId = s.Id, reason = ServerRestartReason });
        scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("RemoteHub.Bootstrap")
            .LogWarning("Closed {Count} session(s) left open by the previous server run.", open.Count);
    }

    /// <summary>
    /// A migration in the database that this version does not have, or null. EF ignores such a database, and queries fail later on what
    /// the newer version changed.
    /// </summary>
    public static async Task<string?> UnknownMigrationAsync(AppDb db) =>
        (await db.Database.GetAppliedMigrationsAsync()).Except(db.Database.GetMigrations()).LastOrDefault();

    /// <summary>Applies migrations, closes sessions orphaned by the previous run, then creates the first Admin from config when there are no users.</summary>
    public static async Task InitializeAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("RemoteHub.Bootstrap");

        if (await UnknownMigrationAsync(db) is { } unknown)
            throw new InvalidOperationException($"The database belongs to a newer server version (migration {unknown}). Install that version, or restore the backup made before the update (README, 되돌리기).");
        await db.Database.MigrateAsync();
        await CloseOrphanSessionsAsync(services);
        if (await db.AdminUsers.AnyAsync()) return;

        var login = config["RemoteHub:BootstrapAdmin"];
        var password = config["RemoteHub:BootstrapAdminPassword"];
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
        {
            log.LogWarning("No admin users exist. Set RemoteHub:BootstrapAdmin and RemoteHub:BootstrapAdminPassword to create one.");
            return;
        }
        if (Passwords.Validate(password) is not null)
            throw new InvalidOperationException($"RemoteHub:BootstrapAdminPassword must be at least {Passwords.MinLength} characters.");
        await CreateFirstAdminAsync(db, login, password);
        log.LogInformation("Bootstrap admin {Login} created.", login);
    }

    /// <summary>False (and no change) when any user exists.</summary>
    public static async Task<bool> CreateFirstAdminAsync(AppDb db, string login, string password)
    {
        if (await db.AdminUsers.AnyAsync()) return false;
        db.AdminUsers.Add(new AdminUser
        {
            Login = login.Trim(), PasswordHash = Passwords.Hash(password), Role = Roles.Admin,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return true;
    }
}

/// <summary>
/// Runs <see cref="Bootstrap.InitializeAsync"/> before Kestrel starts listening. A hosted service rather than a call before Run:
/// as a Windows service the process must reach the service manager within 30 s, and the database may still be starting after a reboot.
/// </summary>
public sealed class BootstrapService(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Bootstrap.InitializeAsync(services);
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
