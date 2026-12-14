// Dev-only test bed against the local dev server (https://localhost:8443, DB RemoteHub_Dev). See docs/TESTING.md.
//  1. Seeds the test Admin "tester" with a fixed password and a pre-enrolled TOTP secret (directly in the dev DB).
//  2. Creates 3 customers / 5 sites and 20 fake PCs (2 stay offline) that heartbeat and answer thumbnail requests.
//  3. Enrolls and runs this PC's real Agent (--console) so view/control/files can be tried on a real screen.
// Fake PC identities are kept in %LOCALAPPDATA%\RemoteHub\devsim\state.json, so reruns reuse the same devices.
// Args: --reset (forget fake PCs and this PC's agent identity, enroll again)  --no-agent (fake PCs only)
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;
using RemoteHub.E2E.Tests;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

const string ServerUrl = "https://localhost:8443";
const string TesterLogin = "tester";
const string TesterPassword = "Tester-Dev-2026";
var testerSecret = "RemoteHub-DevSim-Key"u8.ToArray(); // 20 bytes → Base32 shown in the manual

var reset = args.Contains("--reset");
var withAgent = !args.Contains("--no-agent");
var repo = FindRepoRoot();
var pin = File.ReadAllText(Path.Combine(repo, "secrets", "dev-cert.pin.txt")).Trim();
var connectionString = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "src", "RemoteHub.Server", "appsettings.Development.json")))
    .RootElement.GetProperty("ConnectionStrings").GetProperty("Db").GetString()!;
DbContextOptions<AppDb> Db() => new DbContextOptionsBuilder<AppDb>().UseSqlServer(connectionString).Options;
var simDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteHub", "devsim");
var statePath = Path.Combine(simDir, "state.json");
var agentDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteHub");
string[] agentFiles = ["agent.json", "device.dat", "protect.dat", "parts.txt"];
Directory.CreateDirectory(simDir);

var pcs = new List<FakePc>();
void AddPcs(string customer, string site, string prefix, int count, params int[] offline)
{
    for (int i = 1; i <= count; i++) pcs.Add(new FakePc(customer, site, $"{prefix}-{i:00}", offline.Contains(i)));
}
AddPcs("한빛정밀", "1공장", "HB-1F", 7);
AddPcs("한빛정밀", "2공장", "HB-2F", 5, 5);
AddPcs("대성전자", "본사", "DS-HQ", 3);
AddPcs("대성전자", "평택공장", "DS-PT", 2, 2);
AddPcs("미래식품", "물류센터", "MR-LC", 3);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Process? agent = null;

if (reset)
{
    File.Delete(statePath);
    foreach (var f in agentFiles) File.Delete(Path.Combine(agentDataDir, f));
    Log("--reset: 가짜 PC 등록 정보와 이 PC Agent 등록 정보를 지웠습니다.");
}

try
{
    await WaitForServerAsync();
    await SeedTesterAsync();
    using var api = await LoginAsync();
    var sites = await EnsureSitesAsync(api);
    var state = await EnsureFakePcsAsync(api, sites);
    if (withAgent) agent = await StartRealAgentAsync(api, sites[("한빛정밀", "1공장")]);

    var jpegs = RenderScreens();
    var runs = pcs.Where(p => !p.Offline).Select(p => RunFakeAsync(p, state[p.Name], jpegs[p.Name], stop.Token)).ToList();

    PrintBanner();
    string lastCode = "";
    while (!stop.IsCancellationRequested)
    {
        var code = Totp.Code(testerSecret, Totp.StepAt(DateTimeOffset.UtcNow));
        if (code != lastCode)
        {
            var left = 30 - DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30;
            Log($"tester TOTP 코드: {code}  ({left}초 남음)");
            lastCode = code;
        }
        if (agent is { HasExited: true }) { Log($"이 PC Agent가 종료됨(exit {agent.ExitCode}). {Path.Combine(simDir, "agent.log")} 확인"); agent = null; }
        try { await Task.Delay(1000, stop.Token); } catch (OperationCanceledException) { }
    }
    Log("종료 중...");
    await Task.WhenAll(runs);
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log("실패: " + ex.Message);
    Environment.ExitCode = 1;
}
finally
{
    if (agent is { HasExited: false }) { agent.Kill(entireProcessTree: true); agent.WaitForExit(5000); }
}
return;

