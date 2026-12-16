using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using RemoteHub.Console.Services;
using RemoteHub.Console.ViewModels;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.E2E.Tests;

[CollectionDefinition(Name)]
public sealed class E2ECollection : ICollectionFixture<E2EServer>
{
    public const string Name = "e2e";
}

/// <summary>
/// The real server on real Kestrel (HTTPS, self-signed cert generated here, free localhost port) with a throwaway
/// SQL Server database. The bootstrap admin goes through the real Console login flow once.
/// </summary>
public sealed class E2EServer : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Release signing key of the test host (Updates:PublicKeyXml), standing in for secrets\update-signing-key.xml.</summary>
    public static readonly System.Security.Cryptography.RSA ReleaseKey = System.Security.Cryptography.RSA.Create(2048);

    /// <summary>What tools\sign-package.ps1 prints for <paramref name="package"/> released as <paramref name="version"/>.</summary>
    public static string SignRelease(string version, byte[] package) => Convert.ToBase64String(ReleaseKey.SignData(
        RemoteHub.Protocol.ReleaseSignature.Payload(version, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(package))),
        System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));

    public const string BootstrapLogin = "root";
    public const string BootstrapPassword = "bootstrap-password-1";

    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "RemoteHubE2E", Guid.NewGuid().ToString("N"));
    private readonly string _pfxPath;
    private const string PfxPassword = "e2e-pfx";

    public string DbName { get; } = $"RemoteHub_E2E_{Guid.NewGuid():N}";
    public int Port { get; } = FreePort();
    public string BaseUrl => $"https://localhost:{Port}";
    public string Pin { get; }
    public ConsoleSettings Settings => new() { ServerUrl = BaseUrl, CertPin = Pin };

    /// <summary>Admin token after the bootstrap login.</summary>
    public string AdminToken { get; private set; } = "";
    public LoginResult? Login { get; private set; }

    public string WorkDir => _workDir;

    public E2EServer()
    {
        Directory.CreateDirectory(_workDir);
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _pfxPath = Path.Combine(_workDir, "server.pfx");
        File.WriteAllBytes(_pfxPath, cert.Export(X509ContentType.Pfx, PfxPassword));
        Pin = CertPinning.Fingerprint(cert);
    }

    private string ConnectionString => $"Server=.\\SQLEXPRESS;Database={DbName};Trusted_Connection=True;TrustServerCertificate=True";

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Db", ConnectionString);
        builder.UseSetting("RemoteHub:BootstrapAdmin", BootstrapLogin);
        builder.UseSetting("RemoteHub:BootstrapAdminPassword", BootstrapPassword);
        builder.UseSetting("RemoteHub:LoginRateLimitPerMinute", "1000");
        builder.UseSetting("Updates:SpreadSeconds", "0");
        builder.UseSetting("Updates:PublicKeyXml", ReleaseKey.ToXmlString(false));
        builder.UseSetting("Kestrel:Endpoints:Https:Url", $"https://127.0.0.1:{Port}");
        builder.UseSetting("Kestrel:Endpoints:Https:Certificate:Path", _pfxPath);
        builder.UseSetting("Kestrel:Endpoints:Https:Certificate:Password", PfxPassword);
    }

    public async Task InitializeAsync()
    {
        UseKestrel();
        StartServer();
        await BootstrapLoginAsync();
    }

    /// <summary>Real LoginViewModel with a deployed console.json.</summary>
    private async Task BootstrapLoginAsync()
    {
        var path = Path.Combine(_workDir, "console.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(Settings));
        var vm = new LoginViewModel(new SettingsStore(path));
        vm.LoggedIn += r => Login = r;

        vm.Login = BootstrapLogin;
        vm.Password = BootstrapPassword;
        await vm.LoginCommand.ExecuteAsync(null);
        if (Login is null) throw new InvalidOperationException("bootstrap login failed: " + vm.ErrorMessage);
        AdminToken = Login.Api.Token!;
        Login.Api.Dispose();
    }

    /// <summary>A fresh authenticated ApiClient going through cert pinning.</summary>
    public ApiClient Api(string? token = null)
    {
        var api = ApiClient.Create(Settings);
        api.Token = token ?? AdminToken;
        return api;
    }

    public AppSession Session(string? token = null, string login = BootstrapLogin, string role = "Admin") =>
        new(Settings, Api(token), login, role);

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection("Server=.\\SQLEXPRESS;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID('{DbName}') IS NOT NULL BEGIN ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DbName}]; END";
        await cmd.ExecuteNonQueryAsync();
        try { Directory.Delete(_workDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)];
}
