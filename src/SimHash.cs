using System;
using System.Collections.Generic;

namespace TiefseeFilterApp
{
    // 相似图指纹的计算和比较（电脑版 SimIndex.cs 和安卓版 Gallery 共用；这里不碰任何图片解码，只吃 32×32 灰度图）。
    // pHash：DCT 低频 8×8 和中位数比；dHash：块平均成 9×8 比左右相邻。比较时数不同的位数（汉明距离）。
    internal static partial class Program
    {
        private const int SimHashSide = 32;


        private static readonly double[,] _dctCos = BuildDctTable();
        private static double[,] BuildDctTable()
        {
            var t = new double[8, SimHashSide];
            for (int u = 0; u < 8; u++)
                for (int x = 0; x < SimHashSide; x++)
                    t[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2.0 * SimHashSide));
            return t;
        }

        private static void HashFromGray(byte[] g, out ulong phash, out ulong dhash)
        {
            phash = dhash = 0;
            const int N = SimHashSide;
            // pHash：可分离 DCT，只算低频 8×8
            var rowCoef = new double[N, 8];
            for (int y = 0; y < N; y++)
                for (int u = 0; u < 8; u++)
                {
                    double s = 0;
                    for (int x = 0; x < N; x++) s += g[y * N + x] * _dctCos[u, x];
                    rowCoef[y, u] = s;
                }
            var coef = new double[64];
            for (int v = 0; v < 8; v++)
                for (int u = 0; u < 8; u++)
                {
                    double s = 0;
                    for (int y = 0; y < N; y++) s += rowCoef[y, u] * _dctCos[v, y];
                    coef[v * 8 + u] = s;
                }
            var sorted = (double[])coef.Clone();
            Array.Sort(sorted);
            double median = (sorted[31] + sorted[32]) / 2;
            for (int i = 0; i < 64; i++) if (coef[i] > median) phash |= 1UL << i;
            // dHash：32×32 按块平均成 9×8，比较左右相邻
            var cell = new double[8, 9];
            for (int r = 0; r < 8; r++)
                for (int c = 0; c < 9; c++)
                {
                    int y0 = r * 4, y1 = y0 + 4, x0 = c * N / 9, x1 = Math.Max(x0 + 1, (c + 1) * N / 9);
                    double s = 0; int n = 0;
                    for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { s += g[y * N + x]; n++; }
                    cell[r, c] = s / n;
                }
            int bit = 0;
            for (int r = 0; r < 8; r++) for (int c = 0; c < 8; c++, bit++) if (cell[r, c] > cell[r, c + 1]) dhash |= 1UL << bit;
        }

        // 32×32 灰度图顺时针转 90° / 左右翻转（缩放是两个方向各自缩到 32，和旋转可以交换，所以直接转缩小后的图就行）
        private static byte[] Rot90(byte[] g)
        {
            const int N = SimHashSide; var o = new byte[N * N];
            for (int y = 0; y < N; y++) for (int x = 0; x < N; x++) o[y * N + x] = g[(N - 1 - x) * N + y];
            return o;
        }
        private static byte[] FlipH(byte[] g)
        {
            const int N = SimHashSide; var o = new byte[N * N];
            for (int y = 0; y < N; y++) for (int x = 0; x < N; x++) o[y * N + x] = g[y * N + (N - 1 - x)];
            return o;
        }

        /// <summary>一次「找相似图」的查询：目标图各个方向的指纹 + 距离上限。</summary>
        private sealed class SimQuery
        {
            public readonly List<ulong[]> Variants = new List<ulong[]>(); // [0] = 原方向
            public int MaxP, MaxD;
            /// <summary>和某张图的最小 pHash 距离（各方向里取最近的）；不够相似返回 -1。dd = 对应方向的 dHash 距离。</summary>
            public int Distance(ulong p, ulong d, out int dd)
            {
                int best = -1; dd = 0;
                foreach (var v in Variants)
                {
                    int dp = PopCount64(p ^ v[0]);
                    if (dp > MaxP || (best >= 0 && dp >= best)) continue;
                    int dh = PopCount64(d ^ v[1]);
                    if (dh > MaxD) continue;
                    best = dp; dd = dh;
                }
                return best;
            }
        }

        /// <summary>按百分比阈值（相似度 = (64 − pHash 距离) / 64）建查询；rot：也找转过 90° / 180° / 270° 的；flip：也找左右 / 上下翻转的。</summary>
        private static SimQuery BuildSimQueryFromGray(byte[] g, int thresholdPct, bool rot, bool flip)
        {
            var q = new SimQuery();
            int t = Math.Max(50, Math.Min(100, thresholdPct));
            q.MaxP = (64 * (100 - t)) / 100; q.MaxD = q.MaxP + 10;
            var imgs = new List<byte[]> { g };
            if (rot) { var r1 = Rot90(g); var r2 = Rot90(r1); imgs.Add(r1); imgs.Add(r2); imgs.Add(Rot90(r2)); }
            if (flip)
            {
                var f = FlipH(g); imgs.Add(f);
                if (rot) { var f1 = Rot90(f); var f2 = Rot90(f1); imgs.Add(f1); imgs.Add(f2); imgs.Add(Rot90(f2)); }
                else imgs.Add(Rot90(Rot90(f))); // 上下翻转 = 左右翻转再转 180°
            }
            foreach (var im in imgs) { ulong ph, dh; HashFromGray(im, out ph, out dh); q.Variants.Add(new[] { ph, dh }); }
            return q;
        }

        private static int PopCount64(ulong x)
        {
            x = x - ((x >> 1) & 0x5555555555555555UL);
            x = (x & 0x3333333333333333UL) + ((x >> 2) & 0x3333333333333333UL);
            x = (x + (x >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
            return (int)((x * 0x0101010101010101UL) >> 56);
        }
    }
}
