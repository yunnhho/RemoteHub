using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteHub.Server.Data;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[CollectionDefinition(Name)]
public sealed class ServerCollection : ICollectionFixture<ServerFixture>
{
    public const string Name = "server";
}

/// <summary>Real SQL Server (.\SQLEXPRESS) database per test run, dropped at the end.</summary>
public sealed class ServerFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Release signing key of the test host (Updates:PublicKeyXml), standing in for secrets\update-signing-key.xml.</summary>
    public static readonly System.Security.Cryptography.RSA ReleaseKey = System.Security.Cryptography.RSA.Create(2048);

    /// <summary>What tools\sign-package.ps1 prints for <paramref name="package"/> released as <paramref name="version"/>.</summary>
    public static string SignRelease(string version, byte[] package) => Convert.ToBase64String(ReleaseKey.SignData(
        RemoteHub.Protocol.ReleaseSignature.Payload(version, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(package))),
        System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));

    public const string BootstrapLogin = "root";
    public const string BootstrapPassword = "bootstrap-password-1";
    public const string TestIpHeader = "X-Test-Ip";
    private static int _ipCounter;

    public string DbName { get; } = $"RemoteHub_Test_{Guid.NewGuid():N}";
    private readonly string _keysDir = Path.Combine(Path.GetTempPath(), "RemoteHubTestKeys", Guid.NewGuid().ToString("N"));

    public string ConnectionString => $"Server=.\\SQLEXPRESS;Database={DbName};Trusted_Connection=True;TrustServerCertificate=True";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Db", ConnectionString);
        builder.UseSetting("RemoteHub:BootstrapAdmin", BootstrapLogin);
        builder.UseSetting("RemoteHub:BootstrapAdminPassword", BootstrapPassword);
        builder.UseSetting("RemoteHub:DataProtectionKeysPath", _keysDir);
        builder.UseSetting("Updates:SpreadSeconds", "0"); // offer updates immediately; staggering has its own test
        builder.UseSetting("Updates:PublicKeyXml", ReleaseKey.ToXmlString(false));
        builder.ConfigureServices(s => s.AddTransient<IStartupFilter, TestIpStartupFilter>());
    }

    public Task InitializeAsync()
    {
        _ = Server; // boots the host: migrations + bootstrap admin
        return Task.CompletedTask;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection("Server=.\\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID('{DbName}') IS NOT NULL BEGIN ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DbName}]; END";
        await cmd.ExecuteNonQueryAsync();
        try { Directory.Delete(_keysDir, recursive: true); } catch (IOException) { }
    }

    public static string UniqueName(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    /// <summary>Each client gets its own fake remote IP so the login rate limit does not couple tests.</summary>
    public HttpClient Client(string? bearer = null, string? ip = null)
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        c.DefaultRequestHeaders.Add(TestIpHeader, ip ?? NextIp());
        if (bearer is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return c;
    }

    public static string NextIp()
    {
        var n = Interlocked.Increment(ref _ipCounter);
        return $"10.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}";
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public AppDb Db() => Services.CreateScope().ServiceProvider.GetRequiredService<AppDb>();

    /// <summary>Creates a user with enrolled TOTP directly in the DB, then logs in over HTTP.</summary>
    public async Task<TestUser> CreateUserAsync(string role, params Grant[] grants)
    {
        var login = UniqueName("u");
        var password = "password-" + Guid.NewGuid().ToString("N")[..8];
        var secret = Totp.NewSecret();
        await using (var db = Db())
        {
            var u = new AdminUser
            {
                Login = login, PasswordHash = Passwords.Hash(password, 1000), Role = role, CreatedAt = DateTimeOffset.UtcNow,
                TotpSecretProtected = Get<TotpProtector>().Protect(secret),
                Permissions = grants.Select(g => new Permission { Scope = g.Scope, ScopeId = g.ScopeId, Level = g.Level }).ToList(),
            };
            db.AdminUsers.Add(u);
            await db.SaveChangesAsync();
            var user = new TestUser(u.Id, login, password, secret, "");
            return user with { Token = await LoginAsync(user) };
        }
    }

    public async Task<string> LoginAsync(TestUser user, int stepOffset = 0)
    {
        var code = Totp.Code(user.Secret, Totp.StepAt(DateTimeOffset.UtcNow) + stepOffset);
        var res = await Client().PostAsJsonAsync("/api/auth/login", new { login = user.Login, password = user.Password, totp = code });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<LoginBody>())!.Token!;
    }

    public async Task<(int CustomerId, int SiteId)> CreateSiteAsync()
    {
        await using var db = Db();
        var c = new Customer { Name = UniqueName("cust") };
        var s = new Site { Customer = c, Name = UniqueName("site") };
        db.Sites.Add(s);
        await db.SaveChangesAsync();
        return (c.Id, s.Id);
    }

    /// <summary>Enrolls a device through the public API using an admin-issued code.</summary>
    public async Task<(Guid DeviceId, string Token)> EnrollDeviceAsync(string adminToken, int siteId, string? line = null)
    {
        var admin = Client(adminToken);
        var codeRes = await admin.PostAsJsonAsync("/api/admin/enroll-codes", new { siteId, expiresHours = 1 });
        codeRes.EnsureSuccessStatusCode();
        var code = (await codeRes.Content.ReadFromJsonAsync<EnrollCodeBody>())!.Code;
        var res = await Client().PostAsJsonAsync("/api/agent/enroll", new { code, machineName = UniqueName("pc"), os = "Windows 10" });
        res.EnsureSuccessStatusCode();
        var body = (await res.Content.ReadFromJsonAsync<EnrollBody>())!;
        if (line is not null)
        {
            await using var db = Db();
            var d = await db.Devices.FindAsync(body.DeviceId);
            d!.Line = line;
            await db.SaveChangesAsync();
        }
        return (body.DeviceId, body.DeviceToken);
    }

    public async Task<WsPeer> ConnectAsync(string path, string authorization, string? hardwareId = null)
    {
        var client = Server.CreateWebSocketClient();
        client.ConfigureRequest = r =>
        {
            r.Headers.Authorization = authorization;
            if (hardwareId is not null) r.Headers[RemoteHub.Server.Api.HardwareIds.Header] = hardwareId;
        };
        var ws = await client.ConnectAsync(new Uri(Server.BaseAddress, path), CancellationToken.None);
        return new WsPeer(ws);
    }

    /// <summary>Expected handshake failure status code.</summary>
    public async Task<int> ConnectFailureAsync(string path, string authorization, string? hardwareId = null)
    {
        var client = Server.CreateWebSocketClient();
        client.ConfigureRequest = r =>
        {
            r.Headers.Authorization = authorization;
            if (hardwareId is not null) r.Headers[RemoteHub.Server.Api.HardwareIds.Header] = hardwareId;
        };
        try
        {
            await client.ConnectAsync(new Uri(Server.BaseAddress, path), CancellationToken.None);
            return 101;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("status code"))
        {
            return int.Parse(new string(ex.Message.Where(char.IsDigit).ToArray())[..3]);
        }
    }

    private sealed class TestIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nxt) =>
            {
                if (IPAddress.TryParse(ctx.Request.Headers[TestIpHeader], out var ip)) ctx.Connection.RemoteIpAddress = ip;
                return nxt(ctx);
            });
            next(app);
        };
    }
}

public sealed record TestUser(int Id, string Login, string Password, byte[] Secret, string Token);
public sealed record LoginBody(string? Token, bool TotpSetupRequired, string? TotpSetupUri, string? PendingToken, string Login, string Role, bool MustChangePassword);
public sealed record EnrollCodeBody(int Id, string Code, DateTimeOffset ExpiresAt);
public sealed record EnrollBody(Guid DeviceId, string DeviceToken);
public sealed record ErrorBody(string Error, string Message);
