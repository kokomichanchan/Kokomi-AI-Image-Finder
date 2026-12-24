using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiefseeFilterApp
{
    // === 缩略图解码改用系统自带的 WIC（2026-12-02，审查功能建议 13）===
    // · JPEG 解码时直接按目标尺寸缩小（DCT 缩放），比 GDI+ 先解出整张原图快得多；
    // · Windows 10/11 自带 WebP 解码器，WebP 也能生成缩略图了（以前网格里 WebP 一直加载原图）；
    // · 透明图按网格底色合成；按 EXIF 方向旋转。WIC 失败时退回原来的 GDI+ 路径。
    internal static partial class Program
    {
        private const long MaxThumbSourcePixels = 150L * 1000 * 1000; // 超过 1.5 亿像素的图不做缩略图（防解压炸弹）

        /// <summary>
        /// 用系统解码读完图以后调用（放在 finally 里）。系统会给每条解码过的线程建一个隐藏窗口，线程结束了也不收：
        /// 每来一批新图漏一两个，电脑几天不关，整个 Windows 共用的 1.6 万个名额就会用完，别的程序也开不了窗口。
        /// 同一条线程收过以后还能照常解码，不会再建。
        /// </summary>
        private static void WpfDone()
        {
            if (_wpfLater) return;
            try
            {
                var d = System.Windows.Threading.Dispatcher.FromThread(System.Threading.Thread.CurrentThread);
                if (d != null && !d.HasShutdownStarted) d.InvokeShutdown();
            }
            catch (Exception ex) { LogWarn("收回解码用的隐藏窗口失败：" + ex.Message); }
        }

        [ThreadStatic] private static bool _wpfLater;
        /// <summary>后台一口气要解码很多图的线程：隐藏窗口等整条线程做完再收一次（每张图都收、都重建，算指纹要慢两三成）。</summary>
        private static System.Threading.Thread NewDecodeThread(Action work, string name)
        {
            return new System.Threading.Thread(delegate () { _wpfLater = true; try { work(); } finally { _wpfLater = false; WpfDone(); } }) { IsBackground = true, Priority = System.Threading.ThreadPriority.Lowest, Name = name };
        }

        /// <summary>用 WIC 生成缩略图 JPEG。返回 null = 原图本身够小（直接用原图）。解码失败抛异常。</summary>
        private static byte[] RenderThumbJpegWic(byte[] bytes) { try { return RenderThumbJpegWicCore(bytes); } finally { WpfDone(); } }
        private static byte[] RenderThumbJpegWicCore(byte[] bytes)
        {
            using (var ms = new MemoryStream(bytes, false))
            {
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count == 0) throw new InvalidDataException("没有图像帧");
                var frame = decoder.Frames[0];
                int w = frame.PixelWidth, h = frame.PixelHeight;
                if (w <= 0 || h <= 0) throw new InvalidDataException("尺寸无效");
                if ((long)w * h > MaxThumbSourcePixels) throw new InvalidDataException("图片像素过多：" + w + "×" + h);
                if (Math.Min(w, h) <= ThumbShortSide * 1.25 && bytes.Length <= 300 * 1024) return null; // 本身就是小图
                int orientation = ReadWicOrientation(frame);

                // 按短边目标尺寸让解码器直接缩小（超长图会再裁成 3:1，所以按「裁剪后的短边」算）
                int shortSide = Math.Min(w, h);
                double scale = Math.Min(1.0, (double)ThumbShortSide / shortSide);
                int decodeW = Math.Max(1, (int)Math.Round(w * scale));
                ms.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.StreamSource = ms;
                bi.DecodePixelWidth = decodeW; // 只给宽度：保持比例
                bi.EndInit();
                bi.Freeze();

                BitmapSource src = bi;
                if (src.Format != PixelFormats.Pbgra32) src = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
                int sw = src.PixelWidth, sh = src.PixelHeight;
                int stride = sw * 4;
                var px = new byte[(long)stride * sh];
                src.CopyPixels(px, stride, 0);

                // 透明部分铺网格同色的深底（预乘 alpha：out = src + bg × (1 − a)）
                const int bgR = 0x13, bgG = 0x15, bgB = 0x2c;
                for (int i = 0; i < px.Length; i += 4)
                {
                    int a = px[i + 3];
                    if (a == 255) continue;
                    int inv = 255 - a;
                    px[i] = (byte)Math.Min(255, px[i] + bgB * inv / 255);
                    px[i + 1] = (byte)Math.Min(255, px[i + 1] + bgG * inv / 255);
                    px[i + 2] = (byte)Math.Min(255, px[i + 2] + bgR * inv / 255);
                    px[i + 3] = 255;
                }

                // 超长图居中裁到 3:1（与网格 object-fit: cover 的可见区域一致）
                int cx = 0, cy = 0, cw = sw, ch = sh;
                if (cw > ch * ThumbMaxAspect) { cw = ch * ThumbMaxAspect; cx = (sw - cw) / 2; }
                else if (ch > cw * ThumbMaxAspect) { ch = cw * ThumbMaxAspect; cy = (sh - ch) / 2; }

                using (var bmp = new Bitmap(cw, ch, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    try
                    {
                        for (int y = 0; y < ch; y++)
                            Marshal.Copy(px, (cy + y) * stride + cx * 4, IntPtr.Add(data.Scan0, y * data.Stride), cw * 4);
                    }
                    finally { bmp.UnlockBits(data); }
                    RotateFlipType rf = OrientationToRotateFlip(orientation);
                    if (rf != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(rf);
                    using (var outMs = new MemoryStream())
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, ThumbJpegQuality);
                        bmp.Save(outMs, GetJpegCodec(), ep);
                        return outMs.ToArray();
                    }
                }
            }
        }

        private static int ReadWicOrientation(BitmapFrame frame)
        {
            try
            {
                var md = frame.Metadata as BitmapMetadata;
                if (md == null) return 1;
                object v = null;
                try { v = md.GetQuery("System.Photo.Orientation"); } catch { }
                if (v == null) return 1;
                int o = Convert.ToInt32(v);
                return o >= 1 && o <= 8 ? o : 1;
            }
            catch { return 1; }
        }

        private static RotateFlipType OrientationToRotateFlip(int o)
        {
            switch (o)
            {
                case 2: return RotateFlipType.RotateNoneFlipX;
                case 3: return RotateFlipType.Rotate180FlipNone;
                case 4: return RotateFlipType.Rotate180FlipX;
                case 5: return RotateFlipType.Rotate90FlipX;
                case 6: return RotateFlipType.Rotate90FlipNone;
                case 7: return RotateFlipType.Rotate270FlipX;
                case 8: return RotateFlipType.Rotate270FlipNone;
                default: return RotateFlipType.RotateNoneFlipNone;
            }
        }
    }
}
