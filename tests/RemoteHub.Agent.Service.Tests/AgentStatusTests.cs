using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class AgentStatusTests
    {
        [Fact]
        public void Classify_MapsFailuresToStates()
        {
            Assert.Equal(AgentStatus.InvalidCode, AgentStatus.Classify(new EnrollException(401, "x")));
            Assert.Equal(AgentStatus.InvalidCode, AgentStatus.Classify(new EnrollException(409, "name taken")));
            Assert.Equal(AgentStatus.Error, AgentStatus.Classify(new EnrollException(429, "x")));
            Assert.Equal(AgentStatus.Revoked, AgentStatus.Classify(new WsHandshakeException(401, "x")));
            Assert.Equal(AgentStatus.HardwareConflict, AgentStatus.Classify(new WsHandshakeException(409, "x")));
            Assert.Equal(AgentStatus.CertMismatch, AgentStatus.Classify(new AuthenticationException("x")));
            Assert.Equal(AgentStatus.CertMismatch, AgentStatus.Classify(new HttpRequestException("x", new WebException("x", WebExceptionStatus.TrustFailure))));
            Assert.Equal(AgentStatus.Unreachable, AgentStatus.Classify(new SocketException(10061)));
            Assert.Equal(AgentStatus.Unreachable, AgentStatus.Classify(new HttpRequestException("x", new WebException("x", WebExceptionStatus.NameResolutionFailure))));
            Assert.Equal(AgentStatus.Unreachable, AgentStatus.Classify(new IOException("x")));
            Assert.Equal(AgentStatus.Error, AgentStatus.Classify(new InvalidOperationException("x")));
        }

        [Fact]
        public async Task Host_RejectedCode_WritesInvalidCode_WithoutTheCode()
        {
            using (var dir = new TempDir())
            using (var server = new TestHttpServer(ctx => TestHttpServer.WriteAsync(ctx, 401, Encoding.UTF8.GetBytes("{\"error\":\"invalid_code\"}"))))
            {
                var paths = new AgentPaths(dir.Path);
                new AgentSettings { ServerUrl = server.Url, EnrollCode = "SECRETCODE22" }.Save(paths.AgentJson);
                using (var cts = new CancellationTokenSource(1500)) await new AgentHost(paths).RunAsync(cts.Token);

                var text = File.ReadAllText(paths.StatusJson);
                Assert.DoesNotContain("SECRETCODE22", text);
                var d = Json.Parse(text);
                Assert.Equal(AgentStatus.InvalidCode, Json.GetString(d, "state"));
                var at = DateTime.Parse(Json.GetString(d, "at"), null, System.Globalization.DateTimeStyles.RoundtripKind);
                Assert.Equal(DateTimeKind.Utc, at.Kind);
                Assert.InRange(at, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddSeconds(1));
            }
        }

        [Fact]
        public async Task Host_Connected_WritesConnected_WhileTheConnectionIsOpen()
        {
            using (var dir = new TempDir())
            {
                var release = new TaskCompletionSource<bool>();
                using (var server = new TestHttpServer(async ctx => { await ctx.AcceptWebSocketAsync(null); await release.Task; }))
                using (var cts = new CancellationTokenSource())
                {
                    var paths = new AgentPaths(dir.Path);
                    new AgentSettings { ServerUrl = server.Url }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("d", "SECRETTOKEN"));
                    var run = new AgentHost(paths).RunAsync(cts.Token);
                    for (int i = 0; i < 100 && !File.Exists(paths.StatusJson); i++) await Task.Delay(100);
                    var text = File.ReadAllText(paths.StatusJson);
                    Assert.Equal(AgentStatus.Connected, Json.GetString(Json.Parse(text), "state"));
                    Assert.DoesNotContain("SECRETTOKEN", text);
                    cts.Cancel();
                    release.TrySetResult(true);
                    await Task.WhenAny(run, Task.Delay(10000));
                }
            }
        }

        /// <summary>An exception here reaches ServiceBase.OnStop: Windows then keeps the service "running" and an MSI update or removal fails (1921).</summary>
        [Fact]
        public async Task Host_StoppedWhileConnected_EndsWithoutError()
        {
            using (var dir = new TempDir())
            {
                var heartbeat = new TaskCompletionSource<bool>();
                var release = new TaskCompletionSource<bool>();
                using (var server = new TestHttpServer(async ctx =>
                {
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    await ws.ReceiveAsync(new ArraySegment<byte>(new byte[4096]), CancellationToken.None);
                    heartbeat.TrySetResult(true);
                    await release.Task;
                }))
                using (var cts = new CancellationTokenSource())
                {
                    var paths = new AgentPaths(dir.Path);
                    new AgentSettings { ServerUrl = server.Url }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("d", "t"));
                    var run = new AgentHost(paths).RunAsync(cts.Token);
                    Assert.Same(heartbeat.Task, await Task.WhenAny(heartbeat.Task, Task.Delay(15000)));
                    await Task.Delay(500); // now idle, waiting for the next message: the normal state when Windows stops the service

                    cts.Cancel();
                    Assert.Same(run, await Task.WhenAny(run, Task.Delay(10000)));
                    release.TrySetResult(true);

                    Assert.Null(run.Exception);
                }
            }
        }

        [Fact]
        public void Write_FailureIsNotFatal()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                Directory.CreateDirectory(paths.StatusJson);
                AgentStatus.Write(paths, AgentStatus.Connected);
            }
        }
    }
}
