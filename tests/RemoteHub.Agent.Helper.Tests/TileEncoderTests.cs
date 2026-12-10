using System.Drawing;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class TileEncoderTests
    {
        [Fact]
        public void FirstFrameIsKeyFrameCoveringWholeImage()
        {
            using (var img = new PinnedImage(160, 100, Color.Green))
            {
                img.Fill(new Rectangle(10, 10, 30, 30), Color.Red);
                var enc = new TileEncoder();
                bool key;
                var tiles = enc.Encode(img.Image, false, 85, out key);
                Assert.True(key);
                var tile = Assert.Single(tiles);
                Assert.Equal(0, tile.X); Assert.Equal(0, tile.Y);
                Assert.Equal(160, tile.Width); Assert.Equal(100, tile.Height);
                using (var bmp = TestImages.Decode(tile.Data.ToByteArray()))
                {
                    Assert.Equal(160, bmp.Width);
                    Assert.True(TestImages.Near(Color.Red, bmp.GetPixel(25, 25)));
                    Assert.True(TestImages.Near(Color.Green, bmp.GetPixel(100, 70)));
                }
            }
        }

        [Fact]
        public void UnchangedFrameProducesNoTiles()
        {
            using (var img = new PinnedImage(160, 100, Color.Green))
            {
                var enc = new TileEncoder();
                bool key;
                enc.Encode(img.Image, false, 85, out key);
                Assert.Empty(enc.Encode(img.Image, false, 85, out key));
                Assert.False(key);
            }
        }

        [Fact]
        public void ChangedRegionIsEncodedAsBlockAlignedTileWithCorrectPixels()
        {
            using (var img = new PinnedImage(200, 130, Color.White))
            {
                var enc = new TileEncoder();
                bool key;
                enc.Encode(img.Image, false, 85, out key);
                img.Fill(new Rectangle(70, 70, 20, 20), Color.Blue);
                var tiles = enc.Encode(img.Image, false, 85, out key);
                Assert.False(key);
                var tile = Assert.Single(tiles);
                Assert.Equal(new Rectangle(64, 64, 64, 64), new Rectangle(tile.X, tile.Y, tile.Width, tile.Height));
                using (var bmp = TestImages.Decode(tile.Data.ToByteArray()))
                {
                    Assert.Equal(64, bmp.Width);
                    // saturated blue loses ~30 levels to 4:2:0 chroma subsampling
                    Assert.True(TestImages.Near(Color.Blue, bmp.GetPixel(80 - 64, 80 - 64), 40));
                    Assert.True(TestImages.Near(Color.White, bmp.GetPixel(2, 2)));
                }
            }
        }

        [Fact]
        public void ForcedKeyFrameAndResolutionChangeSendWholeImage()
        {
            var enc = new TileEncoder();
            bool key;
            using (var img = new PinnedImage(100, 100, Color.Gray))
            {
                enc.Encode(img.Image, false, 50, out key);
                Assert.Single(enc.Encode(img.Image, true, 50, out key));
                Assert.True(key);
            }
            using (var bigger = new PinnedImage(128, 100, Color.Gray))
            {
                var tiles = enc.Encode(bigger.Image, false, 50, out key);
                Assert.True(key);
                Assert.Equal(128, Assert.Single(tiles).Width);
            }
        }

        [Fact]
        public void LowerQualityProducesSmallerJpeg()
        {
            using (var img = new PinnedImage(128, 128, Color.White))
            {
                for (int i = 0; i < 128; i += 4) img.Fill(new Rectangle(i, 0, 2, 128), Color.FromArgb(i * 2, 255 - i, 40));
                var r = new Rectangle(0, 0, 128, 128);
                Assert.True(JpegCodec.Encode(img.Image, r, 30).Length < JpegCodec.Encode(img.Image, r, 90).Length);
            }
        }
    }
}
