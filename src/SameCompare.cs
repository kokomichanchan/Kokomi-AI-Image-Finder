using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiefseeFilterApp
{
    // === 两张图是不是同一张（给「相同的图叠起来」和「带参数的版本」用，SameImage.cs）===
    // 指纹（SimHash.cs）只能找出「很像」的：同一张底图换个表情、换行字，指纹也几乎一样。所以指纹很近的再逐格比一遍颜色：
    // 两张都缩成 48×48，先去掉整体的一点色差（重新压缩会有），再看差得最多的那一格——
    // 同一张图压缩 / 缩小过，每一格都差不多；改过表情、文字、换过种子的，总有几格差得多。
    // 标准是拿 QQ 给同一张图存的大小两份（确定相同）和种子不同的图（确定不同）量出来的。
    internal static partial class Program
    {
        private const int SameSide = 48;
        private const double SameMaxCell24 = 8.5, SameMaxCell48 = 18.0, SameMaxShift = 8.0; // 颜色差（0~255）
        private const double SameLocalMinCell = 3.0, SameLocalRatio = 60.0;
        private const double SameMaxAspectDiff = 0.02;

        private sealed class SameThumb
        {
            public byte[] Px;                 // 48×48 BGR（null = 没法比：太小）
            public byte[] Al;                 // 48×48 不透明的程度（null = 整张不透明）
            public int W, H;                  // 原图尺寸
            public int Frames = 1;            // 动图的帧数（静态图 = 1）
            public SameThumb Mid, Last;       // 动图的中间一帧和最后一帧（读不出来 = null）
        }

        [ThreadStatic] private static byte[] _sameBuf; // 解码用的大缓冲，每个线程重复使用

        /// <summary>解码成 48×48（透明的地方按黑底算）。读不出来返回 null。</summary>
        private static SameThumb DecodeSameThumb(byte[] bytes, bool countFrames)
        {
            try
            {
                var t = new SameThumb();
                BitmapSource src;
                using (var ms = new MemoryStream(bytes, false))
                {
                    var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    src = dec.Frames[0];
                    t.W = src.PixelWidth; t.H = src.PixelHeight;
                    if (t.W < 1 || t.H < 1 || (long)t.W * t.H > 60000000L) return null;
                    if (Math.Min(t.W, t.H) < 8) return t; // 几个像素的占位图：不和别的图比
                    if (countFrames) t.Frames = Math.Max(1, dec.Frames.Count);
                    // 大的 JPEG：解码时直接按 1/2、1/4、1/8 出图（JPEG 本身支持，等于取平均），省时间
                    int k = 1;
                    if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8) while (k < 8 && Math.Min(t.W, t.H) / (k * 2) >= SameSide * 7) k *= 2;
                    if (k > 1)
                    {
                        ms.Position = 0;
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        bi.StreamSource = ms;
                        bi.DecodePixelWidth = (t.W + k - 1) / k; bi.DecodePixelHeight = (t.H + k - 1) / k;
                        bi.EndInit();
                        src = bi;
                    }
                    int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
                    if (_sameBuf == null || _sameBuf.Length < stride * h) _sameBuf = new byte[Math.Max(stride * h, 4 << 20)];
                    new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0).CopyPixels(_sameBuf, stride, 0);
                    t.Px = AreaAverage(_sameBuf, w, h, SameSide);
                    t.Al = AlphaAverage(_sameBuf, w, h);
                    if (t.Frames > 1) { t.Mid = FrameThumb(dec, t.Frames / 2); t.Last = FrameThumb(dec, t.Frames - 1); }
                }
                return t;
            }
            catch (Exception) { return null; }
            finally { WpfDone(); }
        }

        /// <summary>动图里的某一帧（GIF 每帧可能只存有变化的那一块，比的就是这一块）。读不出来返回 null。</summary>
        private static SameThumb FrameThumb(BitmapDecoder dec, int i)
        {
            try
            {
                var src = dec.Frames[i];
                int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
                if (w < 1 || h < 1 || (long)w * h > 60000000L) return null;
                if (_sameBuf.Length < stride * h) _sameBuf = new byte[stride * h];
                new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0).CopyPixels(_sameBuf, stride, 0);
                return new SameThumb { W = w, H = h, Px = AreaAverage(_sameBuf, w, h, SameSide) };
            }
            catch (Exception) { return null; }
        }

        /// <summary>两个动图的同一帧像不像；两边都读不出来时不拿它说事。</summary>
        private static bool SameFrame(SameThumb a, SameThumb b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (Math.Abs((double)a.W / a.H / ((double)b.W / b.H) - 1) > 0.05) return false;
            double c24, c48, mean, sh;
            MeasureSame(a, b, out c24, out c48, out mean, out sh);
            return c24 <= SameMaxCell24 && c48 <= SameMaxCell48 && sh <= SameMaxShift;
        }

        /// <summary>有透明的图：另外算一份每格有多不透明。黑线画在透明底上的表情按黑底看是一片全黑，只有靠它才分得出来。</summary>
        private static byte[] AlphaAverage(byte[] px, int w, int h)
        {
            int len = w * h * 4; bool any = false;
            for (int i = 3; i < len; i += 4) if (px[i] < 250) { any = true; break; }
            if (!any) return null;
            for (int i = 0; i < len; i += 4) px[i] = px[i + 1] = px[i + 2] = px[i + 3]; // 颜色已经算完，缓冲里换成透明度再缩一次
            var bgr = AreaAverage(px, w, h, SameSide);
            var res = new byte[SameSide * SameSide];
            for (int i = 0; i < res.Length; i++) res[i] = bgr[i * 3];
            return res;
        }

        /// <summary>缩小后几乎一片同色（按黑底看）。</summary>
        private static bool IsFlatThumb(SameThumb t)
        {
            int lo = 255, hi = 0;
            foreach (byte v in t.Px) { if (v < lo) lo = v; if (v > hi) hi = v; }
            return hi - lo < 24;
        }

        /// <summary>透明的形状一不一样。只有一张带透明（另一份被压成了不透明的）时没法比形状，但一片同色的不能算。</summary>
        private static bool SameAlpha(SameThumb a, SameThumb b, double k)
        {
            if (a.Al == null && b.Al == null) return true;
            if (a.Al == null || b.Al == null) return !IsFlatThumb(a) && !IsFlatThumb(b);
            const int n = SameSide;
            for (int y = 0; y < n; y += 2)
                for (int x = 0; x < n; x += 2)
                {
                    int sum = 0;
                    for (int dy = 0; dy < 2; dy++) for (int dx = 0; dx < 2; dx++)
                    {
                        int i = (y + dy) * n + x + dx, d = a.Al[i] - b.Al[i]; sum += d;
                        if (Math.Abs(d) > SameMaxCell48 * 2 * k) return false;
                    }
                    if (Math.Abs(sum / 4.0) > SameMaxCell24 * 2 * k) return false;
                }
            return true;
        }

        /// <summary>BGRA → n×n 的 BGR，每格 = 原图对应区域的平均（边界上的像素按比例分给两格）。WIC 自带的缩小会跳像素，大小两份缩出来会差很多，所以自己算。</summary>
        private static byte[] AreaAverage(byte[] px, int w, int h, int n)
        {
            var acc = new double[n * n * 3];
            var row = new double[n * 3];
            var c0 = new int[w]; var w0 = new double[w]; // 这一列落在第几格、有多少归这一格（其余归下一格）
            double sx = (double)n / w, sy = (double)n / h;
            // 原图比 48 还小：一个像素要铺到好几格，下面的「最多跨两格」不成立，按最近的像素取
            if (w < n || h < n)
            {
                var small = new byte[n * n * 3];
                for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
                {
                    int i = (Math.Min(h - 1, y * h / n) * w + Math.Min(w - 1, x * w / n)) * 4, j = (y * n + x) * 3;
                    small[j] = px[i]; small[j + 1] = px[i + 1]; small[j + 2] = px[i + 2];
                }
                return small;
            }
            for (int x = 0; x < w; x++)
            {
                double l = x * sx, r = (x + 1) * sx; int c = Math.Min(n - 1, (int)l);
                c0[x] = c; w0[x] = c >= n - 1 || r <= c + 1 ? r - l : (c + 1) - l;
            }
            for (int y = 0; y < h; y++)
            {
                Array.Clear(row, 0, row.Length);
                int i = y * w * 4;
                for (int x = 0; x < w; x++, i += 4)
                {
                    int j = c0[x] * 3; double a = w0[x], b = sx - a;
                    row[j] += px[i] * a; row[j + 1] += px[i + 1] * a; row[j + 2] += px[i + 2] * a;
                    if (b > 1e-9 && j + 5 < row.Length) { row[j + 3] += px[i] * b; row[j + 4] += px[i + 1] * b; row[j + 5] += px[i + 2] * b; }
                }
                double t = y * sy, e = (y + 1) * sy; int cy = Math.Min(n - 1, (int)t);
                double wa = cy >= n - 1 || e <= cy + 1 ? e - t : (cy + 1) - t, wb = sy - wa;
                int o = cy * n * 3;
                for (int j = 0; j < row.Length; j++) acc[o + j] += row[j] * wa;
                if (wb > 1e-9 && cy + 1 < n) { o += n * 3; for (int j = 0; j < row.Length; j++) acc[o + j] += row[j] * wb; }
            }
            var res = new byte[acc.Length];
            for (int j = 0; j < acc.Length; j++) res[j] = (byte)Math.Max(0, Math.Min(255, (int)(acc[j] + 0.5)));
            return res;
        }

        /// <summary>量两张图差多少：cell48 / cell24 = 差得最多的一格（48×48 / 24×24），mean = 平均每格差多少，shift = 整体色差。</summary>
        private static void MeasureSame(SameThumb a, SameThumb b, out double cell24, out double cell48, out double mean, out double shift)
        {
            const int n = SameSide;
            var med = new int[3];
            var hist = new int[511];
            for (int c = 0; c < 3; c++)
            {
                Array.Clear(hist, 0, hist.Length);
                for (int i = c; i < a.Px.Length; i += 3) hist[a.Px[i] - b.Px[i] + 255]++;
                int acc = 0, half = n * n / 2;
                for (int v = 0; v < 511; v++) { acc += hist[v]; if (acc > half) { med[c] = v - 255; break; } }
            }
            shift = Math.Max(Math.Abs(med[0]), Math.Max(Math.Abs(med[1]), Math.Abs(med[2])));
            cell24 = 0; cell48 = 0; mean = 0;
            for (int y = 0; y < n; y += 2)
                for (int x = 0; x < n; x += 2)
                {
                    double s24 = 0;
                    for (int c = 0; c < 3; c++)
                    {
                        int sum = 0;
                        for (int dy = 0; dy < 2; dy++) for (int dx = 0; dx < 2; dx++) { int i = ((y + dy) * n + x + dx) * 3 + c; sum += a.Px[i] - b.Px[i] - med[c]; }
                        s24 += Math.Abs(sum / 4.0);
                    }
                    if (s24 / 3 > cell24) cell24 = s24 / 3;
                    for (int dy = 0; dy < 2; dy++) for (int dx = 0; dx < 2; dx++)
                    {
                        int i = ((y + dy) * n + x + dx) * 3, d = 0;
                        for (int c = 0; c < 3; c++) d += Math.Abs(a.Px[i + c] - b.Px[i + c] - med[c]);
                        mean += d / 3.0; if (d / 3.0 > cell48) cell48 = d / 3.0;
                    }
                }
            mean /= n * n;
        }

        private static bool IsSameThumb(SameThumb a, SameThumb b)
        {
            if (a == null || b == null || a.Px == null || b.Px == null) return false;
            if (a.Frames != b.Frames) return false; // 动图和静态图、帧数不同的动图都不算同一张
            if (!SameFrame(a.Mid, b.Mid) || !SameFrame(a.Last, b.Last)) return false; // 开头一样、后面动作不同的动图（好多表情都从黑场或同一个姿势开始）
            double ra = (double)a.W / a.H, rb = (double)b.W / b.H;
            // 很小的图缩放时四舍五入，比例会差一点：允许差 1 个像素
            if (Math.Abs(ra / rb - 1) > Math.Max(SameMaxAspectDiff, 1.5 / Math.Min(Math.Min(a.W, a.H), Math.Min(b.W, b.H)))) return false;
            double c24, c48, mean, sh;
            MeasureSame(a, b, out c24, out c48, out mean, out sh);
            // 太小的图（表情）缩不出细节：要求更严
            double k = Math.Min(Math.Min(a.W, a.H), Math.Min(b.W, b.H)) < 120 ? 0.5 : 1;
            if (c24 > SameMaxCell24 * k || c48 > SameMaxCell48 * k || sh > SameMaxShift) return false;
            if (!SameAlpha(a, b, k)) return false;
            // 差别只集中在一小块、别处几乎一模一样：是改过几笔 / 局部重绘的图，不是同一张（压缩、缩放的差别是到处都有一点）
            return c48 < SameLocalMinCell || c48 / Math.Max(mean, 0.02) <= SameLocalRatio;
        }
    }
}