async Task WaitForServerAsync()
{
    using var http = new HttpClient(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, cert, _, errors) => CertPinning.Validate(cert, errors, pin),
    }) { Timeout = TimeSpan.FromSeconds(5) };
    Log($"서버 {ServerUrl} 대기 중...");
    var deadline = DateTime.UtcNow.AddMinutes(2);
    while (true)
    {
        try { using var _ = await http.GetAsync(ServerUrl + "/api/tree", stop.Token); return; } // any HTTP answer (401) = up
        catch (HttpRequestException) when (DateTime.UtcNow < deadline) { await Task.Delay(1000, stop.Token); }
        catch (TaskCanceledException) when (!stop.IsCancellationRequested && DateTime.UtcNow < deadline) { }
    }
}

// Straight into the dev DB: the server only lets a user enroll TOTP with a secret it generates, and the manual needs
// a fixed one. The secret is encrypted with the server's own Data Protection keys (same folder, same app name).
async Task SeedTesterAsync()
{
    var keys = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteHub", "keys"));
    var protector = new TotpProtector(DataProtectionProvider.Create(keys, b => b.SetApplicationName("RemoteHub.Server").ProtectKeysWithDpapi()));

    await using var db = new AppDb(Db());
    var user = await db.AdminUsers.SingleOrDefaultAsync(u => u.Login == TesterLogin);
    if (user is null) db.AdminUsers.Add(user = new AdminUser { Login = TesterLogin, CreatedAt = DateTimeOffset.UtcNow });
    user.PasswordHash = Passwords.Hash(TesterPassword);
    user.TotpSecretProtected = protector.Protect(testerSecret);
    user.TotpLastStep = 0;
    user.Role = Roles.Admin;
    user.FailedCount = 0;
    user.LockedUntil = null;
    user.Disabled = false;
    user.MustChangePassword = false;
    await db.SaveChangesAsync();
    Log($"테스트 계정 {TesterLogin} 준비 (Admin, TOTP 등록됨)");
}

async Task<ApiClient> LoginAsync()
{
    var api = ApiClient.Create(new ConsoleSettings { ServerUrl = ServerUrl, CertPin = pin });
    var r = await api.LoginAsync(TesterLogin, TesterPassword, Totp.Code(testerSecret, Totp.StepAt(DateTimeOffset.UtcNow)));
    api.Token = r.Token ?? throw new InvalidOperationException("로그인 응답에 토큰이 없습니다.");
    // That login used the current TOTP step; clear it so the person can log in with the same code right away.
    await using var db = new AppDb(Db());
    await db.AdminUsers.Where(u => u.Login == TesterLogin).ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastStep, 0));
    return api;
}

