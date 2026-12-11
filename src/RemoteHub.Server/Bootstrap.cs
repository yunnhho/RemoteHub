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

    /// <summary>Applies migrations, closes sessions orphaned by the previous run, then creates the first Admin from config when there are no users.</summary>
    public static async Task InitializeAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("RemoteHub.Bootstrap");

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
        db.AdminUsers.Add(new AdminUser
        {
            Login = login.Trim(), PasswordHash = Passwords.Hash(password), Role = Roles.Admin,
            MustChangePassword = true, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        log.LogInformation("Bootstrap admin {Login} created (password change required at first login).", login);
    }
}
