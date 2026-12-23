using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>HttpListener stand-in for the server (http://localhost needs no URL ACL).</summary>
    public sealed class TestHttpServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Func<HttpListenerContext, Task> _handler;

        public TestHttpServer(Func<HttpListenerContext, Task> handler)
        {
            _handler = handler;
            AgentSettings.AllowInsecureForTests = true; // loopback http:// server; production requires https
            _listener = Listen();
            Task.Run(LoopAsync);
        }

        /// <summary>HttpListener cannot pick a port itself, and another process can take a free one before Start: try the next.</summary>
        private HttpListener Listen()
        {
            for (int attempt = 1; ; attempt++)
            {
                Port = Ports.Free();
                var listener = new HttpListener(); // a failed Start disposes it
                listener.Prefixes.Add("http://localhost:" + Port + "/");
                try { listener.Start(); return listener; }
                catch (HttpListenerException) when (attempt < 20) { }
            }
        }

        public int Port { get; private set; }
        public string Url { get { return "http://localhost:" + Port; } }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                var _ = Task.Run(async () =>
                {
                    try { await _handler(ctx); }
                    catch (Exception) { try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch (Exception) { } }
                });
            }
        }

        public static async Task WriteAsync(HttpListenerContext ctx, int status, byte[] body, string contentType = "application/json")
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
            ctx.Response.Close();
        }

        public void Dispose() { _listener.Close(); }
    }

    public class EnrollmentTests
    {
        [Fact]
        public async Task Enroll_PostsCodeAndParsesCredentials()
        {
            string body = null;
            using (var server = new TestHttpServer(async ctx =>
            {
                body = new StreamReader(ctx.Request.InputStream).ReadToEnd();
                Assert.Equal("/api/agent/enroll", ctx.Request.Url.AbsolutePath);
                await TestHttpServer.WriteAsync(ctx, 200, Encoding.UTF8.GetBytes("{\"deviceId\":42,\"deviceToken\":\"tok\"}"));
            }))
            {
                var creds = await ServerApi.EnrollAsync(new AgentSettings { ServerUrl = server.Url, EnrollCode = "ABC-123" }, "PC1", "Windows X", CancellationToken.None);
                Assert.Equal("42", creds.DeviceId);
                Assert.Equal("tok", creds.DeviceToken);
                Assert.Contains("\"code\":\"ABC-123\"", body);
                Assert.Contains("\"machineName\":\"PC1\"", body);
                Assert.Contains("\"os\":\"Windows X\"", body);
            }
        }

        [Theory]
        [InlineData(400, "{\"error\":\"invalid_code\"}")]
        [InlineData(200, "{\"deviceId\":\"x\"}")]
        public async Task Enroll_Failure_Throws(int status, string response)
        {
            using (var server = new TestHttpServer(ctx => TestHttpServer.WriteAsync(ctx, status, Encoding.UTF8.GetBytes(response))))
                await Assert.ThrowsAnyAsync<System.Net.Http.HttpRequestException>(() =>
                    ServerApi.EnrollAsync(new AgentSettings { ServerUrl = server.Url, EnrollCode = "x" }, "PC", "os", CancellationToken.None));
        }

        [Fact]
        public void CreateClient_WithProxy_Configured()
        {
            using (var http = ServerApi.CreateClient(new AgentSettings { ServerUrl = "https://hub", Proxy = "http://proxy:3128" }, TimeSpan.FromSeconds(5)))
                Assert.Equal(new Uri("https://hub/"), http.BaseAddress);
        }
    }

    public class UpdaterTests : IDisposable
    {
        private readonly RSA _key = RSA.Create();
        private readonly TempDir _dir = new TempDir();
        private static readonly byte[] Package = Encoding.ASCII.GetBytes("fake msi bytes");

        public UpdaterTests() { _key.KeySize = 2048; }

        public void Dispose()
        {
            _key.Dispose();
            _dir.Dispose();
        }

        private static string Sha(byte[] b)
        {
            using (var s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
        }

        private const string V = "99.0.0";

        /// <summary>Signature over "&lt;version&gt;|&lt;sha256&gt;" as tools\sign-package.ps1 makes it.</summary>
        private string Sign(byte[] b, string version = V)
        {
            return Convert.ToBase64String(_key.SignData(ReleaseSignature.Payload(version, Sha(b)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        [Fact]
        public void Verify_ValidSignature()
        {
            Assert.True(Updater.Verify(Package, V, Sha(Package), Sign(Package), _key.ToXmlString(false)));
        }

        [Fact]
        public void Verify_RejectsPackageOfferedUnderAnotherVersion()
        {
            // A signed 1.0.0 package relabelled 99.0.0 (downgrade disguised as an upgrade) must not verify.
            Assert.False(Updater.Verify(Package, "99.0.0", Sha(Package), Sign(Package, "1.0.0"), _key.ToXmlString(false)));
            Assert.True(Updater.Verify(Package, "1.0.0", Sha(Package), Sign(Package, "1.0.0"), _key.ToXmlString(false)));
        }

        [Fact]
        public void Verify_Rejects_TamperedHashSignatureOrKey()
        {
            var pub = _key.ToXmlString(false);
            var sig = Sign(Package);
            var tampered = Encoding.ASCII.GetBytes("fake msi bytez");
            Assert.False(Updater.Verify(tampered, V, Sha(Package), sig, pub));
            Assert.False(Updater.Verify(tampered, V, Sha(tampered), sig, pub));
            Assert.False(Updater.Verify(Package, V, Sha(Package), "not-base64!", pub));
            Assert.False(Updater.Verify(Package, V, Sha(Package), Convert.ToBase64String(new byte[256]), pub));
            Assert.False(Updater.Verify(Package, V, Sha(Package), sig)); // embedded key did not sign this
            Assert.False(Updater.Verify(null, V, "", "", pub));
            Assert.False(Updater.Verify(Package, "", Sha(Package), sig, pub));
        }

        [Fact]
        public void EmbeddedKey_Is3072BitPublicOnly()
        {
            using (var rsa = new RSACng())
            {
                rsa.FromXmlString(Updater.PublicKeyXml);
                Assert.Equal(3072, rsa.KeySize);
            }
            Assert.DoesNotContain("<D>", Updater.PublicKeyXml);
        }

        [Fact]
        public void EmbeddedKey_MatchesDevSigningKey_WhenPresent()
        {
            var keyFile = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\..\..\secrets\update-signing-key.xml"));
            if (!File.Exists(keyFile)) return; // secrets/ is gitignored; only checked on the dev machine
            using (var priv = new RSACng())
            {
                priv.FromXmlString(File.ReadAllText(keyFile));
                var sig = Convert.ToBase64String(priv.SignData(ReleaseSignature.Payload(V, Sha(Package)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                Assert.True(Updater.Verify(Package, V, Sha(Package), sig));
            }
        }

        [Theory]
        [InlineData("1.0.1", "1.0.0", true)]
        [InlineData("2.0", "1.9.9", true)]
        [InlineData("1.0.0", "1.0.0", false)]
        [InlineData("0.9", "1.0.0", false)]
        [InlineData("garbage", "1.0.0", false)]
        public void IsNewer(string offered, string current, bool expected)
        {
            Assert.Equal(expected, Updater.IsNewer(offered, current));
        }

        [Fact]
        public async Task DownloadAndVerify_UsesDeviceAuth_AndReturnsVerifiedMsi()
        {
            string auth = null;
            using (var server = new TestHttpServer(ctx =>
            {
                auth = ctx.Request.Headers["Authorization"];
                return TestHttpServer.WriteAsync(ctx, 200, Package, "application/octet-stream");
            }))
            {
                var updater = new Updater(new AgentPaths(_dir.Path), _key.ToXmlString(false));
                var settings = new AgentSettings { ServerUrl = server.Url };
                var u = new UpdateAvailable { Version = "99.0.0", DownloadPath = "/api/agent/releases/99.0.0/package", Sha256Hex = Sha(Package), SignatureB64 = Sign(Package) };
                string msi, folder;
                using (var pkg = await updater.DownloadAndVerifyAsync(u, settings, "devtok", CancellationToken.None))
                {
                    msi = pkg.Path;
                    folder = Path.GetDirectoryName(msi);
                    Assert.Equal("Device devtok", auth);
                    Assert.Equal(Package, File.ReadAllBytes(msi)); // readers allowed (msiexec)
                    // H3 TOCTOU: random per-download folder, and the verified file cannot be rewritten, replaced or deleted while held.
                    Assert.Equal(Path.Combine(_dir.Path, "updates"), Path.GetDirectoryName(folder));
                    Assert.Matches("^[0-9a-f]{32}$", Path.GetFileName(folder));
                    Assert.ThrowsAny<IOException>(() => File.OpenWrite(msi).Dispose());
                    Assert.ThrowsAny<IOException>(() => File.Delete(msi));
                    Assert.ThrowsAny<IOException>(() => File.Move(msi, msi + ".x"));
                    Assert.True(Directory.GetAccessControl(folder).AreAccessRulesProtected);
                }
                Assert.False(Directory.Exists(folder)); // released and cleaned up

                u.SignatureB64 = Sign(Encoding.ASCII.GetBytes("other"));
                await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAndVerifyAsync(u, settings, "devtok", CancellationToken.None));
                Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_dir.Path, "updates")));

                u.Version = "0.0.1";
                Assert.Null(await updater.DownloadAndVerifyAsync(u, settings, "devtok", CancellationToken.None));
            }
        }

        [Fact]
        public async Task DownloadAndVerify_StaysBusyUntilPackageReleased()
        {
            using (var server = new TestHttpServer(ctx => TestHttpServer.WriteAsync(ctx, 200, Package, "application/octet-stream")))
            {
                var updater = new Updater(new AgentPaths(_dir.Path), _key.ToXmlString(false));
                var settings = new AgentSettings { ServerUrl = server.Url };
                var u = new UpdateAvailable { Version = "99.0.0", DownloadPath = "p", Sha256Hex = Sha(Package), SignatureB64 = Sign(Package) };
                using (var first = await updater.DownloadAndVerifyAsync(u, settings, "t", CancellationToken.None))
                {
                    Assert.NotNull(first);
                    Assert.Null(await updater.DownloadAndVerifyAsync(u, settings, "t", CancellationToken.None)); // install still pending
                }
                using (var again = await updater.DownloadAndVerifyAsync(u, settings, "t", CancellationToken.None))
                    Assert.NotNull(again);
            }
        }

        [Fact]
        public async Task Download_HttpError_Throws()
        {
            using (var server = new TestHttpServer(ctx => TestHttpServer.WriteAsync(ctx, 401, new byte[0])))
            {
                var updater = new Updater(new AgentPaths(_dir.Path), _key.ToXmlString(false));
                var u = new UpdateAvailable { Version = "99.0.0", DownloadPath = "x", Sha256Hex = "a", SignatureB64 = "b" };
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() =>
                    updater.DownloadAndVerifyAsync(u, new AgentSettings { ServerUrl = server.Url }, "t", CancellationToken.None));
            }
        }
    }

    /// <summary>Which of several offers is tried again after a failed update.</summary>
    public class UpdateRetryTests : IDisposable
    {
        private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(700);
        private readonly TempDir _dir = new TempDir();
        private readonly ConcurrentQueue<string> _requests = new ConcurrentQueue<string>();
        private readonly TaskCompletionSource<bool> _failFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TestHttpServer _server;
        private readonly AgentRuntime _runtime;

        /// <summary>Every download fails; the first one only once <see cref="_failFirst"/> is set.</summary>
        public UpdateRetryTests()
        {
            _server = new TestHttpServer(async ctx =>
            {
                _requests.Enqueue(ctx.Request.Url.AbsolutePath);
                await _failFirst.Task;
                await TestHttpServer.WriteAsync(ctx, 500, new byte[0]);
            });
            _runtime = new AgentRuntime(new AgentPaths(_dir.Path), retryDelay: Delay);
            _runtime.SetIdentity(new AgentSettings { ServerUrl = _server.Url }, new DeviceCredentials("d", "t"));
        }

        public void Dispose()
        {
            _runtime.Update(new UpdateAvailable()); // no retry after the test
            _server.Dispose();
            _dir.Dispose();
        }

        private void Offer(string version, string path) { _runtime.Update(new UpdateAvailable { Version = version, DownloadPath = path }); }

        private static async Task Until(Func<bool> condition)
        {
            for (int i = 0; !condition(); i++)
            {
                Assert.True(i < 500, "the condition must become true");
                await Task.Delay(20);
            }
        }

        [Fact]
        public async Task OfferDuringAnotherUpdate_IsTriedLater_AndOnlyTheNewestOne()
        {
            Offer("99.0.0", "a");
            await Until(() => _requests.Count == 1);
            Offer("99.1.0", "b1");
            Offer("99.1.0", "b2");
            await Task.Delay(Delay); // both have found the first one in progress
            _failFirst.SetResult(true);
            await Until(() => _requests.Contains("/b2"));
            Assert.Equal(new[] { "/a", "/b2" }, _requests);
        }

        [Fact]
        public async Task OfferDuringAnotherUpdate_ThatIsNotNewer_IsNotTriedLater()
        {
            Offer("99.0.0", "a");
            await Until(() => _requests.Count == 1);
            Offer("0.0.1", "old");
            await Task.Delay(Delay);
            _failFirst.SetResult(true);
            await Until(() => _runtime.UpdateFailure != null);
            await Task.Delay(Delay + Delay);
            Assert.Equal(new[] { "/a" }, _requests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EmptyOffer_DropsThePendingRetry_WithoutADownloadOrAFailure(bool withdrawn)
        {
            _failFirst.SetResult(true);
            Offer("99.0.0", "a");
            await Until(() => _runtime.UpdateFailure != null);
            if (!withdrawn)
            {
                await Until(() => _requests.Count > 1); // the retry this test is about
                return;
            }
            Offer("", "");
            await Task.Delay(Delay + Delay);
            Assert.Equal(new[] { "/a" }, _requests);
            Assert.Equal(1, _runtime.UpdateFailure.Attempts);
            Assert.Equal("99.0.0", _runtime.UpdateFailure.Version);
        }
    }

    public class UpdateWithdrawnTests
    {
        /// <summary>The package is not an MSI: if msiexec is started after all, it refuses it (1620) and a failure is recorded.</summary>
        [Theory]
        [InlineData("")]
        [InlineData("0.0.1")] // an older release still has this PC as a target
        public async Task ReleaseWithdrawnDuringTheDownload_IsNotInstalled(string offeredInstead)
        {
            using (var dir = new TempDir())
            using (var key = new RSACryptoServiceProvider(2048) { PersistKeyInCsp = false })
            {
                var package = Encoding.ASCII.GetBytes("not an msi");
                string sha;
                using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(package)).Replace("-", "").ToLowerInvariant();
                var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var server = new TestHttpServer(async ctx =>
                {
                    requested.TrySetResult(true);
                    await answer.Task;
                    await TestHttpServer.WriteAsync(ctx, 200, package);
                }))
                {
                    var paths = new AgentPaths(dir.Path);
                    var runtime = new AgentRuntime(paths, updateKeyXml: key.ToXmlString(false));
                    runtime.SetIdentity(new AgentSettings { ServerUrl = server.Url }, new DeviceCredentials("d", "t"));
                    runtime.Update(new UpdateAvailable
                    {
                        Version = "99.0.0", DownloadPath = "p", Sha256Hex = sha,
                        SignatureB64 = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes("99.0.0|" + sha), "SHA256")),
                    });
                    Assert.Same(requested.Task, await Task.WhenAny(requested.Task, Task.Delay(10000)));

                    runtime.Update(new UpdateAvailable { Version = offeredInstead });
                    answer.SetResult(true);

                    var updates = Path.Combine(dir.Path, "updates");
                    await Task.Delay(500);
                    for (int i = 0; Directory.GetFileSystemEntries(updates).Length > 0 && i < 200; i++) await Task.Delay(50);
                    Assert.Empty(Directory.GetFileSystemEntries(updates));
                    Assert.Null(runtime.UpdateFailure);
                }
            }
        }
    }

    /// <summary>The server goes silent in the middle of the package (network cut, power loss).</summary>
    public class UpdateDownloadTimeoutTests : IDisposable
    {
        private static readonly TimeSpan Short = TimeSpan.FromSeconds(2); // also covers the headers, which take a moment on a busy PC
        private readonly TempDir _dir = new TempDir();
        private readonly TestHttpServer _server;
        private int _requests;

        public UpdateDownloadTimeoutTests()
        {
            _server = new TestHttpServer(async ctx =>
            {
                Interlocked.Increment(ref _requests);
                ctx.Response.ContentLength64 = 1000;
                await ctx.Response.OutputStream.WriteAsync(new byte[10], 0, 10);
                await ctx.Response.OutputStream.FlushAsync();
                await Task.Delay(Timeout.Infinite);
            });
        }

        public void Dispose()
        {
            _server.Dispose();
            _dir.Dispose();
        }

        [Fact]
        public async Task Download_ThatStopsHalfway_Fails_AndLeavesNothingBehind()
        {
            var updater = new Updater(new AgentPaths(_dir.Path), downloadTimeout: Short);
            var u = new UpdateAvailable { Version = "99.0.0", DownloadPath = "p" };
            for (int i = 1; i <= 2; i++) // the second one: not "already in progress"
            {
                var download = updater.DownloadAndVerifyAsync(u, new AgentSettings { ServerUrl = _server.Url }, "t", CancellationToken.None);
                Assert.Same(download, await Task.WhenAny(download, Task.Delay(10000)));
                await Assert.ThrowsAsync<TimeoutException>(() => download);
                Assert.Equal(i, _requests);
                Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_dir.Path, "updates")));
            }
        }

        [Fact]
        public async Task Update_WhoseDownloadStops_IsReportedAsFailed_AndTriedAgain()
        {
            var runtime = new AgentRuntime(new AgentPaths(_dir.Path), retryDelay: Short, downloadTimeout: Short);
            runtime.SetIdentity(new AgentSettings { ServerUrl = _server.Url }, new DeviceCredentials("d", "t"));
            runtime.Update(new UpdateAvailable { Version = "99.0.0", DownloadPath = "p" });
            for (int i = 0; Volatile.Read(ref _requests) < 2 && i < 200; i++) await Task.Delay(50);
            Assert.Equal(UpdateFailures.Download, runtime.UpdateFailure == null ? null : runtime.UpdateFailure.Stage);
            Assert.True(Volatile.Read(ref _requests) >= 2, "the retry must start");
            runtime.Update(new UpdateAvailable()); // no retry after the test
        }
    }

    public class AgentHostTests
    {
        private static async Task SendEnvelopeAsync(WebSocket ws, MsgType type, IMessage msg)
        {
            var bytes = Envelopes.Create(Channel.Control, type, msg, 1).ToByteArray();
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        private static async Task<Envelope> ReceiveEnvelopeAsync(WebSocket ws)
        {
            var buf = new byte[1 << 20];
            int n = 0;
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(new ArraySegment<byte>(buf, n, buf.Length - n), CancellationToken.None);
                n += r.Count;
            } while (!r.EndOfMessage);
            return Envelope.Parser.ParseFrom(buf, 0, n);
        }

        [Fact]
        public async Task Host_Enrolls_Connects_AppliesConfig_AndSendsHeartbeat()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                var heartbeat = new TaskCompletionSource<Heartbeat>();
                var wsAuth = new ConcurrentQueue<string>();
                var hash = Pbkdf2.Hash("pw", Encoding.ASCII.GetBytes("saltsalt"), 10);
                using (var server = new TestHttpServer(async ctx =>
                {
                    if (ctx.Request.Url.AbsolutePath == "/api/agent/enroll")
                    {
                        await TestHttpServer.WriteAsync(ctx, 200, Encoding.UTF8.GetBytes("{\"deviceId\":\"dev1\",\"deviceToken\":\"tok1\"}"));
                        return;
                    }
                    wsAuth.Enqueue(ctx.Request.Headers["Authorization"]);
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    await SendEnvelopeAsync(ws, MsgType.AgentConfig, new AgentConfig { ProtectionPasswordHash = hash, HeartbeatIntervalSec = 1 });
                    var env = await ReceiveEnvelopeAsync(ws);
                    heartbeat.TrySetResult(Heartbeat.Parser.ParseFrom(env.Payload));
                }))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "CODE" }.Save(paths.AgentJson);
                    using (var cts = new CancellationTokenSource())
                    {
                        var run = new AgentHost(paths).RunAsync(cts.Token);
                        var done = await Task.WhenAny(heartbeat.Task, Task.Delay(15000));
                        Assert.Same(heartbeat.Task, done);
                        Assert.Equal(Environment.MachineName, heartbeat.Task.Result.MachineName);
                        Assert.Equal("Device tok1", wsAuth.ToArray()[0]);

                        for (int i = 0; i < 50 && !File.Exists(paths.ProtectDat); i++) await Task.Delay(100);
                        Assert.True(ProtectionStore.Verify(paths.ProtectDat, paths.DeviceDat, "pw"));
                        Assert.False(ProtectionStore.Verify(paths.ProtectDat, paths.DeviceDat, "bad"));

                        cts.Cancel();
                        Assert.Same(run, await Task.WhenAny(run, Task.Delay(10000)));
                    }
                }
                Assert.Equal("tok1", DeviceStore.Load(paths.DeviceDat).DeviceToken);
                Assert.Null(AgentSettings.Load(paths.AgentJson).EnrollCode);
            }
        }

        [Fact]
        public async Task Runtime_FileSession_ConnectsRelayWithSessionToken_ServesOps_AndEndsOnSessionEnd()
        {
            using (var dir = new TempDir())
            {
                var result = new TaskCompletionSource<Envelope>();
                var closed = new TaskCompletionSource<bool>();
                string auth = null, query = null;
                using (var server = new TestHttpServer(async ctx =>
                {
                    auth = ctx.Request.Headers["Authorization"];
                    query = ctx.Request.Url.Query;
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    var bytes = Envelopes.Create(Channel.File, MsgType.FileOp, new FileOp { RequestId = "r", Kind = FileOpKind.Mkdir, Path = dir.Combine("made") }, 1, "sess 1").ToByteArray();
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, CancellationToken.None);
                    result.TrySetResult(await ReceiveEnvelopeAsync(ws));
                    try { await ws.ReceiveAsync(new ArraySegment<byte>(new byte[16]), CancellationToken.None); }
                    catch (Exception) { }
                    closed.TrySetResult(true);
                }))
                {
                    var runtime = new AgentRuntime(new AgentPaths(dir.Path));
                    runtime.SetIdentity(new AgentSettings { ServerUrl = server.Url }, new DeviceCredentials("d", "t"));
                    runtime.StartRelaySession(new SessionStart { SessionId = "sess 1", Kind = SessionKind.File, AgentToken = "agtok" });

                    Assert.Same(result.Task, await Task.WhenAny(result.Task, Task.Delay(10000)));
                    var env = result.Task.Result;
                    Assert.Equal(MsgType.FileOpResult, env.Type);
                    Assert.Equal("sess 1", env.SessionId);
                    Assert.True(FileOpResult.Parser.ParseFrom(env.Payload).Ok);
                    Assert.Equal("Session agtok", auth);
                    Assert.Equal("?session_id=sess%201", query);

                    runtime.EndSession("sess 1");
                    Assert.Same(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(10000)));
                    runtime.ApplyConfig(new AgentConfig { ProtectionPasswordHash = "" });
                    Assert.Equal(ProtectionStore.NoProtection, File.ReadAllText(dir.Combine("protect.dat"))); // M1: always written
                    runtime.StopAll();
                }
            }
        }

        [Fact]
        public async Task Runtime_TerminalSession_RunsTheShellOverTheTerminalChannel()
        {
            using (var dir = new TempDir())
            {
                var output = new TaskCompletionSource<string>();
                using (var server = new TestHttpServer(async ctx =>
                {
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    foreach (var m in new[]
                    {
                        Envelopes.Create(Channel.Terminal, MsgType.TerminalOpen, new TerminalOpen { Shell = TerminalShell.Cmd }, 1, "t 1"),
                        Envelopes.Create(Channel.Terminal, MsgType.TerminalInput, new TerminalInput { Text = "echo term-%USERNAME%-x" }, 2, "t 1"),
                    })
                        await ws.SendAsync(new ArraySegment<byte>(m.ToByteArray()), WebSocketMessageType.Binary, true, CancellationToken.None);
                    var text = "";
                    while (text.IndexOf("term-" + Environment.UserName + "-x", StringComparison.OrdinalIgnoreCase) < 0) // after cmd's unexpanded echo
                    {
                        var env = await ReceiveEnvelopeAsync(ws);
                        Assert.Equal(Channel.Terminal, env.Channel);
                        text += TerminalOutput.Parser.ParseFrom(env.Payload).Text;
                    }
                    output.TrySetResult(text);
                }))
                {
                    var runtime = new AgentRuntime(new AgentPaths(dir.Path));
                    runtime.SetIdentity(new AgentSettings { ServerUrl = server.Url }, new DeviceCredentials("d", "t"));
                    runtime.StartRelaySession(new SessionStart { SessionId = "t 1", Kind = SessionKind.Terminal, AgentToken = "agtok" });

                    Assert.Same(output.Task, await Task.WhenAny(output.Task, Task.Delay(10000)));
                    Assert.Contains("term-" + Environment.UserName + "-x", output.Task.Result, StringComparison.OrdinalIgnoreCase);
                    runtime.StopAll();
                }
            }
        }

        [Fact]
        public async Task Host_WithoutConfig_OrEnrollCode_KeepsWaitingUntilCancelled()
        {
            using (var dir = new TempDir())
            using (var cts = new CancellationTokenSource(1500))
            {
                var paths = new AgentPaths(dir.Path);
                await new AgentHost(paths).RunAsync(cts.Token); // no agent.json
                new AgentSettings { ServerUrl = "http://localhost:1" }.Save(paths.AgentJson);
                using (var cts2 = new CancellationTokenSource(1500))
                    await new AgentHost(paths).RunAsync(cts2.Token); // no enroll code, not enrolled
                Assert.False(File.Exists(paths.DeviceDat));
            }
        }

        [Fact]
        public async Task Host_UnexpectedEnrollFailure_KeepsRetrying()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                int hits = 0;
                // e.g. a proxy answering with an HTML page: Json.Parse throws ArgumentException
                using (var cts = new CancellationTokenSource(20000)) // limit only: the second try ends the run
                using (var server = new TestHttpServer(ctx => { if (Interlocked.Increment(ref hits) >= 2) cts.Cancel(); return TestHttpServer.WriteAsync(ctx, 200, Encoding.UTF8.GetBytes("<html>proxy</html>"), "text/html"); }))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "CODE" }.Save(paths.AgentJson);
                    await new AgentHost(paths).RunAsync(cts.Token);
                    Assert.True(hits >= 2, "hits=" + hits);
                }
            }
        }

        [Fact]
        public async Task Host_EnrollSaveFails_KeepsCredentialsInMemory_AndConnects()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                Directory.CreateDirectory(paths.DeviceDat); // device.dat cannot be written
                int enrolls = 0;
                var wsAuth = new ConcurrentQueue<string>();
                using (var cts = new CancellationTokenSource(20000)) // limit only: the second connection ends the run
                using (var server = new TestHttpServer(async ctx =>
                {
                    if (ctx.Request.Url.AbsolutePath == "/api/agent/enroll")
                    {
                        Interlocked.Increment(ref enrolls);
                        await TestHttpServer.WriteAsync(ctx, 200, Encoding.UTF8.GetBytes("{\"deviceId\":\"dev1\",\"deviceToken\":\"tok1\"}"));
                        return;
                    }
                    wsAuth.Enqueue(ctx.Request.Headers["Authorization"]);
                    if (wsAuth.Count >= 2) { cts.Cancel(); return; }
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "CODE" }.Save(paths.AgentJson);
                    await new AgentHost(paths).RunAsync(cts.Token);
                    Assert.Equal(1, enrolls); // one-time code used once
                    Assert.True(wsAuth.Count >= 2, "connects=" + wsAuth.Count);
                    Assert.All(wsAuth, a => Assert.Equal("Device tok1", a));
                }
            }
        }

        [Fact]
        public async Task Host_ServerDropsRightAfterConnect_BacksOff()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                int connects = 0;
                using (var server = new TestHttpServer(async ctx =>
                {
                    Interlocked.Increment(ref connects);
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }))
                {
                    new AgentSettings { ServerUrl = server.Url }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("d", "t"));
                    using (var cts = new CancellationTokenSource(4500))
                        await new AgentHost(paths).RunAsync(cts.Token);
                    // backoff 1s, 2s, 4s (+-20%) => at most 3 connects in 4.5s; a reset on every connect gives ~5
                    Assert.True(connects <= 3, "connects=" + connects);
                }
            }
        }

        /// <summary>Device deleted on the server, then re-enrolled with a new code: device.dat survives an uninstall and used to win over the code.</summary>
        [Theory]
        [InlineData(401)]
        [InlineData(409)]
        public async Task Host_OldTokenRefused_EnrollsWithTheNewCode(int refusal)
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                var statuses = new ConcurrentQueue<string>();
                var wsAuth = new ConcurrentQueue<string>();
                int enrolls = 0;
                using (var cts = new CancellationTokenSource(20000)) // limit only: the new token's connection ends the run
                using (var server = new TestHttpServer(async ctx =>
                {
                    if (ctx.Request.Url.AbsolutePath == "/api/agent/enroll")
                    {
                        Interlocked.Increment(ref enrolls);
                        if (File.Exists(paths.StatusJson)) statuses.Enqueue(File.ReadAllText(paths.StatusJson));
                        await TestHttpServer.WriteAsync(ctx, 200, Encoding.UTF8.GetBytes("{\"deviceId\":\"new\",\"deviceToken\":\"newtok\"}"));
                        return;
                    }
                    var auth = ctx.Request.Headers["Authorization"];
                    wsAuth.Enqueue(auth);
                    if (auth == "Device newtok") cts.Cancel();
                    await TestHttpServer.WriteAsync(ctx, refusal, new byte[0]);
                }))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "CODE" }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("old", "oldtok"));
                    await new AgentHost(paths).RunAsync(cts.Token);
                }
                Assert.Equal(new[] { "Device oldtok", "Device newtok" }, wsAuth);
                Assert.Equal(1, enrolls);
                Assert.Empty(statuses); // no "revoked" in between: the setup program would report it as the result
                Assert.Equal("new", DeviceStore.Load(paths.DeviceDat).DeviceId);
                Assert.Null(AgentSettings.Load(paths.AgentJson).EnrollCode);
            }
        }

        /// <summary>Reinstall with a code while device.dat is still valid: a code left on disk would undo a later revocation.</summary>
        [Fact]
        public async Task Host_OldTokenAccepted_DropsTheUnusedCode()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                int connects = 0;
                using (var cts = new CancellationTokenSource(20000)) // limit only: the second connection ends the run
                using (var server = new TestHttpServer(async ctx =>
                {
                    if (Interlocked.Increment(ref connects) >= 2) { cts.Cancel(); return; }
                    var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "CODE" }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("d", "t"));
                    await new AgentHost(paths).RunAsync(cts.Token);
                }
                Assert.Null(AgentSettings.Load(paths.AgentJson).EnrollCode);
                Assert.Equal("d", DeviceStore.Load(paths.DeviceDat).DeviceId);
            }
        }

        [Fact]
        public async Task Host_OldTokenRefused_BadNewCode_KeepsTheOldCredentials()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                using (var server = new TestHttpServer(ctx => TestHttpServer.WriteAsync(ctx, 401, new byte[0])))
                {
                    new AgentSettings { ServerUrl = server.Url, EnrollCode = "USED" }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("old", "oldtok"));
                    using (var cts = new CancellationTokenSource(3000))
                        await new AgentHost(paths).RunAsync(cts.Token);
                }
                Assert.Contains("invalid_code", File.ReadAllText(paths.StatusJson));
                Assert.Equal("old", DeviceStore.Load(paths.DeviceDat).DeviceId);
            }
        }

        [Fact]
        public async Task Host_Revoked401_RetriesWithoutCrashing()
        {
            using (var dir = new TempDir())
            {
                var paths = new AgentPaths(dir.Path);
                int hits = 0;
                using (var server = new TestHttpServer(ctx => { Interlocked.Increment(ref hits); return TestHttpServer.WriteAsync(ctx, 401, new byte[0]); }))
                {
                    new AgentSettings { ServerUrl = server.Url }.Save(paths.AgentJson);
                    DeviceStore.Save(paths.DeviceDat, new DeviceCredentials("d", "revoked"));
                    using (var cts = new CancellationTokenSource(2000))
                        await new AgentHost(paths).RunAsync(cts.Token);
                    Assert.Equal(1, hits); // second attempt only after ~60s
                }
            }
        }
    }
}
