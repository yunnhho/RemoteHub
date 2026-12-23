using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Setup;

/// <param name="ServiceAccount">Windows account the service runs as; null = no DB grant and no folder ACL (tests).</param>
/// <param name="Update">Existing install: back up the database, migrate, keep everything else.</param>
/// <param name="BackupDir">Daily backup folder for settings that name none; null = <c>D:\RH_Backup</c>.</param>
public sealed record SetupRequest(string? ServerHost, string? AdminLogin, string? AdminPassword, string? ServiceAccount,
    string? DataDir, string? ConnectionString, bool Update, string? BackupDir = null);

/// <param name="Error">Korean message for the setup screen.</param>
/// <param name="Warning">Installed, but something needs attention (Korean).</param>
/// <param name="Backup">Folder of the backup made before the database was changed, also when a later step failed.</param>
public sealed record SetupResult(bool Ok, string? CertPin, bool AdminCreated, string? Error, string? Warning = null, string? Backup = null);

/// <summary>
/// <c>RemoteHub.Server.exe --setup</c>, run elevated by the server setup program: database, first admin, certificate, settings file.
/// Input is JSON on stdin (a command line would expose the admin password). Safe to run again after a failure.
/// </summary>
public static partial class ServerSetup
{
    public const string ConfigFileName = "appsettings.json";
    private const string DefaultBackupFolder = @"D:\RH_Backup";
    internal const string PfxFileName = "hub.pfx";
    private const string DefaultConnectionString = @"Server=.\SQLEXPRESS;Database=RemoteHub;Trusted_Connection=True;TrustServerCertificate=True";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Settings and certificate of an installed server. Separate from the Agent's %ProgramData%\RemoteHub.</summary>
    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub Server");

    /// <summary>Reads the request from stdin and prints the result as the last stdout line. Exit code 0 = ok.</summary>
    public static async Task<int> RunCliAsync()
    {
        SetupResult result;
        try
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var request = JsonSerializer.Deserialize<SetupRequest>(await stdin.ReadToEndAsync(), Json);
            result = request is null ? Fail("입력이 없습니다.") : await RunAsync(request);
        }
        catch (JsonException)
        {
            result = Fail("입력 형식이 올바르지 않습니다.");
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine(JsonSerializer.Serialize(result, Json));
        return result.Ok ? 0 : 1;
    }

    public static async Task<SetupResult> RunAsync(SetupRequest request)
    {
        var dir = request.DataDir ?? DefaultDataDir;
        var configPath = Path.Combine(dir, ConfigFileName);
        if (Validate(request, File.Exists(configPath)) is { } invalid) return Fail(invalid);
        string? backup = null;
        try
        {
            if (OperatingSystem.IsWindows()) PrepareDataDir(dir, request.ServiceAccount);
            else Directory.CreateDirectory(dir);
            var config = File.Exists(configPath) ? JsonNode.Parse(await File.ReadAllTextAsync(configPath))!.AsObject() : [];
            var connectionString = (string?)config["ConnectionStrings"]?["Db"] ?? request.ConnectionString ?? DefaultConnectionString;

            await using var db = new AppDb(new DbContextOptionsBuilder<AppDb>().UseSqlServer(connectionString).Options);
            if (await Bootstrap.UnknownMigrationAsync(db) is not null)
                return Fail("데이터베이스가 더 새 버전의 서버에서 쓰던 것입니다. 이 PC에 설치된 버전이나 더 새 버전의 설치 프로그램을 사용하세요. "
                    + "이전 버전으로 되돌리려면 README의 \"업데이트 되돌리기\" 순서대로 데이터베이스를 먼저 복구하세요.");
            // Also a database left by an earlier install whose settings are gone.
            var existing = (await db.Database.GetAppliedMigrationsAsync()).Any();
            if (request.Update && !existing) return Fail("업데이트할 데이터베이스가 없습니다. SQL Server에 RemoteHub 데이터베이스가 있는지 확인하세요.");
            config["Backup"] ??= new JsonObject { ["Folder"] = request.BackupDir ?? DefaultBackupFolder, ["Time"] = "02:00", ["KeepDays"] = 14 };
            if (existing)
            {
                try { backup = await BackupAsync(db, config, configPath, request.ServiceAccount); }
                catch (Exception ex) when (ex is SqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return Fail("업데이트 전 백업을 하지 못해 데이터베이스를 바꾸지 않았습니다. 디스크 공간과 SQL Server를 확인하세요. (" + ex.Message + ")");
                }
            }
            await db.Database.MigrateAsync();
            if (request.ServiceAccount is not null) await GrantAsync(db, request.ServiceAccount);
            var adminCreated = !request.Update && await Bootstrap.CreateFirstAdminAsync(db, request.AdminLogin!, request.AdminPassword!);

            var pin = await EnsureConfigAsync(config, configPath, connectionString, request.ServerHost);
            var warning = OperatingSystem.IsWindows() && request.ServiceAccount is not null
                ? await PrepareBackupDirAsync(db, (string?)config["Backup"]?["Folder"], request.ServiceAccount) : null;
            return new SetupResult(true, pin, adminCreated, null, warning, backup);
        }
        catch (SqlException ex)
        {
            return Fail("데이터베이스를 준비하지 못했습니다. SQL Server가 실행 중인지, 현재 계정이 SQL Server 관리자인지 확인하세요. (" + ex.Message + ")") with { Backup = backup };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidOperationException)
        {
            return Fail("서버 설정을 저장하지 못했습니다. (" + ex.Message + ")") with { Backup = backup };
        }
    }

