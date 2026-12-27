using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 同一张图（v2.0）：找出图库里内容相同的图，用在三个地方 ===
    // ① 自己没有参数、但有一份带参数的同一张图：按那份的来源 / 模型 / 提示词参与筛选（「有元数据」、对应的模型里都能看到），卡片上特别标出来；
    // ② 列表里相同的图叠成一张，最新的在最上面（Query.cs 的 StackRecords）；③ 同一份提示词出的其它图（按正向提示词分组）。
    // · 怎么找：相似图指纹（SimIndex.cs）很近的先挑出来，再逐格比颜色（SameCompare.cs）；两张都带参数但种子不同的不算。
    // · 范围是「已有图库」里的全部图片。指纹算完后在后台慢慢比（最低优先级，扫描一开始就停），比过的记在数据库的 same 表
    //   （键 → 组，组 = 这一组里第一张图的键，等于自己 = 比过、没有相同的）。
    // · 结果做成一份只读的快照 _sameView，记录第一次用到时按 MD5 / 路径去查（SameOf），所以新建、替换的记录都不用另外挂。
    internal static partial class Program
    {
        private const int SameMaxP = 6, SameMaxD = 10; // 指纹差多少位以内才拿去逐格比（只是初步筛选，一不一样由 SameCompare.cs 说了算）
        private const string SameIndexVer = "2"; // 判断标准改了就加 1：旧结果作废，重新比（2：动图多比两帧，组里每张的种子都要对得上）

        private sealed class SameGroup
        {
            public string Key;
            public SimEntry[] Members;   // 文件还在的
            public ImageRecord Twin;     // 带参数的那份（null = 这一组都没有参数）
            public string TwinLib = "";  // 它在哪个图库
        }
        private sealed class SameView
        {
            public int Ver;
            public Dictionary<string, SameGroup> ByMd5, ByPath;
            public Dictionary<ulong, SimEntry[]> Prompts; // 正向提示词 → 用它出的图（至少两张）
            public Dictionary<ulong, int> PromptN;        // 正向提示词 → 画面不同的有几张（同一张图的几份只算一张；至少两张才记）
            public int Groups, Extra;
            public ulong Sig;
        }
        private static readonly object _sameLock = new object();       // _sameIndex / 写文件
        private static readonly object _sameBuildLock = new object();
        private static Dictionary<long, string> _sameIndex;            // 键的指纹（SimKeyHash）→ 组
        private static readonly List<KeyValuePair<string, string>> _samePending = new List<KeyValuePair<string, string>>();
        private static volatile SameView _sameView;
        private static int _sameViewSeq;
        private static volatile bool _sameRunning;
        // 落单的图：记着和另一张相同，可那一张已经不在原来的地方了（移走、改名、删了）。它多半只是换了个位置，但两张各自都「比过了」，
        // 不重新比就再也认不出是同一张（没有参数的那份也就借不到参数）。整理时找出来，后台重新比一次。键 → 组，都在 _sameLock 里用
        private static Dictionary<long, string> _sameLonely = new Dictionary<long, string>();         // 等着重新比的
        private static readonly Dictionary<long, string> _sameAlone = new Dictionary<long, string>(); // 这次运行里重新比过、没有别的和它一样
        private static int _sameDone, _sameTotal, _sameVersion;        // _sameVersion：分组有变化时加 1，网页据此刷新
        // 整理一次要把几十万张图过一遍（图多时好几秒），所以没有会影响结果的变化就不做，连着来新图时攒成一次
        private static readonly HashSet<string> _sameShared = new HashSet<string>(StringComparer.Ordinal); // 不止一张图的组（在 _sameLock 里用）
        private static int _sameNeed = 1, _sameBuilt;                  // 会影响整理结果的变化有过几次 / 上次整理时做到第几次
        private static long _sameBuiltAt, _sameCost;                   // 上次整理完的时间、用了多久（毫秒）
        private static void SameViewChanged() { Interlocked.Increment(ref _sameNeed); }
        private static long SameNow() { return Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000); }

        /// <summary>这张图变了会不会影响整理结果：有提示词的、比出过相同的图的才会。调用时持有 _sameLock。</summary>
        private static bool SameMatters(SimEntry e)
        {
            if (e.Src != "none" && e.Pk > 1) return true;
            string g; return _sameIndex == null || _sameIndex.TryGetValue(e.K, out g) && _sameShared.Contains(g);
        }

        private static int SameViewVer() { var v = _sameView; return v != null ? v.Ver : 0; }

        // ---------- 查询时用 ----------
        /// <summary>这张图所在的「同一张图」组；没有相同的返回 null。</summary>
        private static SameGroup SameOf(ImageRecord r)
        {
            var v = _sameView;
            if (r != null && r.origin_tag == "drop") return r.same as SameGroup; // 拖进来查看的图：图库里和它相同的几张（DropRelated 找好放上去的）
            if (v == null || r == null) return null;
            if (r.sameVer == v.Ver) return r.same as SameGroup;
            SameGroup g;
            if (!string.IsNullOrEmpty(r.md5)) v.ByMd5.TryGetValue(r.md5, out g); else v.ByPath.TryGetValue(r.path, out g);
            r.same = g; r.sameVer = v.Ver;
            return g;
        }

        /// <summary>自己没有参数、但有带参数的同一张图时，返回那一张；否则 null。</summary>
        private static ImageRecord TwinOf(ImageRecord r)
        {
            if (r == null || r.source != "none") return null;
            var g = SameOf(r);
            return g != null ? g.Twin : null;
        }

        /// <summary>带参数的那份在哪个图库；就在现在打开的图库里时返回空。</summary>
        private static string TwinLibOf(SameGroup g)
        {
            if (g == null || g.Twin == null) return "";
            lock (_stateLock) return _knownPaths.Contains(g.Twin.path) ? "" : g.TwinLib;
        }

        /// <summary>按哪张图的参数算：自己有参数（或没有带参数的同一张图）= 自己。</summary>
        private static ImageRecord MetaOf(ImageRecord r) { return TwinOf(r) ?? r; }

        /// <summary>拿出去用（拖出 / 复制图片 / 导入到 Takoma）时给哪一份文件：自己没有参数、有带参数的同一张图 = 给那一份的原文件，带着参数；那份不在了就给自己。</summary>
        private static ImageRecord TakeOutOf(ImageRecord r)
        {
            var t = TwinOf(r);
            if (t == null || !File.Exists(t.path)) return r;
            return IsTomatoRecord(r) && !IsTomatoRecord(t) ? r : t;   // 混淆图：那一份也认出是混淆图才换（给的是还原后的图），免得给出去的是乱的
        }

        // ---------- 索引文件 ----------
        private static void EnsureSameIndexLoadedLocked()
        {
            if (_sameIndex != null) return;
            var d = new Dictionary<long, string>();
            if (IxRead(SameIndexVer, "读取「同一张图」", db => GetDbMeta(db, "same_ver")) != SameIndexVer) // 判断标准改过：旧结果作废，重新比
                IxWrite("清空「同一张图」", db => { db.Exec("DELETE FROM same"); SetDbMeta(db, "same_ver", SameIndexVer); });
            var pool = new Dictionary<string, string>(StringComparer.Ordinal);
            LoadKv("same", "grp", (k, g) => { string s; if (!pool.TryGetValue(g, out s)) pool[g] = s = g; d[SimKeyHash(k)] = s; if (k != s) _sameShared.Add(s); }); // 同一组共用一个字符串
            _sameIndex = d;
        }

        private static void SameRemember(string key, string group)
        {
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                string old; long k = SimKeyHash(key);
                if (_sameIndex.TryGetValue(k, out old) && old == group) return;
                _sameIndex[k] = group;
                if (key != group) _sameShared.Add(group);
                if (key != group || old != null) SameViewChanged();
                _samePending.Add(new KeyValuePair<string, string>(key, group));
                if (_samePending.Count >= 400) FlushSameLocked();
            }
        }

        private static void FlushSameLocked() { FlushBatch(_samePending, "写入「同一张图」", (db, x) => PutKvIn(db, "same", "grp", SimKeyHash(x.Key), x.Key, x.Value)); }

        private static void FlushSameIndex() { lock (_sameLock) { FlushSameLocked(); } }

        // ---------- 后台比较 ----------
        /// <summary>前面的段里已经有一段相同：这一对在那一段已经遇到过了。</summary>
        private static bool SameEarlierBand(ulong x, int band)
        {
            for (int c = 0; c < band; c++) if (((x >> (16 * c)) & 0xFFFF) == 0) return true;
            return false;
        }

        /// <summary>接在相似图指纹后面跑（RunSimIndex 里，持有 _simRunLock）：给还没比过的图找相同的图。</summary>
        private static void RunSameIndex(int my)
        {
            var all = GetSimGlobal(false);
            var arr = new List<SimEntry>(all.Count);
            foreach (var e in all) if (e.Has && !e.Removed) arr.Add(e);
            int n = arr.Count;
            var todo = new List<int>();
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                for (int i = 0; i < n; i++)
                {
                    string g, old;
                    if (!_sameIndex.TryGetValue(arr[i].K, out g)) { if (!arr[i].Compared) todo.Add(i); }
                    else if (_sameLonely.Count > 0 && _sameLonely.TryGetValue(arr[i].K, out old) && old == g) todo.Add(i);
                }
            }
            if (todo.Count == 0 || n < 2) { SameViewAfterCompare(); return; }

            // 指纹 64 位分成 4 段，只在某一段完全相同的图里找：差 3 位以内的一定能找到，差 4~6 位的（缩小得多、压得厉害）大多数也能找到
            var start = new int[4][]; var order = new int[4][];
            for (int b = 0; b < 4; b++)
            {
                var s = new int[65537]; var o = new int[n];
                for (int i = 0; i < n; i++) s[(int)((arr[i].P >> (16 * b)) & 0xFFFF) + 1]++;
                for (int v = 0; v < 65536; v++) s[v + 1] += s[v];
                var at = (int[])s.Clone();
                for (int i = 0; i < n; i++) o[at[(int)((arr[i].P >> (16 * b)) & 0xFFFF)]++] = i;
                start[b] = s; order[b] = o;
            }
            var near = new Dictionary<int, List<int>>();
            var parent = new Dictionary<int, int>();
            Func<int, int> find = null;
            find = x => { int p; if (!parent.TryGetValue(x, out p)) { parent[x] = x; return x; } while (p != x) { int gp = parent[p]; parent[x] = gp; x = p; p = parent[x]; } return x; };
            for (int t = 0; t < todo.Count; t++)
            {
                if ((t & 1023) == 0 && (my != _simToken || !_running)) return;
                int i = todo[t]; var e = arr[i];
                List<int> list = null;
                for (int b = 0; b < 4 && (list == null || list.Count < 64); b++)
                {
                    int v = (int)((e.P >> (16 * b)) & 0xFFFF);
                    for (int k = start[b][v]; k < start[b][v + 1]; k++)
                    {
                        int j = order[b][k];
                        if (j == i) continue;
                        ulong x = e.P ^ arr[j].P;
                        if (PopCount64(x) > SameMaxP || SameEarlierBand(x, b) || PopCount64(e.D ^ arr[j].D) > SameMaxD) continue;
                        if (list == null) list = new List<int>();
                        list.Add(j);
                        if (list.Count >= 64) break; // 纯色图之类指纹都一样：最多挑 64 张比
                    }
                }
                if (list == null) { e.Compared = true; if (_sameLonely.Count > 0) lock (_sameLock) _sameLonely.Remove(e.K); continue; }
                near[i] = list;
                foreach (int j in list) { int a = find(i), c = find(j); if (a != c) parent[a] = c; }
            }
            start = null; order = null;
            var comps = new Dictionary<int, List<int>>();
            foreach (int i in new List<int>(parent.Keys)) { int r = find(i); List<int> l; if (!comps.TryGetValue(r, out l)) comps[r] = l = new List<int>(); l.Add(i); }
            var jobs = comps.Values.OrderByDescending(l => l.Max(i => arr[i].T)).ToList(); // 最新的图先比
            _sameTotal = near.Count; _sameDone = 0;
            if (jobs.Count == 0) { SameViewAfterCompare(); return; }

            _sameRunning = true;
            var sw = Stopwatch.StartNew();
            bool logIt = near.Count >= 20;
            if (logIt) LogInfo("同一张图：开始在后台比较 " + near.Count + " 张很像的图");
            try
            {
                int next = -1; long lastBuild = 0;
                var threads = new List<Thread>();
                int nThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
                for (int w = 0; w < nThreads; w++)
                {
                    bool builder = w == 0;
                    var th = NewDecodeThread(delegate ()
                    {
                        while (true)
                        {
                            if (my != _simToken || !_running) return;
                            bool scanning; lock (_stateLock) { scanning = _scanning; }
                            if (scanning) return;
                            int c = Interlocked.Increment(ref next);
                            if (c >= jobs.Count) return;
                            try { SameCompareGroup(my, jobs[c], arr, near); }
                            catch (Exception ex) { LogWarn("比较相同的图失败：" + ex.Message); }
                            if (builder && sw.ElapsedMilliseconds - lastBuild > 60000) { lastBuild = sw.ElapsedMilliseconds; BuildSameView(); } // 第一次要比好几分钟：先把已经比出来的用上
                            if ((c & 15) == 15) Thread.Sleep(2);
                        }
                    }, "SameIndex" + w);
                    threads.Add(th); th.Start();
                }
                foreach (var th in threads) th.Join();
            }
            finally { FlushSameIndex(); _sameRunning = false; }
            SameViewAfterCompare();
            if (logIt)
            {
                var v = _sameView;
                LogInfo("同一张图：这次比了 " + _sameDone + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒；现在共 " + (v != null ? v.Groups + " 组、多出来 " + v.Extra + " 张" : "0 组") + (_sameDone < near.Count ? "（中途停下，之后接着比）" : ""));
            }
        }

        /// <summary>一批互相很像的图：逐张和已有的组比，一样就归进去，都不一样就自成一组。</summary>
        private static void SameCompareGroup(int my, List<int> comp, List<SimEntry> arr, Dictionary<int, List<int>> near)
        {
            var thumbs = new Dictionary<int, SameThumb>();
            Func<int, SameThumb> thumb = i => { SameThumb t; if (!thumbs.TryGetValue(i, out t)) thumbs[i] = t = LoadSameThumb(arr[i]); return t; };
            var groupOf = new Dictionary<int, string>(); var rep = new Dictionary<string, int>(StringComparer.Ordinal);
            var withMeta = new Dictionary<string, List<int>>(StringComparer.Ordinal); // 组 → 组里带参数的（种子要逐张对：组里的第一张可能没有参数）
            Action<int, string> join = (i, g) =>
            {
                groupOf[i] = g; if (arr[i].Src == "none") return;
                List<int> l; if (!withMeta.TryGetValue(g, out l)) withMeta[g] = l = new List<int>(1);
                l.Add(i);
            };
            var seeds = new Dictionary<int, string>();
            Func<int, string> seed = i => { string s; if (!seeds.TryGetValue(i, out s)) seeds[i] = s = SeedOfEntry(arr[i]); return s; };
            lock (_sameLock)
                foreach (int i in comp)
                {
                    if (near.ContainsKey(i)) continue; // 这次要比的
                    string g; if (!_sameIndex.TryGetValue(arr[i].K, out g)) g = arr[i].Key;
                    join(i, g); if (!rep.ContainsKey(g) || arr[i].Key == g) rep[g] = i;
                }
            foreach (int i in comp.Where(near.ContainsKey).OrderBy(x => arr[x].T))
            {
                if (my != _simToken || !_running) return;
                var e = arr[i];
                string found = null; int with = -1;
                var tested = new HashSet<string>(StringComparer.Ordinal);
                foreach (int j in near[i].Where(groupOf.ContainsKey).OrderBy(x => PopCount64(e.P ^ arr[x].P) + PopCount64(e.D ^ arr[x].D)))
                {
                    string g = groupOf[j];
                    if (!tested.Add(g)) continue;
                    if (tested.Count > 12) break;
                    int k = rep[g];
                    if (thumb(k) == null) { k = j; if (thumb(k) == null) { tested.Remove(g); continue; } } // 组里的第一张、代替它的这张都读不出来（刚移走 / 改名）：换组里的下一张来比
                    if (IsSameThumb(thumb(i), thumb(k)) && !SeedClash(i, g, arr, withMeta, seed)) { found = g; with = k; break; }
                }
                e.Compared = true; lock (_sameLock) _sameLonely.Remove(e.K);
                Interlocked.Increment(ref _sameDone);
                string own = null; if (found == null) lock (_sameLock) _sameIndex.TryGetValue(e.K, out own); // 有 = 落单的。没找到一样的：组照旧（另一张可能只是图库暂时去掉了）
                if (own != null && tested.Count == 0) { rep[own] = i; join(i, own); continue; } // 很像的那几张文件都不在了：不用读它
                if (thumb(i) == null) continue; // 读不出来（被占用 / 坏图）：这次运行不再试，也不写进文件
                if (found == null)
                {
                    found = own ?? e.Key; rep[found] = i;
                    if (own != null) lock (_sameLock) _sameAlone[e.K] = own; // 这次运行不再比
                }
                else SameRemember(arr[with].Key, found); // 组里的第一张以前没有相同的图，可能还没记过
                join(i, found);
                SameRemember(e.Key, found);
            }
        }

        private static SameThumb LoadSameThumb(SimEntry e)
        {
            // 动图和静态图不算同一张，按显示的那份文件判断；像素用最小的那份读（通常是 QQ 的缩略图），太小时换成大的
            try
            {
                string path = e.Path;
                if (DiskBadSkip(path, true)) return null;
                bool anim = DetectAnimatedFile(path) != '-';
                SameThumb t = null;
                string small = anim || e.HashK == e.PathK ? "" : e.HashPath;
                if (small.Length > 0 && File.Exists(small))
                {
                    byte[] b = ReadFirstReadable(small); // null = 小的那份在硬盘坏点上：用大的
                    if (b != null) t = DecodeSameThumb(b, false);
                    if (t != null && Math.Min(t.W, t.H) < 150) t = null;
                }
                if (t != null) return t;
                return DiskBadSkip(path) ? null : DecodeSameThumb(ReadAllBytesShared(path), anim);
            }
            catch (Exception) { return null; }
        }

        private static readonly Regex SameSeedRe = new Regex(@"(?:^|[\n, ])Seed: *(\d+)", RegexOptions.Compiled);

        /// <summary>两张都带参数、而且种子不同：不是同一张（只改了几笔、换种子重出的图，缩小后几乎看不出差别）。和组里每一张带参数的都对一遍。</summary>
        private static bool SeedClash(int i, string g, List<SimEntry> arr, Dictionary<string, List<int>> withMeta, Func<int, string> seed)
        {
            List<int> l;
            if (arr[i].Src == "none" || !withMeta.TryGetValue(g, out l)) return false;
            string x = seed(i);
            if (x.Length == 0) return false;
            foreach (int j in l) { string y = seed(j); if (y.Length > 0 && x != y) return true; }
            return false;
        }

        private static string SeedOfEntry(SimEntry e)
        {
            var ce = e.LoadCe(); string path = e.Path;
            var m = SameSeedRe.Match(ce.pr ?? "");
            if (m.Success) return m.Groups[1].Value;
            var p = PrmOfEntry(path, ce);
            if (p == null)
            {
                try
                {
                    var rec = NewRecordFromCache(new FileInfo(path), ce, "");
                    var det = BuildPromptDetail(rec);
                    int aw, ah; if (!TryReadImageDims(rec.path, out aw, out ah)) { aw = -1; ah = -1; }
                    p = PhParamsFromDet(det, aw, ah);
                    PrmRemember(AnimKey(rec), p);
                }
                catch (Exception) { return ""; }
            }
            return (p.Seed ?? "").Trim();
        }

        private static PhParams PrmOfEntry(string path, CacheEntry ce) { return PrmLookup(path.ToLowerInvariant() + "|" + ce.t + "|" + ce.s); }

        /// <summary>按「小写路径|修改时间|大小」查已经读出来的参数；没有返回 null。</summary>
        private static PhParams PrmLookup(string key)
        {
            lock (_prmLock) { EnsurePrmIndexLoadedLocked(); PhParams p; return _prmIndex.TryGetValue(TextKey(key), out p) ? p : null; }
        }

        // ---------- 快照 ----------
        private static readonly object _sameDueLock = new object();
        private static Timer _sameTimer;
        private static long _sameDue; // 排好的下一次整理的时间（0 = 没有排）
        /// <summary>过一会儿在后台重做快照（扫描完、放进回收站、改了过滤规则之后）。已经排了更早的一次就不用再排；排着的那次更晚就提前。</summary>
        private static void ScheduleSameView(int delayMs)
        {
            lock (_sameDueLock)
            {
                long due = SameNow() + delayMs;
                if (_sameDue != 0 && _sameDue <= due) return;
                _sameDue = due;
                if (_sameTimer == null) _sameTimer = new Timer(SameTimerTick);
                _sameTimer.Change(delayMs, Timeout.Infinite);
            }
        }
        private static void SameTimerTick(object state)
        {
            lock (_sameDueLock) _sameDue = 0;
            try { BuildSameView(); } catch (Exception ex) { LogError("整理相同的图", ex); }
        }

        /// <summary>
        /// 收了新图、比完以后：结果不会变就不整理（过了半小时还是做一次：别的图库的硬盘可能拔了又接上）；
        /// 刚整理过就等一会儿，把这段时间来的攒成一次。上次用了多久就歇它的 20 倍，最多 5 分钟：小图库照样马上更新。
        /// </summary>
        private static void SameViewAfterCompare()
        {
            long ago = SameNow() - _sameBuiltAt, gap = Math.Min(300000, _sameCost * 20);
            if (_sameView == null) BuildSameView();
            else if (_sameBuilt == _sameNeed && ago < 1800000) return;
            else if (ago >= gap) BuildSameView();
            else ScheduleSameView((int)(gap - ago));
        }

        private static ulong SameHash(string s, ulong h) { foreach (char c in s) { h ^= c; h *= 1099511628211UL; } return h; }

        private static void BuildSameView()
        {
            lock (_sameBuildLock)
            {
                var sw = Stopwatch.StartNew();
                GetSimGlobal(false); int need = Thread.VolatileRead(ref _sameNeed); // 先把列表补到最新再记次数、再取列表：中间又有变化的话下次还会做
                var all = GetSimGlobal(false);
                long tGlobal = sw.ElapsedMilliseconds;
                var groups = new Dictionary<string, List<SimEntry>>(StringComparer.Ordinal); var single = new HashSet<string>(StringComparer.Ordinal);
                lock (_sameLock)
                {
                    EnsureSameIndexLoadedLocked();
                    if (_sameIndex.Count > 0)
                        foreach (var e in all)
                        {
                            string g;
                            if (e.Removed || !_sameIndex.TryGetValue(e.K, out g)) continue;
                            List<SimEntry> l; if (!groups.TryGetValue(g, out l)) groups[g] = l = new List<SimEntry>(1);
                            l.Add(e);
                        }
                    foreach (string g in _sameShared) { List<SimEntry> l; if (groups.TryGetValue(g, out l) && l.Count == 1 && l[0].Key != g) single.Add(g); }
                }
                var v = new SameView { ByMd5 = new Dictionary<string, SameGroup>(StringComparer.Ordinal), ByPath = new Dictionary<string, SameGroup>(StringComparer.OrdinalIgnoreCase) };
                ulong sig = 0;
                // 文件在不在：当前图库的看文件清单就行（一直跟着文件夹更新），别的图库才去问硬盘（几万次要两秒）
                var here = new HashSet<long>();
                lock (_stateLock)
                    foreach (var kv in groups) if (kv.Value.Count > 1 || single.Contains(kv.Key)) foreach (var e in kv.Value) if (_knownPaths.Contains(e.PathK)) here.Add(e.PathK);
                var lonely = new Dictionary<long, string>();
                foreach (var kv in groups)
                {
                    if (kv.Value.Count < 2 && !single.Contains(kv.Key)) continue;
                    var mem = kv.Value.Where(e => here.Contains(e.PathK) || File.Exists(e.Path) || (e.HashK != e.PathK && File.Exists(e.HashPath))).ToArray();
                    if (mem.Length == 1 && mem[0].Key != kv.Key) lonely[mem[0].K] = kv.Key; // 组就是用它自己起的名的不算：另一张会来找它
                    if (mem.Length < 2) continue;
                    var g = new SameGroup { Key = kv.Key, Members = mem };
                    PickTwin(g);
                    ulong gh = 14695981039346656037UL;
                    foreach (var e in mem)
                    {
                        if (e.IsMd5) v.ByMd5[e.Md5] = g; else v.ByPath[e.Path] = g;
                        sig += SameHash(e.Key, SameHash(kv.Key, gh));
                    }
                    if (g.Twin != null) sig += SameHash(g.Twin.path, gh);
                    v.Groups++; v.Extra += mem.Length - 1;
                }
                long tGroups = sw.ElapsedMilliseconds;
                // 同一份提示词：正向（含角色词，不看空白和大小写）完全一样的图
                var prompts = new Dictionary<ulong, List<SimEntry>>();
                foreach (var e in all)
                {
                    if (e.Removed || e.Src == "none") continue;
                    ulong k = e.Pk;
                    if (k <= 1) continue;
                    List<SimEntry> l; if (!prompts.TryGetValue(k, out l)) prompts[k] = l = new List<SimEntry>(1);
                    l.Add(e);
                }
                v.Prompts = new Dictionary<ulong, SimEntry[]>();
                v.PromptN = new Dictionary<ulong, int>();
                var hereP = new HashSet<long>();
                lock (_stateLock)
                    foreach (var kv in prompts) if (kv.Value.Count > 1) foreach (var e in kv.Value) if (_knownPaths.Contains(e.PathK)) hereP.Add(e.PathK);
                foreach (var kv in prompts)
                {
                    if (kv.Value.Count < 2) continue;
                    var l = kv.Value.Where(e => hereP.Contains(e.PathK) || File.Exists(e.Path)).ToArray();
                    if (l.Length < 2) continue;
                    v.Prompts[kv.Key] = l;
                    var gs = new HashSet<SameGroup>(); int n = 0;
                    foreach (var e in l)
                    {
                        SameGroup g;
                        if (e.IsMd5) v.ByMd5.TryGetValue(e.Md5, out g); else v.ByPath.TryGetValue(e.Path, out g);
                        if (g == null || gs.Add(g)) n++;
                    }
                    if (n > 1) { v.PromptN[kv.Key] = n; sig += kv.Key * (ulong)n; } // 数量变了，网页上的「同提示词 N」也要跟着刷新
                }
                lock (_sameLock)
                {
                    foreach (var kv in _sameAlone) { string g; if (lonely.TryGetValue(kv.Key, out g) && g == kv.Value) lonely.Remove(kv.Key); }
                    _sameLonely = lonely;
                }
                if (lonely.Count > 0) ScheduleSimIndexForNew(2000);
                v.Sig = sig; v.Ver = Interlocked.Increment(ref _sameViewSeq);
                var old = _sameView;
                _sameView = v;
                if (old == null ? v.Groups > 0 : old.Sig != sig) Interlocked.Increment(ref _sameVersion);
                _sameBuilt = need; _sameCost = sw.ElapsedMilliseconds; _sameBuiltAt = SameNow();
                if (_sameCost > 3000 || old == null)
                    LogInfo("相同的图：" + v.Groups + " 组、多出来 " + v.Extra + " 张；同提示词 " + v.Prompts.Count + " 组；整理用时 " + sw.ElapsedMilliseconds + " ms（列表 " + tGlobal + "，分组 " + (tGroups - tGlobal) + "）");
            }
        }

        /// <summary>挑带参数的那份：文件还在、不是占位元数据；有提示词的优先，再看文件大小。组里都有参数时不用挑（没有图要借）。</summary>
        private static void PickTwin(SameGroup g, bool always = false)
        {
            if (!always && !g.Members.Any(e => e.Src == "none")) return;
            foreach (var e in g.Members.Where(x => x.Src != "none").OrderByDescending(x => x.Pk == 0 ? 0 : 1).ThenByDescending(x => x.S))
            {
                try
                {
                    var fi = new FileInfo(e.Path);
                    if (!fi.Exists) continue;
                    var ce = e.LoadCe();
                    var rec = NewRecordFromCache(fi, ce, "");
                    rec.prm = PrmOfEntry(fi.FullName, ce);
                    if (PhRuleOf(rec) != null) continue;
                    g.Twin = rec;
                    g.TwinLib = e.Lib >= 0 && e.Lib < _simGlobalLibNames.Count ? _simGlobalLibNames[e.Lib] : "";
                    return;
                }
                catch (Exception) { }
            }
        }

        // ---------- 同一份提示词 ----------
        /// <summary>正向提示词的指纹（不看空白和大小写；去掉隐写标记和「Steps: …」参数行）；没有像样的提示词时返回 1。</summary>
        private static ulong PromptKeyOf(CacheEntry ce)
        {
            if (ce.promptKey != 0) return ce.promptKey;
            int neg; string low = BuildSearchLower(ce.pr ?? "", out neg);
            return ce.promptKey = PromptKeyOf(low, neg);
        }

        private static ulong PromptKeyOf(string low, int negStart)
        {
            if (string.IsNullOrEmpty(low)) return 1;
            int from = low.StartsWith(StealthPrefix, StringComparison.Ordinal) ? StealthPrefix.Length : 0;
            int to = negStart > 0 ? negStart - 1 : low.Length;
            int st = FindLineStart(low, "steps: ", 0);
            if (st >= from && st < to) to = st;
            ulong h = 14695981039346656037UL; int n = 0;
            for (int i = from; i < to; i++) { char c = low[i]; if (char.IsWhiteSpace(c)) continue; h ^= c; h *= 1099511628211UL; n++; }
            return n < 6 || h <= 1 ? 1 : h;
        }

        /// <summary>图片上的「同提示词 N」标记：还有几张用同一份提示词出的其它图（后台整理时数好的，列表里直接查）。</summary>
        private static int SamePromptCount(ImageRecord r)
        {
            var v = _sameView;
            if (v == null || v.PromptN.Count == 0 || r.origin_tag == "drop") return 0;
            var m = MetaOf(r);
            if (m == null || m.source == "none" || PhRuleOf(m) != null) return 0;
            int n;
            string low = m.prompt_lower;
            if (low == null) return 0;
            ulong k = m.promptKey;
            if (k == 0 || !ReferenceEquals(m.promptKeyFor, low)) { k = PromptKeyOf(low, m.neg_start); m.promptKey = k; m.promptKeyFor = low; }
            return v.PromptN.TryGetValue(k, out n) ? n - 1 : 0;
        }

        /// <summary>这些图里有两张以上的「相同的图」的组（来源「相同的图」用：和图片上的「N 张」对得上，只在别的图库里有副本的不算）。</summary>
        private static HashSet<SameGroup> DupGroupsOf(IEnumerable<ImageRecord> list)
        {
            var once = new HashSet<SameGroup>(); var dup = new HashSet<SameGroup>();
            if (_sameView == null) return dup;
            bool phOn = _config.ph_filter;
            foreach (var r in list)
            {
                var g = SameOf(r);
                if (g == null || (phOn && PhRuleOf(r) != null)) continue;
                if (!once.Add(g)) dup.Add(g);
            }
            return dup;
        }

        /// <summary>和这张图同一份正向提示词、但画面不同的图（同一张图的几份只留一份，最多 2000 张）。</summary>
        private static List<SimEntry> SamePromptEntries(ImageRecord r)
        {
            var res = new List<SimEntry>();
            var v = _sameView; var m = MetaOf(r);
            if (v == null || m == null || m.source == "none" || PhRuleOf(m) != null) return res;
            ulong k = PromptKeyOf(m.prompt_lower, m.neg_start);
            SimEntry[] l; bool drop = r.origin_tag == "drop";
            if (k == 1) return res;
            if (drop) l = GetSimGlobal(false).Where(e => e.Pk == k && !e.Removed && e.Src != "none").ToArray(); // 拖进来的图不在图库里：图库里只有一张用这份提示词的也要找到
            else if (!v.Prompts.TryGetValue(k, out l)) return res;
            var mine = SameOf(r);
            var mineKeys = drop && mine != null ? new HashSet<long>(mine.Members.Select(e => e.K)) : null;
            var seen = new HashSet<SameGroup>(); if (mine != null) seen.Add(mine);
            long rk = PathKey(r.path), mk = PathKey(m.path);
            foreach (var e in l.OrderByDescending(x => x.T))
            {
                if (e.Removed || e.PathK == rk || e.PathK == mk || mineKeys != null && mineKeys.Contains(e.K)) continue;
                SameGroup g = null;
                if (e.IsMd5) { string md = e.Md5; if (md == r.md5 || md == m.md5) continue; v.ByMd5.TryGetValue(md, out g); }
                else v.ByPath.TryGetValue(e.Path, out g);
                if (g != null && !seen.Add(g)) continue;
                if (!File.Exists(e.Path)) continue;
                res.Add(e);
                if (res.Count >= 2000) break;
            }
            return res;
        }

        /// <summary>全部图库列表里的一条 → 记录：当前图库里有的用当前的，别的图库的做成临时记录；文件不在了返回 null。</summary>
        private static ImageRecord RecordOfEntry(SimEntry e)
        {
            ImageRecord rec = null; string path = e.Path;
            lock (_stateLock)
            {
                if (e.IsMd5 && _recByMd5 != null) _recByMd5.TryGetValue(e.Md5, out rec);
                if (rec == null && _recByPath != null) _recByPath.TryGetValue(path, out rec);
            }
            if (rec != null) return rec;
            if (IsTrashed(path)) return null;
            if (!File.Exists(path) && !UseHashFile(e)) return null;
            return GetOrCreateForeignRecord(e);
        }

        /// <summary>「同提示词的图」「相同的图」两个临时列表（忽略其它筛选条件，范围是全部图库）；目标图排第一，其余新的在前。</summary>
        private static List<ImageRecord> SpecialMatched(FilterSpec spec, out ImageRecord target)
        {
            var res = new List<ImageRecord>();
            target = GetRecordById(spec.same_prompt_to > 0 ? spec.same_prompt_to : spec.same_image_to);
            if (target == null) return res;
            if (target.origin_tag != "drop") res.Add(target); // 拖进来查看的图不在图库里：只列图库里的
            IEnumerable<SimEntry> list;
            if (spec.same_prompt_to > 0) list = SamePromptEntries(target);
            else { var g = SameOf(target); list = g != null ? g.Members.OrderByDescending(x => x.T) : Enumerable.Empty<SimEntry>(); }
            var seen = new HashSet<ImageRecord> { target };
            foreach (var e in list)
            {
                var r = RecordOfEntry(e);
                if (r == null || !seen.Add(r) || (_config.ph_filter && PhRuleOf(r) != null)) continue;
                res.Add(r);
            }
            return res;
        }

        // ---------- 相同的图叠起来 ----------
        private sealed class StackInfo { public string Key; public List<ImageRecord> Members; public bool Open; public int Index; }

        /// <summary>
        /// 列表里相同的图只留最新的一张（放在它自己的排序位置上），其余的叠在下面；open 里的组照常全部列出来，紧跟在最新那张后面。
        /// info：留在列表里的叠着的图 → 这一叠的信息；hidden：叠在下面的图 → 最上面那张（跳转用）。
        /// </summary>
        private static List<ImageRecord> StackRecords(List<ImageRecord> matched, ICollection<string> open, out Dictionary<ImageRecord, StackInfo> info, out Dictionary<int, ImageRecord> hidden)
        {
            info = new Dictionary<ImageRecord, StackInfo>(); hidden = new Dictionary<int, ImageRecord>();
            if (_sameView == null) return matched;
            Dictionary<SameGroup, List<ImageRecord>> by = null;
            var gs = new SameGroup[matched.Count]; // 分组快照可能中途换掉：每张只查一次
            for (int i = 0; i < matched.Count; i++)
            {
                var r = matched[i];
                var g = gs[i] = SameOf(r);
                if (g == null) continue;
                if (by == null) by = new Dictionary<SameGroup, List<ImageRecord>>();
                List<ImageRecord> l; if (!by.TryGetValue(g, out l)) by[g] = l = new List<ImageRecord>(2);
                l.Add(r);
            }
            if (by == null || !by.Values.Any(l => l.Count > 1)) return matched;
            foreach (var l in by.Values) if (l.Count > 1) l.Sort((a, b) => { int c = b.mtime.CompareTo(a.mtime); return c != 0 ? c : (b.size != a.size ? b.size.CompareTo(a.size) : a.id.CompareTo(b.id)); });
            var res = new List<ImageRecord>(matched.Count);
            for (int n = 0; n < matched.Count; n++)
            {
                var r = matched[n]; var g = gs[n]; List<ImageRecord> l;
                if (g == null || !by.TryGetValue(g, out l) || l.Count < 2) { res.Add(r); continue; }
                if (!ReferenceEquals(l[0], r)) { if (open == null || !open.Contains(g.Key)) hidden[r.id] = l[0]; continue; }
                bool isOpen = open != null && open.Contains(g.Key);
                for (int i = 0; i < (isOpen ? l.Count : 1); i++) { res.Add(l[i]); info[l[i]] = new StackInfo { Key = g.Key, Members = l, Open = isOpen, Index = i }; }
            }
            return res;
        }

        /// <summary>批量复制时「相同的图只复制一份」：每组留带参数的那份，都一样时留文件最大的。</summary>
        private static List<ImageRecord> OnePerSame(List<ImageRecord> list)
        {
            var best = new Dictionary<SameGroup, ImageRecord>();
            foreach (var r in list)
            {
                var g = SameOf(r); ImageRecord b;
                if (g == null) continue;
                if (!best.TryGetValue(g, out b)) { best[g] = r; continue; }
                bool rm = r.source != "none", bm = b.source != "none";
                if (rm != bm ? rm : r.size > b.size) best[g] = r;
            }
            if (best.Count == 0) return list;
            return list.Where(r => { var g = SameOf(r); ImageRecord b; return g == null || !best.TryGetValue(g, out b) || ReferenceEquals(b, r); }).ToList();
        }
    }
}
