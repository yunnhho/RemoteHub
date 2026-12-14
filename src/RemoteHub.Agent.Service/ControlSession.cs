using System;
using System.Threading;
using System.Threading.Tasks;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service
{
    /// <summary>Side effects of Control messages. Test seam: the real implementation is <see cref="AgentRuntime"/>.</summary>
    public interface IAgentActions
    {
        /// <summary>False when no user is logged on to the console.</summary>
        bool StartStream(SessionStart start);
        /// <summary>FILE and TERMINAL: handled in the service itself over its own relay connection.</summary>
        void StartRelaySession(SessionStart start);
        void EndSession(string sessionId);
        void Thumbnails(ThumbnailRequest request);
        void SendSas();
        void Power(PowerAction action);
        void ApplyConfig(AgentConfig config);
        void Update(UpdateAvailable update);
    }

    /// <summary>One /ws/agent connection: periodic Heartbeat + dispatch of incoming Control messages.</summary>
    public sealed class ControlSession
    {
        public const int DefaultHeartbeatSec = 10;
        private readonly EnvelopeConnection _conn;
        private readonly IAgentActions _actions;
        private readonly Func<Heartbeat> _heartbeat;
        private volatile int _heartbeatSec = DefaultHeartbeatSec;

        public ControlSession(EnvelopeConnection conn, IAgentActions actions, Func<Heartbeat> heartbeat)
        {
            _conn = conn;
            _actions = actions;
            _heartbeat = heartbeat;
        }

        public int HeartbeatIntervalSec { get { return _heartbeatSec; } }

        /// <summary>Returns when the server closes the connection; throws on transport errors.</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var hb = HeartbeatLoopAsync(stop.Token);
                try
                {
                    while (true)
                    {
                        var env = await _conn.ReceiveAsync(ct).ConfigureAwait(false);
                        if (env == null) return;
                        await HandleAsync(env, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    stop.Cancel();
                    await hb.ConfigureAwait(false);
                }
            }
        }

        private async Task HeartbeatLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _conn.SendAsync(MsgType.Heartbeat, _heartbeat(), ct).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(_heartbeatSec), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // Send failed: the connection is dead. Dispose so the pending receive fails and the host reconnects.
                Log.Warn("heartbeat send failed", ex);
                _conn.Dispose();
            }
        }

        /// <summary>Never throws: one bad message must not drop the connection.</summary>
        public async Task HandleAsync(Envelope env, CancellationToken ct)
        {
            try
            {
                switch (env.Type)
                {
                    case MsgType.SessionStart: await OnSessionStartAsync(env.Unpack(SessionStart.Parser), ct).ConfigureAwait(false); break;
                    case MsgType.SessionEnd: _actions.EndSession(env.Unpack(SessionEnd.Parser).SessionId); break;
                    case MsgType.ThumbnailRequest: _actions.Thumbnails(env.Unpack(ThumbnailRequest.Parser)); break;
                    case MsgType.SasRequest: _actions.SendSas(); break;
                    case MsgType.PowerCommand: _actions.Power(env.Unpack(PowerCommand.Parser).Action); break;
                    case MsgType.AgentConfig: OnConfig(env.Unpack(AgentConfig.Parser)); break;
                    case MsgType.UpdateAvailable: _actions.Update(env.Unpack(UpdateAvailable.Parser)); break;
                    case MsgType.Error:
                        var err = env.Unpack(Error.Parser);
                        Log.Warn("server error " + err.Code + ": " + err.Message);
                        break;
                    default: Log.Warn("control: ignored message " + env.Type); break;
                }
            }
            catch (Exception ex)
            {
                Log.Error("control: handling " + env.Type + " failed", ex);
            }
        }

        private async Task OnSessionStartAsync(SessionStart s, CancellationToken ct)
        {
            Log.Info("session start " + s.SessionId + " kind=" + s.Kind + " mode=" + s.Mode + " admin=" + s.AdminLogin);
            if (s.Kind == SessionKind.File || s.Kind == SessionKind.Terminal)
            {
                _actions.StartRelaySession(s);
                return;
            }
            if (s.Kind != SessionKind.Stream) return;
            string reason = null;
            try
            {
                if (!_actions.StartStream(s)) reason = "no_user_session";
            }
            catch (Exception ex)
            {
                Log.Error("helper launch failed", ex);
                reason = "helper_failed";
            }
            if (reason != null)
                await _conn.SendAsync(MsgType.SessionEnd, new SessionEnd { SessionId = s.SessionId, Reason = reason }, ct).ConfigureAwait(false);
        }

        private void OnConfig(AgentConfig c)
        {
            if (c.HeartbeatIntervalSec > 0) _heartbeatSec = Math.Min(c.HeartbeatIntervalSec, 3600);
            _actions.ApplyConfig(c);
        }
    }
}
