using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Logic;

public sealed class JpegTileDecoder : ITileDecoder
{
    public DecodedTile Decode(Tile tile)
    {
        using var ms = new MemoryStream(tile.Data.ToByteArray());
        var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource src = decoder.Frames[0];
        if (src.Format != PixelFormats.Bgra32) src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        var pixels = new byte[w * h * 4];
        src.CopyPixels(pixels, w * 4, 0);
        return new DecodedTile(tile.X, tile.Y, w, h, pixels);
    }
}
