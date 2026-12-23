using System.Globalization;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server.Data;
using RemoteHub.Server.Setup;

namespace RemoteHub.Server;

/// <summary>
/// Daily backup of everything a new server PC needs: the database, the server certificate and the settings file (which holds the
/// certificate's password). One folder per backup, <c>yyyyMMdd-HHmmss</c> in local time; it is called <c>*.partial</c> until complete.
/// Settings: Backup:Folder (empty = off; the server setup writes it), Backup:Time, Backup:KeepDays. Restore: tools\restore-server.ps1.
/// </summary>
public sealed class Backups(IDbContextFactory<AppDb> dbFactory, IConfiguration config, TimeProvider clock, Func<string, bool>? isTrusted = null)
{
    public const string DatabaseFile = "RemoteHub.bak";
    private const string NameFormat = "yyyyMMdd-HHmmss", PartialSuffix = ".partial", BeforeUpdateSuffix = "-before-update";
    private const int TimeoutSeconds = 1800;
    /// <summary>A day between two backups plus time to run and to retry once.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(26);

    public string Folder => config["Backup:Folder"] ?? "";
    public bool Enabled => Folder.Length > 0;
    private TimeOnly Time => TimeOnly.ParseExact(config["Backup:Time"] ?? "02:00", "HH:mm", CultureInfo.InvariantCulture);
    private int KeepDays => Math.Max(1, config.GetValue("Backup:KeepDays", 14));
    private DateTime Now => clock.GetLocalNow().DateTime;

    /// <summary>Local time of the newest complete backup. One from the future (the clock was wrong) does not count: it would stop the backups.</summary>
    public DateTime? Last() => Completed().Where(b => b.At <= Now.AddHours(2)).Select(b => (DateTime?)b.At).Max();

    /// <summary>False when the newest backup is too old, there is none, or the folder cannot be read.</summary>
    public bool Healthy()
    {
        try { return !Enabled || Last() is { } last && Now - last < StaleAfter; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>True when the last <c>Backup:Time</c> has passed without a backup since, also when the server was off at that time.</summary>
    public bool Due()
    {
        var slot = Now.Date + Time.ToTimeSpan();
        if (slot > Now) slot = slot.AddDays(-1);
        return Last() is not { } last || last < slot;
    }

    /// <summary>
    /// Returns the folder of the new backup. Old ones are deleted only after it is complete, and never the newest KeepDays ones whatever
    /// their age: a new server that finds the backups of a lost one must not delete them before they are restored.
    /// </summary>
    public async Task<string> RunAsync(CancellationToken ct)
    {
        // Not created here: only the server setup knows whom to give access, and the backup holds the certificate's private key.
        if (!Directory.Exists(Folder)) throw new DirectoryNotFoundException("Backup folder not found: " + Folder);
        if (!(isTrusted ?? ServerSetup.IsSecured)(Folder))
            throw new UnauthorizedAccessException($"Backup folder {Folder} may be open to other accounts. Run the server setup again to secure it.");
        DeletePartial(Folder);

        var now = Now;
        var target = Path.Combine(Folder, Name(now));
        var settings = Path.Combine(config["Backup:SettingsFolder"] ?? ServerSetup.DefaultDataDir, ServerSetup.ConfigFileName);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await WriteAsync(db, target, settings, config["Kestrel:Certificates:Default:Path"], ct);

        foreach (var old in Completed().OrderByDescending(b => b.At).Skip(KeepDays).Where(b => b.At < now.AddDays(-KeepDays)).ToList()) Directory.Delete(old.Path, true);
        return target;
    }

    /// <summary>
    /// Backup made by the server setup right before it changes the database. The name differs from the daily ones, so it neither counts
    /// as one nor is deleted with them. ponytail: never deleted; add a limit if updates become frequent or the database large.
    /// </summary>
    internal static async Task<string> BeforeUpdateAsync(AppDb db, string folder, string? settings, string? certificate)
    {
        DeletePartial(folder);
        var target = Path.Combine(folder, Name(DateTime.Now) + BeforeUpdateSuffix);
        await WriteAsync(db, target, settings, certificate, default);
        return target;
    }

    /// <summary>The format restore-server.ps1 reads. SQL Server itself writes the database file, so its service account needs access to the folder.</summary>
    private static async Task WriteAsync(AppDb db, string target, string? settings, string? certificate, CancellationToken ct)
    {
        var partial = target + PartialSuffix;
        Directory.CreateDirectory(partial);
        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(TimeoutSeconds);
        await db.Database.ExecuteSqlAsync($"DECLARE @db sysname = DB_NAME(); BACKUP DATABASE @db TO DISK = {Path.Combine(partial, DatabaseFile)} WITH INIT, CHECKSUM;", ct);
        db.Database.SetCommandTimeout(timeout);
        // Fixed names, whatever the certificate file is called on this server.
        if (!string.IsNullOrEmpty(settings)) File.Copy(settings, Path.Combine(partial, ServerSetup.ConfigFileName));
        if (!string.IsNullOrEmpty(certificate)) File.Copy(certificate, Path.Combine(partial, ServerSetup.PfxFileName));
        Directory.Move(partial, target);
    }

    /// <summary>What an interrupted run left behind.</summary>
    private static void DeletePartial(string folder)
    {
        foreach (var dir in Directory.GetDirectories(folder, "*" + PartialSuffix))
        {
            var name = Path.GetFileName(dir)[..^PartialSuffix.Length];
            if (At(name.EndsWith(BeforeUpdateSuffix, StringComparison.Ordinal) ? name[..^BeforeUpdateSuffix.Length] : name) is not null) Directory.Delete(dir, true);
        }
    }

    private static string Name(DateTime at) => at.ToString(NameFormat, CultureInfo.InvariantCulture);

    private IEnumerable<(string Path, DateTime At)> Completed() =>
        from dir in Directory.GetDirectories(Folder)
        let at = At(Path.GetFileName(dir))
        where at is not null
        select (dir, at.Value);

    private static DateTime? At(string name) =>
        DateTime.TryParseExact(name, NameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
}

/// <summary>Runs <see cref="Backups"/> when due. A failure goes to the event log, makes /health fail and is retried after an hour.</summary>
public sealed class BackupService(Backups backups, ILogger<BackupService> log) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1), RetryDelay = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!backups.Enabled)
        {
            log.LogWarning("Backups are off: Backup:Folder is not set.");
            return;
        }
        try
        {
            while (true)
            {
                await Task.Delay(await RunIfDueAsync(stoppingToken) ? Tick : RetryDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>False when a backup failed.</summary>
    private async Task<bool> RunIfDueAsync(CancellationToken ct)
    {
        try
        {
            if (backups.Due()) log.LogInformation("Backup complete: {Folder}", await backups.RunAsync(ct));
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Backup to {Folder} failed; next try in {Minutes} minutes", backups.Folder, RetryDelay.TotalMinutes);
            return false;
        }
    }
}