async Task<Dictionary<(string Customer, string Site), string>> EnsureSitesAsync(ApiClient api)
{
    var customers = await api.GetAsync<List<NamedItem>>("api/admin/customers");
    var sites = await api.GetAsync<List<SiteItem>>("api/admin/sites");
    var result = new Dictionary<(string Customer, string Site), string>();
    foreach (var (customerName, siteName) in pcs.Select(p => (p.Customer, p.Site)).Distinct())
    {
        var c = customers.FirstOrDefault(x => x.Name == customerName);
        if (c is null) customers.Add(c = await api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/customers", new { name = customerName }));
        var s = sites.FirstOrDefault(x => x.CustomerId == c.Id && x.Name == siteName);
        if (s is null)
        {
            var created = await api.SendAsync<NamedItem>(HttpMethod.Post, "api/admin/sites", new { customerId = Json.IdValue(c.Id), name = siteName });
            sites.Add(s = new SiteItem { Id = created.Id, CustomerId = c.Id, Name = siteName });
        }
        result[(customerName, siteName)] = s.Id;
    }
    Log($"고객사 {result.Keys.Select(k => k.Customer).Distinct().Count()}곳, 사이트 {result.Count}곳 준비");
    return result;
}

async Task<string> EnrollCodeAsync(ApiClient api, string siteId) =>
    (await api.SendAsync<EnrollCodeDto>(HttpMethod.Post, "api/admin/enroll-codes", new { siteId = Json.IdValue(siteId), expiresHours = 1 })).Code!;

async Task<Dictionary<string, Identity>> EnsureFakePcsAsync(ApiClient api, Dictionary<(string, string), string> sites)
{
    var state = File.Exists(statePath)
        ? JsonSerializer.Deserialize<Dictionary<string, Identity>>(File.ReadAllText(statePath))!
        : new Dictionary<string, Identity>();
    var enrolled = 0;
    foreach (var pc in pcs.Where(p => !state.ContainsKey(p.Name)))
    {
        var fa = new FakeAgent(ServerUrl, pin);
        var code = await EnrollCodeAsync(api, sites[(pc.Customer, pc.Site)]);
        while (true)
        {
            try { await fa.EnrollAsync(code, pc.Name, Os); break; }
            catch (HttpRequestException ex) when (ex.Message.Contains("HTTP 429")) // server started without devsim.ps1's raised limit
            {
                Log($"{pc.Name}: 등록 속도 제한(분당 10회), 15초 후 재시도");
                await Task.Delay(15000, stop.Token);
            }
        }
        state[pc.Name] = new Identity(fa.DeviceId, fa.DeviceToken);
        File.WriteAllText(statePath, JsonSerializer.Serialize(state));
        enrolled++;
    }
    Log($"가짜 PC {pcs.Count}대 (새로 등록 {enrolled}대, 오프라인 {pcs.Count(p => p.Offline)}대)");
    return state;
}

async Task<Process> StartRealAgentAsync(ApiClient api, string siteId)
{
    Directory.CreateDirectory(agentDataDir);
    var enrolled = File.Exists(Path.Combine(agentDataDir, "device.dat"));
    object config = enrolled
        ? new { serverUrl = ServerUrl, certPin = pin }
        : new { serverUrl = ServerUrl, certPin = pin, enrollCode = await EnrollCodeAsync(api, siteId) };
    File.WriteAllText(Path.Combine(agentDataDir, "agent.json"), JsonSerializer.Serialize(config));

    // Service and Helper side by side, as the MSI installs them (HelperLauncher looks next to the service exe).
    var bin = Path.Combine(simDir, "agent");
    foreach (var p in Process.GetProcessesByName("RemoteHub.Agent.Service").Concat(Process.GetProcessesByName("RemoteHub.Agent.Helper")))
        if (IsUnder(p, bin)) { p.Kill(true); p.WaitForExit(5000); } // left over from a run that was not stopped with Ctrl+C
    Directory.CreateDirectory(bin);
    foreach (var project in new[] { "RemoteHub.Agent.Service", "RemoteHub.Agent.Helper" })
    {
        var from = Path.Combine(repo, "src", project, "bin", "Debug", "net48");
        if (!Directory.Exists(from)) throw new InvalidOperationException($"{from} 없음: 먼저 빌드하세요 (tools/devsim.ps1).");
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
    }

    var log = new StreamWriter(Path.Combine(simDir, "agent.log"), append: false) { AutoFlush = true };
    var proc = new Process
    {
        StartInfo = new ProcessStartInfo(Path.Combine(bin, "RemoteHub.Agent.Service.exe"), "--console")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true },
    };
    proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
    proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
    proc.Start();
    proc.BeginOutputReadLine();
    proc.BeginErrorReadLine();
    Log($"이 PC({Environment.MachineName}) 실제 Agent 시작 → 한빛정밀/1공장 ({(enrolled ? "기존 등록으로 접속" : "새로 등록")}), 로그 {Path.Combine(simDir, "agent.log")}");
    return proc;
}

static bool IsUnder(Process p, string dir)
{
    try { return p.MainModule?.FileName.StartsWith(dir, StringComparison.OrdinalIgnoreCase) == true; }
    catch (Exception) { return false; } // exited, or another user's process
}

async Task RunFakeAsync(FakePc pc, Identity id, byte[] jpeg, CancellationToken ct)
{
    var rnd = new Random(pc.Name.GetHashCode());
    while (!ct.IsCancellationRequested)
    {
        await using var fa = new FakeAgent(ServerUrl, pin, id.DeviceId, id.DeviceToken);
        try
        {
            await fa.ConnectAsync();
        }
        catch (WsHandshakeException ex) when (ex.StatusCode is 401 or 403)
        {
            Log($"{pc.Name}: 서버가 접속 거부({ex.StatusCode}) — 폐기됐거나 DB가 초기화됨. 다시 쓰려면 --reset");
            return;
        }
        catch (Exception ex)
        {
            Log($"{pc.Name}: 접속 실패({ex.Message}), 5초 후 재시도");
            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { return; }
            continue;
        }

        using var conn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var beats = Task.Run(async () =>
        {
            while (!conn.IsCancellationRequested)
            {
                await fa.HeartbeatAsync(Beat(pc, rnd));
                await Task.Delay(10000, conn.Token);
            }
        });
        var inbox = Task.Run(async () =>
        {
            await foreach (var env in fa.Inbox.Reader.ReadAllAsync(conn.Token))
            {
                if (env.Type == MsgType.ThumbnailRequest)
                    await fa.PostThumbnailsAsync(env.Unpack(ThumbnailRequest.Parser), jpeg, 1920, 1080);
                else if (env.Type == MsgType.SessionStart)
                {
                    // No screen behind a fake PC: end the session at once instead of leaving the Console waiting.
                    var start = env.Unpack(SessionStart.Parser);
                    await fa.SendControlAsync(MsgType.SessionEnd, new SessionEnd { SessionId = start.SessionId, Reason = "closed" });
                    Log($"{pc.Name}: 가짜 PC라 원격 세션을 바로 종료했습니다 (보기·제어·파일은 이 PC로 시험)");
                }
            }
        });
        await Task.WhenAny(fa.Closed.Task, beats, inbox, Task.Delay(Timeout.Infinite, ct)).ContinueWith(_ => { });
        conn.Cancel();
        try { await Task.WhenAll(beats, inbox); } catch (Exception) { /* connection gone or stopping */ }
        if (ct.IsCancellationRequested) return;
        Log($"{pc.Name}: 연결 끊김, 5초 후 재접속");
        try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { return; }
    }
}

