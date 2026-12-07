using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiefseeFilterApp
{
    // === 相似图索引与搜索（公开 v1.0 之后，2026-12-03）===
    // · 指纹：图缩成 32×32 灰度后算两种 64 位感知哈希——pHash（DCT 低频 8×8 与中位数比较）和 dHash（9×8 相邻像素比较）。
    //   缩放、重新压缩、轻微裁边 / 加水印后的同一张图指纹几乎不变；比较时数不同的位数（汉明距离）。
    // · 不让用户等：导入 / 切换图库时照常先建好普通索引；扫描结束 15 秒后才在后台低优先级线程里给还没算过的图算指纹，
    //   最新的先算；扫描一开始就停下，扫完再接着来。可以在「选项」里关掉（配置 sim_index）。
    // · NTQQ 同一张图有 Ori / Thumb / _720 多份：指纹一样，挑文件最小的那份算（通常是 _720 缩略图），省很多时间。
    // · 结果追加到 image_hashes.tsv（键\tpHash\tdHash，键 = m:MD5 或 p:小写路径|修改时间|大小；读不出来的记 x，不再反复试），
    //   可随时删除，删了就重新算。不改动缓存等任何已有数据文件。
    // · 搜索：对当前图库里已算好指纹的图逐个比汉明距离（33 万张几毫秒），还没算到的目标图当场算。
    internal static partial class Program
    {
        private static string SimIndexPath { get { return Path.Combine(AppDir, "image_hashes.tsv"); } }
        private static readonly object _simLock = new object();        // _simIndex / 写文件
        private static readonly object _simRunLock = new object();     // 同一时间只跑一个索引任务
        private static Dictionary<string, ulong[]> _simIndex;          // 键 → {pHash, dHash}；null 值 = 读不出来
        private static readonly List<string> _simPendingLines = new List<string>();
        private static int _simToken;
        private static volatile bool _simRunning;
        private static int _simTotal, _simDone;

        private const int SimHashSide = 32;

        // ---------- 指纹 ----------
        private static readonly double[,] _dctCos = BuildDctTable();
        private static double[,] BuildDctTable()
        {
            var t = new double[8, SimHashSide];
            for (int u = 0; u < 8; u++)
                for (int x = 0; x < SimHashSide; x++)
                    t[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2.0 * SimHashSide));
            return t;
        }

        /// <summary>解码成 32×32 灰度（WIC 直接按目标尺寸解码，JPEG 走 DCT 缩放很快；WIC 读不了时退回 GDI+）。</summary>
        private static byte[] DecodeGray32(byte[] bytes)
        {
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bi.StreamSource = ms;
                    bi.DecodePixelWidth = SimHashSide; bi.DecodePixelHeight = SimHashSide; // 不保持比例：指纹本来就按 32×32 算
                    bi.EndInit();
                    bi.Freeze();
                    BitmapSource src = bi;
                    if (src.PixelWidth != SimHashSide || src.PixelHeight != SimHashSide) throw new InvalidDataException("尺寸不对");
                    var gray = new FormatConvertedBitmap(src, PixelFormats.Gray8, null, 0);
                    var px = new byte[SimHashSide * SimHashSide];
                    gray.CopyPixels(px, SimHashSide, 0);
                    return px;
                }
            }
            catch
            {
                try
                {
                    using (var ms = new MemoryStream(bytes, false))
                    using (var img = Image.FromStream(ms))
                    using (var bmp = new Bitmap(SimHashSide, SimHashSide, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                            g.DrawImage(img, 0, 0, SimHashSide, SimHashSide);
                        }
                        var px = new byte[SimHashSide * SimHashSide];
                        for (int y = 0; y < SimHashSide; y++)
                            for (int x = 0; x < SimHashSide; x++)
                            {
                                var c = bmp.GetPixel(x, y);
                                px[y * SimHashSide + x] = (byte)((c.R * 299 + c.G * 587 + c.B * 114) / 1000);
                            }
                        return px;
                    }
                }
                catch { return null; }
            }
        }

        private static bool ComputeSimHash(byte[] bytes, out ulong phash, out ulong dhash)
        {
            phash = dhash = 0;
            byte[] g = DecodeGray32(bytes);
            if (g == null) return false;
            HashFromGray(g, out phash, out dhash);
            return true;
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

        /// <summary>
        /// 按百分比阈值（相似度 = (64 − pHash 距离) / 64）建查询；rot：也找转过 90° / 180° / 270° 的；flip：也找左右 / 上下翻转的。
        /// 目标图当场解码一次（约 10ms），图库里的图用已存的指纹。
        /// </summary>
        private static SimQuery BuildSimQuery(ImageRecord target, int thresholdPct, bool rot, bool flip)
        {
            if (target == null) return null;
            byte[] bytes;
            try { bytes = ReadAllBytesShared(target.path); } catch { return null; }
            byte[] g = DecodeGray32(bytes);
            if (g == null) return null;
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
            if (!target.simHashed)
            {
                target.simP = q.Variants[0][0]; target.simD = q.Variants[0][1]; target.simHashed = true;
                if (target.origin_tag != "drop") SimRemember(SimKey(target), true, target.simP, target.simD);
            }
            return q;
        }

        /// <summary>文件已经不在了的索引：从内存和索引文件里去掉（追加一行「键\t-」，载入时以最后一行为准），稍后整理文件。</summary>
        private static void SimRemoveInvalid(string key)
        {
            lock (_simLock)
            {
                EnsureSimIndexLoadedLocked();
                bool had = _simIndex.Remove(key);
                if (had) _simPendingLines.Add(key + "\t-");
                var map = _simGlobalByKey; SimEntry e;
                if (map != null && map.TryGetValue(key, out e)) { if (e.Has || e.Failed) Interlocked.Decrement(ref _simAllDone); e.Has = false; e.Failed = false; e.Removed = true; }
            }
            ScheduleSimCompact();
        }

        private static int _simCompactQueued;
        /// <summary>移除过无效索引后，过一分钟把索引文件重写一遍（去掉被覆盖 / 删除的行）。</summary>
        private static void ScheduleSimCompact()
        {
            if (Interlocked.Exchange(ref _simCompactQueued, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(60000);
                    Interlocked.Exchange(ref _simCompactQueued, 0);
                    var sb = new StringBuilder(1 << 20);
                    int n = 0;
                    lock (_simLock)
                    {
                        EnsureSimIndexLoadedLocked();
                        foreach (var kv in _simIndex) { sb.Append(kv.Key).Append('\t'); if (kv.Value == null) sb.Append('x'); else sb.Append(kv.Value[0].ToString("x16")).Append('\t').Append(kv.Value[1].ToString("x16")); sb.Append("\r\n"); n++; }
                        _simPendingLines.Clear();
                        WriteTextAtomic(SimIndexPath, sb.ToString(), false);
                    }
                    LogInfo("相似图索引文件已整理：" + n + " 条");
                }
                catch (Exception ex) { LogWarn("整理相似图索引文件失败：" + ex.Message); }
            });
        }

        private static int PopCount64(ulong x)
        {
            x = x - ((x >> 1) & 0x5555555555555555UL);
            x = (x & 0x3333333333333333UL) + ((x >> 2) & 0x3333333333333333UL);
            x = (x + (x >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
            return (int)((x * 0x0101010101010101UL) >> 56);
        }

        // ---------- 索引文件 ----------
        private static string SimKey(ImageRecord r)
        {
            string m = r.md5;
            if (string.IsNullOrEmpty(m)) m = ExtractNtqqMd5Key(r.path);
            return !string.IsNullOrEmpty(m) ? "m:" + m.ToLowerInvariant() : "p:" + (r.path ?? "").ToLowerInvariant() + "|" + r.mtime + "|" + r.size;
        }

        private static void EnsureSimIndexLoadedLocked()
        {
            if (_simIndex != null) return;
            var d = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(SimIndexPath))
                    foreach (string line in File.ReadLines(SimIndexPath, Encoding.UTF8))
                    {
                        string[] parts = line.Split('\t');
                        if (parts.Length < 2 || parts[0].Length < 3) continue;
                        if (parts[1] == "x") { d[parts[0]] = null; continue; }
                        if (parts[1] == "-") { d.Remove(parts[0]); continue; } // 文件已删除的索引
                        ulong p, dh;
                        if (parts.Length < 3 || !ulong.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out p) || !ulong.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out dh)) continue;
                        d[parts[0]] = new[] { p, dh };
                    }
            }
            catch (Exception ex) { LogWarn("读取相似图索引失败（会重新计算）：" + ex.Message); }
            _simIndex = d;
        }

        private static void SimRemember(string key, bool ok, ulong p, ulong d)
        {
            lock (_simLock)
            {
                EnsureSimIndexLoadedLocked();
                _simIndex[key] = ok ? new[] { p, d } : null;
                _simPendingLines.Add(key + "\t" + (ok ? p.ToString("x16") + "\t" + d.ToString("x16") : "x"));
                SimGlobalUpdateLocked(key, ok, p, d);
                if (_simPendingLines.Count >= 400) FlushSimLinesLocked();
            }
        }

        private static void FlushSimLinesLocked()
        {
            if (_simPendingLines.Count == 0) return;
            try { File.AppendAllText(SimIndexPath, string.Join("\r\n", _simPendingLines) + "\r\n", new UTF8Encoding(false)); _simPendingLines.Clear(); }
            catch (Exception ex) { LogWarn("写入相似图索引失败：" + ex.Message); if (_simPendingLines.Count > 20000) _simPendingLines.Clear(); }
        }

        private static void FlushSimIndex() { lock (_simLock) { FlushSimLinesLocked(); } }

        // ---------- 后台建索引 ----------
        private static void CancelSimIndex() { Interlocked.Increment(ref _simToken); }

        /// <summary>扫描 / 切回图库 / 收录新图之后调用：等 delayMs 再在后台给还没算过的图算指纹（不影响正在用的功能）。</summary>
        private static void ScheduleSimIndex(int delayMs)
        {
            _simGlobalDirty = true; // 图库内容可能变了：全部图库的候选列表下次用时重建
            if (_config != null && _config.sim_index == false) return;
            int my = Interlocked.Increment(ref _simToken);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Thread.Sleep(delayMs); RunSimIndex(my); }
                catch (Exception ex) { LogError("相似图索引", ex); _simRunning = false; }
            });
        }

        private static void RunSimIndex(int my)
        {
            lock (_simRunLock)
            {
                if (my != _simToken || (_config != null && _config.sim_index == false)) return;
                List<ImageRecord> recs; List<string> known;
                lock (_stateLock)
                {
                    if (_scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    recs = new List<ImageRecord>(_records);
                    known = new List<string>(_knownPaths);
                }
                var sw = Stopwatch.StartNew();
                // NTQQ：同一张图挑最小的那份文件算指纹
                var smallest = new Dictionary<string, KeyValuePair<string, long>>(StringComparer.Ordinal);
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (string p in known)
                    {
                        string m = ExtractNtqqMd5Key(p);
                        if (string.IsNullOrEmpty(m)) continue;
                        m = m.ToLowerInvariant();
                        CacheEntry ce; long sz = mem.TryGetValue(p, out ce) ? ce.s : long.MaxValue;
                        KeyValuePair<string, long> cur;
                        if (!smallest.TryGetValue(m, out cur) || sz < cur.Value) smallest[m] = new KeyValuePair<string, long>(p, sz);
                    }
                }
                var todo = new List<ImageRecord>();
                lock (_simLock)
                {
                    EnsureSimIndexLoadedLocked();
                    foreach (var r in recs)
                    {
                        ulong[] h;
                        if (_simIndex.TryGetValue(SimKey(r), out h)) { if (h != null) { r.simP = h[0]; r.simD = h[1]; r.simHashed = true; } else r.simFailed = true; }
                        else todo.Add(r);
                    }
                }
                _simTotal = recs.Count; _simDone = recs.Count - todo.Count;
                _simRunning = true;
                try
                {
                    if (todo.Count > 0)
                    {
                        todo.Sort((a, b) => DisplayTimeOf(b).CompareTo(DisplayTimeOf(a))); // 最新的先算
                        LogInfo("相似图索引：开始在后台给当前图库的 " + todo.Count + " 张图算指纹（已有 " + _simDone + " 张）");
                        int done = RunHashWorkers(my, todo.Count, i =>
                        {
                            var r = todo[i];
                            string m = r.md5; if (string.IsNullOrEmpty(m)) m = ExtractNtqqMd5Key(r.path);
                            KeyValuePair<string, long> sm;
                            return (!string.IsNullOrEmpty(m) && smallest.TryGetValue(m.ToLowerInvariant(), out sm) && File.Exists(sm.Key)) ? sm.Key : r.path;
                        }, i => SimKey(todo[i]), (i, ok, ph, dh) =>
                        {
                            var r = todo[i];
                            if (ok) { r.simP = ph; r.simD = dh; r.simHashed = true; } else r.simFailed = true;
                            Interlocked.Increment(ref _simDone);
                        });
                        LogInfo("相似图索引：当前图库这次算了 " + done + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (my != _simToken ? "（中途停下，之后接着算）" : ""));
                    }
                    // 第二段：其它图库（找相似图默认在全部图库里找）
                    if (my == _simToken && _running) RunSimIndexOtherLibraries(my);
                }
                finally { FlushSimIndex(); _simRunning = false; }
            }
        }

        /// <summary>
        /// 用 min(2, 核数/4) 个最低优先级线程按顺序算指纹；扫描开始或 token 变了就停。返回这次算了几张。
        /// fileOf：算哪个文件；keyOf：存进索引的键；onDone：算完回调（可为 null）。
        /// </summary>
        private static int RunHashWorkers(int my, int count, Func<int, string> fileOf, Func<int, string> keyOf, Action<int, bool, ulong, ulong> onDone)
        {
            int next = -1, done = 0;
            int nThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
            var threads = new List<Thread>();
            for (int t = 0; t < nThreads; t++)
            {
                var th = new Thread(delegate ()
                {
                    while (true)
                    {
                        if (my != _simToken || !_running) return;
                        bool scanning; lock (_stateLock) { scanning = _scanning; }
                        if (scanning) return; // 扫描开始了：先停，扫完会重新安排
                        int i = Interlocked.Increment(ref next);
                        if (i >= count) return;
                        try
                        {
                            byte[] bytes;
                            try { bytes = ReadAllBytesShared(fileOf(i)); }
                            catch (Exception) { continue; } // 被占用 / 没了：这次跳过，下次再算
                            ulong p = 0, d = 0;
                            bool ok = bytes.Length > 0 && ComputeSimHash(bytes, out p, out d);
                            SimRemember(keyOf(i), ok, p, d);
                            if (onDone != null) onDone(i, ok, p, d);
                            Interlocked.Increment(ref done);
                        }
                        catch (Exception ex) { LogWarn("算相似图指纹失败：" + ex.Message); }
                        if ((i & 31) == 31) Thread.Sleep(2); // 给前台读图留点余地
                    }
                }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "SimIndex" + t };
                threads.Add(th);
                th.Start();
            }
            foreach (var th in threads) th.Join();
            FlushSimIndex();
            return done;
        }

        /// <summary>目标图还没有指纹时当场算（拖入查看的图也走这里，拖入的图不写进索引文件）。</summary>
        private static bool EnsureSimHash(ImageRecord r)
        {
            if (r.simHashed) return true;
            if (r.origin_tag != "drop")
            {
                lock (_simLock)
                {
                    EnsureSimIndexLoadedLocked();
                    ulong[] h;
                    if (_simIndex.TryGetValue(SimKey(r), out h) && h != null) { r.simP = h[0]; r.simD = h[1]; r.simHashed = true; return true; }
                }
            }
            byte[] bytes;
            try { bytes = ReadAllBytesShared(r.path); } catch { return false; }
            ulong p, d;
            if (!ComputeSimHash(bytes, out p, out d)) return false;
            r.simP = p; r.simD = d; r.simHashed = true;
            if (r.origin_tag != "drop") SimRemember(SimKey(r), true, p, d);
            return true;
        }

        /// <summary>在当前图库里找和目标相似的图：按 pHash 距离、再按 dHash 距离排序。返回 (记录, pHash 距离)；文件已经不在的跳过。</summary>
        private static List<KeyValuePair<ImageRecord, int>> FindSimilarRecords(ImageRecord target, SimQuery q, out int hashedCount, out int totalCount)
        {
            var res = new List<KeyValuePair<ImageRecord, int>>();
            hashedCount = 0; totalCount = 0;
            if (target == null || q == null) return res;
            List<ImageRecord> recs;
            lock (_stateLock) { recs = new List<ImageRecord>(_records); }
            var dd = new Dictionary<ImageRecord, int>();
            totalCount = recs.Count;
            // 刚启动 / 刚扫完时后台还没把文件里存的指纹挂到记录上：这里先挂一遍（只查还没有的，越往后越少）
            lock (_simLock)
            {
                EnsureSimIndexLoadedLocked();
                foreach (var r in recs)
                {
                    if (r.simHashed || r.simFailed) continue;
                    ulong[] h;
                    if (_simIndex.TryGetValue(SimKey(r), out h)) { if (h != null) { r.simP = h[0]; r.simD = h[1]; r.simHashed = true; } else r.simFailed = true; }
                }
            }
            foreach (var r in recs)
            {
                if (!r.simHashed) { if (r.simFailed) hashedCount++; continue; } // 读不出来的图也算「已检查」
                hashedCount++;
                int dh = 0;
                int dp = ReferenceEquals(r, target) ? 0 : q.Distance(r.simP, r.simD, out dh);
                if (dp < 0) continue;
                if (!ReferenceEquals(r, target) && !File.Exists(r.path)) continue; // 文件已经不在了（下次扫描 / 新图监控会同步）
                res.Add(new KeyValuePair<ImageRecord, int>(r, dp)); dd[r] = dh;
            }
            res.Sort((a, b) =>
            {
                if (ReferenceEquals(a.Key, target)) return -1;
                if (ReferenceEquals(b.Key, target)) return 1;
                int c = a.Value.CompareTo(b.Value);
                if (c != 0) return c;
                c = dd[a.Key].CompareTo(dd[b.Key]);
                return c != 0 ? c : DisplayTimeOf(b.Key).CompareTo(DisplayTimeOf(a.Key));
            });
            return res;
        }
    }
}
