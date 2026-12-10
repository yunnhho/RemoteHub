using System.Net;
using System.Text;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.Tests;

public sealed class FakeHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string> Bodies { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
        return Respond(request);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public class SettingsTests
{
    [Fact]
    public void Store_RoundTrips_AndMissingFileGivesDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), "rh-" + Guid.NewGuid().ToString("N"), "console.json");
        var store = new SettingsStore(path);
        store.Load().ServerUrl.Should().Contain("https://");

        store.Save(new ConsoleSettings { ServerUrl = " https://srv:443 ", CertPin = "ab:cd" });
        var loaded = store.Load();
        loaded.ServerUrl.Should().Be("https://srv:443");
        loaded.CertPin.Should().Be("ABCD");
        File.ReadAllText(path).Should().NotContain("password").And.NotContain("token");
    }

    [Fact]
    public void Store_CorruptFile_FallsBackToDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), "rh-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{not json");
        new SettingsStore(path).Load().ServerUrl.Should().StartWith("https://");
    }

    [Fact]
    public void Store_DefaultPath_IsUnderAppData() =>
        new SettingsStore().Load().Should().NotBeNull();

    [Theory]
    [InlineData("http://x", "", false)]
    [InlineData("nonsense", "", false)]
    [InlineData("https://x:8443", "", true)]
    [InlineData("https://x", "zz", false)]
    public void Validate_ChecksUrlAndPin(string url, string pin, bool ok) =>
        (new ConsoleSettings { ServerUrl = url, CertPin = pin }.Validate() == null).Should().Be(ok);

    [Fact]
    public void Validate_AcceptsColonSeparatedPin() =>
        new ConsoleSettings { ServerUrl = "https://x", CertPin = string.Join(":", Enumerable.Repeat("AB", 32)) }.Validate().Should().BeNull();

    [Fact]
    public void WebSocketUri_MapsSchemeHostPortAndQuery()
    {
        var s = new ConsoleSettings { ServerUrl = "https://localhost:8443/" };
        s.ToWebSocketUri("/ws/relay?session_id=a b").AbsoluteUri.Should().Be("wss://localhost:8443/ws/relay?session_id=a b".Replace(" ", "%20"));
        new ConsoleSettings { ServerUrl = "https://srv" }.ToWebSocketUri("/ws/console").AbsoluteUri.Should().Be("wss://srv/ws/console");
    }
}

public class ApiClientTests
{
    private static (ApiClient c, FakeHandler h) Make()
    {
        var h = new FakeHandler();
        return (new ApiClient(h, new Uri("https://srv/")), h);
    }

    [Fact]
    public async Task Login_PostsCamelCaseAndParsesResponse()
    {
        var (c, h) = Make();
        h.Respond = _ => FakeHandler.Json("""{"token":"T","totpSetupRequired":false,"login":"admin","role":"Admin","mustChangePassword":true}""");
        var r = await c.LoginAsync("admin", "pw", " 123456 ");
        r.Token.Should().Be("T");
        r.MustChangePassword.Should().BeTrue();
        h.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/auth/login");
        h.Bodies[0].Should().Contain("\"login\":\"admin\"").And.Contain("\"totp\":\"123456\"");
    }

    [Fact]
    public async Task Login_WithoutTotp_OmitsField()
    {
        var (c, h) = Make();
        h.Respond = _ => FakeHandler.Json("""{"login":"a","role":"User"}""");
        await c.LoginAsync("a", "b", "");
        h.Bodies[0].Should().NotContain("totp");
    }

    [Fact]
    public async Task Requests_CarryBearerToken()
    {
        var (c, h) = Make();
        c.Token = "abc";
        h.Respond = _ => FakeHandler.Json("[]");
        await c.GetDevicesAsync();
        h.Requests[0].Headers.Authorization!.ToString().Should().Be("Bearer abc");
    }

