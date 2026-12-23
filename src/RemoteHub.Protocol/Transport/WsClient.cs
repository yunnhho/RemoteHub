using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteHub.Protocol.Transport
{
    /// <summary>One binary message in, one binary message out. PRD: transport abstraction (Relay today, P2P later).</summary>
    public interface IMessageTransport : IDisposable
    {
        Task SendAsync(byte[] message, CancellationToken ct);
        /// <summary>Returns null when the peer closed the connection.</summary>
        Task<byte[]> ReceiveAsync(CancellationToken ct);
        /// <summary>The reason the peer gave when it closed the connection ("" = none); null while open, or when it just dropped.</summary>
        string CloseReason { get; }
        Task CloseAsync(CancellationToken ct);
    }

    public sealed class WsHandshakeException : Exception
    {
        public int StatusCode { get; }
        public WsHandshakeException(int statusCode, string message) : base(message) { StatusCode = statusCode; }
    }

    public static class CertPinning
    {
        /// <summary>SHA-256 over the full DER certificate, hex (case-insensitive).</summary>
        public static string Fingerprint(X509Certificate cert)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(cert.GetRawCertData()));
        }

        /// <summary>
        /// Pins in a pin string: several may be listed (comma, semicolon or whitespace separated) so a renewed server
        /// certificate can be pinned before it goes live. Colons inside a pin are ignored; upper-case hex.
        /// </summary>
        public static string[] ParsePins(string pins)
        {
            if (string.IsNullOrWhiteSpace(pins)) return new string[0];
            var list = new List<string>();
            foreach (var p in pins.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var pin = p.Replace(":", "").ToUpperInvariant();
                if (pin.Length > 0 && !list.Contains(pin)) list.Add(pin);
            }
            return list.ToArray();
        }

        /// <summary>True when the certificate matches any pin in <paramref name="pinHex"/> (see <see cref="ParsePins"/>).</summary>
        public static bool Matches(X509Certificate cert, string pinHex)
        {
            if (cert == null) return false;
            var pins = ParsePins(pinHex);
            if (pins.Length == 0) return false;
            var fp = Fingerprint(cert);
            foreach (var pin in pins) if (pin == fp) return true;
            return false;
        }

        /// <summary>Pin(s) set: accept only a pinned cert (expiry and host name are not checked). No pin: normal chain validation.</summary>
        public static bool Validate(X509Certificate cert, SslPolicyErrors errors, string pinHex)
        {
            return ParsePins(pinHex).Length == 0 ? errors == SslPolicyErrors.None : Matches(cert, pinHex);
        }

        internal static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }
    }

    /// <summary>
    /// Minimal RFC 6455 client over TLS 1.2 (SslStream). Needed because ClientWebSocket does not work on Win7.
    /// Binary messages only; text frames are treated as binary. Thread-safe for one concurrent sender + one receiver.
    /// </summary>
    public sealed class WsClient : IMessageTransport
    {
        private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int OpContinuation = 0, OpText = 1, OpBinary = 2, OpClose = 8, OpPing = 9, OpPong = 10;
        // GetBytes on the default RandomNumberGenerator is thread-safe: one shared instance for keys and masks.
        private static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();

        /// <summary>SHA-256 of the server certificate seen in the TLS handshake (wss only), upper-case hex.</summary>
        public string ServerCertFingerprint { get; private set; }

        public string CloseReason { get; private set; }

        private readonly TcpClient _tcp;
        private readonly Stream _stream;
        private readonly int _maxMessageSize;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly byte[] _header = new byte[14];
        private int _closeSent;

        private WsClient(TcpClient tcp, Stream stream, int maxMessageSize)
        {
            _tcp = tcp;
            _stream = stream;
            _maxMessageSize = maxMessageSize;
        }

        /// <param name="uri">wss://host:port/path?query (ws:// allowed for tests only)</param>
        /// <param name="headers">extra request headers, e.g. Authorization</param>
        /// <param name="certPinHex">see <see cref="CertPinning"/>; null = system validation</param>
        /// <param name="proxy">optional HTTP proxy (CONNECT tunnel), e.g. http://proxy:8080</param>
        public static async Task<WsClient> ConnectAsync(Uri uri, IDictionary<string, string> headers, string certPinHex,
            CancellationToken ct, Uri proxy = null, int maxMessageSize = ProtocolInfo.MaxMessageSize)
        {
            bool secure = uri.Scheme == "wss" || uri.Scheme == "https";
            int port = uri.IsDefaultPort ? (secure ? 443 : 80) : uri.Port;
            var tcp = new TcpClient { NoDelay = true };
            string fingerprint = null;
            try
            {
                using (ct.Register(() => tcp.Close()))
                {
                    if (proxy != null) await tcp.ConnectAsync(proxy.Host, proxy.Port).ConfigureAwait(false);
                    else await tcp.ConnectAsync(uri.Host, port).ConfigureAwait(false);
                    Stream stream = tcp.GetStream();
                    if (proxy != null) await ProxyConnectAsync(stream, uri.Host, port).ConfigureAwait(false);
                    if (secure)
                    {
                        var ssl = new SslStream(stream, false, (s, cert, chain, errors) =>
                        {
                            if (cert != null) fingerprint = CertPinning.Fingerprint(cert);
                            return CertPinning.Validate(cert, errors, certPinHex);
                        });
                        await ssl.AuthenticateAsClientAsync(uri.Host, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                        stream = ssl;
                    }
                    await HandshakeAsync(stream, uri, headers).ConfigureAwait(false);
                    return new WsClient(tcp, stream, maxMessageSize) { ServerCertFingerprint = fingerprint };
                }
            }
            catch
            {
                tcp.Close();
                ct.ThrowIfCancellationRequested();
                throw;
            }
        }

        private static async Task ProxyConnectAsync(Stream stream, string host, int port)
        {
            var req = "CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port + "\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(req);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            var status = ParseStatus(await ReadHttpHeadAsync(stream).ConfigureAwait(false));
            if (status != 200) throw new WsHandshakeException(status, "Proxy CONNECT failed: " + status);
        }

        private static async Task HandshakeAsync(Stream stream, Uri uri, IDictionary<string, string> headers)
        {
            var keyBytes = new byte[16];
            Rng.GetBytes(keyBytes);
            var key = Convert.ToBase64String(keyBytes);

            var sb = new StringBuilder();
            sb.Append("GET ").Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(uri.Authority).Append("\r\n");
            sb.Append("Upgrade: websocket\r\nConnection: Upgrade\r\n");
            sb.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
            sb.Append("Sec-WebSocket-Version: 13\r\n");
            if (headers != null)
                foreach (var h in headers)
                {
                    if (h.Key.IndexOfAny(new[] { '\r', '\n', ':' }) >= 0 || (h.Value ?? "").IndexOfAny(new[] { '\r', '\n' }) >= 0)
                        throw new ArgumentException("Invalid header: " + h.Key);
                    sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
                }
            sb.Append("\r\n");
            var req = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(req, 0, req.Length).ConfigureAwait(false);

            var head = await ReadHttpHeadAsync(stream).ConfigureAwait(false);
            var status = ParseStatus(head);
            if (status != 101) throw new WsHandshakeException(status, "WebSocket handshake rejected: HTTP " + status);

            string expected;
            using (var sha1 = SHA1.Create())
                expected = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + WsGuid)));
            if (head.IndexOf("Sec-WebSocket-Accept: " + expected, StringComparison.OrdinalIgnoreCase) < 0)
                throw new WsHandshakeException(status, "Invalid Sec-WebSocket-Accept");
        }

        /// <summary>Reads byte-by-byte up to CRLFCRLF so no frame bytes are consumed.</summary>
        private static async Task<string> ReadHttpHeadAsync(Stream stream)
        {
            var buf = new List<byte>(512);
            var one = new byte[1];
            while (buf.Count < 16 * 1024)
            {
                if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0) throw new IOException("Connection closed during handshake");
                buf.Add(one[0]);
                int n = buf.Count;
                if (n >= 4 && buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n')
                    return Encoding.ASCII.GetString(buf.ToArray());
            }
            throw new IOException("HTTP response header too large");
        }

        private static int ParseStatus(string head)
        {
            var parts = head.Split(' ');
            int status;
            if (parts.Length < 2 || !int.TryParse(parts[1], out status)) throw new IOException("Malformed HTTP response");
            return status;
        }

        public Task SendAsync(byte[] message, CancellationToken ct)
        {
            return SendFrameAsync(OpBinary, message, ct);
        }

        private async Task SendFrameAsync(int opcode, byte[] payload, CancellationToken ct)
        {
            payload = payload ?? new byte[0];
            int len = payload.Length;
            var header = new byte[14];
            int h = 0;
            header[h++] = (byte)(0x80 | opcode);
            if (len < 126) header[h++] = (byte)(0x80 | len);
            else if (len <= ushort.MaxValue)
            {
                header[h++] = 0x80 | 126;
                header[h++] = (byte)(len >> 8);
                header[h++] = (byte)len;
            }
            else
            {
                header[h++] = 0x80 | 127;
                for (int i = 7; i >= 0; i--) header[h++] = (byte)((long)len >> (8 * i));
            }
            var mask = new byte[4];
            Rng.GetBytes(mask);
            Buffer.BlockCopy(mask, 0, header, h, 4);
            h += 4;

            var masked = new byte[len];
            for (int i = 0; i < len; i++) masked[i] = (byte)(payload[i] ^ mask[i & 3]);

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Not cancellable once started: half a frame would break the connection for every later message. Dispose aborts it.
                await _stream.WriteAsync(header, 0, h, CancellationToken.None).ConfigureAwait(false);
                await _stream.WriteAsync(masked, 0, len, CancellationToken.None).ConfigureAwait(false);
                await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            MemoryStream message = null;
            while (true)
            {
                if (!await ReadExactAsync(_header, 0, 2, ct).ConfigureAwait(false)) return null;
                bool fin = (_header[0] & 0x80) != 0;
                int opcode = _header[0] & 0x0F;
                bool masked = (_header[1] & 0x80) != 0;
                long len = _header[1] & 0x7F;
                if (len == 126)
                {
                    if (!await ReadExactAsync(_header, 0, 2, ct).ConfigureAwait(false)) return null;
                    len = (_header[0] << 8) | _header[1];
                }
                else if (len == 127)
                {
                    if (!await ReadExactAsync(_header, 0, 8, ct).ConfigureAwait(false)) return null;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | _header[i];
                }
                var mask = new byte[4];
                if (masked && !await ReadExactAsync(mask, 0, 4, ct).ConfigureAwait(false)) return null;
                if (len < 0 || len + (message == null ? 0 : message.Length) > _maxMessageSize)
                    throw new IOException("WebSocket message exceeds limit");

                var payload = new byte[len];
                if (!await ReadExactAsync(payload, 0, (int)len, ct).ConfigureAwait(false)) return null;
                if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

                switch (opcode)
                {
                    case OpPing:
                        await SendFrameAsync(OpPong, payload, ct).ConfigureAwait(false);
                        continue;
                    case OpPong:
                        continue;
                    case OpClose:
                        CloseReason = payload.Length > 2 ? Encoding.UTF8.GetString(payload, 2, payload.Length - 2) : ""; // after the 2-byte code
                        await TrySendCloseAsync(ct).ConfigureAwait(false);
                        return null;
                    case OpBinary:
                    case OpText:
                    case OpContinuation:
                        if (fin && message == null) return payload;
                        if (message == null) message = new MemoryStream();
                        message.Write(payload, 0, payload.Length);
                        if (fin) return message.ToArray();
                        continue;
                    default:
                        throw new IOException("Unknown WebSocket opcode " + opcode);
                }
            }
        }

        private async Task<bool> ReadExactAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            while (count > 0)
            {
                int n = await _stream.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
                if (n == 0) return false;
                offset += n;
                count -= n;
            }
            return true;
        }

        private async Task TrySendCloseAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _closeSent, 1) == 1) return;
            try { await SendFrameAsync(OpClose, new byte[] { 0x03, 0xE8 }, ct).ConfigureAwait(false); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public Task CloseAsync(CancellationToken ct)
        {
            return TrySendCloseAsync(ct);
        }

        public void Dispose()
        {
            _stream.Dispose();
            _tcp.Close();
            _sendLock.Dispose();
        }
    }
}
