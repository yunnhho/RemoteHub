using System.Drawing;
using System.Linq;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class BlockDiffTests
    {
        [Fact]
        public void UnchangedImageHasNoDirtyBlocks()
        {
            using (var img = new PinnedImage(200, 130, Color.Blue))
            {
                var prev = (byte[])img.Pixels.Clone();
                var dirty = BlockDiff.Diff(img.Image, prev);
                Assert.Equal(3, dirty.GetLength(0)); // rows: ceil(130/64)
                Assert.Equal(4, dirty.GetLength(1)); // cols: ceil(200/64)
                Assert.DoesNotContain(true, dirty.Cast<bool>());
            }
        }

        [Fact]
        public void SinglePixelChangeMarksOnlyItsBlockAndUpdatesPrevious()
        {
            using (var img = new PinnedImage(200, 130, Color.Blue))
            {
                var prev = (byte[])img.Pixels.Clone();
                img.Fill(new Rectangle(70, 129, 1, 1), Color.Red); // block col 1, row 2 (partial edge block)
                var dirty = BlockDiff.Diff(img.Image, prev);
                Assert.True(dirty[2, 1]);
                Assert.Equal(1, dirty.Cast<bool>().Count(d => d));
                Assert.Equal(img.Pixels, prev); // dirty block copied into previous frame
                Assert.DoesNotContain(true, BlockDiff.Diff(img.Image, prev).Cast<bool>());
            }
        }

        [Fact]
        public void ChangeInRightEdgePartialBlockIsDetected()
        {
            using (var img = new PinnedImage(130, 64, Color.White))
            {
                var prev = (byte[])img.Pixels.Clone();
                img.Fill(new Rectangle(129, 63, 1, 1), Color.Black);
                var dirty = BlockDiff.Diff(img.Image, prev);
                Assert.True(dirty[0, 2]);
            }
        }

        [Fact]
        public void MergeJoinsHorizontalRunsAndStacksIdenticalRunsVertically()
        {
            var dirty = new bool[3, 4];
            dirty[0, 1] = dirty[0, 2] = true;   // run x 64..192 in row 0
            dirty[1, 1] = dirty[1, 2] = true;   // identical run in row 1 -> merged
            dirty[2, 0] = true; dirty[2, 3] = true; // two separate runs, last clipped to width
            var rects = BlockDiff.Merge(dirty, 200, 130);
            Assert.Equal(3, rects.Count);
            Assert.Contains(new Rectangle(64, 0, 128, 128), rects);
            Assert.Contains(new Rectangle(0, 128, 64, 2), rects);
            Assert.Contains(new Rectangle(192, 128, 8, 2), rects);
        }

        [Fact]
        public void MergeOfAllDirtyIsOneFullRectangle()
        {
            var dirty = new bool[3, 4];
            for (int r = 0; r < 3; r++) for (int c = 0; c < 4; c++) dirty[r, c] = true;
            Assert.Equal(new[] { new Rectangle(0, 0, 200, 130) }, BlockDiff.Merge(dirty, 200, 130));
        }

        [Fact]
        public void MergeDoesNotStackDifferentWidthRuns()
        {
            var dirty = new bool[2, 3];
            dirty[0, 0] = dirty[0, 1] = true;
            dirty[1, 0] = true;
            var rects = BlockDiff.Merge(dirty, 192, 128);
            Assert.Equal(2, rects.Count);
            Assert.Contains(new Rectangle(0, 0, 128, 64), rects);
            Assert.Contains(new Rectangle(0, 64, 64, 64), rects);
        }
    }
}
