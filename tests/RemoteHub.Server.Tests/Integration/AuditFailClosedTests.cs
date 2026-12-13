using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AuditFailClosedTests(ServerFixture f)
{
    [Fact]
    public async Task AdminChange_IsRolledBack_WhenItsAuditRowCannotBeWritten()
    {
        using var scope = f.Services.CreateScope();
        var audit = scope.ServiceProvider.GetRequiredService<Audit>();
        var factory = f.Get<IDbContextFactory<AppDb>>();
        var name = "audit-fail-" + Guid.NewGuid().ToString("N");

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Customers.Add(new Customer { Name = name });
            var act = () => audit.SaveAuditedAsync(db, "tester", "customer.create", null,
                () => throw new InvalidOperationException("audit store down"));
            await act.Should().ThrowAsync<AuditUnavailableException>();
        }

        await using var check = await factory.CreateDbContextAsync();
        (await check.Customers.AnyAsync(c => c.Name == name)).Should().BeFalse("the change must not commit without its audit row");
    }

    [Fact]
    public async Task AdminChange_And_AuditRow_CommitTogether()
    {
        using var scope = f.Services.CreateScope();
        var audit = scope.ServiceProvider.GetRequiredService<Audit>();
        var factory = f.Get<IDbContextFactory<AppDb>>();
        var name = "audit-ok-" + Guid.NewGuid().ToString("N");

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Customers.Add(new Customer { Name = name });
            await audit.SaveAuditedAsync(db, "tester", "customer.create", null, () => new { name });
        }

        await using var check = await factory.CreateDbContextAsync();
        (await check.Customers.AnyAsync(c => c.Name == name)).Should().BeTrue();
        (await check.AuditLogs.AnyAsync(a => a.Action == "customer.create" && a.Detail.Contains(name))).Should().BeTrue();
    }
}
