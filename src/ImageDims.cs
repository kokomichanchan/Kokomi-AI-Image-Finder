using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media.Imaging;

namespace TiefseeFilterApp
{
    // === 图片分辨率（右栏 / 大图信息栏显示用）===
    // 只读文件头（WIC 延迟解码，不解出像素），读不了再退回 GDI+；EXIF 方向是 5~8（转了 90°）时宽高对调，和浏览器里显示的一致。
    // 图库里的小番茄混淆图按实际用来还原的那份文件算（QQ 缩小过的副本和原尺寸那份分辨率不一样，网页显示的是还原后的原尺寸）。
    internal static partial class Program
    {
        private static readonly Dictionary<string, int[]> _dimsCache = new Dictionary<string, int[]>();

        private static Dictionary<string, object> GetImageDims(ImageRecord rec)
        {
            if (rec == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            string file = rec.path;
            try
            {
                if (IsTomatoRecord(rec))
                {
                    TomatoSrc ts = null;
                    lock (_tomatoLock) { EnsureTomatoIndexLoadedLocked(); _tomatoSrc.TryGetValue(TomatoKey(rec), out ts); }
                    if (ts != null && !string.IsNullOrEmpty(ts.File) && File.Exists(ts.File)) file = ts.File;
                }
            }
            catch { }
            FileInfo fi;
            try { fi = new FileInfo(file); if (!fi.Exists) return new Dictionary<string, object> { { "error", "文件不在了" } }; }
            catch { return new Dictionary<string, object> { { "error", "读不了这个文件" } }; }
            string key = file.ToLowerInvariant() + "|" + TicksOf(fi) + "|" + fi.Length;
            int[] d;
            lock (_dimsCache) { _dimsCache.TryGetValue(key, out d); }
            if (d == null)
            {
                int w, h;
                if (!TryReadImageDims(file, out w, out h)) return new Dictionary<string, object> { { "error", "读不出分辨率" } };
                d = new[] { w, h };
                lock (_dimsCache) { if (_dimsCache.Count > 20000) _dimsCache.Clear(); _dimsCache[key] = d; }
            }
            return new Dictionary<string, object> { { "w", d[0] }, { "h", d[1] } };
        }

        private static bool TryReadImageDims(string path, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (dec.Frames.Count > 0)
                    {
                        var fr = dec.Frames[0];
                        w = fr.PixelWidth; h = fr.PixelHeight;
                        int o = 1;
                        try { o = ReadWicOrientation(fr); } catch { }
                        if (o >= 5 && o <= 8) { int t = w; w = h; h = t; }
                        if (w > 0 && h > 0) return true;
                    }
                }
            }
            catch { }
            finally { WpfDone(); }
            try // AVIF：系统没装 AV1 解码器时自己从文件里读
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] hd = new byte[12];
                    if (ReadExact(fs, hd, 0, 12) == 12 && IsAvifHead(hd, 12)) { ReadAvifMetadataChunks(fs, out w, out h); return w > 0 && h > 0; }
                }
            }
            catch { }
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var img = System.Drawing.Image.FromStream(fs, false, false))
                {
                    w = img.Width; h = img.Height;
                    if (Array.IndexOf(img.PropertyIdList, 0x0112) >= 0)
                    {
                        var pi = img.GetPropertyItem(0x0112);
                        int o = pi.Value != null && pi.Value.Length >= 2 ? BitConverter.ToUInt16(pi.Value, 0) : 1;
                        if (o >= 5 && o <= 8) { int t = w; w = h; h = t; }
                    }
                    return w > 0 && h > 0;
                }
            }
            catch { return false; }
        }
    }
}
