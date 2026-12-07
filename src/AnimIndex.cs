using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 动图识别：来源下拉里的「动图（GIF / WebP）」===
    // · 只按文件内容判断，不看扩展名（QQ 会把动图改成 .jpg）：GIF（GIF87a / GIF89a）至少 2 帧才算动图；
    //   WebP（RIFF….WEBP + VP8X）带「动画」标记才算动图。静态 GIF / 静态 WebP 不算。
    // · 33 万张要逐个打开文件头看，所以和相似图一样在后台慢慢识别（最低优先级、一个线程、扫描时停下），
    //   结果存在 image_anim.tsv（「小写路径|修改时间|大小 \t g / w / -」，后写的行为准，可随时删，删了重新识别）。
    internal static partial class Program
    {
        private static string AnimIndexPath { get { return Path.Combine(AppDir, "image_anim.tsv"); } }
        private static readonly object _animLock = new object();     // 索引字典 + 待写入的行
        private static readonly object _animRunLock = new object();  // 同一时间只跑一轮
        private static Dictionary<string, char> _animIndex;
        private static readonly List<string> _animPendingLines = new List<string>();
        private static int _animToken;
        private static volatile bool _animRunning;
        private static int _animDone, _animTotal, _animCount, _animVersion;

        private static string AnimKey(ImageRecord r) { return r.path.ToLowerInvariant() + "|" + r.mtime + "|" + r.size; }
        private static bool IsAnimRecord(ImageRecord r) { return r.anim == 'g' || r.anim == 'w'; }

        private static void EnsureAnimIndexLoadedLocked()
        {
            if (_animIndex != null) return;
            var d = new Dictionary<string, char>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(AnimIndexPath))
                    foreach (string line in File.ReadLines(AnimIndexPath, Encoding.UTF8))
                    {
                        int t = line.LastIndexOf('\t');
                        if (t <= 0 || t != line.Length - 2) continue;
                        char c = line[t + 1];
                        if (c == 'g' || c == 'w' || c == '-') d[line.Substring(0, t)] = c;
                    }
            }
            catch (Exception ex) { LogWarn("读取动图索引失败（会重新识别）：" + ex.Message); }
            _animIndex = d;
        }

        private static void AnimRemember(string key, char v)
        {
            lock (_animLock)
            {
                EnsureAnimIndexLoadedLocked();
                _animIndex[key] = v;
                _animPendingLines.Add(key + "\t" + v);
                if (_animPendingLines.Count >= 500) FlushAnimLinesLocked();
            }
        }

        private static void FlushAnimLinesLocked()
        {
            if (_animPendingLines.Count == 0) return;
            try { File.AppendAllText(AnimIndexPath, string.Join("\r\n", _animPendingLines) + "\r\n", new UTF8Encoding(false)); _animPendingLines.Clear(); }
            catch (Exception ex) { LogWarn("写入动图索引失败：" + ex.Message); if (_animPendingLines.Count > 20000) _animPendingLines.Clear(); }
        }

        private static void FlushAnimIndex() { lock (_animLock) { FlushAnimLinesLocked(); } }

        private static void CancelAnimIndex() { Interlocked.Increment(ref _animToken); }

        /// <summary>扫描完 / 切回图库 / 收录新图后调用：等 delayMs 再在后台识别还没看过的图。</summary>
        private static void ScheduleAnimIndex(int delayMs)
        {
            int my = Interlocked.Increment(ref _animToken);
            var th = new Thread(delegate ()
            {
                try { Thread.Sleep(delayMs); RunAnimIndex(my); }
                catch (Exception ex) { LogError("动图识别", ex); _animRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "AnimIndex" };
            th.Start();
        }

        private static void RunAnimIndex(int my)
        {
            lock (_animRunLock)
            {
                if (my != _animToken) return;
                List<ImageRecord> recs;
                lock (_stateLock)
                {
                    if (_scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    recs = new List<ImageRecord>(_records);
                }
                var todo = new List<ImageRecord>();
                int count = 0;
                lock (_animLock)
                {
                    EnsureAnimIndexLoadedLocked();
                    foreach (var r in recs)
                    {
                        char v;
                        if (_animIndex.TryGetValue(AnimKey(r), out v)) { r.anim = v; if (v != '-') count++; }
                        else { r.anim = '\0'; todo.Add(r); }
                    }
                }
                _animTotal = recs.Count; _animDone = recs.Count - todo.Count; _animCount = count;
                Interlocked.Increment(ref _animVersion);
                if (todo.Count == 0) return;
                _animRunning = true;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int found = 0, checkedNow = 0;
                long lastBump = 0;
                try
                {
                    todo.Sort((a, b) => DisplayTimeOf(b).CompareTo(DisplayTimeOf(a))); // 最新的先识别
                    bool logIt = todo.Count >= 20; // 新图监控每收一两张就会跑一次：少量的不写日志，免得刷屏
                    if (logIt) LogInfo("动图识别：开始在后台检查 " + todo.Count + " 张图（已识别 " + _animDone + " 张）");
                    for (int i = 0; i < todo.Count; i++)
                    {
                        if (my != _animToken || !_running) break;
                        bool scanning; lock (_stateLock) { scanning = _scanning; }
                        if (scanning) break; // 扫描开始了：先停，扫完会重新安排
                        var r = todo[i];
                        char v;
                        try { v = DetectAnimatedFile(r.path); }
                        catch (Exception) { continue; } // 被占用 / 没了：这次跳过，下次再看
                        r.anim = v;
                        AnimRemember(AnimKey(r), v);
                        Interlocked.Increment(ref _animDone);
                        checkedNow++;
                        if (v != '-')
                        {
                            found++;
                            Interlocked.Increment(ref _animCount);
                            // 正在看「动图」的网页据此刷新；新动图接连出现时最多 2 秒通知一次
                            if (sw.ElapsedMilliseconds - lastBump > 2000) { lastBump = sw.ElapsedMilliseconds; Interlocked.Increment(ref _animVersion); }
                        }
                        if ((i & 63) == 63) Thread.Sleep(1); // 给前台读图留点余地
                    }
                    if (logIt) LogInfo("动图识别：这次检查了 " + checkedNow + " 张，找到 " + found + " 张动图，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (checkedNow < todo.Count ? "（中途停下，之后接着识别）" : ""));
                }
                finally
                {
                    FlushAnimIndex();
                    _animRunning = false;
                    Interlocked.Increment(ref _animVersion);
                }
            }
        }

        /// <summary>按文件内容判断是不是动图：'g' = GIF 动图（至少 2 帧），'w' = WebP 动图，'-' = 不是（静态图 / 其它格式）。</summary>
        private static char DetectAnimatedFile(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
            {
                var h = new byte[32];
                int n = ReadUpTo(fs, h, 32);
                if (n >= 13 && h[0] == 'G' && h[1] == 'I' && h[2] == 'F' && h[3] == '8' && (h[4] == '7' || h[4] == '9') && h[5] == 'a')
                    return GifHasTwoFrames(fs, h) ? 'g' : '-';
                if (n >= 21 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' && h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P'
                    && h[12] == 'V' && h[13] == 'P' && h[14] == '8' && h[15] == 'X')
                    return (h[20] & 0x02) != 0 ? 'w' : '-'; // VP8X 标志位：0x02 = 动画
                return '-';
            }
        }

        private static int ReadUpTo(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count) { int k = s.Read(buf, got, count - got); if (k <= 0) break; got += k; }
            return got;
        }

        // GIF：文件头 6 字节 + 逻辑屏幕描述 7 字节（+ 全局调色板），之后是一串块：0x21 扩展、0x2C 图像（一帧）、0x3B 结束。
        // 数到第二帧就返回，不读完整个文件。
        private static bool GifHasTwoFrames(FileStream fs, byte[] h)
        {
            long len = fs.Length;
            int packed = h[10];
            long pos = 13 + ((packed & 0x80) != 0 ? 3L * (1 << ((packed & 7) + 1)) : 0);
            if (pos >= len) return false;
            fs.Position = pos;
            int frames = 0;
            var desc = new byte[9];
            while (fs.Position < len)
            {
                int b = fs.ReadByte();
                if (b < 0 || b == 0x3B) break;
                if (b == 0x21) { if (fs.ReadByte() < 0) break; if (!SkipGifSubBlocks(fs, len)) break; continue; }
                if (b == 0x2C)
                {
                    if (++frames >= 2) return true;
                    if (ReadUpTo(fs, desc, 9) < 9) break;
                    int p = desc[8];
                    if ((p & 0x80) != 0) fs.Seek(3L * (1 << ((p & 7) + 1)), SeekOrigin.Current); // 局部调色板
                    if (fs.ReadByte() < 0) break; // LZW 最小码长
                    if (!SkipGifSubBlocks(fs, len)) break;
                    continue;
                }
                break; // 不认识的块：文件坏了
            }
            return false;
        }

        private static bool SkipGifSubBlocks(FileStream fs, long len)
        {
            while (true)
            {
                int sz = fs.ReadByte();
                if (sz < 0) return false;
                if (sz == 0) return true;
                if (fs.Position + sz > len) return false;
                fs.Seek(sz, SeekOrigin.Current);
            }
        }
    }
}
