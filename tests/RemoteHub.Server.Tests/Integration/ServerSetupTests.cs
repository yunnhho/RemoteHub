using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;
using RemoteHub.Server.Setup;

namespace RemoteHub.Server.Tests.Integration;

/// <summary>RemoteHub.Server.exe --setup, against a throwaway database on .\SQLEXPRESS and a temp data folder.</summary>
public sealed class ServerSetupTests : IAsyncLifetime
{
    private const string Password = "first-admin-password";
    private readonly string _db = $"RemoteHub_Test_{Guid.NewGuid():N}";
    // Public: SQL Server's service account must be able to write there.
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "rh-setup-" + Guid.NewGuid().ToString("N"));

    private string Cs => $"Server=.\\SQLEXPRESS;Database={_db};Trusted_Connection=True;TrustServerCertificate=True";
    private string BackupDir => Path.Combine(_dir, "daily");
    private string ConfigPath => Path.Combine(_dir, ServerSetup.ConfigFileName);

    private SetupRequest Request(string password = Password) => new("hub.example.local", "admin", password, null, _dir, Cs, false, BackupDir);
    private SetupRequest UpdateRequest => new(null, null, null, null, _dir, null, true, BackupDir);
    private AppDb Db() => new(new DbContextOptionsBuilder<AppDb>().UseSqlServer(Cs).Options);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await ExecuteMasterAsync($"IF DB_ID('{_db}') IS NOT NULL BEGIN ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]; END");
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static async Task<object?> ExecuteMasterAsync(string sql)
    {
        await using var conn = new SqlConnection("Server=.\\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Fresh_install_creates_certificate_config_and_first_admin()
    {
        var result = await ServerSetup.RunAsync(Request());

        result.Error.Should().BeNull();
        result.Ok.Should().BeTrue();
        result.AdminCreated.Should().BeTrue();
        var json = await File.ReadAllTextAsync(ConfigPath);
        json.Should().NotContain(Password);
        var cert = JsonNode.Parse(json)!["Kestrel"]!["Certificates"]!["Default"]!;
        using var x = X509CertificateLoader.LoadPkcs12FromFile((string)cert["Path"]!, (string)cert["Password"]!);
        x.HasPrivateKey.Should().BeTrue();
        x.MatchesHostname("hub.example.local").Should().BeTrue();
        result.CertPin.Should().Be(Convert.ToHexString(SHA256.HashData(x.RawData)));
        await using var db = Db();
        var admin = await db.AdminUsers.SingleAsync();
        admin.Role.Should().Be(Roles.Admin);
        Passwords.Verify(Password, admin.PasswordHash).Should().BeTrue();
    }

    [Fact]
    public async Task Running_again_keeps_certificate_admin_and_operator_settings()
    {
        var first = await ServerSetup.RunAsync(Request());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!;
        ((string)config["Backup"]!["Folder"]!).Should().Be(BackupDir);
        config["RemoteHub"] = new JsonObject { ["AgentCertPins"] = "kept" };
        config["Backup"] = new JsonObject { ["Folder"] = "" }; // switched off by the operator
        await File.WriteAllTextAsync(ConfigPath, config.ToJsonString());

        var second = await ServerSetup.RunAsync(Request("another-password-1") with { AdminLogin = "other" });

        second.Ok.Should().BeTrue(second.Error);
        second.AdminCreated.Should().BeFalse();
        second.CertPin.Should().Be(first.CertPin);
        ((string)JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!["RemoteHub"]!["AgentCertPins"]!).Should().Be("kept");
        ((string)JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!["Backup"]!["Folder"]!).Should().BeEmpty();
        await using var db = Db();
        Passwords.Verify(Password, (await db.AdminUsers.SingleAsync()).PasswordHash).Should().BeTrue();
    }

    [Fact]
    public async Task Update_backs_up_the_database_and_needs_no_password()
    {
        var first = await ServerSetup.RunAsync(Request());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!.AsObject();
        config.Remove("Backup"); // installed before there were daily backups
        await File.WriteAllTextAsync(ConfigPath, config.ToJsonString());

        var updated = await ServerSetup.RunAsync(UpdateRequest);

        updated.Ok.Should().BeTrue(updated.Error);
        updated.CertPin.Should().Be(first.CertPin);
        ((string)JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!["Backup"]!["Folder"]!).Should().Be(BackupDir);
        Path.GetDirectoryName(updated.Backup).Should().Be(BackupDir);
        Directory.GetFiles(updated.Backup!).Select(Path.GetFileName).Should().BeEquivalentTo("RemoteHub.bak", "appsettings.json", "hub.pfx");
        await ExecuteMasterAsync($"RESTORE VERIFYONLY FROM DISK = N'{Path.Combine(updated.Backup!, "RemoteHub.bak")}' WITH CHECKSUM"); // as restore-server.ps1 does
        await ExecuteMasterAsync($"EXEC msdb.dbo.sp_delete_database_backuphistory N'{_db}'");
    }

    [Fact]
    public async Task The_backup_before_an_update_outlives_the_daily_ones_and_is_not_one_of_them()
    {
        await ServerSetup.RunAsync(Request());
        var updated = await ServerSetup.RunAsync(UpdateRequest);
        var daily = new Backups(null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Folder"] = BackupDir }).Build(), TimeProvider.System);

        // Retention works on what Last() sees: a name it does not know is never deleted.
        daily.Last().Should().BeNull();
        Directory.Exists(updated.Backup).Should().BeTrue();
    }

    [Theory]
    [InlineData("")] // daily backups are off
    [InlineData(@"Q:\no\such\disk")]
    public async Task An_update_is_backed_up_even_without_a_usable_daily_backup_folder(string folder)
    {
        await ServerSetup.RunAsync(Request());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!;
        config["Backup"]!["Folder"] = folder;
        await File.WriteAllTextAsync(ConfigPath, config.ToJsonString());

        var updated = await ServerSetup.RunAsync(UpdateRequest);

        updated.Ok.Should().BeTrue(updated.Error);
        updated.Backup.Should().StartWith(_dir);
        File.Exists(Path.Combine(updated.Backup!, "RemoteHub.bak")).Should().BeTrue();
    }

    [Fact]
    public async Task The_backup_before_an_update_brings_the_old_database_back()
    {
        await ServerSetup.RunAsync(Request());
        await using var db = Db();
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[^2]); // what the previous version left
        var updated = await ServerSetup.RunAsync(UpdateRequest);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(all);

        SqlConnection.ClearAllPools();
        await ExecuteMasterAsync($"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; "
            + $"RESTORE DATABASE [{_db}] FROM DISK = N'{Path.Combine(updated.Backup!, "RemoteHub.bak")}' WITH REPLACE, CHECKSUM");

        (await db.Database.GetAppliedMigrationsAsync()).Should().Equal(all[..^1]);
        await ExecuteMasterAsync($"EXEC msdb.dbo.sp_delete_database_backuphistory N'{_db}'");
    }

    [Fact]
    public async Task An_update_without_a_backup_does_not_touch_the_database()
    {
        await ServerSetup.RunAsync(Request());
        await using var db = Db();
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[^2]);
        File.Delete(Path.Combine(_dir, "hub.pfx"));

        var updated = await ServerSetup.RunAsync(UpdateRequest);

        updated.Ok.Should().BeFalse();
        (await db.Database.GetAppliedMigrationsAsync()).Should().NotContain(all[^1]);
    }

    [Fact]
    public async Task A_database_of_a_newer_version_is_refused_by_setup_and_by_the_server()
    {
        await ServerSetup.RunAsync(Request());
        await using var db = Db();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29990101000000_Newer', '10.0.0')");

        var updated = await ServerSetup.RunAsync(UpdateRequest);

        updated.Ok.Should().BeFalse();
        updated.Error.Should().Contain("더 새 버전");
        Directory.Exists(BackupDir).Should().BeFalse("nothing was done");
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddDbContext<AppDb>(o => o.UseSqlServer(Cs)).AddSingleton(TimeProvider.System).BuildServiceProvider();
        await FluentActions.Awaiting(() => Bootstrap.InitializeAsync(services)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*29990101000000_Newer*");
    }

    [Fact]
    public async Task Update_with_a_missing_database_is_refused()
    {
        await ServerSetup.RunAsync(Request());
        SqlConnection.ClearAllPools();
        await ExecuteMasterAsync($"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]");

        (await ServerSetup.RunAsync(UpdateRequest)).Ok.Should().BeFalse();

        (await ExecuteMasterAsync($"SELECT COUNT(*) FROM sys.databases WHERE name='{_db}'")).Should().Be(0, "an empty one would look like a working server");
    }

    [Fact]
    public async Task Update_without_an_existing_install_is_refused()
    {
        var r = await ServerSetup.RunAsync(new SetupRequest(null, null, null, null, _dir, Cs, true));

        r.Ok.Should().BeFalse();
        (await ExecuteMasterAsync($"SELECT COUNT(*) FROM sys.databases WHERE name='{_db}'")).Should().Be(0);
    }

    [Theory]
    [InlineData("hub.example.local", "admin", "short", null)]
    [InlineData("hub.example.local", " ", Password, null)]
    [InlineData("https://hub/x", "admin", Password, null)]
    [InlineData("", "admin", Password, null)]
    [InlineData("hub.example.local", "admin", Password, "x]; DROP LOGIN sa;--")]
    public async Task Bad_input_is_refused_before_anything_is_created(string host, string login, string password, string? account)
    {
        var r = await ServerSetup.RunAsync(new SetupRequest(host, login, password, account, _dir, Cs, false));

        r.Ok.Should().BeFalse();
        r.Error.Should().NotBeNullOrEmpty();
        Directory.Exists(_dir).Should().BeFalse();
        (await ExecuteMasterAsync($"SELECT COUNT(*) FROM sys.databases WHERE name='{_db}'")).Should().Be(0);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Service_accounts_are_found_as_sql_server_names_them()
    {
        var guest = (SecurityIdentifier)new NTAccount(Environment.MachineName, "Guest").Translate(typeof(SecurityIdentifier));

        ServerSetup.AccountSid("LocalSystem").IsWellKnown(WellKnownSidType.LocalSystemSid).Should().BeTrue();
        ServerSetup.AccountSid(@"NT AUTHORITY\NETWORKSERVICE").IsWellKnown(WellKnownSidType.NetworkServiceSid).Should().BeTrue();
        ServerSetup.AccountSid(@".\Guest").Should().Be(guest);
        FluentActions.Invoking(() => ServerSetup.AccountSid(@".\no-such-account")).Should().Throw<InvalidOperationException>().WithMessage(@"*.\no-such-account*");
    }

    [Fact]
    public async Task Service_account_becomes_db_owner_and_granting_twice_is_fine()
    {
        await ServerSetup.RunAsync(Request());
        await using var db = Db();

        // SYSTEM has a login on every default SQL Server install: nothing is left behind after the database is dropped.
        await ServerSetup.GrantAsync(db, @"NT AUTHORITY\SYSTEM");
        await ServerSetup.GrantAsync(db, @"NT AUTHORITY\SYSTEM");

        (await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id=m.role_principal_id " +
            @"JOIN sys.database_principals u ON u.principal_id=m.member_principal_id WHERE r.name='db_owner' AND u.name='NT AUTHORITY\SYSTEM'").SingleAsync()).Should().Be(1);
    }
}
