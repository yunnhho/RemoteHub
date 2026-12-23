using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using RemoteHub.Protocol;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class AgentTests(ServerFixture f)
{
    public static Heartbeat Beat(string version = "1.0.0") => new()
    {
        CpuPercent = 42.5, MemTotalBytes = 8_000, MemUsedBytes = 4_000, LoggedInUser = @"PLANT\op", Os = "Windows 10 Pro",
        AgentVersion = version, MachineName = "PC1",
        Disks = { new DiskInfo { Name = @"C:\", TotalBytes = 100, FreeBytes = 50 } },
        Monitors = { new MonitorInfo { Index = 0, Name = @"\\.\DISPLAY1", Width = 1920, Height = 1080, Primary = true } },
        IpAddresses = { "10.0.0.5" },
    };

    [Fact]
    public async Task Enroll_IsOneTime_AndExpires()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var deviceName = ServerFixture.UniqueName("dev");
        var code = (await (await f.Client(admin.Token).PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName, expiresHours = 1 }))
            .Content.ReadFromJsonAsync<EnrollCodeBody>())!.Code;
        var first = await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code = code.ToLowerInvariant(), machineName = "PC-A", os = "Win7" });
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code, machineName = "PC-B", os = "Win7" });
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code = "", machineName = "PC-B" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var expired = (await (await f.Client(admin.Token).PostAsJsonAsync("/api/admin/enroll-codes", new { customerId, deviceName = ServerFixture.UniqueName("dev"), expiresHours = 1 }))
            .Content.ReadFromJsonAsync<EnrollCodeBody>())!;
        await using (var db = f.Db())
            await db.EnrollCodes.Where(e => e.Id == expired.Id).ExecuteUpdateAsync(u => u.SetProperty(e => e.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        (await f.Client().PostAsJsonAsync("/api/agent/enroll", new { code = expired.Code, machineName = "PC-C", os = "Win7" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        await using var check = f.Db();
        (await check.AuditLogs.CountAsync(a => a.Action == "device.enroll" && a.Actor == "agent:" + deviceName)).Should().Be(1);
    }

    [Fact]
    public async Task AgentSocket_RequiresValidDeviceToken()
    {
        (await f.ConnectFailureAsync("/ws/agent", "Device nope")).Should().Be(401);
        (await f.ConnectFailureAsync("/ws/agent", "Bearer nope")).Should().Be(401);
        (await f.ConnectFailureAsync("/ws/console", "Bearer nope")).Should().Be(401);
        (await f.Client().GetAsync("/ws/agent")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Heartbeat_MakesDeviceOnline_AndVisibleToEveryAccount()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var viewer = await f.CreateUserAsync(Roles.User);
        var controller = await f.CreateUserAsync(Roles.User, new Grant("customer", customerId, "control"));

        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        var config = (await agent.ExpectAsync(MsgType.AgentConfig)).Unpack(AgentConfig.Parser);
        config.HeartbeatIntervalSec.Should().Be(10);

        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + viewer.Token);
        await agent.SendAsync(MsgType.Heartbeat, Beat());
        var status = await ExpectStatusAsync(console, deviceId, s => s.LastHeartbeat?.CpuPercent == 42.5);
        status.Online.Should().BeTrue();

        var devices = await f.Client(viewer.Token).GetFromJsonAsync<List<JsonElement>>("/api/devices");
        var dto = devices!.Single(d => d.GetProperty("id").GetGuid() == deviceId);
        dto.GetProperty("online").GetBoolean().Should().BeTrue();
        dto.GetProperty("permission").GetString().Should().Be("view");
        dto.TryGetProperty("line", out _).Should().BeFalse();
        dto.GetProperty("monitors").GetArrayLength().Should().Be(1);
        dto.GetProperty("disks")[0].GetProperty("freeBytes").GetUInt64().Should().Be(50);
        (await f.Client(viewer.Token).GetAsync($"/api/devices/{deviceId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await f.Client(controller.Token).GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}"))
            .GetProperty("permission").GetString().Should().Be("control");

        var tree = await f.Client(viewer.Token).GetFromJsonAsync<List<JsonElement>>("/api/tree");
        tree!.Should().ContainSingle(c => c.GetProperty("id").GetInt32() == customerId);

        var me = await f.Client(controller.Token).GetFromJsonAsync<JsonElement>("/api/me");
        me.GetProperty("permissions")[0].GetProperty("level").GetString().Should().Be("control");

        // last_seen + heartbeat facts are flushed to the DB.
        await f.Services.GetServices<IHostedService>().OfType<Housekeeping>().Single().FlushLastSeenAsync();
        await using (var db = f.Db())
        {
            var row = await db.Devices.FindAsync(deviceId);
            row!.LastSeen.Should().NotBeNull();
            row.AgentVersion.Should().Be("1.0.0");
            row.MonitorsJson.Should().Contain("DISPLAY1");
        }

        await agent.DisposeAsync();
        (await ExpectStatusAsync(console, deviceId, s => !s.Online)).Online.Should().BeFalse();
    }

    [Fact]
    public async Task ConsoleSnapshot_IncludesOfflineDevicesInScope()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, _) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
        var status = await ExpectStatusAsync(console, deviceId, _ => true);
        status.Online.Should().BeFalse();
        await console.SendAsync(MsgType.Frame, new Frame());
        (await console.ExpectAsync(MsgType.Error)).Unpack(Error.Parser).Code.Should().Be("unsupported");
        await console.SendRawAsync([0xFF, 0x01]);
        (await console.ExpectAsync(MsgType.Error)).Unpack(Error.Parser).Code.Should().Be("invalid_message");
    }

    [Fact]
    public async Task Revoke_DisconnectsAgent_AndBlocksReconnect()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);

        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{deviceId}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await agent.WaitClosedAsync()).Should().BeTrue();
        (await f.ConnectFailureAsync("/ws/agent", "Device " + token)).Should().Be(401);
        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{Guid.NewGuid()}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var dto = await f.Client(admin.Token).GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        dto.GetProperty("revoked").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Revoke_AbortsAgentThatIgnoresTheCloseFrame()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);

        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{deviceId}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await agent.WaitClosedAsync()).Should().BeTrue();
        // A misbehaving agent does not echo the close and keeps sending heartbeats: the server must not read them.
        try
        {
            await agent.SendAsync(MsgType.Heartbeat, Beat("7.7.7"));
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException or OperationCanceledException) { }
        await Task.Delay(500);
        f.Get<Presence>().Get(deviceId)?.LastHeartbeat?.AgentVersion.Should().NotBe("7.7.7");
    }

    [Theory]
    [InlineData("/ws/agent")]
    [InlineData("/ws/console")]
    public async Task PeerClose_IsAnsweredWithACloseFrame(string path)
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (_, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var peer = await f.ConnectAsync(path, path == "/ws/agent" ? "Device " + token : "Bearer " + admin.Token);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await peer.Socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        peer.Socket.State.Should().Be(System.Net.WebSockets.WebSocketState.Closed);
        peer.Socket.CloseStatus.Should().Be(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure);
        peer.Socket.Dispose();
    }

    [Fact]
    public async Task UpdateDevice_MovesItAndValidates()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var customer2 = await f.CreateCustomerAsync();
        var (deviceId, _) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var press = ServerFixture.UniqueName("Press");
        var client = f.Client(admin.Token);
        (await client.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name = press, customerId = customer2 })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name = press, customerId = 999999 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name = "", customerId = customer2 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync($"/api/admin/devices/{Guid.NewGuid()}", new { name = "x", customerId = customer2 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var dto = await client.GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        dto.GetProperty("customerId").GetInt32().Should().Be(customer2);
        dto.GetProperty("name").GetString().Should().Be(press);
    }

    [Fact]
    public async Task Releases_OfferUpdate_ToAgentsInRollout_AndServePackage()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (_, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        await agent.SendAsync(MsgType.Heartbeat, Beat("0.0.1"));

        var version = $"9.{Random.Shared.Next(1000, 9999)}.0";
        var package = RandomNumberGenerator.GetBytes(4096);
        var http = f.Client(admin.Token);
        (await http.PostAsync("/api/admin/releases", Form(version, package, "!!"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PostAsync("/api/admin/releases", Form("not-a-version", package, "c2ln"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PostAsync("/api/admin/releases", Form(version, package, "c2ln", "maybe"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PostAsync("/api/admin/releases", Form(version, [], "c2ln"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PostAsJsonAsync("/api/admin/releases", new { version })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var signature = ServerFixture.SignRelease(version, package);
        var relabelled = await http.PostAsync("/api/admin/releases", Form(version, package, ServerFixture.SignRelease("1.0.0", package)));
        relabelled.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a package signed as 1.0.0 cannot be released under another version");
        (await relabelled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_signature");
        var created = await http.PostAsync("/api/admin/releases", Form(version, package, signature));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await http.PostAsync("/api/admin/releases", Form(version, package, signature))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var update = await ExpectOfferAsync(agent);
        update.Version.Should().Be(version);
        update.Sha256Hex.Should().Be(Convert.ToHexStringLower(SHA256.HashData(package)));
        update.SignatureB64.Should().Be(signature);

        var dl = f.Client();
        dl.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Device", token);
        var download = await dl.GetAsync(update.DownloadPath);
        download.Content.Headers.ContentLength.Should().Be(package.Length);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/x-msi");
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(package);
        (await dl.GetAsync("/api/agent/releases/0.0.0/package")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await f.Client().GetAsync(update.DownloadPath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await http.GetFromJsonAsync<List<JsonElement>>("/api/admin/releases"))!.Should().Contain(r => r.GetProperty("version").GetString() == version);
        (await http.PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = false, groupIds = Array.Empty<int>() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await http.PutAsJsonAsync($"/api/admin/releases/{id}", new { rolloutPercent = 50 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PutAsJsonAsync("/api/admin/releases/999999", new { allGroups = true })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReleaseForAGroup_IsOffered_OnceThePcIsInIt()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var http = f.Client(admin.Token);
        var (own, target) = (await f.CreateCustomerAsync(), await f.CreateCustomerAsync());
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, own);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        var version = $"8.{Random.Shared.Next(1000, 9999)}.0";
        (await http.PostAsync("/api/admin/releases", Form(version, [1], ServerFixture.SignRelease(version, [1]), "false", "999999"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.PostAsync("/api/admin/releases", Form(version, [1], ServerFixture.SignRelease(version, [1]), "false", "x"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var created = await http.PostAsync("/api/admin/releases", Form(version, [1], ServerFixture.SignRelease(version, [1]), "false", $"{target}"));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        // Just below the release, so that no release of another test is offered instead.
        await agent.SendAsync(MsgType.Heartbeat, Beat(version[..^2]));
        for (var i = 0; i < 100 && f.Get<Presence>().Get(deviceId)?.LastHeartbeat is null; i++) await Task.Delay(20);
        await f.Get<AgentPush>().OfferToAllAsync();
        (await agent.ExpectAsync(MsgType.UpdateAvailable)).Unpack(UpdateAvailable.Parser).Should().Be(new UpdateAvailable(), "the release is for another group");

        var name = ServerFixture.UniqueName("Moved");
        (await http.PutAsJsonAsync($"/api/admin/devices/{deviceId}", new { name, customerId = target })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ExpectOfferAsync(agent)).Version.Should().Be(version);

        // A PC of a deleted group counts as one without a group.
        (await http.PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = false, groupIds = new[] { 0 } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await http.DeleteAsync($"/api/admin/customers/{target}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ExpectOfferAsync(agent)).Version.Should().Be(version);

        // The rollout was stopped: an agent that failed before must drop its pending retry.
        (await http.PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = false, groupIds = Array.Empty<int>() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await agent.ExpectAsync(MsgType.UpdateAvailable)).Unpack(UpdateAvailable.Parser).Should().Be(new UpdateAvailable());
    }

    [Fact]
    public async Task OlderRelease_CanOnlyBeStopped()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var http = f.Client(admin.Token);
        async Task<int> CreateAsync()
        {
            var version = $"6.{Random.Shared.Next(1, 60000)}.{Random.Shared.Next(1, 60000)}";
            var created = await http.PostAsync("/api/admin/releases", Form(version, [1], ServerFixture.SignRelease(version, [1]), "false", "0"));
            created.StatusCode.Should().Be(HttpStatusCode.Created);
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        }
        var (older, latest) = (await CreateAsync(), await CreateAsync());
        Task<HttpResponseMessage> PutAsync(int id, bool all, params int[] groups) => http.PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = all, groupIds = groups });

        foreach (var refused in new[] { await PutAsync(older, true), await PutAsync(older, false, 0) })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("not_latest");
        }
        (await PutAsync(older, false)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await using var db = f.Db();
        db.AgentReleases.Where(r => r.Id == older).Select(r => r.GroupIds).Single().Should().BeEmpty();
        db.AuditLogs.Count(a => a.Actor == admin.Login && a.Action == "admin.release.update").Should().Be(1, "the refused changes are not recorded");
        (await PutAsync(latest, false)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Skips "nothing to install" (an empty version).</summary>
    private static async Task<UpdateAvailable> ExpectOfferAsync(WsPeer agent)
    {
        while (true)
        {
            var offer = (await agent.ExpectAsync(MsgType.UpdateAvailable)).Unpack(UpdateAvailable.Parser);
            if (offer.Version.Length > 0) return offer;
        }
    }

    [Fact]
    public async Task UpdateFailure_IsShown_AndAuditedOncePerTry()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, await f.CreateCustomerAsync());
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        async Task BeatAsync(int attempt)
        {
            var hb = Beat("99.0.0");
            hb.UpdateFailure = new UpdateFailure { Version = "99.1.0", Stage = "install", Code = 1603, Attempts = attempt, AtUnixMs = 1000 + attempt };
            await agent.SendAsync(MsgType.Heartbeat, hb);
        }
        async Task<int> RowsAsync()
        {
            await using var db = f.Db();
            return db.AuditLogs.Count(a => a.DeviceId == deviceId && a.Action == "device.update_failed" && a.Detail.Contains("1603"));
        }

        await BeatAsync(1);
        await BeatAsync(1);
        await BeatAsync(9); // too soon after the first: an agent cannot flood the audit log
        for (var i = 0; i < 100 && f.Get<Presence>().Get(deviceId)?.LastHeartbeat?.UpdateFailure?.Attempts != 9; i++) await Task.Delay(20);
        await Task.Delay(300);
        (await RowsAsync()).Should().Be(1);
        for (var restart = 0; restart < 2; restart++)
        {
            f.Get<Presence>().Forget(deviceId); // a restarted server knows no earlier heartbeat
            await using var again = await f.ConnectAsync("/ws/agent", "Device " + token);
            await again.ExpectAsync(MsgType.AgentConfig);
            var repeated = Beat("99.0.0");
            repeated.UpdateFailure = new UpdateFailure { Version = "99.1.0", Stage = "install", Code = 1603, Attempts = 2, AtUnixMs = 1002 };
            await again.SendAsync(MsgType.Heartbeat, repeated);
            for (var i = 0; i < 100 && f.Get<Presence>().Get(deviceId)?.AuditedUpdateFailure is null; i++) await Task.Delay(20);
        }

        (await RowsAsync()).Should().Be(2);
        var dto = await f.Client(admin.Token).GetFromJsonAsync<JsonElement>($"/api/devices/{deviceId}");
        dto.GetProperty("updateFailure").GetProperty("attempts").GetInt32().Should().Be(2);
        dto.GetProperty("updateFailure").GetProperty("code").GetInt32().Should().Be(1603);
    }

    [Fact]
    public async Task UpdateOffer_WaitsWhileSessionActive_SentWhenLastSessionEnds()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        await agent.SendAsync(MsgType.Heartbeat, Beat("0.0.1"));
        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
        await ExpectStatusAsync(console, deviceId, s => s.Online);
        await console.SendAsync(MsgType.SessionRequest, new SessionRequest
        {
            RequestId = "r", DeviceId = deviceId.ToString(), Kind = SessionKind.Stream, Mode = SessionMode.Control,
        });
        (await console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser).Ok.Should().BeTrue();
        var start = (await agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);

        var version = $"7.{Random.Shared.Next(1000, 9999)}.0";
        var created = await f.Client(admin.Token).PostAsync("/api/admin/releases", Form(version, [1, 2, 3], ServerFixture.SignRelease(version, [1, 2, 3])));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        await f.Get<AgentPush>().PushConfigToAllAsync();
        (await agent.ReceiveAsync())!.Type.Should().Be(MsgType.AgentConfig, "no update offer while a remote session is active");

        await agent.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = start.SessionId, Reason = "helper_failed" });
        (await ExpectOfferAsync(agent)).Version.Should().Be(version);
        await f.Client(admin.Token).PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = false, groupIds = Array.Empty<int>() });

        // Only the newest upload can still be changed.
        var newer = version[..^1] + "1";
        (await f.Client(admin.Token).PostAsync("/api/admin/releases", Form(newer, [1], ServerFixture.SignRelease(newer, [1]), "false"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await f.Client(admin.Token).PutAsJsonAsync($"/api/admin/releases/{id}", new { allGroups = true })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task FlushLastSeen_SurvivesDeviceDeletedSinceHeartbeat()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        await agent.SendAsync(MsgType.Heartbeat, Beat("2.5.0"));
        var presence = f.Get<Presence>();
        var ghost = Guid.NewGuid(); // in memory, but its row is gone (deleted between heartbeat and flush)
        presence.Connect(ghost, new WsConn(System.Net.WebSockets.WebSocket.CreateFromStream(new MemoryStream(), new() { IsServer = true })));
        presence.Heartbeat(ghost, Beat("9.9.9"));
        for (var i = 0; i < 50 && presence.Get(deviceId)?.LastHeartbeat?.AgentVersion != "2.5.0"; i++) await Task.Delay(20);

        await f.Services.GetServices<IHostedService>().OfType<Housekeeping>().Single().FlushLastSeenAsync();
        presence.Forget(ghost);

        await using var db = f.Db();
        (await db.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceId)).AgentVersion.Should().Be("2.5.0");
    }

    [Fact]
    public async Task ClonedPc_WithOtherHardwareId_IsRefused_UntilAdminReset()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var original = new string('A', 64);
        var clone = new string('B', 64);
        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);

        await using (var first = await f.ConnectAsync("/ws/agent", "Device " + token, original)) // pins A
        {
            await first.ExpectAsync(MsgType.AgentConfig);
            (await f.ConnectFailureAsync("/ws/agent", "Device " + token, clone)).Should().Be(409);
            (await f.ConnectFailureAsync("/ws/agent", "Device " + token, clone)).Should().Be(409);
            await first.SendAsync(MsgType.Heartbeat, Beat());
            (await ExpectStatusAsync(console, deviceId, s => s.HardwareConflict && s.Online)).Online.Should().BeTrue("the pinned PC keeps its connection");
        }
        await using (var db = f.Db())
        {
            (await db.Devices.AsNoTracking().SingleAsync(d => d.Id == deviceId)).HardwareId.Should().Be(original);
            (await db.AuditLogs.CountAsync(a => a.DeviceId == deviceId && a.Action == "device.conflict")).Should().Be(1, "audited once per hour");
        }
        (await f.ConnectFailureAsync("/ws/agent", "Device " + token, "not-a-fingerprint")).Should().Be(101, "malformed or missing = no check (older agents)");

        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{deviceId}/reset-hardware", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ExpectStatusAsync(console, deviceId, s => !s.HardwareConflict);
        await using (var replaced = await f.ConnectAsync("/ws/agent", "Device " + token, clone)) // e.g. new mainboard: pins B
            await replaced.ExpectAsync(MsgType.AgentConfig);
        (await f.ConnectFailureAsync("/ws/agent", "Device " + token, original)).Should().Be(409);
        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{Guid.NewGuid()}/reset-hardware", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SettingsChange_PushesAgentConfig()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (_, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        (await f.Client(admin.Token).PutAsJsonAsync("/api/admin/settings", new { agentProtectionPassword = "pushed-secret-1" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var pushed = (await agent.ExpectAsync(MsgType.AgentConfig)).Unpack(AgentConfig.Parser);
        pushed.ProtectionPasswordHash.Should().StartWith("pbkdf2-sha256$");
    }

    [Fact]
    public async Task SecondConnection_ReplacesFirst()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        await using var first = await f.ConnectAsync("/ws/agent", "Device " + token);
        await first.ExpectAsync(MsgType.AgentConfig);
        await using var second = await f.ConnectAsync("/ws/agent", "Device " + token);
        await second.ExpectAsync(MsgType.AgentConfig);
        (await first.WaitClosedAsync()).Should().BeTrue();
        f.Get<Presence>().Get(deviceId)!.Online.Should().BeTrue();
    }

    private static MultipartFormDataContent Form(string version, byte[] package, string signature, string allGroups = "true", string groupIds = "")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(version), "version" },
            { new StringContent(signature), "signature" },
            { new StringContent(allGroups), "allGroups" },
            { new StringContent(groupIds), "groupIds" },
        };
        if (package.Length > 0) form.Add(new ByteArrayContent(package), "package", "agent.msi");
        return form;
    }

    public static async Task<DeviceStatus> ExpectStatusAsync(WsPeer console, Guid deviceId, Func<DeviceStatus, bool> match)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var st = (await console.ExpectAsync(MsgType.DeviceStatus, deadline - DateTime.UtcNow)).Unpack(DeviceStatus.Parser);
            if (st.DeviceId == deviceId.ToString() && match(st)) return st;
        }
        throw new TimeoutException("DeviceStatus not received");
    }
}
