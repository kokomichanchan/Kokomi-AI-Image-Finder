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
    // · 结果存在数据库的 sim 表（键 = m:MD5 或 p:小写路径|修改时间|大小；读不出来的也记着，不再反复试）。
    // · 搜索：对当前图库里已算好指纹的图逐个比汉明距离（33 万张几毫秒），还没算到的目标图当场算。
    internal static partial class Program
    {
        private static readonly object _simLock = new object();        // 指纹（待写入的 + 全部图库列表里的）
        private static readonly object _simRunLock = new object();     // 同一时间只跑一个索引任务
        private static int _simToken;
        private static volatile bool _simRunning;
        private static int _simTotal, _simDone;

        // ---------- 指纹 ----------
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
            finally { WpfDone(); }
        }

        /// <summary>先按原尺寸完整解码，再缩成 32×32（JPEG 用；别的格式本来就是这样，返回 null）。</summary>
        private static byte[] DecodeGray32Full(byte[] bytes)
        {
            if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8) return null;
            try
            {
                using (var ms = new MemoryStream(bytes, false)) using (var bmp = new MemoryStream())
                {
                    var f = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
                    if ((long)f.PixelWidth * f.PixelHeight > 60000000L) return null;
                    var enc = new BmpBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(f, PixelFormats.Bgr24, null, 0))); enc.Save(bmp);
                    return DecodeGray32(bmp.ToArray());
                }
            }
            catch (Exception) { return null; }
            finally { WpfDone(); }
        }

        private static bool ComputeSimHash(byte[] bytes, out ulong phash, out ulong dhash)
        {
            phash = dhash = 0;
            byte[] g = DecodeGray32(bytes);
            if (g == null) return false;
            HashFromGray(g, out phash, out dhash);
            return true;
        }

        /// <summary>
        /// 按百分比阈值（相似度 = (64 − pHash 距离) / 64）建查询；rot：也找转过 90° / 180° / 270° 的；flip：也找左右 / 上下翻转的。
        /// 目标图当场解码一次（约 10ms），图库里的图用已存的指纹。
        /// </summary>
        private static SimQuery BuildSimQuery(ImageRecord target, int thresholdPct, bool rot, bool flip)
        {
            if (target == null) return null;
            byte[] bytes;
            try { bytes = target.origin_tag == "drop" ? ReadAllBytesShared(target.path) : ReadFirstReadable(SimFilesOf(target, false)); } catch { return null; }
            if (bytes == null) return null; // 在硬盘坏点上，又没有别的副本
            byte[] g = DecodeGray32(bytes);
            if (g == null) return null;
            var q = BuildSimQueryFromGray(g, thresholdPct, rot, flip);
            if (target.origin_tag == "drop") // 拖进来的只有一张，多花点时间：小 JPEG 按目标尺寸直接解码会走样，完整解码再缩小也算一份，两份都拿去比
            {
                byte[] full = DecodeGray32Full(bytes);
                if (full != null) q.Variants.AddRange(BuildSimQueryFromGray(full, thresholdPct, rot, flip).Variants);
            }
            ulong p0 = q.Variants[0][0], d0 = q.Variants[0][1];
            if (!target.simHashed && target.origin_tag != "drop")
            {
                SimVal v;
                lock (_simLock) if (SimLookupLocked(SimK(target), out v) && v.Ok) { target.simP = v.P; target.simD = v.D; target.simHashed = true; }
            }
            if (!target.simHashed)
            {
                target.simP = p0; target.simD = d0; target.simHashed = true;
                if (target.origin_tag != "drop") SimRemember(SimKey(target), true, p0, d0);
            }
            // 存着的指纹是按最小的那份文件算的：长图、部分动图的 QQ 缩略图裁过，和原图差很多。别的副本存的也是裁过的，所以两种都拿去比
            else if (target.simP != p0 || target.simD != d0) q.Variants.Add(new[] { target.simP, target.simD });
            return q;
        }

        /// <summary>文件已经不在了的指纹：从库里去掉。条目本身留着（只是没有指纹）：文件回来后还会再算，星标、相同的图也跟着回来。</summary>
        private static void SimRemoveInvalid(string key)
        {
            lock (_simLock)
            {
                long k = SimKeyHash(key);
                _simPending[k] = new SimPending { Key = key, Remove = true };
                if (!_simUnread.ContainsKey(k)) _simUnread[k] = 0;
                SameViewChanged();
                var map = _simGlobalByKey; SimEntry e;
                if (map != null && map.TryGetValue(k, out e)) { if (e.Has || e.Failed) Interlocked.Decrement(ref _simAllDone); e.Has = false; e.Failed = false; }
            }
        }


        // ---------- 索引文件 ----------
        private static string SimKey(ImageRecord r)
        {
            string m = r.md5;
            if (string.IsNullOrEmpty(m)) m = ExtractNtqqMd5Key(r.path);
            return !string.IsNullOrEmpty(m) ? "m:" + m.ToLowerInvariant() : "p:" + (r.path ?? "").ToLowerInvariant() + "|" + r.mtime + "|" + r.size;
        }


        private static void SimRemember(string key, bool ok, ulong p, ulong d)
        {
            lock (_simLock)
            {
                long k = SimKeyHash(key); var v = new SimVal { P = p, D = d, Ok = ok };
                _simPending[k] = new SimPending { Key = key, Val = v };
                _simUnread.Remove(k);
                SimGlobalUpdateLocked(k, v);
                if (_simPending.Count >= 400) FlushSimPendingLocked();
            }
        }


        private static void FlushSimIndex() { lock (_simLock) { FlushSimPendingLocked(); } }

        // ---------- 读不了的图 ----------
        // 文件不在了、一直被占用的图：以前每收一张新图都把它们重排一遍、写两行日志，日志几乎全是这个。
        // 键 → 文件在、却读不了的次数（0 = 文件不在）；在 _simLock 里用，只记在内存，重启或重新扫描后再试
        private static readonly Dictionary<long, int> _simUnread = new Dictionary<long, int>();
        private static volatile bool _simRetryAll;
        private static void SimNoteUnread(long k, bool exists)
        {
            lock (_simLock) { int n; _simUnread.TryGetValue(k, out n); _simUnread[k] = exists ? n + 1 : n; }
        }

        /// <summary>这次先不排：文件不在的等它回来再算；在的（正在写入、被占用、没有权限）试过 3 次就等重启 / 下次扫描。</summary>
        private static bool SimSkipUnread(long k, ImageRecord r, SimEntry e, Dictionary<string, bool> asked)
        {
            int n;
            lock (_simLock) if (!_simUnread.TryGetValue(k, out n)) return false;
            if (n >= 3) return true;
            string path = r != null ? r.path : SimFileOf(e);
            return SimLibOffline(path, asked) || !File.Exists(path);
        }

        // ---------- 后台建索引 ----------
        private static void CancelSimIndex() { Interlocked.Increment(ref _simToken); _simRetryAll = true; }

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

        private static int _simNewWaiting; // 1 = 已经有一遍排着队
        /// <summary>收到新图：不打断正在算的那一遍（每隔几秒来一张时，一打断就永远算不完）；已经有一遍排着队就不用再排。</summary>
        private static void ScheduleSimIndexForNew(int delayMs)
        {
            _simGlobalDirty = true;
            if (_config != null && _config.sim_index == false) return;
            if (Interlocked.Exchange(ref _simNewWaiting, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(delayMs);
                    lock (_simRunLock) { Interlocked.Exchange(ref _simNewWaiting, 0); RunSimIndex(_simToken); } // 开始算之前就放开：这以后来的图再排下一遍，不会漏
                }
                catch (Exception ex) { LogError("相似图索引", ex); _simRunning = false; }
            });
        }

        private static void RunSimIndex(int my)
        {
            lock (_simRunLock)
            {
                if (my != _simToken || (_config != null && _config.sim_index == false)) return;
                List<ImageRecord> recs;
                lock (_stateLock)
                {
                    if (_scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    recs = new List<ImageRecord>(_records);
                }
                var sw = Stopwatch.StartNew();
                GetSimGlobal(true); // NTQQ：同一张图挑最小的那份文件算指纹（列表里记着是哪一份）
                List<ImageRecord> todo;
                lock (_simLock)
                {
                    if (_simRetryAll) { _simRetryAll = false; _simUnread.Clear(); }
                    todo = AttachSimLocked(recs);
                }
                _simTotal = recs.Count; _simDone = recs.Count - todo.Count;
                var asked = new Dictionary<string, bool>();
                todo.RemoveAll(r => SimSkipUnread(SimK(r), r, null, asked));
                _simRunning = true;
                try
                {
                    if (todo.Count > 0)
                    {
                        todo.Sort((a, b) => b.mtime.CompareTo(a.mtime)); // 最新的先算
                        if (todo.Count > 2) LogInfo("相似图索引：开始在后台给当前图库的 " + todo.Count + " 张图算指纹（已有 " + _simDone + " 张）");
                        int done = RunHashWorkers(my, todo.Count, i => SimFilesOf(todo[i], true), i => SimKey(todo[i]), (i, ok, ph, dh) =>
                        {
                            var r = todo[i];
                            if (ok) { r.simP = ph; r.simD = dh; r.simHashed = true; } else r.simFailed = true;
                            Interlocked.Increment(ref _simDone);
                        });
                        if (todo.Count > 2) LogInfo("相似图索引：当前图库这次算了 " + done + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (my != _simToken ? "（中途停下，之后接着算）" : ""));
                    }
                    // 第二段：其它图库（找相似图默认在全部图库里找）
                    if (my == _simToken && _running) RunSimIndexOtherLibraries(my);
                }
                finally { FlushSimIndex(); _simRunning = false; }
                // 第三段：指纹很近的图逐格比，找出内容相同的（SameImage.cs）
                if (my == _simToken && _running) RunSameIndex(my);
            }
        }

        /// <summary>
        /// 用 min(2, 核数/4) 个最低优先级线程按顺序算指纹；扫描开始或 token 变了就停。返回这次算了几张。
        /// filesOf：算哪个文件（后面的是同一张图的别的副本，前面的在硬盘坏点上时换着用）；keyOf：存进索引的键；onDone：算完回调（可为 null）。
        /// </summary>
        private static int RunHashWorkers(int my, int count, Func<int, string[]> filesOf, Func<int, string> keyOf, Action<int, bool, ulong, ulong> onDone)
        {
            int next = -1, done = 0, bad = 0;
            int nThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
            var threads = new List<Thread>();
            for (int t = 0; t < nThreads; t++)
            {
                var th = NewDecodeThread(delegate ()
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
                            byte[] bytes; string[] files = filesOf(i);
                            try { bytes = ReadFirstReadable(files); }
                            catch (Exception) { SimNoteUnread(SimKeyHash(keyOf(i)), File.Exists(files[0])); Interlocked.Increment(ref bad); continue; } // 被占用 / 没了：先跳过
                            if (bytes == null) { SimNoteUnread(SimKeyHash(keyOf(i)), true); Interlocked.Increment(ref bad); continue; } // 几份都在硬盘坏点上：没有真的去读
                            ulong p = 0, d = 0;
                            bool ok = bytes.Length > 0 && ComputeSimHash(bytes, out p, out d);
                            SimRemember(keyOf(i), ok, p, d);
                            if (onDone != null) onDone(i, ok, p, d);
                            Interlocked.Increment(ref done);
                        }
                        catch (Exception ex) { LogWarn("算相似图指纹失败：" + ex.Message); }
                        if ((i & 31) == 31) Thread.Sleep(2); // 给前台读图留点余地
                    }
                }, "SimIndex" + t);
                threads.Add(th);
                th.Start();
            }
            foreach (var th in threads) th.Join();
            FlushSimIndex();
            if (bad > 2) LogInfo("相似图索引：有 " + bad + " 张图读不了（文件不在了、正被占用，或者在硬盘坏点上），先跳过");
            return done;
        }

        /// <summary>当前图库的图算指纹读哪个文件：smallFirst = 先读最小的那份（QQ 的缩略图），否则先读它自己；后面跟着同一张图的别的副本。</summary>
        private static string[] SimFilesOf(ImageRecord r, bool smallFirst)
        {
            SimEntry e = null; var map = _simGlobalByKey;
            if (map != null) lock (_simLock) map.TryGetValue(SimK(r), out e);
            if (e == null || !e.IsMd5) return new[] { r.path };
            string hp = e.HashPath;
            return smallFirst && hp.Length > 0 && File.Exists(hp) ? new[] { hp, r.path, e.Path } : new[] { r.path, e.Path, hp };
        }

        /// <summary>目标图还没有指纹时当场算（拖入查看的图也走这里，拖入的图不写进索引文件）。</summary>
        private static bool EnsureSimHash(ImageRecord r)
        {
            if (r.simHashed) return true;
            if (r.origin_tag != "drop")
            {
                lock (_simLock)
                {
                    SimVal v;
                    if (SimLookupLocked(SimK(r), out v) && v.Ok) { r.simP = v.P; r.simD = v.D; r.simHashed = true; return true; }
                }
            }
            byte[] bytes;
            if (TooBigToDecode(r.path)) return false;
            try { bytes = r.origin_tag == "drop" ? ReadAllBytesShared(r.path) : ReadFirstReadable(SimFilesOf(r, false)); } catch { return false; }
            if (bytes == null) return false;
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
            lock (_simLock) AttachSimLocked(recs);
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
                return c != 0 ? c : b.Key.mtime.CompareTo(a.Key.mtime);
            });
            return res;
        }
    }
}
