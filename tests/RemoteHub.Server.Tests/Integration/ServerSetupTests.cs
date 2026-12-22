using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;
using RemoteHub.Server.Setup;

namespace RemoteHub.Server.Tests.Integration;

/// <summary>RemoteHub.Server.exe --setup, against a throwaway database on .\SQLEXPRESS and a temp data folder.</summary>
public sealed class ServerSetupTests : IAsyncLifetime
{
    private const string Password = "first-admin-password";
    private readonly string _db = $"RemoteHub_Test_{Guid.NewGuid():N}";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rh-setup-" + Guid.NewGuid().ToString("N"));

    private string Cs => $"Server=.\\SQLEXPRESS;Database={_db};Trusted_Connection=True;TrustServerCertificate=True";
    private string ConfigPath => Path.Combine(_dir, ServerSetup.ConfigFileName);

    private SetupRequest Request(string password = Password) => new("hub.example.local", "admin", password, null, _dir, Cs, false);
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
        ((string)config["Backup"]!["Folder"]!).Should().Be(@"D:\RH_Backup");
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

        var updated = await ServerSetup.RunAsync(new SetupRequest(null, null, null, null, _dir, null, true));

        updated.Ok.Should().BeTrue(updated.Error);
        updated.CertPin.Should().Be(first.CertPin);
        ((string)JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath))!["Backup"]!["Folder"]!).Should().Be(@"D:\RH_Backup");
        (await ExecuteMasterAsync($"SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name='{_db}'")).Should().Be(1);
        var file = (string)(await ExecuteMasterAsync("SELECT TOP 1 f.physical_device_name FROM msdb.dbo.backupset b " +
            $"JOIN msdb.dbo.backupmediafamily f ON f.media_set_id=b.media_set_id WHERE b.database_name='{_db}'"))!;
        await ExecuteMasterAsync($"EXEC master.dbo.xp_delete_file 0, N'{file}'; EXEC msdb.dbo.sp_delete_database_backuphistory N'{_db}'");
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
