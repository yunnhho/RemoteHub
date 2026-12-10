using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RemoteHub.Protocol;
using RemoteHub.Protocol.Transport;

namespace RemoteHub.Agent.Helper
{
    /// <summary>
    /// Capture -> encode -> send, one frame at a time (latest-frame-wins: the next capture starts only after the send
    /// completed, so nothing queues). Runs on its own thread so it can follow input-desktop switches.
    /// </summary>
    public sealed class StreamPump
    {
        public const int KeepaliveMs = 1000;
        public const int RetryMs = 250;
        private const int MaxCaptureWaitMs = 100;

        private readonly EnvelopeConnection _conn;
        private readonly Func<MonitorInfo, int, IScreenCapturer> _factory;
        private readonly Func<bool> _switchDesktop;
        private readonly Func<long> _clockMs;
        private readonly TileEncoder _encoder = new TileEncoder();
        private readonly object _gate = new object();
        private readonly RateController _rate = new RateController();

        private MonitorInfo _monitor;
        private bool _keyRequested = true;
        private bool _recreate;
        private IScreenCapturer _capturer;
        private bool _hasImage;
        private int _failures;
        private ulong _frameNo;
        private long _lastSentMs = long.MinValue / 2;
        private int _lastWidth, _lastHeight;
        private long _deadline;

        /// <param name="factory">(monitor, consecutive failures) -> capturer</param>
        /// <param name="switchDesktop">attach this thread to the input desktop (called at start and after capture failures)</param>
        /// <param name="clockMs">monotonic milliseconds; null = Stopwatch</param>
        public StreamPump(EnvelopeConnection conn, MonitorInfo monitor, Func<MonitorInfo, int, IScreenCapturer> factory,
            Func<bool> switchDesktop, Func<long> clockMs = null)
        {
            _conn = conn;
            _monitor = monitor;
            _factory = factory;
            _switchDesktop = switchDesktop;
            if (clockMs == null)
            {
                var sw = Stopwatch.StartNew();
                clockMs = () => sw.ElapsedMilliseconds;
            }
            _clockMs = clockMs;
        }

        public RateController Rate { get { return _rate; } }

        public MonitorInfo Monitor { get { lock (_gate) return _monitor; } }

        /// <summary>Monitor switch or changed bounds: re-create the capturer and send a key frame.</summary>
        public void SetMonitor(MonitorInfo monitor)
        {
            lock (_gate)
            {
                _monitor = monitor;
                _recreate = true;
                _keyRequested = true;
            }
        }

        public void RequestKeyFrame() { lock (_gate) _keyRequested = true; }

        public void Configure(StreamQuality quality, int maxFps)
        {
            lock (_gate) if (_rate.Configure(quality, maxFps)) _keyRequested = true;
        }

        public void Run(CancellationToken ct)
        {
            _switchDesktop();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int wait = Step(ct);
                    if (wait > 0) ct.WaitHandle.WaitOne(wait);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException ex) { Log.Warn("Stream send failed, stopping: " + ex.Message); }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Log.Error("Stream pump failed, ending session", ex);
                _conn.Dispose(); // unblocks the relay receive loop so the session ends instead of streaming nothing
            }
            finally { DisposeCapturer(); }
        }

        /// <summary>One capture/send iteration. Returns milliseconds to wait before the next one.</summary>
        public int Step(CancellationToken ct)
        {
            long start = _clockMs();
            MonitorInfo monitor;
            lock (_gate)
            {
                monitor = _monitor;
                if (_recreate) { _recreate = false; DisposeCapturer(); }
            }
            if (_capturer == null && !CreateCapturer(monitor)) return RetryMs;

            RawImage image;
            bool changed;
            try
            {
                changed = _capturer.TryCapture(Math.Min(_rate.IntervalMs, MaxCaptureWaitMs), out image);
                _failures = 0;
            }
            catch (Exception ex)
            {
                Log.Warn("Capture failed (" + _capturer.Name + "), re-creating: " + ex.Message);
                OnFailure();
                return RetryMs;
            }
            _hasImage |= changed;
            bool key;
            lock (_gate)
            {
                key = _keyRequested && _hasImage; // read and clear together: a request arriving later stays pending
                if (key) _keyRequested = false;
            }

            var frame = BuildFrame(image, changed, key);
            if (frame != null) Send(frame, ct);
            return NextWait(start);
        }

        /// <summary>Absolute deadlines so timer granularity (~15.6 ms) does not round every interval up.</summary>
        private int NextWait(long start)
        {
            long now = _clockMs();
            _deadline = Math.Max(_deadline + _rate.IntervalMs, start);
            if (_deadline < now - _rate.IntervalMs) _deadline = now; // fell behind (slow send): don't burst to catch up
            return (int)Math.Max(0, _deadline - now);
        }

        private bool CreateCapturer(MonitorInfo monitor)
        {
            try
            {
                _capturer = _factory(monitor, _failures);
                _hasImage = false;
                _rate.SetDefaultFps(_capturer.DefaultFps);
                lock (_gate) _keyRequested = true;
                Log.Info("Capturer " + _capturer.Name + " on " + monitor.Name + " " + monitor.Width + "x" + monitor.Height);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("Capturer creation failed: " + ex.Message);
                OnFailure();
                return false;
            }
        }

        private void OnFailure()
        {
            _failures++;
            DisposeCapturer();
            _switchDesktop();
        }

        private Frame BuildFrame(RawImage image, bool changed, bool key)
        {
            var frame = new Frame { Codec = TileEncoder.Codec, Quality = _rate.Quality };
            if (changed || key)
            {
                bool isKey;
                frame.Tiles.AddRange(_encoder.Encode(image, key, frame.Quality, out isKey));
                frame.KeyFrame = isKey;
                _lastWidth = image.Width;
                _lastHeight = image.Height;
            }
            bool keepaliveDue = _clockMs() - _lastSentMs >= KeepaliveMs;
            if (frame.Tiles.Count == 0 && (!keepaliveDue || _lastWidth == 0)) return null;
            frame.Width = _lastWidth;
            frame.Height = _lastHeight;
            return frame;
        }

        private void Send(Frame frame, CancellationToken ct)
        {
            frame.FrameNo = ++_frameNo;
            var sw = Stopwatch.StartNew();
            _conn.SendAsync(MsgType.Frame, frame, ct).GetAwaiter().GetResult();
            _lastSentMs = _clockMs();
            _rate.OnFrameSent(sw.ElapsedMilliseconds);
        }

        private void DisposeCapturer()
        {
            if (_capturer == null) return;
            try { _capturer.Dispose(); }
            catch (Exception ex) { Log.Warn("Capturer dispose failed: " + ex.Message); }
            _capturer = null;
        }
    }
}