    private static SetupResult Fail(string error) => new(false, null, false, error);

    private static string? Validate(SetupRequest r, bool installed)
    {
        if (r.ServiceAccount is not null && !ServiceAccountName().IsMatch(r.ServiceAccount)) return "서비스 계정 이름이 올바르지 않습니다.";
        if (r.Update) return installed ? null : "업데이트할 서버 설정이 없습니다.";
        if (r.ServerHost is null || Uri.CheckHostName(r.ServerHost) is UriHostNameType.Unknown or UriHostNameType.Basic)
            return "서버 주소는 DNS 이름이나 IP 주소여야 합니다.";
        if (string.IsNullOrWhiteSpace(r.AdminLogin) || r.AdminLogin.Trim().Length > 100) return "관리자 아이디를 1~100자로 입력하세요.";
        return Passwords.Validate(r.AdminPassword) is null ? null : $"관리자 비밀번호는 {Passwords.MinLength}자 이상 256자 이하여야 합니다.";
    }

    [GeneratedRegex(@"^NT SERVICE\\[A-Za-z0-9]{1,80}$")]
    private static partial Regex ServiceAccountName();

    /// <summary>Keeps every existing setting; fills in only what is missing. Written last, so its presence means "installed".</summary>
    private static async Task<string> EnsureConfigAsync(JsonObject config, string configPath, string connectionString, string? host)
    {
        var existing = config["Kestrel"]?["Certificates"]?["Default"];
        if (existing is not null)
        {
            await SaveConfigAsync(config, configPath);
            return SetupCertificate.Pin((string)existing["Path"]!, (string?)existing["Password"]);
        }

        var pfxPath = Path.Combine(Path.GetDirectoryName(configPath)!, PfxFileName);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await File.WriteAllBytesAsync(pfxPath, SetupCertificate.CreatePfx(host!, password));
        config["ConnectionStrings"] = new JsonObject { ["Db"] = connectionString };
        config["Kestrel"] = new JsonObject
        {
            ["Certificates"] = new JsonObject { ["Default"] = new JsonObject { ["Path"] = pfxPath, ["Password"] = password } },
        };
        await SaveConfigAsync(config, configPath);
        return SetupCertificate.Pin(pfxPath, password);
    }

    private static async Task SaveConfigAsync(JsonObject config, string configPath)
    {
        var temp = configPath + ".tmp";
        await File.WriteAllTextAsync(temp, config.ToJsonString(Indented));
        File.Move(temp, configPath, true);
    }