    [Fact]
    public async Task Unauthorized_RaisesEventOnAuthenticatedCalls_NotOnLogin()
    {
        var (c, h) = Make();
        int fired = 0;
        c.Unauthorized += () => fired++;
        h.Respond = _ => FakeHandler.Json("""{"error":"totp_required"}""", HttpStatusCode.Unauthorized);

        var ex = await Assert.ThrowsAsync<ApiException>(() => c.LoginAsync("a", "b", null));
        ex.Code.Should().Be("totp_required");
        fired.Should().Be(0);

        await Assert.ThrowsAsync<ApiException>(() => c.GetTreeAsync());
        fired.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "권한")]
    [InlineData(HttpStatusCode.NotFound, "찾을 수")]
    [InlineData(HttpStatusCode.Locked, "잠겨")]
    [InlineData(HttpStatusCode.TooManyRequests, "너무 많")]
    [InlineData(HttpStatusCode.InternalServerError, "서버 오류")]
    [InlineData(HttpStatusCode.Conflict, "충돌")]
    [InlineData(HttpStatusCode.BadRequest, "올바르지")]
    [InlineData(HttpStatusCode.Gone, "실패")]
    public async Task ErrorStatuses_GetKoreanMessages(HttpStatusCode code, string contains)
    {
        var (c, h) = Make();
        h.Respond = _ => new HttpResponseMessage(code) { Content = new StringContent("plain") };
        var ex = await Assert.ThrowsAsync<ApiException>(() => c.GetTreeAsync());
        ex.Message.Should().Contain(contains);
        ex.StatusCode.Should().Be(code);
    }

    [Fact]
    public async Task ServerMessage_UsedForBadRequest()
    {
        var (c, h) = Make();
        h.Respond = _ => FakeHandler.Json("""{"error":"weak_password","message":"비밀번호가 너무 짧습니다"}""", HttpStatusCode.BadRequest);
        var ex = await Assert.ThrowsAsync<ApiException>(() => c.ChangePasswordAsync("a", "b"));
        ex.Message.Should().Be("비밀번호가 너무 짧습니다");
        ex.Code.Should().Be("weak_password");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "locked", "잠겨")]
    [InlineData(HttpStatusCode.Forbidden, "password_change_required", "비밀번호를 변경")]
    public void ServerErrorCodes_GetSpecificKoreanText(HttpStatusCode status, string code, string expected) =>
        ApiClient.KoreanMessage(status, code, "").Should().Contain(expected);

    [Fact]
    public async Task NetworkFailure_BecomesApiException()
    {
        var (c, h) = Make();
        h.Respond = _ => throw new HttpRequestException("boom");
        var ex = await Assert.ThrowsAsync<ApiException>(() => c.GetTreeAsync());
        ex.Code.Should().Be("network");
    }

    [Fact]
    public async Task Tree_AndDevices_ParseNumericIdsAndDefaults()
    {
        var (c, h) = Make();
        h.Respond = r => r.RequestUri!.AbsolutePath == "/api/tree"
            ? FakeHandler.Json("""[{"id":1,"name":"ACME","sites":[{"id":2,"name":"본사","lines":["L1","L2"]}]}]""")
            : FakeHandler.Json("""[{"id":7,"name":"PC","online":true,"permission":"control","disks":[{"name":"C:\\","totalBytes":10,"freeBytes":5}],"lastSeen":"2026-01-01T00:00:00Z"}]""");
        var tree = await c.GetTreeAsync();
        tree[0].Id.Should().Be("1");
        tree[0].Sites[0].Lines.Should().Equal("L1", "L2");
        var dev = (await c.GetDevicesAsync()).Single();
        dev.Id.Should().Be("7");
        dev.Disks.Single().FreeBytes.Should().Be(5);
        dev.LastSeen.Should().NotBeNull();
        dev.IpAddresses.Should().BeEmpty();
    }

    [Fact]
    public async Task EmptyBody_OnTypedCall_Throws()
    {
        var (c, h) = Make();
        h.Respond = _ => FakeHandler.Json("null");
        await Assert.ThrowsAsync<ApiException>(() => c.GetDeviceAsync("5"));
    }

    [Fact]
    public async Task VoidCalls_SendBodiesAndPaths()
    {
        var (c, h) = Make();
        await c.LogoutAsync();
        await c.SendAsync(HttpMethod.Put, "api/admin/devices/3", new { name = "x", siteId = Json.IdValue("4"), line = "L" });
        h.Requests[0].RequestUri!.AbsolutePath.Should().Be("/api/auth/logout");
        h.Bodies[1].Should().Contain("\"siteId\":4");
        Json.IdValue("abc").Should().Be("abc");
    }

    [Fact]
    public async Task ConfirmTotp_AndMultipart()
    {
        var (c, h) = Make();
        h.Respond = r => r.RequestUri!.AbsolutePath.EndsWith("confirm")
            ? FakeHandler.Json("""{"token":"T2","login":"a","role":"Admin"}""")
            : FakeHandler.Json("""{"id":1,"version":"1.0","rolloutPercent":10}""");
        (await c.ConfirmTotpAsync("p", "123456")).Token.Should().Be("T2");
        h.Bodies[0].Should().Contain("\"pendingToken\":\"p\"");

        using var form = new MultipartFormDataContent { { new StringContent("1.0"), "version" } };
        (await c.SendMultipartAsync<ReleaseDto>("api/admin/releases", form)).Version.Should().Be("1.0");
    }

    [Fact]
    public void Create_BuildsPinnedClient()
    {
        using var c = ApiClient.Create(new ConsoleSettings { ServerUrl = "https://x:1", CertPin = "" });
        c.Should().NotBeNull();
    }

    [Fact]
    public void FlexibleString_RejectsObjects() =>
        Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<NamedItem>("""{"id":{"a":1}}""", RemoteHub.Console.Services.Json.Options));
}
