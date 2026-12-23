using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Service.Tests
{
    /// <summary>In-memory IMessageTransport: tests push incoming messages and read what the code under test sent.</summary>
    public sealed class FakeTransport : IMessageTransport
    {
        public string CloseReason { get; set; }
        public readonly BlockingCollection<byte[]> Incoming = new BlockingCollection<byte[]>();
        public readonly BlockingCollection<byte[]> Sent = new BlockingCollection<byte[]>();
        public bool Disposed;
        public bool FailSends;
        public Action<Envelope> OnSend;

        public Task SendAsync(byte[] message, CancellationToken ct)
        {
            if (FailSends || Disposed) throw new IOException("send failed");
            if (OnSend != null) OnSend(Envelope.Parser.ParseFrom(message));
            Sent.Add(message);
            return Task.FromResult(0);
        }

        public Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                byte[] m;
                try { return Incoming.TryTake(out m, Timeout.Infinite, ct) ? m : null; }
                catch (InvalidOperationException) { return null; }
            });
        }

        public Task CloseAsync(CancellationToken ct) { Incoming.CompleteAdding(); return Task.FromResult(0); }

        public void Dispose()
        {
            Disposed = true;
            if (!Incoming.IsAddingCompleted) Incoming.CompleteAdding();
        }

        public void Push(MsgType type, IMessage payload, Channel channel = Channel.Control)
        {
            Incoming.Add(Envelopes.Create(channel, type, payload, 1).ToByteArray());
        }

        public Envelope Next(int timeoutMs = 5000)
        {
            byte[] m;
            if (!Sent.TryTake(out m, timeoutMs)) throw new TimeoutException("nothing sent");
            return Envelope.Parser.ParseFrom(m);
        }

        public bool NothingSent { get { return Sent.Count == 0; } }
    }

    public sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rh-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; private set; }

        public string Combine(params string[] parts)
        {
            var all = new string[parts.Length + 1];
            all[0] = Path;
            parts.CopyTo(all, 1);
            return System.IO.Path.Combine(all);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static class Ports
    {
        public static int Free()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }
    }
}
