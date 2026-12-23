using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;

namespace RemoteHub.Server;

/// <summary>
/// Can the database still be written? With a full disk or a read-only database, reads work and only sessions, power and admin changes are
/// refused (audit_unavailable), so /health needs this. Housekeeping runs it every minute; requests only read the result.
/// </summary>
public sealed class WriteProbe(IDbContextFactory<AppDb> dbFactory, TimeProvider clock, ILogger<WriteProbe> log)
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);
    private const string Key = "write-test";
    private const int Length = 40_000; // nvarchar: about 80 KB. More than one extent (64 KB): less fits in pages the table already owns, also when the disk is full
    private volatile Result _last = new(true, clock.GetUtcNow()); // just started

    private sealed record Result(bool Ok, DateTimeOffset At);

    /// <summary>False when the last test failed or is too old (it hangs, or housekeeping has stopped).</summary>
    public bool Healthy => _last is { Ok: true } last && clock.GetUtcNow() - last.At <= StaleAfter;

    /// <summary>Inserts a row and rolls it back. Not in the audit table: a rollback would still leave a gap in its numbers.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Settings.Add(new Setting { Key = Key, Value = new string('x', Length) });
            await db.SaveChangesAsync(ct);
            await transaction.RollbackAsync(ct);
            _last = new(true, clock.GetUtcNow());
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return; // shutting down
            if (_last.Ok) log.LogError(ex, "The database cannot be written");
            _last = new(false, clock.GetUtcNow());
        }
    }
}
