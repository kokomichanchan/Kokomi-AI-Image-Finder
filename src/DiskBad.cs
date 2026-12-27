using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 在硬盘坏点上的图（2026-12-26）===
    // 硬盘上有一处坏了，那里的文件再读多少次也读不出来，每读一次系统日志还会多好几条「坏块」。以前后台把它当成「正被占用，等会儿再试」：
    // 一张坏掉的缩略图一周里被读了八千次，系统日志多了四万条。现在分开处理：
    // · 被占用、正在写入、没有权限、盘没接上：照旧，过后再试。
    // · 硬盘读错误（Windows 错误 23 / 27）：记进 image_unreadable.json，后台不再读它，重启、重新扫描也不读。
    // · 同一张图有别的副本时换那一份读（算指纹、比较相同的图），所以多数图照样能找相似图。
    // · 用户自己点开大图时照常去读：读出来了（修好了、换了硬盘）就从名单里去掉；文件换掉了（时间或大小变了）也自动去掉。整个名单可随时删，删了就都再试一次。
    // 以后新加「后台逐张读」的功能：读之前问 DiskBadSkip，读失败了告诉 NoteDiskBad（用 ReadAllBytesShared 读的它自己会记）。
    internal static partial class Program
    {
        private sealed class DiskBadFile
        {
            public string path = ""; public long mtime, size; public int err; public string at = "";
            public bool head;                                 // 开头（读参数、认动图要读的部分）就读不出来；false = 只知道整个读不完
            internal bool Soft;                               // 只在这次运行里有效，不写进文件
        }
        private sealed class DiskBadStore { public int version = 1; public List<DiskBadFile> files = new List<DiskBadFile>(); }

        private const int DiskBadMax = 5000;                  // 硬盘整个要坏了时别无限记下去
        private static string DiskBadPath { get { return Path.Combine(AppDir, "image_unreadable.json"); } }
        private static readonly object _diskBadLock = new object();   // 载入和写文件；里面不拿别的锁
        private static volatile ConcurrentDictionary<string, DiskBadFile> _diskBad;
        private static bool _diskBadReadOnly;                 // 名单在却读不了：这次运行不写它
        private static int _diskBadDirty, _diskBadLogged, _diskBadWriteFails;

        private static ConcurrentDictionary<string, DiskBadFile> DiskBadList()
        {
            var d = _diskBad;
            if (d != null) return d;
            lock (_diskBadLock)
            {
                if (_diskBad != null) return _diskBad;
                d = new ConcurrentDictionary<string, DiskBadFile>(StringComparer.OrdinalIgnoreCase);
                DiskBadStore st = null;
                int r = LoadDataFile(DiskBadPath, "读不出来的图的名单", t => { st = NewJson().Deserialize<DiskBadStore>(t); return st != null && st.files != null; });
                _diskBadReadOnly = r == LoadIoError;
                if (st != null && st.files != null) foreach (var f in st.files) if (f != null && !string.IsNullOrEmpty(f.path)) d[f.path] = f;
                _diskBad = d;
                return d;
            }
        }

        /// <summary>2 = 这一处硬盘坏了（再试也没用）；1 = 硬盘报错，但也可能是盘突然断开，这次运行里不再试；0 = 别的原因（被占用、没了……）。</summary>
        private static int DiskErrorLevel(Exception ex)
        {
            int code = DiskErrorCode(ex);
            return code == 23 || code == 27 ? 2 : code == 1117 || code == 483 ? 1 : 0; // 循环冗余检查 / 找不到扇区；I/O 设备错误 / 硬件出错
        }
        private static int DiskErrorCode(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException) if ((ex.HResult & 0xFFFF0000) == 0x80070000) return ex.HResult & 0xFFFF;
            return 0;
        }

        /// <summary>读图出错时调用：是硬盘读错误就记下来。head = 只读开头就出错了。</summary>
        private static void NoteDiskBad(string path, Exception ex, bool head)
        {
            int level = DiskErrorLevel(ex);
            if (level == 0) return;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return; // 盘断开了
                var d = DiskBadList(); DiskBadFile had;
                if (d.TryGetValue(path, out had) && (had.mtime != TicksOf(fi) || had.size != fi.Length)) had = null; // 记的是换掉以前的那个
                bool soft = level == 1 && (had == null || had.Soft);
                if (had != null && (had.head || !head) && had.Soft == soft) return; // 记过了
                if (had == null && d.Count >= DiskBadMax) return;
                d[path] = new DiskBadFile { path = path, mtime = TicksOf(fi), size = fi.Length, err = level == 1 && !soft ? had.err : DiskErrorCode(ex), head = head || had != null && had.head, at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Soft = soft };
                if (!soft) Interlocked.Exchange(ref _diskBadDirty, 1);
                if ((had == null || had.Soft != soft) && Interlocked.Increment(ref _diskBadLogged) <= 50) // 硬盘整个要坏了时别刷屏
                    LogWarn((soft ? "硬盘报错（Windows 错误 " : "硬盘读错误（Windows 错误 ") + DiskErrorCode(ex) + (soft ? "），这次运行里后台不再读这个文件：" : "），这个文件在硬盘的坏点上，以后后台不再读它：") + path);
            }
            catch (Exception e) { LogWarn("记下读不出来的图失败：" + e.Message); }
        }

        /// <summary>后台读图之前问：这个文件在坏点上，不要去读。headOnly = 只打算读开头（开头没坏的照读）。</summary>
        private static bool DiskBadSkip(string path, bool headOnly = false)
        {
            var d = DiskBadList(); DiskBadFile b;
            if (string.IsNullOrEmpty(path) || !d.TryGetValue(path, out b) || headOnly && !b.head) return false;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return false; // 没了 / 盘没接上：照平常的办法处理，名单先留着
                if (TicksOf(fi) == b.mtime && fi.Length == b.size) return true;
            }
            catch (Exception) { return true; }
            ForgetDiskBad(path); // 换成别的文件了
            return false;
        }

        /// <summary>整个文件读出来了，或者换掉了：从名单里去掉。</summary>
        private static void ForgetDiskBad(string path)
        {
            var d = _diskBad; DiskBadFile b; // 还没载入过 = 没有问过，不用为它载入
            if (d == null || !d.ContainsKey(path) || !d.TryRemove(path, out b)) return;
            if (!b.Soft) Interlocked.Exchange(ref _diskBadDirty, 1);
            LogInfo("以前读不出来的图现在能读了，或者换掉了：" + path);
        }

        /// <summary>扫描之前：只在这次运行里跳过的（可能是盘断开过）再试一次。</summary>
        private static void RetrySoftDiskBad()
        {
            var d = _diskBad; DiskBadFile b;
            if (d == null) return;
            foreach (var kv in d) if (kv.Value.Soft) d.TryRemove(kv.Key, out b);
        }

        /// <summary>有变化才写。每 4 秒的后台任务和退出时调用。</summary>
        private static void FlushDiskBad()
        {
            if (_diskBad == null || Interlocked.Exchange(ref _diskBadDirty, 0) == 0) return;
            lock (_diskBadLock)
            {
                if (_diskBadReadOnly) return;
                try { WriteTextAtomic(DiskBadPath, NewJson().Serialize(new DiskBadStore { files = _diskBad.Values.Where(f => !f.Soft).OrderBy(f => f.at).ToList() }), false); _diskBadWriteFails = 0; }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _diskBadDirty, 1); // 过几秒再写
                    if (++_diskBadWriteFails == 1) LogWarn("保存读不出来的图的名单失败：" + ex.Message);
                }
            }
        }

        /// <summary>
        /// 算指纹用：依次试同一张图的这几份（最小的在前）。碰到坏点才换下一份；第一份被占用、没了照旧抛出去，过后再试。
        /// 在坏点上、又没有别的副本可换时返回 null。太大的不读，返回空的（记成「算不出」，不反复试）。
        /// </summary>
        private static byte[] ReadFirstReadable(params string[] files)
        {
            bool bad = false;
            foreach (string f in files.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (bad && !File.Exists(f)) continue;
                if (DiskBadSkip(f)) { bad = true; continue; }
                try { return ReadAllBytesShared(f, MaxDecodeBytes) ?? new byte[0]; }
                catch (Exception ex) { if (DiskErrorLevel(ex) == 0) throw; bad = true; }
            }
            return null;
        }
    }
}
