using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 轻量缩略图磁盘缓存（网格只加载缩略图，原图留给右侧预览与看图工具） ===
    // 缓存键 = MD5(路径|mtime|大小|规格)，原图被修改后自动失效；thumb_cache 目录可随时整体删除。
    internal static partial class Program
    {
        private const int ThumbShortSide = 360;      // 短边像素（8 列紧凑排版在高分屏下也足够清晰）
        private const int ThumbMaxAspect = 3;        // 超长图先居中裁到 3:1，与网格 object-fit: cover 的可见区域一致
        private const long ThumbJpegQuality = 82L;
        private const int ThumbCacheVer = 1;
        private static string ThumbDir { get { return Path.Combine(AppDir, "thumb_cache"); } } // 属性：避免跨文件静态初始化顺序问题
        /// <summary>是不是程序自己放缩略图的文件夹：程序装在图库里面时，不能把缩略图当成新图收进来。认的是位置，用户自己叫 thumb_cache 的文件夹照常收。</summary>
        private static bool IsOwnThumbDir(string dir)
        {
            return dir.EndsWith("\\thumb_cache", StringComparison.OrdinalIgnoreCase) && SameDir(dir, ThumbDir, new Dictionary<string, RealLoc>());
        }
        private static bool InOwnThumbDir(string path)
        {
            string p = path + "\\";
            for (int i = 0; (i = p.IndexOf("\\thumb_cache\\", i, StringComparison.OrdinalIgnoreCase)) >= 0; i++) if (IsOwnThumbDir(p.Substring(0, i + 12))) return true;
            return false;
        }
        private static long _thumbCacheBytes = -1;  // -1 = 启动后尚未统计完
        private static int _thumbCacheFiles;
        private static int _thumbTrimRunning;
        private static readonly SemaphoreSlim _thumbGate = new SemaphoreSlim(Math.Max(2, Math.Min(4, Environment.ProcessorCount / 2)));
        private static readonly ConcurrentDictionary<string, byte> _thumbUseOriginal = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, int> _thumbFailures = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static ImageCodecInfo _jpegCodec;

        private static readonly object _prewarmLock = new object();
        private static List<ImageRecord> _prewarmQueue = new List<ImageRecord>();
        private static readonly AutoResetEvent _prewarmSignal = new AutoResetEvent(false);
        private static Thread _prewarmThread;

        private static string GetThumbPath(ImageRecord rec, string variant = "")
        {
            string raw = rec.path.ToLowerInvariant() + "|" + rec.mtime + "|" + rec.size + "|" + ThumbShortSide + "|v" + ThumbCacheVer + (variant ?? ""); // variant：小番茄混淆图的还原缩略图用 "|tomato"
            byte[] hash;
            using (var md5 = MD5.Create()) hash = md5.ComputeHash(Encoding.UTF8.GetBytes(raw));
            var sb = new StringBuilder(32);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            string key = sb.ToString();
            return Path.Combine(ThumbDir, key.Substring(0, 2), key + ".jpg");
        }

        /// <summary>读缓存里的缩略图。写到一半断电、硬盘坏道会留下空的、全零的或半截的文件：删掉返回 null，重新生成一份，不然这张图一直显示不出来。</summary>
        private static byte[] ReadThumbFile(string tp)
        {
            byte[] b = File.ReadAllBytes(tp); int n = b.Length;
            if (n > 100 && b[0] == 0xFF && b[1] == 0xD8 && b[n - 2] == 0xFF && b[n - 1] == 0xD9) return b;
            LogWarn("缩略图缓存坏了，重新生成：" + tp);
            File.Delete(tp);
            if (Interlocked.Read(ref _thumbCacheBytes) >= 0) { Interlocked.Add(ref _thumbCacheBytes, -n); Interlocked.Decrement(ref _thumbCacheFiles); }
            return null;
        }

        /// <summary>返回缩略图 JPEG；返回 null 表示应直接使用原图（原图本身够小，或无法解码如 WebP）。</summary>
        private static byte[] GetOrCreateThumb(ImageRecord rec, bool foreground)
        {
            string tp = GetThumbPath(rec);
            try
            {
                var fi = new FileInfo(tp);
                if (fi.Exists)
                {
                    byte[] hit = ReadThumbFile(tp);
                    // 最近被看过的缩略图「续期」（每天最多一次写入），超出上限时按修改时间淘汰最久没看的
                    if (hit != null && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalDays > 1) { try { File.SetLastWriteTimeUtc(tp, DateTime.UtcNow); } catch { } }
                    if (hit != null) return hit;
                }
            }
            catch { }
            if (_thumbUseOriginal.ContainsKey(tp) || TooBigToDecode(rec.path) || DiskBadSkip(rec.path)) return null;

            if (foreground) _thumbGate.Wait();
            try
            {
                try { byte[] hit = File.Exists(tp) ? ReadThumbFile(tp) : null; if (hit != null) return hit; } catch { } // 排队期间可能已被预热线程生成
                byte[] bytes;
                try { bytes = ReadAllBytesShared(rec.path); }
                catch (IOException) { return null; }               // 原图正被写入 / 占用：这次先用原图，下次再试（不再永久退回原图，审查 H3）
                catch (UnauthorizedAccessException) { return null; }
                byte[] data;
                try { data = RenderThumbJpegWic(bytes); }
                catch (Exception wicEx)
                {
                    try { data = RenderThumbJpeg(bytes); }
                    catch (Exception gdiEx)
                    {
                        // 两种解码都失败：多半是格式不支持或文件损坏；连续 3 次才在本次运行内固定用原图
                        int n = _thumbFailures.AddOrUpdate(tp, 1, delegate(string k, int v) { return v + 1; });
                        if (n >= 3) _thumbUseOriginal[tp] = 1;
                        if (n == 1) LogWarn("生成缩略图失败 " + rec.path + "：WIC " + wicEx.Message + "；GDI+ " + gdiEx.Message);
                        return null;
                    }
                }
                if (data == null) { _thumbUseOriginal[tp] = 1; return null; } // 本身就是小图
                SaveThumbAtomic(tp, data);
                return data;
            }
            finally { if (foreground) _thumbGate.Release(); }
        }

        private static void SaveThumbAtomic(string path, byte[] data)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                File.WriteAllBytes(tmp, data);
                bool moved = false;
                try { File.Move(tmp, path); moved = true; } catch { try { File.Delete(tmp); } catch { } }
                if (moved && Interlocked.Read(ref _thumbCacheBytes) >= 0)
                {
                    Interlocked.Add(ref _thumbCacheBytes, data.Length);
                    Interlocked.Increment(ref _thumbCacheFiles);
                    MaybeTrimThumbCache();
                }
            }
            catch (Exception ex) { LogError("写入缩略图失败", ex); }
        }

        // ---------- 缓存占用统计、上限淘汰与一键清理 ----------
        private static void StartThumbCacheStatsScan()
        {
            ThreadPool.QueueUserWorkItem(delegate { RecountThumbCache(); MaybeTrimThumbCache(); });
        }

        private static void RecountThumbCache()
        {
            long bytes = 0; int files = 0;
            try
            {
                if (Directory.Exists(ThumbDir))
                    foreach (var f in new DirectoryInfo(ThumbDir).EnumerateFiles("*.jpg", SearchOption.AllDirectories)) { bytes += f.Length; files++; }
            }
            catch (Exception ex) { LogError("统计缩略图缓存失败", ex); }
            _thumbCacheFiles = files;
            Interlocked.Exchange(ref _thumbCacheBytes, bytes);
        }

        private static long ThumbCacheLimitBytes()
        {
            int mb = _config.thumb_cache_limit_mb;
            return mb <= 0 ? long.MaxValue : (long)mb * 1024 * 1024;
        }

        /// <summary>超出上限时后台删除最久没看过的缩略图，降到上限的 80%。</summary>
        private static void MaybeTrimThumbCache()
        {
            long limit = ThumbCacheLimitBytes();
            long cur = Interlocked.Read(ref _thumbCacheBytes);
            if (cur < 0 || cur <= limit || Interlocked.CompareExchange(ref _thumbTrimRunning, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var files = new DirectoryInfo(ThumbDir).GetFiles("*.jpg", SearchOption.AllDirectories);
                    Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                    long total = 0;
                    foreach (var f in files) total += f.Length;
                    long target = (long)(limit * 0.8);
                    int removed = 0;
                    foreach (var f in files)
                    {
                        if (total <= target) break;
                        try { long len = f.Length; f.Delete(); total -= len; removed++; } catch { }
                    }
                    RecountThumbCache();
                    LogInfo("缩略图缓存超出上限 " + _config.thumb_cache_limit_mb + "MB，已删除最久未看的 " + removed + " 个");
                }
                catch (Exception ex) { LogError("淘汰缩略图缓存失败", ex); }
                finally { Interlocked.Exchange(ref _thumbTrimRunning, 0); }
            });
        }

        private static Dictionary<string, object> ClearThumbCache()
        {
            int removed = 0, failed = 0;
            try
            {
                if (Directory.Exists(ThumbDir))
                {
                    foreach (string f in Directory.GetFiles(ThumbDir, "*", SearchOption.AllDirectories)) { try { File.Delete(f); removed++; } catch { failed++; } }
                    foreach (string d in Directory.GetDirectories(ThumbDir)) { try { Directory.Delete(d, false); } catch { } }
                }
            }
            catch (Exception ex) { LogError("清空缩略图缓存失败", ex); }
            _thumbUseOriginal.Clear();
            _thumbFailures.Clear();
            RecountThumbCache();
            LogInfo("已清空缩略图缓存：删除 " + removed + " 个文件" + (failed > 0 ? "，失败 " + failed : ""));
            return new Dictionary<string, object> { { "ok", true }, { "removed", removed }, { "failed", failed } };
        }

        private static Dictionary<string, object> GetThumbCacheInfo()
        {
            long bytes = Interlocked.Read(ref _thumbCacheBytes);
            return new Dictionary<string, object>
            {
                { "bytes", Math.Max(0, bytes) }, { "files", _thumbCacheFiles }, { "counting", bytes < 0 },
                { "limit_mb", _config.thumb_cache_limit_mb }
            };
        }

        /// <summary>GDI+ 路径（WIC 失败时的后备）。</summary>
        private static byte[] RenderThumbJpeg(byte[] bytes)
        {
            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms, false, false)) // 不校验像素数据 → 只读文件头即可拿到尺寸；按内容识别格式，不看扩展名
            {
                int w = img.Width, h = img.Height;
                if (w <= 0 || h <= 0) return null;
                if ((long)w * h > MaxThumbSourcePixels) throw new InvalidDataException("图片像素过多：" + w + "×" + h);
                if (Math.Min(w, h) <= ThumbShortSide * 1.25 && bytes.Length <= 300 * 1024) return null; // 本身就是小图，没必要再缓存

                int srcX = 0, srcY = 0, srcW = w, srcH = h;
                if (srcW > srcH * ThumbMaxAspect) { srcW = srcH * ThumbMaxAspect; srcX = (w - srcW) / 2; }
                else if (srcH > srcW * ThumbMaxAspect) { srcH = srcW * ThumbMaxAspect; srcY = (h - srcH) / 2; }
                double scale = Math.Min(1.0, (double)ThumbShortSide / Math.Min(srcW, srcH));
                int tw = Math.Max(1, (int)Math.Round(srcW * scale)), th = Math.Max(1, (int)Math.Round(srcH * scale));
                RotateFlipType orient = GetExifRotateFlip(img);

                using (var bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(0x13, 0x15, 0x2c)); // 透明 PNG 铺与网格一致的深色底
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        using (var ia = new ImageAttributes())
                        {
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(img, new Rectangle(0, 0, tw, th), srcX, srcY, srcW, srcH, GraphicsUnit.Pixel, ia);
                        }
                    }
                    if (orient != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(orient); // 缩小后再按 EXIF 方向旋转，省内存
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

        private static ImageCodecInfo GetJpegCodec()
        {
            if (_jpegCodec == null)
                foreach (var c in ImageCodecInfo.GetImageEncoders())
                    if (c.FormatID == ImageFormat.Jpeg.Guid) { _jpegCodec = c; break; }
            return _jpegCodec;
        }

        private static RotateFlipType GetExifRotateFlip(Image img)
        {
            try
            {
                if (Array.IndexOf(img.PropertyIdList, 0x0112) < 0) return RotateFlipType.RotateNoneFlipNone;
                var pi = img.GetPropertyItem(0x0112);
                if (pi.Value == null || pi.Value.Length < 2) return RotateFlipType.RotateNoneFlipNone;
                switch (BitConverter.ToUInt16(pi.Value, 0))
                {
                    case 2: return RotateFlipType.RotateNoneFlipX;
                    case 3: return RotateFlipType.Rotate180FlipNone;
                    case 4: return RotateFlipType.Rotate180FlipX;
                    case 5: return RotateFlipType.Rotate90FlipX;
                    case 6: return RotateFlipType.Rotate90FlipNone;
                    case 7: return RotateFlipType.Rotate270FlipX;
                    case 8: return RotateFlipType.Rotate270FlipNone;
                }
            }
            catch { }
            return RotateFlipType.RotateNoneFlipNone;
        }

        // ---------- 下一页预热：单个低优先级后台线程，新查询会替换旧队列 ----------
        private static void ScheduleThumbPrewarm(List<ImageRecord> recs)
        {
            lock (_prewarmLock)
            {
                _prewarmQueue = recs ?? new List<ImageRecord>();
                if (_prewarmThread == null)
                {
                    _prewarmThread = new Thread(PrewarmLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "ThumbPrewarm" };
                    _prewarmThread.Start();
                }
            }
            _prewarmSignal.Set();
        }

        private static void PrewarmLoop()
        {
            while (_running)
            {
                _prewarmSignal.WaitOne();
                while (_running)
                {
                    ImageRecord rec = null;
                    lock (_prewarmLock)
                    {
                        if (_prewarmQueue.Count == 0) break;
                        rec = _prewarmQueue[0];
                        _prewarmQueue.RemoveAt(0);
                    }
                    try { if (rec != null && File.Exists(rec.path)) GetOrCreateThumb(rec, false); } catch { }
                }
            }
        }
    }
}
