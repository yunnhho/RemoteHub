using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Helper.Tests
{
    internal sealed class FakeTransport : IMessageTransport
    {
        public string CloseReason { get; set; }
        private readonly BlockingCollection<byte[]> _incoming = new BlockingCollection<byte[]>();
        public readonly ConcurrentQueue<Envelope> Sent = new ConcurrentQueue<Envelope>();

        public void Enqueue(MsgType type, IMessage payload)
        {
            _incoming.Add(Envelopes.Create(Channel.Stream, type, payload, 1, "s").ToByteArray());
        }

        public void EnqueueRaw(byte[] bytes) { _incoming.Add(bytes); }
        public void CompleteIncoming() { _incoming.CompleteAdding(); }

        public List<T> SentOf<T>(MsgType type, MessageParser<T> parser) where T : IMessage<T>
        {
            return Sent.Where(e => e.Type == type).Select(e => parser.ParseFrom(e.Payload)).ToList();
        }

        public Task SendAsync(byte[] message, CancellationToken ct)
        {
            Sent.Enqueue(Envelope.Parser.ParseFrom(message));
            return Task.FromResult(0);
        }

        public Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            return Task.Run(() =>
            {
                byte[] next;
                return _incoming.TryTake(out next, Timeout.Infinite, ct) ? next : null;
            }, ct);
        }

        public bool Disposed;
        public Task CloseAsync(CancellationToken ct) { return Task.FromResult(0); }
        public void Dispose() { Disposed = true; }
    }

    internal sealed class FakeCapturer : IScreenCapturer
    {
        public readonly PinnedImage Image;
        public readonly MonitorInfo Monitor;
        public bool Changed = true;
        public bool ThrowNext;
        public bool ZeroSize; // makes JPEG encoding throw
        public bool Disposed;

        public FakeCapturer(MonitorInfo monitor)
        {
            Monitor = monitor;
            Image = new PinnedImage(monitor.Width, monitor.Height, Color.CornflowerBlue);
        }

        public string Name { get { return "fake"; } }
        public int DefaultFps { get { return 30; } }

        public bool TryCapture(int timeoutMs, out RawImage image)
        {
            if (ThrowNext) { ThrowNext = false; throw new InvalidOperationException("capture lost"); }
            image = ZeroSize ? new RawImage(Image.Image.Scan0, 0, 0, 0) : Image.Image;
            bool changed = Changed;
            Changed = false;
            return changed;
        }

        public void Dispose() { Disposed = true; Image.Dispose(); }
    }

    internal sealed class FakeInput : IInputSink
    {
        public readonly List<Tuple<MouseEvent, MonitorInfo>> Mice = new List<Tuple<MouseEvent, MonitorInfo>>();
        public readonly List<KeyEvent> Keys = new List<KeyEvent>();
        public void Mouse(MouseEvent e, MonitorInfo monitor) { Mice.Add(Tuple.Create(e, monitor)); }
        public void Key(KeyEvent e) { Keys.Add(e); }
    }

    /// <summary>Wires a pump + session over fakes with a controllable clock.</summary>
    internal sealed class Rig
    {
        public readonly FakeTransport Transport = new FakeTransport();
        public readonly FakeInput Input = new FakeInput();
        public readonly List<string> Applied = new List<string>();
        public readonly List<FakeCapturer> Capturers = new List<FakeCapturer>();
        public readonly List<int> FactoryFailureArgs = new List<int>();
        public int DesktopSwitches;
        public long Now;
        public bool FactoryThrows;
        public readonly MonitorInfo[] Monitors =
        {
            new MonitorInfo { Index = 0, Name = "P", X = 0, Y = 0, Width = 128, Height = 64, Primary = true },
            new MonitorInfo { Index = 1, Name = "S", X = 128, Y = 0, Width = 64, Height = 64 },
        };
        public readonly EnvelopeConnection Connection;
        public readonly StreamPump Pump;

        public Rig()
        {
            Connection = new EnvelopeConnection(Transport, Channel.Stream, "s");
            Pump = new StreamPump(Connection, Monitors[0], Create, () => { DesktopSwitches++; return true; }, () => Now);
        }

        public FakeCapturer Last { get { return Capturers[Capturers.Count - 1]; } }

        private IScreenCapturer Create(MonitorInfo m, int failures)
        {
            FactoryFailureArgs.Add(failures);
            if (FactoryThrows) throw new InvalidOperationException("no capturer");
            var c = new FakeCapturer(m);
            Capturers.Add(c);
            return c;
        }

        public RelaySession Session(bool control)
        {
            return new RelaySession(Connection, control, Monitors, 0, Pump, Input, t => Applied.Add(t));
        }

        public List<Frame> Frames { get { return Transport.SentOf(MsgType.Frame, Frame.Parser); } }
    }
}
