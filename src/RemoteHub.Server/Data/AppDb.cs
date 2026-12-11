using Microsoft.EntityFrameworkCore;

namespace RemoteHub.Server.Data;

public class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<EnrollCode> EnrollCodes => Set<EnrollCode>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<AgentRelease> AgentReleases => Set<AgentRelease>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Customer>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasIndex(x => x.Name).IsUnique();
        });
        b.Entity<Site>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasIndex(x => new { x.CustomerId, x.Name }).IsUnique();
            e.HasOne(x => x.Customer).WithMany(c => c.Sites).HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<Device>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Line).HasMaxLength(100);
            e.Property(x => x.MachineName).HasMaxLength(200);
            e.Property(x => x.Os).HasMaxLength(300);
            e.Property(x => x.AgentVersion).HasMaxLength(50);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.HardwareId).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<EnrollCode>(e =>
        {
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AdminUser>(e =>
        {
            e.Property(x => x.Login).HasMaxLength(100);
            e.HasIndex(x => x.Login).IsUnique();
            e.Property(x => x.PasswordHash).HasMaxLength(200);
            e.Property(x => x.Role).HasMaxLength(20);
            e.HasMany(x => x.Permissions).WithOne().HasForeignKey(p => p.AdminUserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Permission>(e =>
        {
            e.Property(x => x.Scope).HasMaxLength(20);
            e.Property(x => x.Level).HasMaxLength(20);
        });
        b.Entity<Session>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Mode).HasMaxLength(20);
            e.Property(x => x.EndReason).HasMaxLength(50);
            e.HasIndex(x => x.DeviceId);
            // No FK: sessions are history and must survive device/user deletion.
        });
        b.Entity<AuditLog>(e =>
        {
            e.Property(x => x.Actor).HasMaxLength(100);
            e.Property(x => x.Action).HasMaxLength(64);
            e.HasIndex(x => x.At);
            e.HasIndex(x => new { x.DeviceId, x.At });
            // Append-only: enforced by trigger TR_AuditLogs_AppendOnly (see migration AuditAppendOnly).
            e.ToTable(t => t.HasTrigger("TR_AuditLogs_AppendOnly"));
        });
        b.Entity<AgentRelease>(e =>
        {
            e.Property(x => x.Version).HasMaxLength(50);
            e.HasIndex(x => x.Version).IsUnique();
            e.Property(x => x.Sha256).HasMaxLength(64);
        });
        b.Entity<Setting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });
    }
}
