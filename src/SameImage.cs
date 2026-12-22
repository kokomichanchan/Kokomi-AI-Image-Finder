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
    // · 范围是「已有图库」里的全部图片。指纹算完后在后台慢慢比（最低优先级，扫描一开始就停），比过的记在 image_same.tsv
    //   （「键\t组」，组 = 这一组里第一张图的键，等于自己 = 比过、没有相同的），可随时删除，删了重新比。
    // · 结果做成一份只读的快照 _sameView，记录第一次用到时按 MD5 / 路径去查（SameOf），所以新建、替换的记录都不用另外挂。
    internal static partial class Program
    {
        private const int SameMaxP = 6, SameMaxD = 10; // 指纹差多少位以内才拿去逐格比（只是初步筛选，一不一样由 SameCompare.cs 说了算）
        private const string SameIndexHeader = "#same\t1"; // 判断标准改了就加 1：旧结果作废，重新比
        private static string SameIndexPath { get { return Path.Combine(AppDir, "image_same.tsv"); } }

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
        private static Dictionary<string, string> _sameIndex;          // 键 → 组
        private static readonly List<string> _samePendingLines = new List<string>();
        private static volatile SameView _sameView;
        private static int _sameViewSeq;
        private static volatile bool _sameRunning;
        private static int _sameDone, _sameTotal, _sameVersion;        // _sameVersion：分组有变化时加 1，网页据此刷新

        private static int SameViewVer() { var v = _sameView; return v != null ? v.Ver : 0; }

        // ---------- 查询时用 ----------
        /// <summary>这张图所在的「同一张图」组；没有相同的返回 null。</summary>
        private static SameGroup SameOf(ImageRecord r)
        {
            var v = _sameView;
            if (v == null || r == null || r.origin_tag == "drop") return null;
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
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(SameIndexPath))
                {
                    bool first = true, ok = false;
                    foreach (string line in File.ReadLines(SameIndexPath, Encoding.UTF8))
                    {
                        if (first) { first = false; ok = line == SameIndexHeader; if (!ok) break; continue; }
                        int t = line.IndexOf('\t');
                        if (t < 3 || t >= line.Length - 3) continue;
                        string k = line.Substring(0, t), g = line.Substring(t + 1), gk;
                        d[k] = g == k ? k : (d.TryGetValue(g, out gk) && gk == g ? gk : g); // 同一组共用一个字符串
                    }
                    if (!ok) File.Delete(SameIndexPath);
                }
            }
            catch (Exception ex) { LogWarn("读取「同一张图」索引失败（会重新比）：" + ex.Message); }
            _sameIndex = d;
        }

        private static void SameRemember(string key, string group)
        {
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                string old;
                if (_sameIndex.TryGetValue(key, out old) && old == group) return;
                _sameIndex[key] = group;
                _samePendingLines.Add(key + "\t" + group);
                if (_samePendingLines.Count >= 400) FlushSameLinesLocked();
            }
        }

        private static void FlushSameLinesLocked()
        {
            if (_samePendingLines.Count == 0) return;
            try
            {
                string head = File.Exists(SameIndexPath) ? "" : SameIndexHeader + "\r\n";
                File.AppendAllText(SameIndexPath, head + string.Join("\r\n", _samePendingLines) + "\r\n", new UTF8Encoding(false));
                _samePendingLines.Clear();
            }
            catch (Exception ex) { LogWarn("写入「同一张图」索引失败：" + ex.Message); if (_samePendingLines.Count > 20000) _samePendingLines.Clear(); }
        }

        private static void FlushSameIndex() { lock (_sameLock) { FlushSameLinesLocked(); } }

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
            foreach (var e in all) if (e.Has && !e.Removed && e.H != null) arr.Add(e);
            int n = arr.Count;
            var todo = new List<int>();
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                for (int i = 0; i < n; i++) if (arr[i].H[2] == 0 && !_sameIndex.ContainsKey(arr[i].Key)) todo.Add(i);
            }
            if (todo.Count == 0 || n < 2) { BuildSameView(); return; }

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
                if (list == null) { e.H[2] = 1; continue; }
                near[i] = list;
                foreach (int j in list) { int a = find(i), c = find(j); if (a != c) parent[a] = c; }
            }
            start = null; order = null;
            var comps = new Dictionary<int, List<int>>();
            foreach (int i in new List<int>(parent.Keys)) { int r = find(i); List<int> l; if (!comps.TryGetValue(r, out l)) comps[r] = l = new List<int>(); l.Add(i); }
            var jobs = comps.Values.OrderByDescending(l => l.Max(i => arr[i].Ce.t)).ToList(); // 最新的图先比
            _sameTotal = near.Count; _sameDone = 0;
            if (jobs.Count == 0) { BuildSameView(); return; }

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
                    var th = new Thread(delegate ()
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
                    }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "SameIndex" + w };
                    threads.Add(th); th.Start();
                }
                foreach (var th in threads) th.Join();
            }
            finally { FlushSameIndex(); _sameRunning = false; }
            BuildSameView();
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
            lock (_sameLock)
                foreach (int i in comp)
                {
                    if (near.ContainsKey(i)) continue; // 这次要比的
                    string g; if (!_sameIndex.TryGetValue(arr[i].Key, out g)) g = arr[i].Key;
                    groupOf[i] = g; if (!rep.ContainsKey(g) || arr[i].Key == g) rep[g] = i;
                }
            foreach (int i in comp.Where(near.ContainsKey).OrderBy(x => arr[x].Ce.t))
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
                    if (thumb(k) == null) k = j;
                    if (IsSameThumb(thumb(i), thumb(k)) && !SeedsDiffer(e, arr[k])) { found = g; with = k; break; }
                }
                e.H[2] = 1;
                Interlocked.Increment(ref _sameDone);
                if (thumb(i) == null) continue; // 读不出来（被占用 / 坏图）：这次运行不再试，也不写进文件
                if (found == null) { found = e.Key; rep[found] = i; }
                else SameRemember(arr[with].Key, found); // 组里的第一张以前没有相同的图，可能还没记过
                groupOf[i] = found;
                SameRemember(e.Key, found);
            }
        }

        private static SameThumb LoadSameThumb(SimEntry e)
        {
            // 动图和静态图不算同一张，按显示的那份文件判断；像素用最小的那份读（通常是 QQ 的缩略图），太小时换成大的
            try
            {
                bool anim = DetectAnimatedFile(e.Path) != '-';
                SameThumb t = null;
                if (!anim && e.HashPath != e.Path && File.Exists(e.HashPath)) { t = DecodeSameThumb(ReadAllBytesShared(e.HashPath), false); if (t != null && Math.Min(t.W, t.H) < 150) t = null; }
                return t ?? DecodeSameThumb(ReadAllBytesShared(e.Path), anim);
            }
            catch (Exception) { return null; }
        }

        private static readonly Regex SameSeedRe = new Regex(@"(?:^|[\n, ])Seed: *(\d+)", RegexOptions.Compiled);

        /// <summary>两张都带参数、而且种子不同：不是同一张（只改了几笔、换种子重出的图，缩小后几乎看不出差别）。</summary>
        private static bool SeedsDiffer(SimEntry a, SimEntry b)
        {
            if (a.Ce.src == "none" || b.Ce.src == "none") return false;
            string x = SeedOfEntry(a), y = SeedOfEntry(b);
            return x.Length > 0 && y.Length > 0 && x != y;
        }

        private static string SeedOfEntry(SimEntry e)
        {
            var m = SameSeedRe.Match(e.Ce.pr ?? "");
            if (m.Success) return m.Groups[1].Value;
            var p = PrmOfEntry(e.Path, e.Ce);
            if (p == null)
            {
                try
                {
                    var rec = NewRecordFromCache(new FileInfo(e.Path), e.Ce, "");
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
            lock (_prmLock) { EnsurePrmIndexLoadedLocked(); PhParams p; return _prmIndex.TryGetValue(key, out p) ? p : null; }
        }

        // ---------- 快照 ----------
        private static int _sameViewQueued;
        /// <summary>过一会儿在后台重做快照（扫描完、放进回收站、改了过滤规则之后）。</summary>
        private static void ScheduleSameView(int delayMs)
        {
            if (Interlocked.Exchange(ref _sameViewQueued, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Thread.Sleep(delayMs); Interlocked.Exchange(ref _sameViewQueued, 0); BuildSameView(); }
                catch (Exception ex) { Interlocked.Exchange(ref _sameViewQueued, 0); LogError("整理相同的图", ex); }
            });
        }

        private static ulong SameHash(string s, ulong h) { foreach (char c in s) { h ^= c; h *= 1099511628211UL; } return h; }

        private static void BuildSameView()
        {
            lock (_sameBuildLock)
            {
                var sw = Stopwatch.StartNew();
                var all = GetSimGlobal(false);
                long tGlobal = sw.ElapsedMilliseconds;
                var groups = new Dictionary<string, List<SimEntry>>(StringComparer.Ordinal);
                lock (_sameLock)
                {
                    EnsureSameIndexLoadedLocked();
                    if (_sameIndex.Count > 0)
                        foreach (var e in all)
                        {
                            string g;
                            if (e.Removed || !_sameIndex.TryGetValue(e.Key, out g)) continue;
                            List<SimEntry> l; if (!groups.TryGetValue(g, out l)) groups[g] = l = new List<SimEntry>(1);
                            l.Add(e);
                        }
                }
                var v = new SameView { ByMd5 = new Dictionary<string, SameGroup>(StringComparer.Ordinal), ByPath = new Dictionary<string, SameGroup>(StringComparer.OrdinalIgnoreCase) };
                ulong sig = 0;
                // 文件在不在：当前图库的看文件清单就行（一直跟着文件夹更新），别的图库才去问硬盘（几万次要两秒）
                var here = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_stateLock)
                    foreach (var kv in groups) if (kv.Value.Count > 1) foreach (var e in kv.Value) if (_knownPaths.Contains(e.Path)) here.Add(e.Path);
                foreach (var kv in groups)
                {
                    if (kv.Value.Count < 2) continue;
                    var mem = kv.Value.Where(e => here.Contains(e.Path) || File.Exists(e.Path) || (e.HashPath != e.Path && File.Exists(e.HashPath))).ToArray();
                    if (mem.Length < 2) continue;
                    var g = new SameGroup { Key = kv.Key, Members = mem };
                    PickTwin(g);
                    ulong gh = 14695981039346656037UL;
                    foreach (var e in mem)
                    {
                        if (e.Key.StartsWith("m:", StringComparison.Ordinal)) v.ByMd5[e.Key.Substring(2)] = g; else v.ByPath[e.Path] = g;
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
                    if (e.Removed || e.Ce.src == "none") continue;
                    ulong k = PromptKeyOf(e.Ce);
                    if (k == 1) continue;
                    List<SimEntry> l; if (!prompts.TryGetValue(k, out l)) prompts[k] = l = new List<SimEntry>(1);
                    l.Add(e);
                }
                v.Prompts = new Dictionary<ulong, SimEntry[]>();
                v.PromptN = new Dictionary<ulong, int>();
                var hereP = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_stateLock)
                    foreach (var kv in prompts) if (kv.Value.Count > 1) foreach (var e in kv.Value) if (_knownPaths.Contains(e.Path)) hereP.Add(e.Path);
                foreach (var kv in prompts)
                {
                    if (kv.Value.Count < 2) continue;
                    var l = kv.Value.Where(e => hereP.Contains(e.Path) || File.Exists(e.Path)).ToArray();
                    if (l.Length < 2) continue;
                    v.Prompts[kv.Key] = l;
                    var gs = new HashSet<SameGroup>(); int n = 0;
                    foreach (var e in l)
                    {
                        SameGroup g;
                        if (e.Key.StartsWith("m:", StringComparison.Ordinal)) v.ByMd5.TryGetValue(e.Key.Substring(2), out g); else v.ByPath.TryGetValue(e.Path, out g);
                        if (g == null || gs.Add(g)) n++;
                    }
                    if (n > 1) { v.PromptN[kv.Key] = n; sig += kv.Key * (ulong)n; } // 数量变了，网页上的「同提示词 N」也要跟着刷新
                }
                v.Sig = sig; v.Ver = Interlocked.Increment(ref _sameViewSeq);
                var old = _sameView;
                _sameView = v;
                if (old == null ? v.Groups > 0 : old.Sig != sig) Interlocked.Increment(ref _sameVersion);
                if (sw.ElapsedMilliseconds > 3000 || old == null)
                    LogInfo("相同的图：" + v.Groups + " 组、多出来 " + v.Extra + " 张；同提示词 " + v.Prompts.Count + " 组；整理用时 " + sw.ElapsedMilliseconds + " ms（列表 " + tGlobal + "，分组 " + (tGroups - tGlobal) + "）");
            }
        }

        /// <summary>挑带参数的那份：文件还在、不是占位元数据；有提示词的优先，再看文件大小。组里都有参数时不用挑（没有图要借）。</summary>
        private static void PickTwin(SameGroup g)
        {
            if (!g.Members.Any(e => e.Ce.src == "none")) return;
            foreach (var e in g.Members.Where(x => x.Ce.src != "none").OrderByDescending(x => string.IsNullOrEmpty(x.Ce.pr) ? 0 : 1).ThenByDescending(x => x.Ce.s))
            {
                try
                {
                    var fi = new FileInfo(e.Path);
                    if (!fi.Exists) continue;
                    var rec = NewRecordFromCache(fi, e.Ce, "");
                    rec.prm = PrmOfEntry(e.Path, e.Ce);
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
            string pr = ce.pr ?? "";
            if (ce.promptKey != 0 && ReferenceEquals(ce.promptKeyFor, pr)) return ce.promptKey;
            string low; int neg;
            if (ce.lower != null && ReferenceEquals(ce.lowerFor, pr)) { low = ce.lower; neg = ce.negStart; } else low = BuildSearchLower(pr, out neg);
            ulong k = PromptKeyOf(low, neg);
            ce.promptKey = k; ce.promptKeyFor = pr;
            return k;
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
            SimEntry[] l;
            if (k == 1 || !v.Prompts.TryGetValue(k, out l)) return res;
            var mine = SameOf(r);
            var seen = new HashSet<SameGroup>(); if (mine != null) seen.Add(mine);
            foreach (var e in l.OrderByDescending(x => x.Ce.t))
            {
                if (e.Removed || string.Equals(e.Path, r.path, StringComparison.OrdinalIgnoreCase) || string.Equals(e.Path, m.path, StringComparison.OrdinalIgnoreCase)) continue;
                SameGroup g = null;
                if (e.Key.StartsWith("m:", StringComparison.Ordinal)) { string md = e.Key.Substring(2); if (md == r.md5 || md == m.md5) continue; v.ByMd5.TryGetValue(md, out g); }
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
            ImageRecord rec = null;
            lock (_stateLock)
            {
                if (e.Key.StartsWith("m:", StringComparison.Ordinal) && _recByMd5 != null) _recByMd5.TryGetValue(e.Key.Substring(2), out rec);
                if (rec == null && _recByPath != null) _recByPath.TryGetValue(e.Path, out rec);
            }
            if (rec != null) return rec;
            if (IsTrashed(e.Path)) return null;
            if (!File.Exists(e.Path)) { if (e.HashPath != e.Path && File.Exists(e.HashPath)) e.Path = e.HashPath; else return null; }
            return GetOrCreateForeignRecord(e);
        }

        /// <summary>「同提示词的图」「相同的图」两个临时列表（忽略其它筛选条件，范围是全部图库）；目标图排第一，其余新的在前。</summary>
        private static List<ImageRecord> SpecialMatched(FilterSpec spec, out ImageRecord target)
        {
            var res = new List<ImageRecord>();
            target = GetRecordById(spec.same_prompt_to > 0 ? spec.same_prompt_to : spec.same_image_to);
            if (target == null) return res;
            res.Add(target);
            IEnumerable<SimEntry> list;
            if (spec.same_prompt_to > 0) list = SamePromptEntries(target);
            else { var g = SameOf(target); list = g != null ? g.Members.OrderByDescending(x => x.Ce.t) : Enumerable.Empty<SimEntry>(); }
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
