using System.Net;
using System.Security.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using RemoteHub.Server;
using RemoteHub.Server.Api;
using RemoteHub.Server.Data;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;
using RemoteHub.Server.Setup;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args is ["--setup"]) return await ServerSetup.RunCliAsync();

// A Windows service starts in System32 and reads the settings written by the server setup; other runs are unaffected.
var isService = WindowsServiceHelpers.IsWindowsService();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = isService ? AppContext.BaseDirectory : null });
if (isService) builder.Configuration.AddJsonFile(Path.Combine(ServerSetup.DefaultDataDir, ServerSetup.ConfigFileName), optional: false);
builder.Services.AddWindowsService(o => o.ServiceName = "RemoteHubServer");
var config = builder.Configuration;

// HTTPS only: endpoints come from Kestrel:Endpoints (no plaintext port), TLS 1.2+.
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.ConfigureHttpsDefaults(h => h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
});

var connectionString = config.GetConnectionString("Db")
    ?? throw new InvalidOperationException("ConnectionStrings:Db is not configured.");
builder.Services.AddDbContextFactory<AppDb>(o => o.UseSqlServer(connectionString));
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContext());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AdminTokenStore>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Audit>();
builder.Services.AddSingleton<Presence>();
builder.Services.AddSingleton<ConsoleRegistry>();
builder.Services.AddSingleton<Notifier>();
builder.Services.AddSingleton<FileJobs>();
builder.Services.AddSingleton<SessionManager>();
builder.Services.AddSingleton<AgentPush>();
builder.Services.AddSingleton<ThumbnailBroker>();
builder.Services.AddSingleton<UserKicker>();
builder.Services.AddScoped<ConsoleSocket>();
builder.Services.AddHostedService<BootstrapService>(); // first: the others expect a migrated database
builder.Services.AddHostedService<Housekeeping>();
builder.Services.AddSingleton<WriteProbe>();
builder.Services.AddSingleton<Backups>();
builder.Services.AddHostedService<BackupService>();

var loginLimit = config.GetValue("RemoteHub:LoginRateLimitPerMinute", 10);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(AuthEndpoints.RateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = loginLimit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy(HealthEndpoint.RateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

app.UseExceptionHandler(e => e.Run(ctx =>
{
    var error = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    if (error is AuditUnavailableException)
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return ctx.Response.WriteAsJsonAsync(new { error = "audit_unavailable", message = "감사 기록을 남길 수 없어 변경하지 않았습니다." });
    }
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    return ctx.Response.WriteAsJsonAsync(new { error = "internal", message = "서버 오류가 발생했습니다." });
}));
// Behind a reverse proxy, list it in RemoteHub:KnownProxies: only its X-Forwarded-For is trusted (rate limit and
// audit ip use the real client). Empty (default) = exposed directly, forwarded headers ignored.
var knownProxies = config.GetSection("RemoteHub:KnownProxies").Get<string[]>() ?? [];
if (knownProxies.Length > 0)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
    forwarded.KnownProxies.Clear();
    foreach (var proxy in knownProxies) forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
    app.UseForwardedHeaders(forwarded);
}
app.UseRateLimiter();
app.UseAdminAuth();
// Ping every 30 s; no Pong within 15 s aborts the socket, so a half-open peer (sleeping laptop, dropped Wi-Fi) is
// dropped instead of lingering until its send buffer fills. Our WsClient answers pings (Agent, Helper, Console).
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
// Agents and Consoles keep their sockets open for days: without this a stop waits 30 s for them and then crashes the service.
app.Use(async (ctx, next) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { await next(ctx); return; }
    using var stopping = app.Lifetime.ApplicationStopping.Register(ctx.Abort);
    await next(ctx);
});

var api = app.MapGroup("/api");
AuthEndpoints.Map(api);
AgentEndpoints.Map(api);
var console = api.MapGroup("").RequireAdminToken();
ConsoleEndpoints.Map(console);
FileJobEndpoints.Map(console);
var admin = console.MapGroup("/admin").RequireAdminRole();
AdminOrgEndpoints.Map(admin);
AdminUserEndpoints.Map(admin);
AdminSystemEndpoints.Map(admin);
HealthEndpoint.Map(app);

app.Map("/ws/agent", AgentSocket.HandleAsync);
app.Map("/ws/console", ConsoleSocket.HandleAsync);
app.Map("/ws/relay", RelaySocket.HandleAsync);

await app.RunAsync();
return 0;

public partial class Program;
