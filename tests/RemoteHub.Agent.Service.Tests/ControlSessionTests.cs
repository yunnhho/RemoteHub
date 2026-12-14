using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;
using Xunit;

namespace RemoteHub.Agent.Service.Tests
{
    public class ControlSessionTests
    {
        private sealed class FakeActions : IAgentActions
        {
            public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();
            public bool StreamResult = true;
            public bool StreamThrows;
            public AgentConfig LastConfig;

            public bool StartStream(SessionStart s)
            {
                Calls.Enqueue("stream:" + s.SessionId);
                if (StreamThrows) throw new InvalidOperationException("launch failed");
                return StreamResult;
            }
            public void StartRelaySession(SessionStart s) { Calls.Enqueue("file:" + s.SessionId); }
            public void EndSession(string id) { Calls.Enqueue("end:" + id); }
            public void Thumbnails(ThumbnailRequest r) { Calls.Enqueue("thumb:" + r.RequestId); }
            public void SendSas() { Calls.Enqueue("sas"); }
            public void Power(PowerAction a) { Calls.Enqueue("power:" + a); }
            public void ApplyConfig(AgentConfig c) { LastConfig = c; Calls.Enqueue("config"); }
            public void Update(UpdateAvailable u) { Calls.Enqueue("update:" + u.Version); }
        }

        private readonly FakeTransport _transport = new FakeTransport();
        private readonly FakeActions _actions = new FakeActions();
        private readonly ControlSession _session;

        public ControlSessionTests()
        {
            _session = new ControlSession(new EnvelopeConnection(_transport, Channel.Control), _actions, () => new Heartbeat { MachineName = "PC" });
        }

        private Task Handle(MsgType type, IMessage msg)
        {
            return _session.HandleAsync(Envelopes.Create(Channel.Control, type, msg, 1), CancellationToken.None);
        }

        [Fact]
        public async Task Dispatches_AllControlMessages()
        {
            await Handle(MsgType.SessionStart, new SessionStart { SessionId = "f", Kind = SessionKind.File });
            await Handle(MsgType.SessionStart, new SessionStart { SessionId = "s", Kind = SessionKind.Stream });
            await Handle(MsgType.SessionStart, new SessionStart { SessionId = "u", Kind = SessionKind.Unspecified });
            await Handle(MsgType.SessionEnd, new SessionEnd { SessionId = "s" });
            await Handle(MsgType.ThumbnailRequest, new ThumbnailRequest { RequestId = "t" });
            await Handle(MsgType.SasRequest, new SasRequest());
            await Handle(MsgType.PowerCommand, new PowerCommand { Action = PowerAction.Reboot });
            await Handle(MsgType.UpdateAvailable, new UpdateAvailable { Version = "2.0.0" });
            await Handle(MsgType.Error, new Error { Code = "x" });
            await Handle(MsgType.Frame, new Frame());
            Assert.Equal(new[] { "file:f", "stream:s", "end:s", "thumb:t", "sas", "power:Reboot", "update:2.0.0" }, _actions.Calls.ToArray());
            Assert.True(_transport.NothingSent);
        }

        [Fact]
        public async Task StreamWithoutUser_SendsSessionEnd_NoUserSession()
        {
            _actions.StreamResult = false;
            await Handle(MsgType.SessionStart, new SessionStart { SessionId = "s1", Kind = SessionKind.Stream });
            var env = _transport.Next();
            Assert.Equal(MsgType.SessionEnd, env.Type);
            var end = SessionEnd.Parser.ParseFrom(env.Payload);
            Assert.Equal("s1", end.SessionId);
            Assert.Equal("no_user_session", end.Reason);
        }

        [Fact]
        public async Task StreamLaunchFailure_SendsSessionEnd_HelperFailed()
        {
            _actions.StreamThrows = true;
            await Handle(MsgType.SessionStart, new SessionStart { SessionId = "s2", Kind = SessionKind.Stream });
            Assert.Equal("helper_failed", SessionEnd.Parser.ParseFrom(_transport.Next().Payload).Reason);
        }

        [Fact]
        public async Task AgentConfig_SetsHeartbeatInterval_AndStoresConfig()
        {
            Assert.Equal(10, _session.HeartbeatIntervalSec);
            await Handle(MsgType.AgentConfig, new AgentConfig { HeartbeatIntervalSec = 5, ProtectionPasswordHash = "h" });
            Assert.Equal(5, _session.HeartbeatIntervalSec);
            Assert.Equal("h", _actions.LastConfig.ProtectionPasswordHash);
            await Handle(MsgType.AgentConfig, new AgentConfig { HeartbeatIntervalSec = 0 });
            Assert.Equal(5, _session.HeartbeatIntervalSec);
        }

        [Fact]
        public async Task BadPayload_DoesNotThrow()
        {
            await _session.HandleAsync(new Envelope { Type = MsgType.SessionStart, Payload = ByteString.CopyFrom(0xFF, 0xFF) }, CancellationToken.None);
            Assert.Empty(_actions.Calls);
        }

        [Fact]
        public async Task Run_SendsHeartbeatImmediately_DispatchesAndEndsOnClose()
        {
            _transport.Push(MsgType.SasRequest, new SasRequest());
            var run = _session.RunAsync(CancellationToken.None);
            var hb = _transport.Next();
            Assert.Equal(MsgType.Heartbeat, hb.Type);
            Assert.Equal(Channel.Control, hb.Channel);
            Assert.Equal("PC", Heartbeat.Parser.ParseFrom(hb.Payload).MachineName);
            for (int i = 0; i < 50 && _actions.Calls.IsEmpty; i++) await Task.Delay(20);
            _transport.Incoming.CompleteAdding();
            await run;
            Assert.Contains("sas", _actions.Calls);
        }

        [Fact]
        public async Task Run_HeartbeatSendFailure_DisposesConnection()
        {
            _transport.FailSends = true;
            await _session.RunAsync(CancellationToken.None); // receive returns null once the transport is disposed
            Assert.True(_transport.Disposed);
        }
    }
}
