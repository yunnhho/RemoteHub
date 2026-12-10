namespace RemoteHub.Console.Logic;

/// <summary>Sliding-window fps / bitrate and ping RTT. Time is injected (ms) so it is testable.</summary>
public sealed class StreamStats
{
    private readonly long _windowMs;
    private readonly Queue<(long At, int Bytes, bool IsFrame)> _samples = new();
    private readonly object _gate = new();

    public string Codec { get; private set; } = "-";
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Quality { get; private set; }
    public double? LatencyMs { get; private set; }

    public StreamStats(long windowMs = 2000) => _windowMs = windowMs;

    public void OnMessage(long nowMs, int bytes, bool isFrame, string? codec = null, int width = 0, int height = 0, int quality = 0)
    {
        lock (_gate)
        {
            _samples.Enqueue((nowMs, bytes, isFrame));
            Trim(nowMs);
            if (isFrame)
            {
                Codec = string.IsNullOrEmpty(codec) ? Codec : codec;
                Width = width; Height = height; Quality = quality;
            }
        }
    }

    /// <summary>Latency = RTT / 2.</summary>
    public void OnPong(long sentMs, long nowMs)
    {
        lock (_gate) LatencyMs = Math.Max(0, nowMs - sentMs) / 2.0;
    }

    public (double Fps, double BytesPerSec) Measure(long nowMs)
    {
        lock (_gate)
        {
            Trim(nowMs);
            if (_samples.Count == 0) return (0, 0);
            double seconds = _windowMs / 1000.0;
            int frames = 0; long bytes = 0;
            foreach (var s in _samples) { bytes += s.Bytes; if (s.IsFrame) frames++; }
            return (frames / seconds, bytes / seconds);
        }
    }

    private void Trim(long nowMs)
    {
        while (_samples.Count > 0 && nowMs - _samples.Peek().At > _windowMs) _samples.Dequeue();
    }
}
