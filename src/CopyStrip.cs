using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiefseeFilterApp
{
    // === 复制图片（去掉参数）：做一份读不出参数的副本放进剪贴板，原图不动。标准和安卓版「去掉参数再分享」（AppShare.cs 的 StripMetadata）一样 ===
    // JPEG 按字节删掉 EXIF / XMP / 注释这些段（画质不变）；WebP 动图删掉 EXIF / XMP 块（还是动图）；GIF 里没有生成参数，照抄；
    // 其它格式解码后把 R G B 的最低一位清掉、透明度 254 / 255 一律改成 255（NAI 的参数藏在这两处），重新存成不带文字块的 PNG。
    internal static partial class Program
    {
        private const long StripMaxPixels = 80L * 1000 * 1000;
        private const string StripPrefix = "无参数_";

        private static Dictionary<string, object> CopyStrippedToClipboard(ImageRecord rec)
        {
            if (rec == null || !File.Exists(rec.path)) return new Dictionary<string, object> { { "error", "未找到该图片文件，请刷新后重试" } };
            string why;
            string f = StripToTemp(rec.path, out why);
            if (f == null) { LogWarn("去掉参数失败：" + why); return new Dictionary<string, object> { { "error", why } }; }
            return CopyImageToClipboard(new ImageRecord { id = rec.id, path = f, name = Path.GetFileName(f) });
        }

        /// <summary>
        /// 在临时文件夹里做一份去掉参数的副本，返回路径；做不了或者没法确认真的去掉了，返回 null 和原因（宁可不复制，也不能让人以为去掉了）。
        /// 文件名不用原来的：NAI 网站下载的图，文件名里就有提示词和种子。
        /// </summary>
        private static string StripToTemp(string src, out string why)
        {
            why = null;
            string outFile = null;
            try
            {
                byte[] b = ReadAllBytesShared(src);
                Directory.CreateDirectory(CopyTempDir);
                foreach (string old in Directory.GetFiles(CopyTempDir, StripPrefix + "*")) // 早先复制过的顺手清掉（一小时内的留着：聊天软件可能还在发）
                    try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-1)) File.Delete(old); } catch { }
                string stem = Path.Combine(CopyTempDir, StripPrefix + DateTime.Now.ToString("yyyyMMdd_HHmmssfff"));
                string mime = DetectImageMime(b, src);
                if (mime == "image/jpeg" && !JpegRotated(b)) File.WriteAllBytes(outFile = stem + ".jpg", StripJpegSegments(b));
                else if (mime == "image/gif") File.WriteAllBytes(outFile = stem + ".gif", b);
                else if (WebpAnimated(new MemoryStream(b, false))) File.WriteAllBytes(outFile = stem + ".webp", StripWebpChunks(b));
                else
                {
                    // 带旋转标记的 JPEG（手机竖着拍的照片）也走这里：删掉 EXIF 会连旋转标记一起删，粘贴出去就是横的，所以转正后存成 PNG
                    why = StripPixels(b, outFile = stem + ".png");
                    if (why != null) { TryDeleteStripped(outFile); return null; }
                }
                var m = ClassifyMetadata(outFile, true, false);
                if (m != null && !m.ReadFailed && (string.IsNullOrEmpty(m.Source) || m.Source == "none")) return outFile;
                why = m == null || m.ReadFailed ? "没能确认参数已经去掉，为了安全没有复制" : "去掉以后还能读出参数，为了安全没有复制";
            }
            catch (Exception ex) { why = "去掉参数时出错：" + ex.Message; }
            TryDeleteStripped(outFile);
            return null;
        }

        private static void TryDeleteStripped(string f) { try { if (f != null && File.Exists(f)) File.Delete(f); } catch { } }

        private static bool JpegRotated(byte[] b)
        {
            try { using (var ms = new MemoryStream(b, false)) using (var img = Image.FromStream(ms, false, false)) return GetExifRotateFlip(img) != RotateFlipType.RotateNoneFlipNone; }
            catch { return false; }
        }

        /// <summary>解码 → 清掉能藏东西的最低位 → 存成 PNG。成功返回 null，不行返回原因。</summary>
        private static string StripPixels(byte[] b, string outFile)
        {
            string why;
            Bitmap bmp = StripDecode(b, out why) ?? (why == null ? StripDecodeWic(b, out why) : null); // GDI+ 不认 WebP / AVIF / HEIC，换系统的解码
            if (bmp == null) return why;
            using (bmp)
            {
                int w = bmp.Width, h = bmp.Height;
                bool alpha = false;
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    var row = new int[w];
                    for (int y = 0; y < h; y++)
                    {
                        var at = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                        Marshal.Copy(at, row, 0, w);
                        for (int x = 0; x < w; x++)
                        {
                            int p = row[x], a = (p >> 24) & 0xFF;
                            if (a >= 254) a = 255; else { a &= 0xFE; alpha = true; }
                            row[x] = (a << 24) | (p & 0x00FEFEFE);
                        }
                        Marshal.Copy(row, 0, at, w);
                    }
                }
                finally { bmp.UnlockBits(bd); }
                if (alpha) bmp.Save(outFile, ImageFormat.Png);
                else using (var rgb = bmp.Clone(new Rectangle(0, 0, w, h), System.Drawing.Imaging.PixelFormat.Format24bppRgb)) rgb.Save(outFile, ImageFormat.Png); // 其实不透明的不留透明通道，文件小一些
            }
            return null;
        }

        private static string StripTooBig(long w, long h) { return w * h > StripMaxPixels ? "图片太大（" + w + "×" + h + "），去不了参数" : null; }

        /// <summary>GDI+ 解码成 32 位，按 EXIF 转正。返回 null 且 why 为 null = 这种格式它不认。</summary>
        private static Bitmap StripDecode(byte[] b, out string why)
        {
            why = null;
            Bitmap o = null;
            try
            {
                using (var ms = new MemoryStream(b, false))
                using (var img = Image.FromStream(ms))
                {
                    var s = img as Bitmap;
                    if (s == null) return null;
                    if ((why = StripTooBig(s.Width, s.Height)) != null) return null;
                    var orient = GetExifRotateFlip(s);
                    if (orient != RotateFlipType.RotateNoneFlipNone) s.RotateFlip(orient);
                    var all = new Rectangle(0, 0, s.Width, s.Height);
                    o = new Bitmap(all.Width, all.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var from = s.LockBits(all, ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        var to = o.LockBits(all, ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        try
                        {
                            var row = new byte[all.Width * 4];
                            for (int y = 0; y < all.Height; y++)
                            {
                                Marshal.Copy(new IntPtr(from.Scan0.ToInt64() + (long)y * from.Stride), row, 0, row.Length);
                                Marshal.Copy(row, 0, new IntPtr(to.Scan0.ToInt64() + (long)y * to.Stride), row.Length);
                            }
                        }
                        finally { o.UnlockBits(to); }
                    }
                    finally { s.UnlockBits(from); }
                    return o;
                }
            }
            catch { if (o != null) o.Dispose(); return null; }
        }

        private static Bitmap StripDecodeWic(byte[] b, out string why)
        {
            Bitmap o = null;
            try
            {
                using (var ms = new MemoryStream(b, false))
                {
                    var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    BitmapSource s = dec.Frames[0];
                    if ((why = StripTooBig(s.PixelWidth, s.PixelHeight)) != null) return null;
                    if (s.Format != PixelFormats.Bgra32) s = new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0);
                    int w = s.PixelWidth, h = s.PixelHeight;
                    o = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var bd = o.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try { s.CopyPixels(Int32Rect.Empty, bd.Scan0, bd.Stride * h, bd.Stride); }
                    finally { o.UnlockBits(bd); }
                    return o;
                }
            }
            catch (Exception ex) { if (o != null) o.Dispose(); why = "电脑读不了这种格式的图：" + ex.Message; return null; }
            finally { WpfDone(); }
        }
    }
}
