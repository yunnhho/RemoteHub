namespace RemoteHub.Console.Logic;

/// <summary>Maps a point inside the view element to remote pixel coordinates.</summary>
public static class CoordinateMapper
{
    /// <param name="fit">true: remote image is scaled uniformly and centered in the view (letterbox); false: 1:1 at the origin.</param>
    public static (int X, int Y) ToRemote(double viewX, double viewY, double viewWidth, double viewHeight,
        int remoteWidth, int remoteHeight, bool fit)
    {
        if (remoteWidth <= 0 || remoteHeight <= 0) return (0, 0);
        double scale = 1, offX = 0, offY = 0;
        if (fit && viewWidth > 0 && viewHeight > 0)
        {
            scale = Math.Min(viewWidth / remoteWidth, viewHeight / remoteHeight);
            offX = (viewWidth - remoteWidth * scale) / 2;
            offY = (viewHeight - remoteHeight * scale) / 2;
        }
        int x = (int)Math.Floor((viewX - offX) / scale);
        int y = (int)Math.Floor((viewY - offY) / scale);
        return (Math.Clamp(x, 0, remoteWidth - 1), Math.Clamp(y, 0, remoteHeight - 1));
    }
}

/// <summary>Limits mouse-move traffic to roughly 60 events per second.</summary>
public sealed class MoveThrottle
{
    private readonly long _minIntervalMs;
    private long _last = long.MinValue / 2;

    public MoveThrottle(long minIntervalMs = 16) => _minIntervalMs = minIntervalMs;

    public bool ShouldSend(long nowMs)
    {
        if (nowMs - _last < _minIntervalMs) return false;
        _last = nowMs;
        return true;
    }
}