static Heartbeat Beat(FakePc pc, Random rnd) => new()
{
    CpuPercent = Math.Round(5 + rnd.NextDouble() * 60, 1),
    MemTotalBytes = 16UL << 30,
    MemUsedBytes = (ulong)((6 + rnd.NextDouble() * 6) * (1UL << 30)),
    Disks = { new DiskInfo { Name = "C:\\", TotalBytes = 500UL << 30, FreeBytes = 210UL << 30 } },
    LoggedInUser = pc.Name[..2] + "\\operator",
    Monitors = { new MonitorInfo { Index = 0, Name = "\\\\.\\DISPLAY1", Width = 1920, Height = 1080, Primary = true } },
    IpAddresses = { $"192.168.{10 + pc.Name.Length % 5}.{20 + Math.Abs(pc.Name.GetHashCode() % 200)}" },
    Os = Os,
    AgentVersion = "1.0.0",
    MachineName = pc.Name,
};

// One fake "desktop" per PC (WPF needs an STA thread), so tiles on the monitoring wall are told apart.
Dictionary<string, byte[]> RenderScreens()
{
    var result = new Dictionary<string, byte[]>();
    var t = new Thread(() =>
    {
        var hues = new[] { Colors.SteelBlue, Colors.SeaGreen, Colors.IndianRed, Colors.DarkGoldenrod, Colors.MediumPurple, Colors.CadetBlue, Colors.Sienna };
        var face = new Typeface("Malgun Gothic");
        for (int i = 0; i < pcs.Count; i++)
        {
            var pc = pcs[i];
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(hues[i % hues.Length]), null, new Rect(0, 0, 640, 360));
                dc.DrawRectangle(Brushes.White, new Pen(Brushes.Gray, 1), new Rect(60, 60, 330, 200));
                dc.DrawRectangle(Brushes.LightGray, null, new Rect(60, 60, 330, 24));
                for (int line = 0; line < 6; line++) dc.DrawRectangle(Brushes.Gainsboro, null, new Rect(76, 100 + line * 24, 120 + (line * 47 % 170), 10));
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 330, 640, 30));
                dc.DrawText(new FormattedText(pc.Name, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 44, Brushes.White, 1), new Point(410, 120));
                dc.DrawText(new FormattedText($"{pc.Customer} / {pc.Site}", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 18, Brushes.White, 1), new Point(410, 180));
            }
            var bmp = new RenderTargetBitmap(640, 360, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(v);
            var enc = new JpegBitmapEncoder { QualityLevel = 80 };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            result[pc.Name] = ms.ToArray();
        }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();
    return result;
}

void PrintBanner()
{
    Log("────────────────────────────────────────────────────────");
    Log($"준비 완료. Console 로그인: {TesterLogin} / {TesterPassword}");
    Log($"TOTP 비밀키(인증 앱 등록용): {Totp.Base32(testerSecret)}  — 아래 코드가 30초마다 갱신됩니다");
    Log("종료: Ctrl+C (이 PC Agent도 함께 종료)");
    Log("────────────────────────────────────────────────────────");
}

static string FindRepoRoot()
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "RemoteHub.sln"))) return d.FullName;
    throw new InvalidOperationException("RemoteHub.sln을 찾지 못했습니다. 저장소 안에서 실행하세요.");
}

static void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");

partial class Program
{
    const string Os = "Windows 10 Pro 22H2 (10.0.19045) x64";
}

record FakePc(string Customer, string Site, string Name, bool Offline);
record Identity(string DeviceId, string DeviceToken);

sealed class SiteItem
{
    public string Id { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string Name { get; set; } = "";
}
