using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server;

public static class Bootstrap
{
    /// <summary>Applies migrations, then creates the first Admin from config when there are no users.</summary>
    public static async Task InitializeAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("RemoteHub.Bootstrap");

        await db.Database.MigrateAsync();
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
