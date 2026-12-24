using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TiefseeFilterApp
{
    // === 用新的识别方法在后台重查「无数据」的图（v1.47）===
    // 识别方法改进以后，以前判成「无数据」的图有的其实读得出来；但这种图动辄几十万张，放进扫描里重读要等好几分钟。
    // 所以扫描照旧直接用缓存，图库能用了以后再在后台从新到旧慢慢重查，认出来的交给新图收录流程换上（图片编号不变）。
    // · 缓存条目的 v：10 / 11 / 12 = 旧方法（不查 / 只查透明通道 / 全查像素隐写），20 / 21 / 22 = 新方法查过的；没认出来的不改写缓存（几十万行），
    //   进度记在 meta_recheck.json（每个图库查到哪个时间点，可随时删，删了重新查）。
    // · 以后识别方法再改：MetaAlgoStep 再加 10、MetaRecheckVer 加 1。
    internal static partial class Program
    {
        private const int MetaAlgoStep = 10;
        private const int MetaRecheckVer = 1;

        private sealed class RecheckLib { public string folder = ""; public bool recursive = true; public long upto; public bool done; } // upto：修改时间不早于它的都查过了（ticks）
        private sealed class RecheckState { public int version; public List<RecheckLib> libs = new List<RecheckLib>(); }

        private static string MetaRecheckPath { get { return Path.Combine(AppDir, "meta_recheck.json"); } }
        private static readonly object _rcRunLock = new object();
        private static int _rcToken, _rcDone, _rcTotal, _rcFound;
        private static volatile bool _rcRunning;

        /// <summary>「无数据」条目是用哪种方式查的（去掉新旧方法的标记）：10 / 11 / 12。</summary>
        private static int NoneMode(int v) { return v >= CacheVerNoStealth + MetaAlgoStep ? v - MetaAlgoStep : v; }

        private static void CancelMetaRecheck() { Interlocked.Increment(ref _rcToken); }

        /// <summary>扫描完 / 切回图库后调用：等 delayMs 再开始（排在相似图索引等前面，认出来的图才能赶上后面那些索引）。</summary>
        private static void ScheduleMetaRecheck(int delayMs)
        {
            int my = Interlocked.Increment(ref _rcToken);
            var th = new Thread(delegate ()
            {
                try { Thread.Sleep(delayMs); RunMetaRecheck(my); }
                catch (Exception ex) { LogError("重查无数据的图", ex); _rcRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "MetaRecheck" };
            th.Start();
        }

        private static RecheckState LoadRecheckState()
        {
            RecheckState st = null;
            try { if (File.Exists(MetaRecheckPath)) st = NewJson().Deserialize<RecheckState>(File.ReadAllText(MetaRecheckPath, Encoding.UTF8)); } catch { }
            return st != null && st.version == MetaRecheckVer && st.libs != null ? st : new RecheckState { version = MetaRecheckVer };
        }

        private static void RunMetaRecheck(int my)
        {
            lock (_rcRunLock)
            {
                string folder; bool recursive, stealth, fast; PathSet paths;
                lock (_stateLock)
                {
                    if (my != _rcToken || _scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    folder = _currentFolder.TrimEnd('\\'); recursive = _currentRecursive; stealth = _currentStealth; fast = _currentFastAlpha;
                    paths = new PathSet(_knownPaths);
                }
                if (!stealth) return; // 关掉了隐写识别：等打开后再说
                var st = LoadRecheckState();
                // 上级图库（例如「全部月份」）查完了，里面的某个月就不用再查
                if (st.libs.Any(l => l.done && (string.Equals(l.folder, folder, StringComparison.OrdinalIgnoreCase) && (l.recursive || !recursive) || l.recursive && (folder + "\\").StartsWith(l.folder + "\\", StringComparison.OrdinalIgnoreCase)))) return;
                var lib = st.libs.FirstOrDefault(l => string.Equals(l.folder, folder, StringComparison.OrdinalIgnoreCase) && l.recursive == recursive);
                if (lib == null) { lib = new RecheckLib { folder = folder, recursive = recursive, upto = long.MaxValue }; st.libs.Add(lib); }

                int ver = GetTargetCacheVer(stealth, fast) + MetaAlgoStep;
                var todo = new List<CacheEntry>();
                bool read = IxReadParallel("找要重查的图", 8, (db, lo, hi, i) =>
                {
                    var mine = new List<CacheEntry>();
                    var q = db.Cached("SELECT " + FileCols + ",f FROM files WHERE k BETWEEN ? AND ? AND t<? AND (src=0 AND v<? OR src<>0 AND mv<?)");
                    q.Bind(1, lo).Bind(2, hi).Bind(3, lib.upto).Bind(4, CacheVerNoStealth + MetaAlgoStep).Bind(5, CurrentModelVer);
                    while (q.Step())
                    {
                        var r = ReadFileRow(q); string f = q.Text(11);
                        if (!paths.Contains(r.K) || f.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) continue;
                        if (r.Src != 0 && (PromptOf(db, r.K) ?? "").IndexOf("\\u", StringComparison.Ordinal) < 0) continue; // 中文写成 最 这种的也重读
                        mine.Add(new CacheEntry { p = JoinDir(DirOf(r.D), f), t = r.T, s = r.S, v = r.V, mv = r.Mv, src = SrcOf(r.Src), mdl = StrOf(r.Mdl), qq = StrOf(r.Qq) });
                    }
                    lock (todo) todo.AddRange(mine);
                });
                if (!read) return; // 没读全：下次再查，不能记成「都查过了」
                if (todo.Count == 0) { lib.done = true; SaveRecheckState(st); return; }
                todo.Sort((a, b) => b.t.CompareTo(a.t));
                _rcTotal = todo.Count; _rcDone = 0; _rcFound = 0; _rcRunning = true;
                var sw = Stopwatch.StartNew(); long lastSave = 0;
                LogInfo("重查「无数据」的图：共 " + todo.Count + " 个文件，在后台慢慢查");
                try
                {
                    const int Batch = 600; bool stopped = false;
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 4)) };
                    for (int i = 0; i < todo.Count; i += Batch)
                    {
                        bool scanning; lock (_stateLock) { scanning = _scanning; }
                        if (my != _rcToken || !_running || scanning) { stopped = true; break; }
                        int end = Math.Min(todo.Count, i + Batch);
                        var found = new List<CacheEntry>();
                        Parallel.For(i, end, po, delegate(int k)
                        {
                            var ce = todo[k];
                            try
                            {
                                var fi = new FileInfo(ce.p);
                                if (!fi.Exists || TicksOf(fi) != ce.t || fi.Length != ce.s) return; // 变了 / 没了：扫描和新图监控会处理
                                var meta = ClassifyMetadata(ce.p, true, fast);
                                if (meta.ReadFailed || meta.Source == "none") return;
                                if (meta.Source == ce.src && meta.Model == (ce.mdl ?? "")) { var old = CacheGet(ce.p); if (old != null && meta.Prompt == (old.pr ?? "")) return; }
                                var ne = new CacheEntry { p = ce.p, t = ce.t, s = ce.s, v = ver, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = ce.qq };
                                lock (found) found.Add(ne);
                            }
                            catch (Exception) { } // 单张读不了：跳过
                        });
                        if (!CanListDir(folder + "\\")) { stopped = true; break; } // 查的时候硬盘断开了：这一批不算查过，下次再查
                        Interlocked.Add(ref _rcDone, end - i);
                        if (found.Count > 0)
                        {
                            AppendCacheEntries(found);
                            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                            foreach (var ne in found) _pendingImages[ne.p] = ready;
                            _rcFound += found.Count;
                            FlushPendingImagesNow();
                        }
                        // 同一时间戳的文件可能跨两批：记到下一批第一张的时间之后，宁可多查几张
                        lib.upto = end < todo.Count ? todo[end].t + 1 : 0;
                        if (sw.ElapsedMilliseconds - lastSave > 15000) { lastSave = sw.ElapsedMilliseconds; SaveRecheckState(st); }
                        Thread.Sleep(15); // 给前台读图留点余地
                    }
                    if (!stopped) lib.done = true;
                    SaveRecheckState(st);
                    LogInfo("重查「无数据」的图：查了 " + _rcDone + " 个文件，新认出 " + _rcFound + " 个，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (stopped ? "（中途停下，之后接着查）" : ""));
                    if (!stopped && _rcFound > 0) lock (_stateLock) { _lastSyncNotice = "重新检查了以前「无数据」的图，补上了 " + _rcFound + " 个文件的生成参数"; }
                }
                finally { _rcRunning = false; }
            }
        }

        private static void SaveRecheckState(RecheckState st)
        {
            try { WriteTextAtomic(MetaRecheckPath, NewJson().Serialize(st), false); } catch (Exception ex) { LogWarn("保存重查进度失败：" + ex.Message); }
        }
    }
}
