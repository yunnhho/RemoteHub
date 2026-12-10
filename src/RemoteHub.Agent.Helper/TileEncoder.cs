using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Google.Protobuf;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Helper
{
    public static class JpegCodec
    {
        private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        /// <summary>JPEG of a sub-rectangle without copying pixels (Bitmap wraps the source memory).</summary>
        public static byte[] Encode(RawImage img, Rectangle r, int quality)
        {
            var origin = IntPtr.Add(img.Scan0, r.Y * img.Stride + r.X * 4);
            using (var bmp = new Bitmap(r.Width, r.Height, img.Stride, PixelFormat.Format32bppRgb, origin))
                return Encode(bmp, quality);
        }

        public static byte[] Encode(Image image, int quality)
        {
            using (var ms = new MemoryStream())
            using (var ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                image.Save(ms, Jpeg, ep);
                return ms.ToArray();
            }
        }
    }

    /// <summary>"jpeg-tiles" codec: only 64x64 blocks that changed since the previous frame, merged and JPEG-encoded.</summary>
    public sealed class TileEncoder
    {
        public const string Codec = "jpeg-tiles";
        private byte[] _prev;
        private int _width, _height;

        /// <param name="forceKey">send the whole image</param>
        /// <param name="key">true when the tiles cover the whole image (forced, first frame or resolution change)</param>
        public List<Tile> Encode(RawImage img, bool forceKey, int quality, out bool key)
        {
            key = forceKey || _prev == null || img.Width != _width || img.Height != _height;
            List<Rectangle> rects;
            if (key)
            {
                _width = img.Width;
                _height = img.Height;
                _prev = new byte[img.Width * img.Height * 4];
                BlockDiff.Diff(img, _prev); // fills _prev
                rects = new List<Rectangle> { new Rectangle(0, 0, img.Width, img.Height) };
            }
            else rects = BlockDiff.Merge(BlockDiff.Diff(img, _prev), img.Width, img.Height);

            var tiles = new List<Tile>(rects.Count);
            foreach (var r in rects)
                tiles.Add(new Tile
                {
                    X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                    Data = ByteString.CopyFrom(JpegCodec.Encode(img, r, quality)),
                });
            return tiles;
        }
    }
}
