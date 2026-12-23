using System.Net;
using System.Net.WebSockets;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RemoteHub.Protocol;
using RemoteHub.Server.Realtime;
using RemoteHub.Server.Security;

namespace RemoteHub.Server.Tests.Integration;

[Collection(ServerCollection.Name)]
public class SessionRelayTests(ServerFixture f)
{
    private sealed record Setup(TestUser Controller, Guid DeviceId, WsPeer Agent, WsPeer Console, int CustomerId);

    private async Task<Setup> SetupAsync()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, token) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var controller = await f.CreateUserAsync(Roles.User, new Grant("customer", customerId, "control"));
        var agent = await f.ConnectAsync("/ws/agent", "Device " + token);
        await agent.ExpectAsync(MsgType.AgentConfig);
        await agent.SendAsync(MsgType.Heartbeat, AgentTests.Beat());
        var console = await f.ConnectAsync("/ws/console", "Bearer " + controller.Token);
        await AgentTests.ExpectStatusAsync(console, deviceId, s => s.Online);
        return new Setup(controller, deviceId, agent, console, customerId);
    }

    private static async Task<SessionResponse> RequestAsync(WsPeer console, Guid deviceId, SessionKind kind, SessionMode mode, int monitor = 0, bool takeover = false)
    {
        var rid = Guid.NewGuid().ToString();
        await console.SendAsync(MsgType.SessionRequest, new SessionRequest { RequestId = rid, DeviceId = deviceId.ToString(), Kind = kind, Mode = mode, Monitor = monitor, Takeover = takeover });
        var resp = (await console.ExpectAsync(MsgType.SessionResponse)).Unpack(SessionResponse.Parser);
        resp.RequestId.Should().Be(rid);
        return resp;
    }

    [Fact]
    public async Task StreamSession_RelaysBothWays_BlocksSecondControl_AndEndsCleanly()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;

        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control, monitor: 0);
        resp.Ok.Should().BeTrue();
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        start.SessionId.Should().Be(resp.SessionId);
        start.AdminLogin.Should().Be(s.Controller.Login);
        start.AgentToken.Should().NotBeEmpty();
        var dto = await f.Client(s.Controller.Token).GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/devices/{s.DeviceId}");
        dto.GetProperty("activeSessions")[0].GetString().Should().Be("control:" + s.Controller.Login);

        // Second control request on the same device: busy. View is still allowed.
        (await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control)).Error.Code.Should().Be("busy");

        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var helperRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        // One-time token: reuse fails.
        (await f.ConnectFailureAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken)).Should().Be(401);
        (await f.ConnectFailureAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token)).Should().Be(409);

        await helperRelay.SendAsync(MsgType.Frame, new Frame { Codec = "jpeg-tiles", Width = 1920, Height = 1080, KeyFrame = true }, Channel.Stream, resp.SessionId);
        (await consoleRelay.ExpectAsync(MsgType.Frame)).Unpack(Frame.Parser).Codec.Should().Be("jpeg-tiles");
        await consoleRelay.SendAsync(MsgType.KeyEvent, new KeyEvent { VirtualKey = 0x41, Down = true }, Channel.Stream, resp.SessionId);
        (await helperRelay.ExpectAsync(MsgType.KeyEvent)).Unpack(KeyEvent.Parser).VirtualKey.Should().Be(0x41);
        await consoleRelay.SendAsync(MsgType.StreamSettings, new StreamSettings { Monitor = 1 }, Channel.Stream, resp.SessionId);
        await helperRelay.ExpectAsync(MsgType.StreamSettings);

        await consoleRelay.DisposeAsync();
        (await helperRelay.WaitClosedAsync()).Should().BeTrue();
        (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser).SessionId.Should().Be(resp.SessionId);
        (await s.Agent.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser).Reason.Should().Be("closed");

        await using var db = f.Db();
        var sid = Guid.Parse(resp.SessionId);
        (await db.Sessions.FindAsync(sid))!.EndedAt.Should().NotBeNull();
        var actions = await db.AuditLogs.Where(a => a.DeviceId == s.DeviceId).Select(a => a.Action).ToListAsync();
        actions.Should().Contain(["session.start", "session.monitor_switch", "session.end"]);
        RelaySocket.BytesRelayed.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ViewSession_DropsInput_ButForwardsFrames()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        start.Mode.Should().Be(SessionMode.View);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var helperRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);

        await consoleRelay.SendAsync(MsgType.MouseEvent, new MouseEvent { Action = MouseAction.Down }, Channel.Stream);
        await consoleRelay.SendAsync(MsgType.Clipboard, new Clipboard { Text = "secret" }, Channel.Stream);
        await consoleRelay.SendAsync(MsgType.Ping, new Ping { TimestampMs = 7 }, Channel.Stream);
        var first = await helperRelay.ReceiveAsync();
        first!.Type.Should().Be(MsgType.Ping, "input must be dropped in view mode");

        await helperRelay.SendAsync(MsgType.Frame, new Frame { FrameNo = 1 }, Channel.Stream);
        (await consoleRelay.ExpectAsync(MsgType.Frame)).Unpack(Frame.Parser).FrameNo.Should().Be(1UL);

        // Agent ends the session over its control channel.
        await s.Agent.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = resp.SessionId, Reason = "no_user_session" });
        (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser).Reason.Should().Be("no_user_session");
        (await consoleRelay.WaitClosedAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task RelayAttach_AfterTheSessionEnded_Is404_Not401()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View);
        await s.Agent.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = resp.SessionId, Reason = "no_user_session" });
        await s.Console.ExpectAsync(MsgType.SessionEnd);

        // The Console logs out on 401, so that must only mean a bad token.
        var path = $"/ws/relay?session_id={resp.SessionId}";
        (await f.ConnectFailureAsync(path, "Bearer " + s.Controller.Token)).Should().Be(404);
        (await f.ConnectFailureAsync(path, "Bearer nope")).Should().Be(401);
    }

    [Fact]
    public async Task FileSession_AuditsMetadata_AndConsoleCanEndViaControl()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        (await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.View)).Error.Code.Should().Be("invalid_request");
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.Control);
        resp.Ok.Should().BeTrue();
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);

        await consoleRelay.SendAsync(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = "t1", RemotePath = @"C:\mes\app.zip", Size = 10, Sha256Hex = "ab" }, Channel.File);
        await agentRelay.ExpectAsync(MsgType.FileUploadBegin);
        await agentRelay.SendAsync(MsgType.FileComplete, new FileComplete { TransferId = "t1", Ok = true, Sha256Hex = "ab" }, Channel.File);
        await consoleRelay.ExpectAsync(MsgType.FileComplete);

        await s.Console.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = resp.SessionId });
        (await agentRelay.WaitClosedAsync()).Should().BeTrue();

        await using var db = f.Db();
        var upload = await db.AuditLogs.SingleAsync(a => a.DeviceId == s.DeviceId && a.Action == "file.upload");
        upload.Detail.Should().Contain("app.zip").And.Contain("\"size\":10");
        (await db.AuditLogs.AnyAsync(a => a.DeviceId == s.DeviceId && a.Action == "file.complete")).Should().BeTrue();
    }

    [Fact]
    public async Task FileJob_WritesStartAndEnd_InsteadOfARowPerFile()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var api = f.Client(s.Controller.Token);
        var jobs = $"/api/devices/{s.DeviceId}/file-jobs";
        var id = Guid.NewGuid();
        object Job(string direction, params string[] paths) => new { id, direction, count = paths.Length, paths };
        (await api.PostAsJsonAsync(jobs, Job("sideways", @"C:\mes"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreach (var everything in new[] { @"C:\", @"\\", "" })
            (await api.PostAsJsonAsync(jobs, Job("upload", everything))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync(jobs, Job("upload"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync($"/api/devices/{Guid.NewGuid()}/file-jobs", Job("upload", @"C:\mes"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var viewer = await f.CreateUserAsync(Roles.User);
        (await f.Client(viewer.Token).PostAsJsonAsync(jobs, Job("upload", @"C:\mes"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await api.PostAsJsonAsync(jobs, Job("upload", @"C:\현장"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await api.PostAsJsonAsync(jobs, Job("upload", @"C:\현장"))).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        async Task UploadAsync(string path)
        {
            await consoleRelay.SendAsync(MsgType.FileUploadBegin, new FileUploadBegin { TransferId = path, RemotePath = path }, Channel.File);
            await agentRelay.ExpectAsync(MsgType.FileUploadBegin);
        }
        async Task OpAsync(FileOpKind kind, string path)
        {
            await consoleRelay.SendAsync(MsgType.FileOp, new FileOp { Kind = kind, Path = path }, Channel.File);
            await agentRelay.ExpectAsync(MsgType.FileOp);
        }
        async Task CompleteAsync(string path, bool ok)
        {
            await agentRelay.SendAsync(MsgType.FileComplete, new FileComplete { TransferId = path, Ok = ok }, Channel.File);
            await consoleRelay.ExpectAsync(MsgType.FileComplete);
        }
        await OpAsync(FileOpKind.Mkdir, @"C:\현장");
        await UploadAsync(@"C:\현장\a");
        await CompleteAsync(@"C:\현장\a", true);
        await UploadAsync(@"C:\현장\bad");
        await CompleteAsync(@"C:\현장\bad", false);
        await UploadAsync(@"C:\현장\last");
        await OpAsync(FileOpKind.Delete, @"C:\현장\b");
        await UploadAsync(@"C:\현장2\outside");
        await CompleteAsync(@"C:\현장2\outside", true);
        await UploadAsync(@"C:\현장\..\dots");

        (await f.Client(viewer.Token).PostAsJsonAsync($"{jobs}/{id}/end", new { result = "failed" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await api.PostAsJsonAsync($"{jobs}/{id}/end", new { result = "?" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync($"{jobs}/{id}/end", new { result = "completed", done = 1 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await api.PostAsJsonAsync($"{jobs}/{id}/end", new { result = "completed", done = 1 })).StatusCode.Should().Be(HttpStatusCode.NotFound, "it is over");
        await CompleteAsync(@"C:\현장\last", true); // the last one may be overtaken by the end
        await UploadAsync(@"C:\현장\later");

        await using var db = f.Db();
        var rows = await db.AuditLogs.Where(a => a.DeviceId == s.DeviceId && a.Action.StartsWith("file.")).OrderBy(a => a.Id).ToListAsync();
        rows.Select(r => r.Action).Should().Equal("file.job_start", "file.complete", "file.op", "file.upload", "file.complete", "file.upload", "file.job_end", "file.upload");
        rows[0].Detail.Should().Contain(@"C:\\현장").And.Contain("\"direction\":\"upload\"");
        rows[1].Detail.Should().Contain("\"ok\":false");
        rows[3].Detail.Should().Contain("outside");
        rows[5].Detail.Should().Contain("dots");
        rows[6].Detail.Should().Contain("\"result\":\"정상완료\"");
        rows[7].Detail.Should().Contain("later");
    }

    [Fact]
    public async Task FileJob_OfAConsoleThatIsGone_EndsAsFailed()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        var id = Guid.NewGuid();
        (await f.Client(s.Controller.Token).PostAsJsonAsync($"/api/devices/{s.DeviceId}/file-jobs",
            new { id, direction = "download", count = 1, paths = new[] { @"C:\log" } })).EnsureSuccessStatusCode();
        var jobs = f.Get<FileJobs>();
        await jobs.SweepAsync(DateTimeOffset.UtcNow + FileJobs.ConsoleGone * 2);
        await using var db = f.Db();
        var ends = db.AuditLogs.Where(a => a.DeviceId == s.DeviceId && a.Action == "file.job_end");
        (await ends.CountAsync()).Should().Be(0, "the Console is still connected");

        await s.Console.DisposeAsync();
        for (var i = 0; i < 100 && f.Get<ConsoleRegistry>().ForUser(s.Controller.Id).Any(); i++) await Task.Delay(50);
        await jobs.SweepAsync(DateTimeOffset.UtcNow + FileJobs.ConsoleGone * 4);
        (await ends.SingleAsync()).Detail.Should().Contain("실패").And.Contain("console_disconnected");
    }

    [Fact]
    public async Task FileJob_WhoseEndIsNeverReported_IsEndedAfterADay()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        (await f.Client(s.Controller.Token).PostAsJsonAsync($"/api/devices/{s.DeviceId}/file-jobs",
            new { id = Guid.NewGuid(), direction = "upload", count = 1, paths = new[] { @"C:\log" } })).EnsureSuccessStatusCode();
        await f.Get<FileJobs>().SweepAsync(DateTimeOffset.UtcNow + FileJobs.MaxDuration + TimeSpan.FromMinutes(1));
        await using var db = f.Db();
        (await db.AuditLogs.SingleAsync(a => a.DeviceId == s.DeviceId && a.Action == "file.job_end")).Detail.Should().Contain("timeout");
    }

    [Fact]
    public async Task TerminalSession_IsAdminOnly_AndAuditsEveryInputLine()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        (await RequestAsync(s.Console, s.DeviceId, SessionKind.Terminal, SessionMode.Control)).Error.Code.Should().Be("forbidden");

        var admin = await f.CreateUserAsync(Roles.Admin);
        await using var adminCtl = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
        var resp = await RequestAsync(adminCtl, s.DeviceId, SessionKind.Terminal, SessionMode.Control);
        resp.Ok.Should().BeTrue();
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        start.Kind.Should().Be(SessionKind.Terminal);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + admin.Token);
        await using var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);

        await consoleRelay.SendAsync(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.Terminal);
        await agentRelay.ExpectAsync(MsgType.TerminalOpen);
        await consoleRelay.SendAsync(MsgType.TerminalInput, new TerminalInput { Text = "ipconfig /all" }, Channel.Terminal);
        (await agentRelay.ExpectAsync(MsgType.TerminalInput)).Unpack(TerminalInput.Parser).Text.Should().Be("ipconfig /all");
        await agentRelay.SendAsync(MsgType.TerminalOutput, new TerminalOutput { Text = "Windows IP" }, Channel.Terminal);
        (await consoleRelay.ExpectAsync(MsgType.TerminalOutput)).Unpack(TerminalOutput.Parser).Text.Should().Be("Windows IP");

        await consoleRelay.SendAsync(MsgType.TerminalInput, new TerminalInput { Text = new string('x', ProtocolInfo.MaxTerminalInputChars + 1) }, Channel.Terminal);
        await consoleRelay.SendAsync(MsgType.Ping, new Ping { TimestampMs = 9 }, Channel.Terminal);
        (await agentRelay.ReceiveAsync())!.Type.Should().Be(MsgType.Ping, "an oversized line is neither audited nor run");

        await using var db = f.Db();
        (await db.AuditLogs.SingleAsync(a => a.DeviceId == s.DeviceId && a.Action == "terminal.open")).Detail.Should().Contain("Cmd");
        (await db.AuditLogs.SingleAsync(a => a.DeviceId == s.DeviceId && a.Action == "terminal.input")).Detail.Should().Contain("ipconfig /all");
    }

    [Fact]
    public async Task TerminalMessages_AreDropped_OutsideTerminalSessions()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);

        await consoleRelay.SendAsync(MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, Channel.File);
        await consoleRelay.SendAsync(MsgType.Ping, new Ping { TimestampMs = 3 }, Channel.File);
        (await agentRelay.ReceiveAsync())!.Type.Should().Be(MsgType.Ping, "a file session must not reach the shell");
    }

    [Fact]
    public async Task ViewOnlyUser_CannotControl_PowerOrSas()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await s.Console.DisposeAsync();
        var viewer = await f.CreateUserAsync(Roles.User, new Grant("customer", Rbac.NoGroup, "control"));
        await using var console = await f.ConnectAsync("/ws/console", "Bearer " + viewer.Token);
        (await RequestAsync(console, s.DeviceId, SessionKind.Stream, SessionMode.Control)).Error.Code.Should().Be("forbidden");
        (await RequestAsync(console, s.DeviceId, SessionKind.File, SessionMode.Control)).Error.Code.Should().Be("forbidden");
        (await RequestAsync(console, Guid.NewGuid(), SessionKind.Stream, SessionMode.View)).Error.Code.Should().Be("not_found");
        (await RequestAsync(console, s.DeviceId, SessionKind.Stream, SessionMode.View, monitor: -1)).Error.Code.Should().Be("invalid_request");

        await console.SendAsync(MsgType.PowerCommand, new PowerCommand { RequestId = "p1", DeviceId = s.DeviceId.ToString(), Action = PowerAction.Reboot });
        (await console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Error.Code.Should().Be("forbidden");
        await console.SendAsync(MsgType.SasRequest, new SasRequest { RequestId = "s1", DeviceId = s.DeviceId.ToString() });
        (await console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Error.Code.Should().Be("forbidden");
    }

    [Fact]
    public async Task ConsoleClosingRelay_SendsAgentSideACloseFrame_NotAReset()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var agentRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        await consoleRelay.SendAsync(MsgType.Ping, new Ping { TimestampMs = 1 }, Channel.File);
        await agentRelay.ExpectAsync(MsgType.Ping); // both sides attached and pumping

        await consoleRelay.DisposeAsync();

        // Aborting the agent side (TCP reset) made the agent log every normal close as "file session failed".
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await agentRelay.Socket.ReceiveAsync(new byte[1024], cts.Token);
        r.MessageType.Should().Be(WebSocketMessageType.Close);
        r.CloseStatus.Should().Be(WebSocketCloseStatus.NormalClosure);
    }

    [Fact]
    public async Task RevokedDevice_IsReportedAsRevoked()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var admin = await f.CreateUserAsync(Roles.Admin);
        (await f.Client(admin.Token).PostAsync($"/api/admin/devices/{s.DeviceId}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View)).Error.Code.Should().Be("revoked");
        await s.Console.SendAsync(MsgType.PowerCommand, new PowerCommand { RequestId = "p1", DeviceId = s.DeviceId.ToString(), Action = PowerAction.Reboot });
        (await s.Console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Error.Code.Should().Be("revoked");
    }

    [Fact]
    public async Task PowerAndSas_AreForwarded_Audited_AndAcknowledged()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        await s.Console.SendAsync(MsgType.PowerCommand, new PowerCommand { RequestId = "p1", DeviceId = s.DeviceId.ToString(), Action = PowerAction.Reboot });
        (await s.Agent.ExpectAsync(MsgType.PowerCommand)).Unpack(PowerCommand.Parser).Action.Should().Be(PowerAction.Reboot);
        (await s.Console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Ok.Should().BeTrue();
        await s.Console.SendAsync(MsgType.PowerCommand, new PowerCommand { RequestId = "p2", DeviceId = s.DeviceId.ToString() });
        (await s.Console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Error.Code.Should().Be("invalid_request");
        await s.Console.SendAsync(MsgType.SasRequest, new SasRequest { RequestId = "s1", DeviceId = s.DeviceId.ToString() });
        await s.Agent.ExpectAsync(MsgType.SasRequest);
        (await s.Console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).RequestId.Should().Be("s1");

        await using var db = f.Db();
        var actions = await db.AuditLogs.Where(a => a.DeviceId == s.DeviceId).Select(a => a.Action).ToListAsync();
        actions.Should().Contain(["device.power", "device.sas"]);
    }

    [Fact]
    public async Task Thumbnail_UploadIsPushedToRequestingConsole()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "th1", DeviceId = s.DeviceId.ToString() });
        var forwarded = (await s.Agent.ExpectAsync(MsgType.ThumbnailRequest)).Unpack(ThumbnailRequest.Parser);
        forwarded.MaxWidth.Should().Be(320);
        forwarded.UploadToken.Should().NotBeEmpty();
        // M2: a second request while one is in flight does not reach the agent; it shares the pending answer.
        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "th1b", DeviceId = s.DeviceId.ToString() });
        // Barrier: a console's messages are handled in order, so once this answer is back th1b has joined the pending request.
        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "sync", DeviceId = Guid.NewGuid().ToString() });
        (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser).RequestId.Should().Be("sync");

        var http = f.Client();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Session", forwarded.UploadToken);
        var body = new ThumbnailResult { Thumbnails = { new MonitorThumbnail { Index = 0, Width = 1920, Height = 1080, Jpeg = ByteString.CopyFrom(1, 2, 3) } } };
        var content = new ByteArrayContent(body.ToByteArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        (await http.PostAsync("/api/agent/thumbnails", content)).StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        (await http.PostAsync("/api/agent/thumbnails", new ByteArrayContent(body.ToByteArray()))).StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);

        var result = (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser);
        result.RequestId.Should().Be("th1");
        result.DeviceId.Should().Be(s.DeviceId.ToString());
        result.Thumbnails.Should().ContainSingle();
        var shared = (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser);
        shared.RequestId.Should().Be("th1b");
        shared.Thumbnails.Should().ContainSingle();

        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "th2", DeviceId = Guid.NewGuid().ToString() });
        (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser).Error.Code.Should().Be("not_found");

        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "th3", DeviceId = s.DeviceId.ToString(), MaxWidth = 5000 });
        var third = (await s.Agent.ExpectAsync(MsgType.ThumbnailRequest)).Unpack(ThumbnailRequest.Parser);
        third.MaxWidth.Should().Be(1920);
        var bad = new ByteArrayContent([0xFF, 0xFF, 0xFF]);
        var http3 = f.Client();
        http3.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Session", third.UploadToken);
        (await http3.PostAsync("/api/agent/thumbnails", bad)).StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser).Error.Code.Should().Be("bad_upload");
    }

    [Fact]
    public async Task OfflineDevice_AndForeignSession_AreRejected()
    {
        var s = await SetupAsync();
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View);
        resp.Ok.Should().BeTrue();
        var other = await f.CreateUserAsync(Roles.Admin);
        (await f.ConnectFailureAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + other.Token)).Should().Be(404);
        (await f.ConnectFailureAsync($"/ws/relay?session_id={Guid.NewGuid()}", "Session nope")).Should().Be(401);
        (await f.ConnectFailureAsync("/ws/relay?session_id=bad", "Session nope")).Should().Be(400);

        await s.Agent.DisposeAsync();
        await AgentTests.ExpectStatusAsync(s.Console, s.DeviceId, st => !st.Online);
        (await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View)).Error.Code.Should().Be("offline");
        await s.Console.SendAsync(MsgType.SasRequest, new SasRequest { RequestId = "s9", DeviceId = s.DeviceId.ToString() });
        (await s.Console.ExpectAsync(MsgType.CommandResult)).Unpack(CommandResult.Parser).Error.Code.Should().Be("offline");
        await s.Console.SendAsync(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "t9", DeviceId = s.DeviceId.ToString() });
        (await s.Console.ExpectAsync(MsgType.ThumbnailResult)).Unpack(ThumbnailResult.Parser).Error.Code.Should().Be("offline");
    }

    [Fact]
    public async Task UnpairedSession_TimesOut()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);

        var session = f.Get<SessionManager>().Get(Guid.Parse(resp.SessionId))!;
        // Simulate the 60 s pairing deadline passing.
        typeof(RelaySession).GetField("<CreatedAt>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session, DateTimeOffset.UtcNow.AddMinutes(-2));
        await f.Get<SessionManager>().SweepAsync();

        (await consoleRelay.WaitClosedAsync()).Should().BeTrue();
        (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser).Reason.Should().Be("timeout");
        // The control slot is free again.
        var again = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        again.Ok.Should().BeTrue();
    }
    [Fact]
    public async Task Admin_CanTakeOverControl_OthersStayBusy()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var held = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        held.Ok.Should().BeTrue();
        await s.Agent.ExpectAsync(MsgType.SessionStart);

        // A non-admin asking for a takeover is still busy.
        var other = await f.CreateUserAsync(Roles.User, new Grant("customer", s.CustomerId, "control"));
        await using var otherConsole = await f.ConnectAsync("/ws/console", "Bearer " + other.Token);
        var busy = await RequestAsync(otherConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control, takeover: true);
        busy.Error.Code.Should().Be("busy");
        busy.Error.Message.Should().Contain(s.Controller.Login, "the console shows who holds control");

        var admin = await f.CreateUserAsync(Roles.Admin);
        await using var adminConsole = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
        (await RequestAsync(adminConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control)).Error.Code.Should().Be("busy");
        var taken = await RequestAsync(adminConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control, takeover: true);
        taken.Ok.Should().BeTrue();

        var end = (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser);
        (end.SessionId, end.Reason).Should().Be((held.SessionId, "taken_over"));
        await using var db = f.Db();
        (await db.AuditLogs.AnyAsync(a => a.DeviceId == s.DeviceId && a.Action == "session.takeover" && a.Actor == admin.Login))
            .Should().BeTrue();
    }

    [Fact]
    public async Task Takeover_AlsoEndsTheHoldersFileSessions()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var held = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        await s.Agent.ExpectAsync(MsgType.SessionStart);
        var file = await RequestAsync(s.Console, s.DeviceId, SessionKind.File, SessionMode.Control);
        file.Ok.Should().BeTrue();
        await s.Agent.ExpectAsync(MsgType.SessionStart);

        var admin = await f.CreateUserAsync(Roles.Admin);
        await using var adminConsole = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
        (await RequestAsync(adminConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control, takeover: true)).Ok.Should().BeTrue();

        var ended = new HashSet<(string, string)>();
        for (var i = 0; i < 2; i++)
        {
            var end = (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser);
            ended.Add((end.SessionId, end.Reason));
        }
        ended.Should().BeEquivalentTo(new[] { (held.SessionId, "taken_over"), (file.SessionId, "taken_over") });
    }

    private static void BackdateInput(RelaySession session, TimeSpan by) =>
        typeof(RelaySession).GetField("_lastInputTicks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session, DateTimeOffset.UtcNow.Subtract(by).UtcTicks);

    [Fact]
    public async Task IdleControl_SwitchesToView_AndCanBeRegained()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var helperRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        var sessions = f.Get<SessionManager>();
        var session = sessions.Get(Guid.Parse(resp.SessionId))!;
        await session.Paired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        BackdateInput(session, SessionManager.ControlIdleTimeout);
        await sessions.SweepAsync();

        var toConsole = (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser);
        (toConsole.Mode, toConsole.Reason).Should().Be((SessionMode.View, "idle"));
        (await helperRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser).Mode.Should().Be(SessionMode.View);
        session.IsEnded.Should().BeFalse("idle demotes to view instead of ending");

        // Input is no longer relayed, and the control slot is free for someone else.
        await consoleRelay.SendAsync(MsgType.KeyEvent, new KeyEvent { VirtualKey = 0x41, Down = true }, Channel.Stream, resp.SessionId);
        await consoleRelay.SendAsync(MsgType.ControlRequest, new ControlRequest(), Channel.Stream, resp.SessionId);
        var regained = (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser);
        (regained.Mode, regained.Reason).Should().Be((SessionMode.Control, "regained"));
        var next = await helperRelay.ExpectAsync(MsgType.SessionMode);
        next.Unpack(SessionModeChanged.Parser).Mode.Should().Be(SessionMode.Control, "the key sent while in view never reached the helper");

        await using var db = f.Db();
        (await db.AuditLogs.CountAsync(a => a.DeviceId == s.DeviceId && a.Action == "session.mode_change")).Should().Be(2);
    }

    [Fact]
    public async Task Regain_IsRefused_WhileSomeoneElseHoldsControl()
    {
        var s = await SetupAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        await using var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        await using var helperRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        var sessions = f.Get<SessionManager>();
        var session = sessions.Get(Guid.Parse(resp.SessionId))!;
        await session.Paired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        BackdateInput(session, SessionManager.ControlIdleTimeout);
        await sessions.SweepAsync();
        await consoleRelay.ExpectAsync(MsgType.SessionMode);

        var other = await f.CreateUserAsync(Roles.User, new Grant("customer", s.CustomerId, "control"));
        await using var otherConsole = await f.ConnectAsync("/ws/console", "Bearer " + other.Token);
        (await RequestAsync(otherConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control)).Ok.Should().BeTrue();

        await consoleRelay.SendAsync(MsgType.ControlRequest, new ControlRequest(), Channel.Stream, resp.SessionId);
        var busy = (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser);
        (busy.Mode, busy.Reason, busy.Holder).Should().Be((SessionMode.View, "busy", other.Login));
        session.Mode.Should().Be(SessionMode.View);
    }

