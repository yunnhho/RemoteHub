using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    /// <summary>Real WsClient against an HttpListener WebSocket: URI, Session auth header, envelope stamping.</summary>
    public class RelayWireTests
    {
        [Fact]
        public async Task HelperConnectsWithSessionHeaderAndStreamsOverRealWebSocket()
        {
            int port = new Random().Next(20000, 40000);
            var listener = new HttpListener();
            listener.Prefixes.Add("http://localhost:" + port + "/");
            listener.Start();
            try
            {
                var options = HelperOptions.Parse(new[]
                {
                    "--relay", "--server", "http://localhost:" + port, "--session", "abc", "--token", "tok", "--mode", "view",
                });
                var serverTask = ServeAsync(listener);
                var headers = new Dictionary<string, string> { { "Authorization", "Session " + options.Token } };
                var rig = new Rig();
                using (var transport = await WsClient.ConnectAsync(options.RelayUri, headers, null, CancellationToken.None))
                using (var conn = new EnvelopeConnection(transport, Channel.Stream, options.SessionId))
                {
                    var pump = new StreamPump(conn, rig.Monitors[0], (m, f) => new FakeCapturer(m), () => true);
                    var session = new RelaySession(conn, false, rig.Monitors, 0, pump, rig.Input, t => { });
                    var run = session.RunAsync(CancellationToken.None);
                    var received = await serverTask;
                    Assert.Same(run, await Task.WhenAny(run, Task.Delay(5000)));

                    Assert.Equal("/ws/relay?session_id=abc", received.Item1);
                    Assert.Equal("Session tok", received.Item2);
                    var envs = received.Item3;
                    Assert.Equal(MsgType.MonitorList, envs[0].Type);
                    Assert.All(envs, e => { Assert.Equal("abc", e.SessionId); Assert.Equal(Channel.Stream, e.Channel); });
                    Assert.Contains(envs, e => e.Type == MsgType.Frame && Frame.Parser.ParseFrom(e.Payload).KeyFrame);
                    Assert.Contains(envs, e => e.Type == MsgType.Pong);
                }
            }
            finally { listener.Close(); }
        }

        /// <summary>Accepts one socket, sends a Ping, collects envelopes until Pong + a frame arrived, then closes.</summary>
        private static async Task<Tuple<string, string, List<Envelope>>> ServeAsync(HttpListener listener)
        {
            var ctx = await listener.GetContextAsync();
            string path = ctx.Request.RawUrl, auth = ctx.Request.Headers["Authorization"];
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            var ping = Envelopes.Create(Channel.Stream, MsgType.Ping, new Ping { TimestampMs = 1 }, 1, "abc").ToByteArray();
            await ws.SendAsync(new ArraySegment<byte>(ping), WebSocketMessageType.Binary, true, CancellationToken.None);
            var envs = new List<Envelope>();
            var buf = new byte[1 << 20];
            using (var timeout = new CancellationTokenSource(10000))
                while (!(envs.Any(e => e.Type == MsgType.Pong) && envs.Any(e => e.Type == MsgType.Frame)))
                {
                    int n = 0;
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buf, n, buf.Length - n), timeout.Token);
                        n += r.Count;
                    } while (!r.EndOfMessage);
                    envs.Add(Envelope.Parser.ParseFrom(buf, 0, n));
                }
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            return Tuple.Create(path, auth, envs);
        }
    }
}
