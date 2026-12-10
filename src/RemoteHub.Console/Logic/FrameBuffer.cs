using RemoteHub.Protocol;

namespace RemoteHub.Console.Logic;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelRect Union(PixelRect o)
    {
        if (IsEmpty) return o;
        if (o.IsEmpty) return this;
        int x1 = Math.Min(X, o.X), y1 = Math.Min(Y, o.Y);
        int x2 = Math.Max(X + Width, o.X + o.Width), y2 = Math.Max(Y + Height, o.Y + o.Height);
        return new PixelRect(x1, y1, x2 - x1, y2 - y1);
    }
}

/// <summary>Decoded BGRA32 tile.</summary>
public sealed record DecodedTile(int X, int Y, int Width, int Height, byte[] Bgra);

public interface ITileDecoder
{
    DecodedTile Decode(Tile tile);
}

/// <summary>Back buffer of the remote screen (BGRA32). Tiles are blitted here off the UI thread; the UI copies dirty rects out.</summary>
public sealed class FrameBuffer
{
    public const int BytesPerPixel = 4;
    private readonly object _gate = new();
    private byte[] _pixels = Array.Empty<byte>();

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * BytesPerPixel;

    /// <summary>Returns true when the size changed (buffer is cleared).</summary>
    public bool Resize(int width, int height)
    {
        lock (_gate)
        {
            if (width == Width && height == Height) return false;
            Width = width;
            Height = height;
            _pixels = new byte[checked(width * height * BytesPerPixel)];
            return true;
        }
    }

    /// <summary>Copies the tile into the buffer, clipped to the frame. Returns the dirty rect.</summary>
    public PixelRect Blit(DecodedTile t)
    {
        lock (_gate)
        {
            int x0 = Math.Max(0, t.X), y0 = Math.Max(0, t.Y);
            int x1 = Math.Min(Width, t.X + t.Width), y1 = Math.Min(Height, t.Y + t.Height);
            if (x1 <= x0 || y1 <= y0 || t.Bgra.Length < t.Width * t.Height * BytesPerPixel) return default;
            int rowBytes = (x1 - x0) * BytesPerPixel;
            for (int y = y0; y < y1; y++)
            {
                int src = ((y - t.Y) * t.Width + (x0 - t.X)) * BytesPerPixel;
                int dst = y * Stride + x0 * BytesPerPixel;
                Buffer.BlockCopy(t.Bgra, src, _pixels, dst, rowBytes);
            }
            return new PixelRect(x0, y0, x1 - x0, y1 - y0);
        }
    }

    /// <summary>Runs <paramref name="action"/> with the raw pixels while holding the buffer lock.</summary>
    public void WithPixels(Action<byte[], int, int, int> action)
    {
        lock (_gate) action(_pixels, Width, Height, Stride);
    }

    public byte[] Snapshot()
    {
        lock (_gate) return (byte[])_pixels.Clone();
    }
}