#pragma warning disable EF1003 // DDL takes no parameters; the values are a Guid and an int
    /// <summary>The device's mode changes cannot be audited: the insert fails after <paramref name="seconds"/>.</summary>
    private async Task<string> BreakModeAuditAsync(Guid deviceId, int seconds)
    {
        var trigger = "TR_Test_" + deviceId.ToString("N");
        await using var db = f.Db();
        await db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} ON AuditLogs AFTER INSERT AS "
            + $"IF EXISTS (SELECT 1 FROM inserted WHERE DeviceId = '{deviceId}' AND Action = 'session.mode_change') "
            + $"BEGIN WAITFOR DELAY '00:00:0{seconds}'; THROW 50001, 'audit store down', 1; END");
        return trigger;
    }

    private async Task DropTriggerAsync(string trigger)
    {
        await using var db = f.Db();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER " + trigger);
    }
#pragma warning restore EF1003

    private async Task<(Setup S, RelaySession Session, WsPeer Console, WsPeer Helper)> DemotedAsync()
    {
        var s = await SetupAsync();
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.Control);
        var start = (await s.Agent.ExpectAsync(MsgType.SessionStart)).Unpack(SessionStart.Parser);
        var consoleRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Bearer " + s.Controller.Token);
        var helperRelay = await f.ConnectAsync($"/ws/relay?session_id={resp.SessionId}", "Session " + start.AgentToken);
        var sessions = f.Get<SessionManager>();
        var session = sessions.Get(Guid.Parse(resp.SessionId))!;
        await session.Paired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        BackdateInput(session, SessionManager.ControlIdleTimeout);
        await sessions.SweepAsync();
        await consoleRelay.ExpectAsync(MsgType.SessionMode);
        await helperRelay.ExpectAsync(MsgType.SessionMode);
        return (s, session, consoleRelay, helperRelay);
    }

    [Fact]
    public async Task Regain_WithoutAudit_StaysInView_AndSaysWhy()
    {
        var (s, session, consoleRelay, helperRelay) = await DemotedAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        await using var c = consoleRelay;
        await using var h = helperRelay;
        var trigger = await BreakModeAuditAsync(s.DeviceId, 0);
        try
        {
            await consoleRelay.SendAsync(MsgType.ControlRequest, new ControlRequest(), Channel.Stream, session.Id.ToString());
            await consoleRelay.SendAsync(MsgType.KeyEvent, new KeyEvent { VirtualKey = 0x41, Down = true }, Channel.Stream, session.Id.ToString());
            var refused = (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser);
            (refused.Mode, refused.Reason).Should().Be((SessionMode.View, "audit_unavailable"));
            session.Mode.Should().Be(SessionMode.View);
            var state = f.Get<Presence>().Get(s.DeviceId)!;
            lock (state) state.ActiveSessions.Should().Equal("view:" + s.Controller.Login);
        }
        finally { await DropTriggerAsync(trigger); }

        await consoleRelay.SendAsync(MsgType.ControlRequest, new ControlRequest(), Channel.Stream, session.Id.ToString());
        (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser).Reason.Should().Be("regained");
        (await helperRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser)
            .Mode.Should().Be(SessionMode.Control, "neither the refused change nor the key reached the helper");
    }

    private sealed class BrokenDb : IDbContextFactory<RemoteHub.Server.Data.AppDb>
    {
        public RemoteHub.Server.Data.AppDb CreateDbContext() => throw new InvalidOperationException("db down");
    }

    [Fact]
    public async Task Regain_WhileTheDbIsDown_StaysInView_AndSaysWhy()
    {
        var (s, session, consoleRelay, helperRelay) = await DemotedAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        await using var c = consoleRelay;
        await using var h = helperRelay;
        var sessions = ActivatorUtilities.CreateInstance<SessionManager>(f.Services, new BrokenDb());

        await sessions.RegainControlAsync(session);

        (await consoleRelay.ExpectAsync(MsgType.SessionMode)).Unpack(SessionModeChanged.Parser).Reason.Should().Be("audit_unavailable");
        session.Mode.Should().Be(SessionMode.View);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Regain_WithoutAudit_LeavesASessionAloneThatEndedOrWasTakenOverMeanwhile(bool takeover)
    {
        var (s, session, consoleRelay, helperRelay) = await DemotedAsync();
        await using var agentCtl = s.Agent;
        await using var consoleCtl = s.Console;
        await using var c = consoleRelay;
        await using var h = helperRelay;
        var trigger = await BreakModeAuditAsync(s.DeviceId, 2);
        try
        {
            var sessions = f.Get<SessionManager>();
            var regain = sessions.RegainControlAsync(session);
            for (var i = 0; i < 50 && session.Mode != SessionMode.Control; i++) await Task.Delay(20);
            session.Mode.Should().Be(SessionMode.Control, "the slot is reserved while the audit row is written");
            if (takeover)
            {
                var admin = await f.CreateUserAsync(Roles.Admin);
                await using var adminConsole = await f.ConnectAsync("/ws/console", "Bearer " + admin.Token);
                (await RequestAsync(adminConsole, s.DeviceId, SessionKind.Stream, SessionMode.Control, takeover: true)).Ok.Should().BeTrue();
                await regain.WaitAsync(TimeSpan.FromSeconds(10));
                var state = f.Get<Presence>().Get(s.DeviceId)!;
                lock (state) state.ActiveSessions.Should().Equal("control:" + admin.Login);
            }
            else
            {
                await sessions.EndAsync(session, "closed");
                await regain.WaitAsync(TimeSpan.FromSeconds(10));
                var state = f.Get<Presence>().Get(s.DeviceId)!;
                lock (state) state.ActiveSessions.Should().BeEmpty();
            }
            session.IsEnded.Should().BeTrue();
            session.Mode.Should().Be(SessionMode.Control, "the regain left the ended session alone");
        }
        finally { await DropTriggerAsync(trigger); }
    }

    [Fact]
    public async Task DeviceOfflineFor30s_EndsItsSessions()
    {
        var s = await SetupAsync();
        await using var consoleCtl = s.Console;
        var resp = await RequestAsync(s.Console, s.DeviceId, SessionKind.Stream, SessionMode.View);
        await s.Agent.ExpectAsync(MsgType.SessionStart);
        await s.Agent.DisposeAsync();
        await AgentTests.ExpectStatusAsync(s.Console, s.DeviceId, st => !st.Online);

        var sessions = f.Get<SessionManager>();
        await sessions.SweepAsync();
        sessions.Get(Guid.Parse(resp.SessionId))!.IsEnded.Should().BeFalse("a brief reconnect keeps the session");

        var state = f.Get<Presence>().Get(s.DeviceId)!;
        lock (state) state.LastSeen = DateTimeOffset.UtcNow - Presence.HeartbeatTimeout;
        await sessions.SweepAsync();
        var end = (await s.Console.ExpectAsync(MsgType.SessionEnd)).Unpack(SessionEnd.Parser);
        (end.SessionId, end.Reason).Should().Be((resp.SessionId, "agent_offline"));
    }

    [Fact]
    public async Task Startup_ClosesSessionsLeftOpenByPreviousRun()
    {
        var admin = await f.CreateUserAsync(Roles.Admin);
        var customerId = await f.CreateCustomerAsync();
        var (deviceId, _) = await f.EnrollDeviceAsync(admin.Token, customerId);
        var orphan = Guid.NewGuid();
        await using (var db = f.Db())
        {
            db.Sessions.Add(new RemoteHub.Server.Data.Session
            {
                Id = orphan, DeviceId = deviceId, AdminUserId = admin.Id, Kind = "Stream", Mode = "Control",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            });
            await db.SaveChangesAsync();
        }

        await RemoteHub.Server.Bootstrap.CloseOrphanSessionsAsync(f.Services);

        await using var check = f.Db();
        var row = await check.Sessions.AsNoTracking().SingleAsync(x => x.Id == orphan);
        row.EndedAt.Should().NotBeNull();
        row.EndReason.Should().Be("server_restart");
        var end = await check.AuditLogs.Where(a => a.DeviceId == deviceId && a.Action == "session.end").ToListAsync();
        end.Should().ContainSingle(a => a.Actor == admin.Login && a.Detail.Contains(orphan.ToString()) && a.Detail.Contains("server_restart"));
    }
}
