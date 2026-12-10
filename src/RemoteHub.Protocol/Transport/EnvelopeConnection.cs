using System;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace RemoteHub.Protocol.Transport
{
    /// <summary>Envelope framing over a message transport: stamps version/channel/seq, parses incoming envelopes.</summary>
    public sealed class EnvelopeConnection : IDisposable
    {
        private readonly IMessageTransport _transport;
        private readonly Channel _channel;
        private readonly string _sessionId;
        private long _seq;

        public EnvelopeConnection(IMessageTransport transport, Channel channel, string sessionId = "")
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _channel = channel;
            _sessionId = sessionId ?? "";
        }

        public IMessageTransport Transport { get { return _transport; } }

        public Task SendAsync(MsgType type, IMessage payload, CancellationToken ct)
        {
            var env = Envelopes.Create(_channel, type, payload, (ulong)Interlocked.Increment(ref _seq), _sessionId);
            return _transport.SendAsync(env.ToByteArray(), ct);
        }

        /// <summary>Returns null when the connection was closed by the peer.</summary>
        public async Task<Envelope> ReceiveAsync(CancellationToken ct)
        {
            var bytes = await _transport.ReceiveAsync(ct).ConfigureAwait(false);
            return bytes == null ? null : Envelope.Parser.ParseFrom(bytes);
        }

        public Task CloseAsync(CancellationToken ct)
        {
            return _transport.CloseAsync(ct);
        }

        public void Dispose()
        {
            _transport.Dispose();
        }
    }
}
