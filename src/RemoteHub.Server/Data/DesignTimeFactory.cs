using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RemoteHub.Server.Data;

/// <summary>Used only by `dotnet ef migrations add`; no database connection is opened.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AppDb>
{
    public AppDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDb>().UseSqlServer("Server=.;Database=RemoteHub_Design").Options);
}
