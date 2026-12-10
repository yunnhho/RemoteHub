using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AuditTriggerTests(ServerFixture f)
{
    private async Task<long> InsertAsync(DateTimeOffset at)
    {
        await using var db = f.Db();
        var row = new AuditLog { At = at, Actor = "test", Action = "test.row", Detail = "{}" };
        db.AuditLogs.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    [Fact]
    public async Task Update_IsBlocked()
    {
        var id = await InsertAsync(DateTimeOffset.UtcNow);
        await using var db = f.Db();
        var act = () => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE AuditLogs SET Actor = 'evil' WHERE Id = {id}");
        (await act.Should().ThrowAsync<SqlException>()).Which.Message.Should().Contain("append-only");
    }

    [Fact]
    public async Task Delete_WithoutPurgeContext_IsBlocked()
    {
        var id = await InsertAsync(DateTimeOffset.UtcNow.AddDays(-400));
        await using var db = f.Db();
        var act = () => db.AuditLogs.Where(a => a.Id == id).ExecuteDeleteAsync();
        await act.Should().ThrowAsync<SqlException>();
    }

    [Fact]
    public async Task Delete_OfRecentRows_IsBlocked_EvenWithContext()
    {
        var id = await InsertAsync(DateTimeOffset.UtcNow);
        await using var db = f.Db();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        var act = () => db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC sp_set_session_context N'audit_purge_before', {cutoff}; DELETE FROM AuditLogs WHERE Id = {id};");
        await act.Should().ThrowAsync<SqlException>();
    }

    [Fact]
    public async Task Purge_DeletesOnlyRowsOlderThanRetention()
    {
        var old = await InsertAsync(DateTimeOffset.UtcNow.AddDays(-400));
        var recent = await InsertAsync(DateTimeOffset.UtcNow.AddDays(-10));
        var audit = f.Get<Audit>();
        (await audit.PurgeAsync(0)).Should().Be(0);
        (await audit.PurgeAsync(365)).Should().BeGreaterThanOrEqualTo(1);
        await using var db = f.Db();
        (await db.AuditLogs.AnyAsync(a => a.Id == old)).Should().BeFalse();
        (await db.AuditLogs.AnyAsync(a => a.Id == recent)).Should().BeTrue();
    }
}