    /// <summary>
    /// The daily backup (<see cref="Backups"/>) is written by SQL Server and the service. A server without it still works, so a problem
    /// is a warning. Null = ready, or backups were switched off.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task<string?> PrepareBackupDirAsync(AppDb db, string? folder, string serviceAccount)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        try
        {
            if (new DriveInfo(folder) is not { DriveType: DriveType.Fixed, IsReady: true })
                throw new IOException("디스크 드라이브가 아니거나 준비되지 않았습니다.");
            SecureDir(folder, (serviceAccount, FileSystemRights.Modify), (await SqlServiceAccountAsync(db), FileSystemRights.Modify));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or SqlException)
        {
            return $"매일 백업할 폴더 {folder}를 준비하지 못해 백업이 되지 않습니다. ({ex.Message})";
        }
    }

    private static Task<string> SqlServiceAccountAsync(AppDb db) => db.Database.SqlQueryRaw<string>(
        "SELECT service_account AS Value FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server (%'").SingleAsync();

    /// <summary>
    /// Into the daily backup folder, or next to the settings when there is none (switched off, disk missing). A failure stops the update.
    /// Returns the folder of the backup. Settings and certificate are missing only when an earlier install lost its settings.
    /// </summary>
    private static async Task<string> BackupAsync(AppDb db, JsonObject config, string configPath, string? serviceAccount)
    {
        var folder = (string?)config["Backup"]?["Folder"];
        var usable = !string.IsNullOrEmpty(folder) && Directory.Exists(Path.GetPathRoot(folder));
        var fallback = Path.Combine(Path.GetDirectoryName(configPath)!, "backups");
        if (OperatingSystem.IsWindows() && serviceAccount is not null)
        {
            if (!usable || await PrepareBackupDirAsync(db, folder, serviceAccount) is not null)
            {
                folder = fallback;
                SecureDir(folder, (await SqlServiceAccountAsync(db), FileSystemRights.Modify));
            }
        }
        else if (!usable) folder = fallback;
        Directory.CreateDirectory(folder!);
        return await Backups.BeforeUpdateAsync(db, folder!, File.Exists(configPath) ? configPath : null,
            (string?)config["Kestrel"]?["Certificates"]?["Default"]?["Path"]);
    }

    /// <summary>Login + user + db_owner (the server applies migrations itself at start).</summary>
    internal static Task GrantAsync(AppDb db, string account) => db.Database.ExecuteSqlAsync($"EXEC dbo.usp_GrantServiceAccount {account}");

    [SupportedOSPlatform("windows")]
    private static void PrepareDataDir(string dir, string? serviceAccount)
    {
        if (serviceAccount is null) Directory.CreateDirectory(dir);
        else SecureDir(dir, (serviceAccount, FileSystemRights.ReadAndExecute));
    }

    /// <summary>True for a folder made by <see cref="SecureDir"/>: owned by administrators and without rights inherited from the drive.</summary>
    internal static bool IsSecured(string dir)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var info = new DirectoryInfo(dir);
        return IsOwnedByAdmins(info) && info.GetAccessControl().AreAccessRulesProtected;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsOwnedByAdmins(DirectoryInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) == 0
        && info.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
        && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    /// <summary>SQL Server reports the name its service was installed with: LocalSystem and .\name are no account names that Windows can look up.</summary>
    /// <exception cref="InvalidOperationException">there is no such account</exception>
    [SupportedOSPlatform("windows")]
    internal static SecurityIdentifier AccountSid(string account)
    {
        if (account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)) return new(WellKnownSidType.LocalSystemSid, null);
        var name = account.StartsWith(@".\", StringComparison.Ordinal) ? Environment.MachineName + account[1..] : account;
        try { return (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException ex) { throw new InvalidOperationException($"Windows 계정 {account}을(를) 찾을 수 없습니다.", ex); }
    }

    /// <summary>SYSTEM and Administrators full, <paramref name="accounts"/> as given, nobody else. A folder somebody else pre-created is refused: its content cannot be trusted.</summary>
    [SupportedOSPlatform("windows")]
    private static void SecureDir(string dir, params (string Account, FileSystemRights Rights)[] accounts)
    {
        var info = new DirectoryInfo(dir);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (info.Exists && !IsOwnedByAdmins(info))
            throw new InvalidOperationException($"{dir} 폴더를 다른 계정이 만들었습니다. 내용을 확인하고 폴더를 지운 뒤 다시 실행하세요.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(admins);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        foreach (var (account, rights) in accounts)
            security.AddAccessRule(new FileSystemAccessRule(AccountSid(account), rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (info.Exists) info.SetAccessControl(security);
        else info.Create(security);
    }
}
