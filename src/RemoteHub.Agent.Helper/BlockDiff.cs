using System;
using System.Collections.Generic;
using System.Drawing;

namespace RemoteHub.Agent.Helper
{
    /// <summary>64x64 block change detection against the previous frame, and merging dirty blocks into rectangles.</summary>
    public static class BlockDiff
    {
        public const int BlockSize = 64;

        /// <summary>
        /// Compares <paramref name="cur"/> with <paramref name="prev"/> (same size, stride = width*4) and copies changed
        /// blocks into prev. Returns dirty[row, col].
        /// </summary>
        public static unsafe bool[,] Diff(RawImage cur, byte[] prev)
        {
            int cols = (cur.Width + BlockSize - 1) / BlockSize;
            int rows = (cur.Height + BlockSize - 1) / BlockSize;
            var dirty = new bool[rows, cols];
            int prevStride = cur.Width * 4;
            fixed (byte* prevBase = prev)
            {
                byte* curBase = (byte*)cur.Scan0;
                for (int by = 0; by < rows; by++)
                {
                    int yEnd = Math.Min(cur.Height, (by + 1) * BlockSize);
                    for (int y = by * BlockSize; y < yEnd; y++)
                    {
                        byte* c = curBase + (long)y * cur.Stride;
                        byte* p = prevBase + (long)y * prevStride;
                        for (int bx = 0; bx < cols; bx++)
                        {
                            if (dirty[by, bx]) continue;
                            int x0 = bx * BlockSize * 4;
                            int len = (Math.Min(cur.Width, (bx + 1) * BlockSize) - bx * BlockSize) * 4;
                            if (!Equal(c + x0, p + x0, len)) dirty[by, bx] = true;
                        }
                    }
                    CopyDirtyRow(curBase, cur.Stride, prevBase, prevStride, cur.Width, by * BlockSize, yEnd, dirty, by);
                }
            }
            return dirty;
        }

        private static unsafe void CopyDirtyRow(byte* cur, int curStride, byte* prev, int prevStride, int width,
            int y0, int y1, bool[,] dirty, int by)
        {
            int cols = dirty.GetLength(1);
            for (int bx = 0; bx < cols; bx++)
            {
                if (!dirty[by, bx]) continue;
                int x0 = bx * BlockSize * 4;
                int len = (Math.Min(width, (bx + 1) * BlockSize) - bx * BlockSize) * 4;
                for (int y = y0; y < y1; y++)
                    Buffer.MemoryCopy(cur + (long)y * curStride + x0, prev + (long)y * prevStride + x0, len, len);
            }
        }

        private static unsafe bool Equal(byte* a, byte* b, int len)
        {
            long* la = (long*)a, lb = (long*)b;
            int n = len / 8;
            for (int i = 0; i < n; i++) if (la[i] != lb[i]) return false;
            for (int i = n * 8; i < len; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>Horizontal runs per block row, stacked vertically when consecutive rows have the same run.</summary>
        public static List<Rectangle> Merge(bool[,] dirty, int width, int height)
        {
            int rows = dirty.GetLength(0), cols = dirty.GetLength(1);
            var done = new List<Rectangle>();
            var open = new List<Rectangle>(); // runs ending at the previous block row
            for (int by = 0; by < rows; by++)
            {
                int y = by * BlockSize, h = Math.Min(height, y + BlockSize) - y;
                var next = new List<Rectangle>();
                for (int bx = 0; bx < cols; bx++)
                {
                    if (!dirty[by, bx]) continue;
                    int start = bx;
                    while (bx + 1 < cols && dirty[by, bx + 1]) bx++;
                    int x = start * BlockSize, w = Math.Min(width, (bx + 1) * BlockSize) - x;
                    int match = open.FindIndex(r => r.X == x && r.Width == w);
                    if (match >= 0)
                    {
                        var r = open[match];
                        open.RemoveAt(match);
                        next.Add(new Rectangle(r.X, r.Y, r.Width, r.Height + h));
                    }
                    else next.Add(new Rectangle(x, y, w, h));
                }
                done.AddRange(open);
                open = next;
            }
            done.AddRange(open);
            return done;
        }
    }
}
