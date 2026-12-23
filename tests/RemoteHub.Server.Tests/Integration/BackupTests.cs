using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public sealed class BackupTests(ServerFixture f) : IDisposable
{
    // Public: SQL Server's service account must be able to write there.
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "rh-backup-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly Clock _clock = new();
    private bool _trusted = true; // the real check needs a folder made by an administrator

    private sealed class Clock : TimeProvider
    {
        public DateTime Local = new(2026, 12, 22, 9, 0, 0);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(Local, TimeSpan.Zero);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string Root => Path.Combine(_dir, "backups");

    private Backups Make()
    {
        Directory.CreateDirectory(Root);
        var settings = Directory.CreateDirectory(Path.Combine(_dir, "settings")).FullName;
        File.WriteAllText(Path.Combine(settings, "appsettings.json"), "{}");
        File.WriteAllText(Path.Combine(settings, "hub.pfx"), "pfx");
        return new Backups(f.Get<IDbContextFactory<AppDb>>(), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Folder"] = Root, ["Backup:SettingsFolder"] = settings, ["Kestrel:Certificates:Default:Path"] = Path.Combine(settings, "hub.pfx"),
        }).Build(), _clock, _ => _trusted);
    }

    private void Existing(string name) => Directory.CreateDirectory(Path.Combine(Root, name));

    [Fact]
    public async Task Run_SavesDatabaseCertificateAndSettings_ThenDeletesOldBackupsOnly()
    {
        var backups = Make();
        for (var day = 5; day <= 21; day++) Existing($"202612{day:00}-020000");
        foreach (var name in new[] { "20261222-020000.partial", "20261201-210000-before-update.partial", "20261201-210000-before-update", "my notes" }) Existing(name);

        var folder = await backups.RunAsync(default);

        Path.GetFileName(folder).Should().Be("20261222-090000");
        Directory.GetFiles(folder).Select(Path.GetFileName).Should().BeEquivalentTo("RemoteHub.bak", "appsettings.json", "hub.pfx");
        Directory.GetDirectories(Root).Select(Path.GetFileName).Should().BeEquivalentTo(
            Enumerable.Range(9, 13).Select(day => $"202612{day:00}-020000").Concat(["20261222-090000", "20261201-210000-before-update", "my notes"]));
        backups.Healthy().Should().BeTrue();
        await using var master = new SqlConnection("Server=.\\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await master.OpenAsync();
        await using var verify = new SqlCommand("RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM", master);
        verify.Parameters.AddWithValue("@f", Path.Combine(folder, Backups.DatabaseFile));
        await verify.ExecuteNonQueryAsync(); // throws when the backup is not usable
    }

    [Fact]
    public async Task ANewServer_KeepsTheOldBackupsOfALostOne()
    {
        var backups = Make();
        string[] old = ["20261101-020000", "20261102-020000", "20261103-020000"];
        foreach (var name in old) Existing(name);

        await backups.RunAsync(default);

        Directory.GetDirectories(Root).Select(Path.GetFileName).Should().Contain(old);
    }

    [Fact]
    public async Task AFolderOthersMayRead_GetsNoBackup()
    {
        var backups = Make();
        _trusted = false;

        await FluentActions.Awaiting(() => backups.RunAsync(default)).Should().ThrowAsync<UnauthorizedAccessException>();

        Directory.GetDirectories(Root).Should().BeEmpty();
        RemoteHub.Server.Setup.ServerSetup.IsSecured(Root).Should().BeFalse("it inherits the rights of its parent folder");
    }

    [Fact]
    public async Task AFailedRun_KeepsOldBackups_AndDoesNotCount()
    {
        var backups = Make();
        Existing("20261201-020000");
        File.Delete(Path.Combine(_dir, "settings", "hub.pfx"));

        await FluentActions.Awaiting(() => backups.RunAsync(default)).Should().ThrowAsync<FileNotFoundException>();

        backups.Last().Should().Be(new DateTime(2026, 12, 1, 2, 0, 0));
        backups.Healthy().Should().BeFalse();
        Directory.Delete(Root, true);
        backups.Healthy().Should().BeFalse();
        await FluentActions.Awaiting(() => backups.RunAsync(default)).Should().ThrowAsync<DirectoryNotFoundException>();
    }

    [Fact]
    public void Due_OncePerDayAtTwo_AndCatchesUp()
    {
        var backups = Make();
        backups.Due().Should().BeTrue("there is no backup yet");
        Existing("20271221-090000"); // made while the clock was wrong
        backups.Due().Should().BeTrue();
        backups.Healthy().Should().BeFalse();
        Existing("20261221-090000");
        _clock.Local = new(2026, 12, 22, 1, 59, 0);
        backups.Due().Should().BeFalse();
        _clock.Local = new(2026, 12, 22, 2, 0, 0);
        backups.Due().Should().BeTrue();
        _clock.Local = new(2026, 12, 22, 9, 0, 0);
        backups.Due().Should().BeTrue("the server was off at 02:00");
        Existing("20261222-020000");
        backups.Due().Should().BeFalse();
    }

    [Fact]
    public async Task Health_FailsWhileTheDatabaseCannotBeWritten()
    {
        async Task Set(string mode)
        {
            await using var master = new SqlConnection("Server=.\\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
            await master.OpenAsync();
            await using var alter = new SqlCommand($"ALTER DATABASE [{f.DbName}] SET {mode} WITH ROLLBACK IMMEDIATE", master);
            await alter.ExecuteNonQueryAsync();
            SqlConnection.ClearAllPools();
        }
        var probe = f.Get<WriteProbe>();
        await Set("READ_ONLY");
        try
        {
            (await f.Client().GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK, "a request does not test it itself");
            await probe.RunAsync(default);
            var r = await f.Client().GetAsync("/health");
            r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await r.Content.ReadAsStringAsync()).Should().Contain("\"database\":\"failed\"");
        }
        finally { await Set("READ_WRITE"); }

        await probe.RunAsync(default);

        (await f.Client().GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = f.Db();
        (await db.Settings.AnyAsync(s => s.Key == "write-test")).Should().BeFalse();
    }

    /// <summary>Reads still work, and tables that own free pages still take small rows: the test must need more than those.</summary>
    [Fact]
    public async Task Health_FailsWhileTheDatabaseFileIsFull_AndRecoversWithRoom()
    {
        await using var own = new ServerFixture(); // its own database
        await own.InitializeAsync();
        try
        {
            var probe = own.Get<WriteProbe>();
            await using var db = own.Db();
            db.Database.SetCommandTimeout(120);
            await db.Database.ExecuteSqlRawAsync("""
                DECLARE @sql nvarchar(max) = (SELECT N'ALTER DATABASE CURRENT MODIFY FILE (NAME = [' + name + N'], FILEGROWTH = 0)' FROM sys.database_files WHERE type = 0);
                EXEC (@sql);
                ALTER DATABASE CURRENT SET QUERY_STORE = OFF; -- it cannot write while the file is full, and then the file cannot be enlarged
                -- Settings owns half-empty pages, as after changing a long value.
                INSERT INTO Settings ([Key], Value) SELECT N'a' + CAST(value AS nvarchar(9)), REPLICATE(N'x', 3500) FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8)) v (value);
                INSERT INTO Settings ([Key], Value) VALUES (N'z', REPLICATE(N'x', 3500));
                UPDATE Settings SET Value = N'' WHERE [Key] LIKE N'a_' OR [Key] = N'z';
                """);
            await probe.RunAsync(default);
            (await own.Client().GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);

            var full = await FluentActions.Awaiting(() => db.Database.ExecuteSqlRawAsync("""
                SET NOCOUNT ON;
                WHILE 1 = 1 INSERT INTO AuditLogs (At, Actor, Action, Detail) VALUES (SYSDATETIMEOFFSET(), 'test', 'fill', REPLICATE(N'x', 3000));
                """)).Should().ThrowAsync<SqlException>();
            full.Which.Number.Should().BeOneOf(1101, 1105);
            await probe.RunAsync(default);
            (await own.Client().GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

            await db.Database.ExecuteSqlRawAsync("""
                DECLARE @sql nvarchar(max) = (SELECT N'ALTER DATABASE CURRENT MODIFY FILE (NAME = [' + name + N'], SIZE = ' + CAST(size / 128 + 8 AS nvarchar(20)) + N'MB)' FROM sys.database_files WHERE type = 0);
                EXEC (@sql);
                """);
            await probe.RunAsync(default);
            (await own.Client().GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally { await ((IAsyncLifetime)own).DisposeAsync(); }
    }

    [Fact]
    public async Task Housekeeping_TestsWritingAtTheStartAndEveryMinute()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var db = new CountingDb();
        using var housekeeping = ActivatorUtilities.CreateInstance<Housekeeping>(f.Services, clock, new Presence(clock),
            ActivatorUtilities.CreateInstance<FileJobs>(f.Services), new WriteProbe(db, clock, NullLogger<WriteProbe>.Instance));

        await housekeeping.StartAsync(default);

        for (var i = 0; i < 100 && db.Runs < 1; i++) await Task.Delay(20);
        db.Runs.Should().Be(1, "no minute has passed yet");
        for (var i = 0; i < 100 && db.Runs < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }
        db.Runs.Should().BeGreaterThanOrEqualTo(3);
        await housekeeping.StopAsync(default);
    }

    private sealed class CountingDb : IDbContextFactory<AppDb>
    {
        public int Runs;
        public AppDb CreateDbContext()
        {
            Interlocked.Increment(ref Runs);
            throw new InvalidOperationException("db down");
        }
    }

    [Fact]
    public async Task WriteProbe_IsHealthyAfterAStart_AndFailsWhenItStopsRunning()
    {
        var probe = new WriteProbe(f.Get<IDbContextFactory<AppDb>>(), _clock, NullLogger<WriteProbe>.Instance);
        probe.Healthy.Should().BeTrue();
        _clock.Local = _clock.Local.AddMinutes(3.1);
        probe.Healthy.Should().BeFalse();
        await probe.RunAsync(default);
        probe.Healthy.Should().BeTrue();
    }

    [Fact]
    public async Task Health_NeedsNoLogin()
    {
        var r = await f.Client().GetAsync("/health");

        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
        (json.GetProperty("database").GetString(), json.GetProperty("backup").GetString()).Should().Be(("ok", "off"));
    }
}
