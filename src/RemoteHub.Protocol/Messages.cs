using Google.Protobuf;

namespace RemoteHub.Protocol
{
    public static class ProtocolInfo
    {
        public const uint Version = 1;
        public const int FileChunkSize = 1024 * 1024;
        /// <summary>Largest WebSocket message either side accepts (one Envelope).</summary>
        public const int MaxMessageSize = 8 * 1024 * 1024;
        /// <summary>Longest TerminalInput line; each line goes whole into the audit log.</summary>
        public const int MaxTerminalInputChars = 8192;
    }

    public static class Envelopes
    {
        public static Envelope Create(Channel channel, MsgType type, IMessage payload, ulong seq, string sessionId = "")
        {
            return new Envelope
            {
                Version = ProtocolInfo.Version,
                SessionId = sessionId ?? "",
                Channel = channel,
                Seq = seq,
                Type = type,
                Payload = payload == null ? ByteString.Empty : payload.ToByteString(),
            };
        }

        public static T Unpack<T>(this Envelope envelope, MessageParser<T> parser) where T : IMessage<T>
        {
            return parser.ParseFrom(envelope.Payload);
        }

        /// <summary>Console-to-agent input that the relay must drop in view mode.</summary>
        public static bool IsInput(MsgType type)
        {
            return type == MsgType.MouseEvent || type == MsgType.KeyEvent || type == MsgType.Clipboard;
        }
    }
}
