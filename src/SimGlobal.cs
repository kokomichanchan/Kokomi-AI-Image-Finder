using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 找相似图：在「已有图库」里的全部图片中找（发行 v1.0 之后，用户要求默认按全部已导入图库找）===
    // · 内存里只有当前图库的记录，所以全部图库的候选来自图片索引（所有扫描过的图片都在里面），
    //   只取路径在「已有图库」列表里某个文件夹下的；同一张图（NTQQ 同一 MD5 / 同一路径）只留一份：
    //   显示用「有元数据 > 文件更大」的那份，算指纹用最小的那份。列表按需重建（图库列表变了 / 扫描或收录新图后）。
    // · 指纹在后台分两段算：先当前图库（SimIndex.cs），算完再接着算其它图库里还没算的（最新的先）。
    // · 结果里不在当前图库的图做成临时记录（和拖入查看的图一样，id 照常递增，不进图库），可以照常看大图、看提示词。
    internal static partial class Program
    {
        /// <summary>
        /// 全部图库列表里的一张图（同一张图的几份文件合成一条）。
        /// 几十万条都在内存里，所以只留要拿来比的数；路径、提示词这些要用时按键去库里取。
        /// </summary>
        private sealed class SimEntry
        {
            public ulong M1, M2; public string KeyText;      // MD5；没有 MD5 的图用「p:小写路径|修改时间|大小」
            public long PathK, HashK, MetaK;                 // 显示用的那份 / 最小的那份（算指纹用）/ 参数取自哪一份
            public long T, S, HashSize; public ulong Pk; public string Src;
            public ulong P, D; public int N, HashN, FirstN, Files, Lib;
            public bool Has, Failed, Removed, Compared;      // Compared：这次运行里已经比过「同一张图」

            public bool IsMd5 { get { return KeyText == null; } }
            public string Md5 { get { return M1.ToString("x16") + M2.ToString("x16"); } }
            public string Key { get { return KeyText ?? "m:" + Md5; } }
            public long K { get { return KeyText == null ? (long)M1 : TextKey(KeyText); } }
            public string Path { get { return PathOfKey(PathK); } }
            public string HashPath { get { return PathOfKey(HashK); } }
            /// <summary>参数（来源、模型、提示词……），混淆图按还原后的算。</summary>
            public CacheEntry LoadCe()
            {
                var ce = CacheGet(MetaK) ?? new CacheEntry { p = Path, t = T, s = S };
                return TomatoCe(ce.p, ce);
            }
        }
        private static readonly object _simGlobalLock = new object();
        private static List<SimEntry> _simGlobal;
        private static Dictionary<long, SimEntry> _simGlobalByKey;       // SimKeyHash(键) → 条目；在 _simLock 里改
        private static List<string> _simGlobalLibNames = new List<string>();
        private static List<string> _simGlobalRoots = new List<string>(); // 各个图库的文件夹（结尾带 \）；只整个换，不在原地改
        private static string _simGlobalRootsSig = "";
        private static volatile bool _simGlobalDirty = true;
        private static volatile bool _simGlobalMust; // 删图 / 还原 / 移动 / 重查过：看星标也必须等新的列表（只是收了新图时先用旧的，见 SimGlobalForStars）
        private static int _simAllDone, _simAllTotal;

        // 收了新图以后不用整份重做：记下哪几条变了，下次要用时只改这几条
        private struct SimChange { public long K, OldT, OldS; public bool Had; }
        private static readonly object _simChangesLock = new object();
        private static List<SimChange> _simChanges = new List<SimChange>();
        private static bool _simChangesTooMany;
        private static void SimNoteChanged(List<SimChange> list)
        {
            foreach (var c in list) ForgetPromptText(c.K);
            lock (_simChangesLock)
            {
                if (_simChanges.Count + list.Count > 5000) { _simChangesTooMany = true; _simChanges.Clear(); } else _simChanges.AddRange(list);
            }
            _simGlobalDirty = true;
        }

        private static readonly object _foreignLock = new object();
        private static readonly Dictionary<int, ImageRecord> _foreignRecords = new Dictionary<int, ImageRecord>();
        private static readonly Dictionary<string, int> _foreignByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<int, string> _foreignLib = new Dictionary<int, string>();
        private static readonly List<int> _foreignOrder = new List<int>();

        private static ImageRecord GetForeignRecord(int id) { lock (_foreignLock) { ImageRecord r; return _foreignRecords.TryGetValue(id, out r) ? r : null; } }
        private static string ForeignLibName(int id) { lock (_foreignLock) { string n; return _foreignLib.TryGetValue(id, out n) ? n : null; } }

        /// <summary>
        /// 看全部图库的星标时用：只是收了新图的话先用现成的列表——当前图库的图本来就直接从记录里取，不靠这份列表；后台算指纹时会重建它。
        /// 以前每来一张新图，下一次点「只看星标」都要等 1~2 秒重建（v2.0）。
        /// </summary>
        private static List<SimEntry> SimGlobalForStars()
        {
            var g = _simGlobal;
            if (g != null && !_simGlobalMust)
            {
                var favs = SimFavs();
                if (string.Join("|", favs.Select(f => SimRootOf(f)).ToArray()).ToLowerInvariant() == _simGlobalRootsSig) { _simGlobalLibNames = SimLibNames(favs); return g; }
            }
            return GetSimGlobal(false);
        }

        /// <summary>按路径排好的图库（长的在前：图库套图库时算在里面那个）。不按「已有图库」里的顺序：用户拖动换了顺序，几十万张的候选列表不用重做。</summary>
        private static List<FolderFav> SimFavs()
        {
            return FolderFavsSnapshot().Where(f => f != null && !string.IsNullOrEmpty(f.path)).OrderByDescending(f => SimRootOf(f).Length).ThenBy(f => SimRootOf(f), StringComparer.OrdinalIgnoreCase).ToList();
        }
        private static List<string> SimLibNames(List<FolderFav> favs) { return favs.Select(f => string.IsNullOrEmpty(f.name) ? f.path : f.name).ToList(); }
        private static string SimRootOf(FolderFav f) { return f.path.Trim().TrimEnd('\\', '/') + "\\"; }

        /// <summary>全部图库的候选列表（同一张图一份）。第一次用、图库列表变了、删图 / 移动之后整份重做；只是收了新图就只改那几条。</summary>
        private static List<SimEntry> GetSimGlobal(bool force)
        {
            lock (_simGlobalLock)
            {
                var favs = SimFavs();
                var roots = favs.Select(f => SimRootOf(f)).ToList(); var names = SimLibNames(favs);
                string sig = string.Join("|", roots.ToArray()).ToLowerInvariant();
                if (_simGlobal != null && !force && !_simGlobalDirty && sig == _simGlobalRootsSig) { _simGlobalLibNames = names; return _simGlobal; } // 只改了图库名字：列表不用重做，名字换成新的

                bool full = _simGlobal == null || _simGlobalMust || sig != _simGlobalRootsSig;
                _simGlobalDirty = false; _simGlobalMust = false; // 先清标记再读库：读的时候又有变化的话，下次再补
                List<SimChange> changes;
                lock (_simChangesLock) { changes = _simChanges; _simChanges = new List<SimChange>(); if (_simChangesTooMany) full = true; _simChangesTooMany = false; }
                if (!full && changes.Count == 0) return _simGlobal;
                if (full || !ApplySimChanges(changes, roots)) { BuildSimGlobal(roots); SameViewChanged(); }
                _simGlobalLibNames = names; _simGlobalRoots = roots; _simGlobalRootsSig = sig;
                return _simGlobal;
            }
        }

        /// <summary>混淆图还原后读出来的参数：路径指纹 → 参数。</summary>
        private static Dictionary<long, CacheEntry> TomatoLiveByKey()
        {
            var d = new Dictionary<long, CacheEntry>();
            foreach (var kv in TomatoLiveMap()) d[PathKey(kv.Key)] = kv.Value;
            return d;
        }

        private static bool FileRowOf(long k, out FileRow row, out string name)
        {
            FileRow r = default(FileRow); string f = null;
            IxRead(false, "查图片", db =>
            {
                var q = db.Cached("SELECT " + FileCols + ",f FROM files WHERE k=?"); q.Bind(1, k);
                if (q.Step()) { r = ReadFileRow(q); f = q.Text(11); }
                q.Reset(); return true;
            });
            row = r; name = f; return f != null;
        }

        private static int LibOfDir(string dir, List<string> roots)
        {
            string d = dir + "\\";
            for (int i = 0; i < roots.Count; i++) if (d.StartsWith(roots[i], StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// <summary>这个文件所在的图库整个都不在（移动硬盘没插、网络盘断开）。asked：每个图库只问一次。</summary>
        private static bool SimLibOffline(string path, Dictionary<string, bool> asked)
        {
            foreach (string root in _simGlobalRoots)
            {
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                bool gone; if (!asked.TryGetValue(root, out gone)) asked[root] = gone = !Directory.Exists(root);
                if (gone) return true;
            }
            return false;
        }

        /// <summary>整份重做：把索引顺着读一遍（几个连接同时读）。</summary>
        private static void BuildSimGlobal(List<string> roots)
        {
            var t = LoadFileTable(true);
            var libOfDir = new Dictionary<int, int>();
            foreach (var kv in _dirById) libOfDir[kv.Key] = LibOfDir(kv.Value, roots);
            var tomato = TomatoLiveByKey(); bool anyTrash = AnyTrash();
            var byKey = new Dictionary<long, SimEntry>(t.Count / 2 + 16);
            for (int part = 0; part < t.Parts.Length; part++)
                for (int i = 0; i < t.Parts[part].Length; i++)
                {
                    var r = t.Parts[part][i]; string f = t.Names[part][i];
                    int li; if (!libOfDir.TryGetValue(r.D, out li)) libOfDir[r.D] = li = LibOfDir(DirOf(r.D), roots);
                    if (li < 0 || anyTrash && IsTrashed(JoinDir(DirOf(r.D), f))) continue; // 放进回收站的不参与（看全部图库的星标、找相似图）
                    MergeSimRow(byKey, r, f, li, tomato);
                }
            t = null;
            var list = new List<SimEntry>(byKey.Values);
            list.Sort((a, b) => a.FirstN.CompareTo(b.FirstN));
            int done = 0;
            lock (_simLock)
            {
                var sim = LoadSimTableLocked();
                foreach (var e in list) { SimVal v; if (sim.TryGet(e.K, out v)) { SetSimVal(e, v); done++; } }
                _simGlobalByKey = byKey; _simGlobal = list;
                _simAllTotal = list.Count; _simAllDone = done;
            }
        }

        private static void SetSimVal(SimEntry e, SimVal v) { if (v.Ok) { e.P = v.P; e.D = v.D; e.Has = true; e.Failed = false; } else e.Failed = true; }

        /// <summary>把一个文件并进列表：同一张图显示用「有元数据 > 文件更大」的那份，算指纹用最小的那份；一样大时用先收进来的。</summary>
        private static SimEntry MergeSimRow(Dictionary<long, SimEntry> byKey, FileRow r, string f, int lib, Dictionary<long, CacheEntry> tomato)
        {
            string src = SrcOf(r.Src); ulong pk = (ulong)r.Pk;
            CacheEntry tm; if (r.Src == 0 && tomato.Count > 0 && tomato.TryGetValue(r.K, out tm) && tm.t == r.T && tm.s == r.S) { src = tm.src; pk = tm.pr.Length == 0 ? 0 : PromptKeyOf(tm); } // 混淆图按还原后读出来的参数算
            ulong m1, m2; string text = null;
            if (!ParseMd5Key(f, out m1, out m2)) text = "p:" + JoinDir(DirOf(r.D), f).ToLowerInvariant() + "|" + r.T + "|" + r.S;
            long k = text == null ? (long)m1 : TextKey(text);
            SimEntry e;
            if (!byKey.TryGetValue(k, out e))
            {
                byKey[k] = e = new SimEntry { M1 = m1, M2 = m2, KeyText = text, PathK = r.K, HashK = r.K, MetaK = r.K, T = r.T, S = r.S, HashSize = r.S, Pk = pk, Src = src, N = r.N, HashN = r.N, FirstN = r.N, Files = 1, Lib = lib };
                return e;
            }
            e.Files++; if (r.N < e.FirstN) e.FirstN = r.N;
            if (r.S < e.HashSize || r.S == e.HashSize && r.N < e.HashN) { e.HashK = r.K; e.HashSize = r.S; e.HashN = r.N; }
            bool curMeta = e.Src != "none", newMeta = src != "none";
            if (newMeta && !curMeta || newMeta == curMeta && (r.S > e.S || r.S == e.S && r.N < e.N)) SetSimMeta(e, r, src, pk, lib);
            return e;
        }
        private static void SetSimMeta(SimEntry e, FileRow r, string src, ulong pk, int lib) { e.PathK = e.MetaK = r.K; e.T = r.T; e.S = r.S; e.Src = src; e.Pk = pk; e.N = r.N; e.Lib = lib; }

        /// <summary>文件名里的 32 位 MD5 → 两个数（和 ExtractNtqqMd5Key 认的一样）。</summary>
        private static bool ParseMd5Key(string fileName, out ulong m1, out ulong m2)
        {
            m1 = m2 = 0;
            string m = fileName; int start = 0, end = fileName.LastIndexOf('.'); if (end <= 0) end = fileName.Length;
            if (!IsHex32At(fileName, 0, end)) { m = ExtractNtqqMd5Key(fileName); if (m.Length == 0) return false; }
            for (int i = 0; i < 16; i++) { m1 = m1 << 4 | (uint)HexVal(m[start + i]); m2 = m2 << 4 | (uint)HexVal(m[start + 16 + i]); }
            return true;
        }
        private static int HexVal(char c) { return c <= '9' ? c - '0' : (c | 32) - 'a' + 10; }

        /// <summary>只改变了的那几条；遇到拿不准的（一张图有好几份、偏偏是正在用的那份变了）返回 false，整份重做。</summary>
        private static bool ApplySimChanges(List<SimChange> changes, List<string> roots)
        {
            var tomato = TomatoLiveByKey(); var added = new List<SimEntry>(); bool removed = false;
            var touched = new List<SimEntry>(); bool matters = false; // 要不要重新整理「相同的图」
            lock (_simLock)
            {
                var byKey = _simGlobalByKey;
                foreach (var c in changes)
                {
                    string f; FileRow r; if (!FileRowOf(c.K, out r, out f)) return false;
                    string path = JoinDir(DirOf(r.D), f);
                    int li = LibOfDir(DirOf(r.D), roots);
                    if (li < 0 || IsTrashed(path)) continue;
                    ulong m1, m2; bool md5 = ParseMd5Key(f, out m1, out m2);
                    if (!md5 && c.Had && (c.OldT != r.T || c.OldS != r.S))
                    {
                        SimEntry gone; long ok = TextKey("p:" + path.ToLowerInvariant() + "|" + c.OldT + "|" + c.OldS); // 内容改过：旧的那条不算了
                        if (byKey.TryGetValue(ok, out gone)) { byKey.Remove(ok); if (gone.Has || gone.Failed) Interlocked.Decrement(ref _simAllDone); gone.Has = gone.Failed = false; gone.Removed = removed = true; touched.Add(gone); }
                    }
                    SimEntry e; long k = md5 ? (long)m1 : TextKey("p:" + path.ToLowerInvariant() + "|" + r.T + "|" + r.S);
                    _simUnread.Remove(k); // 文件有变化：以前读不了的再试
                    if (byKey.TryGetValue(k, out e) && e.Src != "none" && e.Pk > 1) matters = true; // 改之前就有提示词
                    if (e != null && (e.PathK == r.K || e.HashK == r.K || e.MetaK == r.K))
                    {
                        if (e.Files > 1) return false;
                        byKey.Remove(k); var ne = MergeSimRow(byKey, r, f, li, tomato); byKey[k] = e; // 只有这一份：直接换成新的参数
                        e.PathK = e.MetaK = e.HashK = r.K; e.T = ne.T; e.S = ne.S; e.HashSize = ne.HashSize; e.Src = ne.Src; e.Pk = ne.Pk; e.Lib = li;
                        touched.Add(e); continue;
                    }
                    bool isNew = e == null;
                    e = MergeSimRow(byKey, r, f, li, tomato); touched.Add(e);
                    if (isNew) { SimVal v; if (SimLookupLocked(k, out v)) { SetSimVal(e, v); Interlocked.Increment(ref _simAllDone); } added.Add(e); }
                }
                if (added.Count > 0 || removed)
                {
                    var list = new List<SimEntry>(_simGlobal.Count + added.Count); // 别处可能正拿着旧的列表在数：换新的，不在原地改
                    foreach (var e in _simGlobal) if (!e.Removed) list.Add(e);
                    list.AddRange(added); _simGlobal = list; _simAllTotal = list.Count;
                }
            }
            if (!matters && touched.Count > 0) lock (_sameLock) matters = touched.Exists(SameMatters);
            if (matters) SameViewChanged();
            return true;
        }

        /// <summary>SimRemember 调用（持有 _simLock）：新算出的指纹同步到全部图库列表里。</summary>
        private static void SimGlobalUpdateLocked(long k, SimVal v)
        {
            var map = _simGlobalByKey;
            SimEntry e;
            if (map == null || !map.TryGetValue(k, out e)) return;
            bool was = e.Has || e.Failed;
            SetSimVal(e, v);
            if (!was) Interlocked.Increment(ref _simAllDone);
        }

        /// <summary>显示用的那份文件不在了：换成最小的那份（还在的话）。</summary>
        private static bool UseHashFile(SimEntry e)
        {
            if (e.HashK == e.PathK || !File.Exists(e.HashPath)) return false;
            e.PathK = e.HashK; return true;
        }

        private static string SimLibNameOf(SimEntry e) { var names = _simGlobalLibNames; return e.Lib >= 0 && e.Lib < names.Count ? names[e.Lib] : ""; }

        private static ImageRecord GetOrCreateForeignRecord(SimEntry e)
        {
            string epath = e.Path;
            if (epath.Length == 0) return null;
            var fi = new FileInfo(epath);
            string lib = SimLibNameOf(e);
            lock (_foreignLock)
            {
                int id; ImageRecord r;
                if (_foreignByPath.TryGetValue(epath, out id) && _foreignRecords.TryGetValue(id, out r) && (!fi.Exists || !FileReplaced(r, fi))) { _foreignLib[id] = lib; return r; } // 图库改过名字：用新的。换成了同名的另一张：重新做一条
            }
            if (!fi.Exists) return null;
            var ce = e.LoadCe(); MetaResult now = null;
            bool stale = !e.IsMd5 && (ce.t != TicksOf(fi) || ce.s != fi.Length); // 索引里记的还是换掉以前的那张：现读
            if (stale) { now = ClassifyMetadata(epath, true, true); stale = !now.ReadFailed; }
            var rec = stale ? NewRecordFromMeta(fi, now, "") : NewRecordFromCache(fi, ce, ce.qq ?? "");
            rec.id = Interlocked.Increment(ref _nextRecordId);
            if (!stale) { rec.simP = e.P; rec.simD = e.D; rec.simHashed = e.Has; }
            lock (_foreignLock)
            {
                _foreignRecords[rec.id] = rec; _foreignByPath[epath] = rec.id; _foreignLib[rec.id] = lib; _foreignOrder.Add(rec.id);
                while (_foreignOrder.Count > 3000)
                {
                    int old = _foreignOrder[0]; _foreignOrder.RemoveAt(0);
                    ImageRecord or;
                    if (_foreignRecords.TryGetValue(old, out or)) { _foreignRecords.Remove(old); _foreignLib.Remove(old); int cur; if (_foreignByPath.TryGetValue(or.path, out cur) && cur == old) _foreignByPath.Remove(or.path); }
                }
            }
            return rec;
        }

        private sealed class SimHit { public ImageRecord Rec; public int Dp, Dd; public bool IsTarget; }

        /// <summary>
        /// 找相似图。allLibs = true：在「已有图库」的全部图片里找；false：只在当前图库里找。
        /// thresholdPct：相似度下限（百分比）；rot / flip：也找旋转 / 翻转过的。
        /// 返回按相似度排好的结果（目标图在结果里时排第一并标为本图）；hashed / total = 范围里已有指纹的 / 全部；
        /// removed = 这次顺手去掉的无效索引（文件已经不在了）。
        /// </summary>
        private static List<SimHit> FindSimilarHits(ImageRecord target, int thresholdPct, bool rot, bool flip, bool allLibs, out int hashed, out int total, out int removed)
        {
            var hits = new List<SimHit>();
            hashed = 0; total = 0; removed = 0;
            if (target == null) return hits;
            var q = BuildSimQuery(target, thresholdPct, rot, flip);
            if (q == null) return hits;
            if (!allLibs)
            {
                foreach (var kv in FindSimilarRecords(target, q, out hashed, out total))
                    hits.Add(new SimHit { Rec = kv.Key, Dp = kv.Value, IsTarget = ReferenceEquals(kv.Key, target) });
                return hits;
            }
            var g = GetSimGlobal(false);
            bool hasKey = target.origin_tag != "drop"; long targetKey = hasKey ? SimKeyHash(SimKey(target)) : 0;
            var raw = new List<KeyValuePair<SimEntry, int>>();
            var dds = new Dictionary<SimEntry, int>();
            foreach (var e in g)
            {
                if (e.Removed) continue;
                total++;
                if (!e.Has) { if (e.Failed) hashed++; continue; }
                hashed++;
                int dd = 0;
                int dp = hasKey && e.K == targetKey ? 0 : q.Distance(e.P, e.D, out dd);
                if (dp < 0) continue;
                raw.Add(new KeyValuePair<SimEntry, int>(e, dp)); dds[e] = dd;
            }
            raw.Sort((a, b) =>
            {
                bool ta = hasKey && a.Key.K == targetKey, tb = hasKey && b.Key.K == targetKey;
                if (ta != tb) return ta ? -1 : 1;
                int c = a.Value.CompareTo(b.Value);
                if (c != 0) return c;
                c = dds[a.Key].CompareTo(dds[b.Key]);
                return c != 0 ? c : b.Key.T.CompareTo(a.Key.T);
            });
            // 当前图库里有的用当前图库的记录（同一 MD5 用去重后留下的那份），其余做成临时记录；文件已经不在的去掉索引
            Dictionary<string, ImageRecord> byPath, byMd5;
            lock (_stateLock) { byPath = _recByPath; byMd5 = _recByMd5; }
            bool targetSeen = false; var asked = new Dictionary<string, bool>();
            foreach (var kv in raw)
            {
                if (hits.Count >= 2000) break;
                var e = kv.Key;
                bool isT = hasKey && e.K == targetKey; string epath = e.Path;
                if (!isT && !File.Exists(epath))
                {
                    if (!UseHashFile(e))
                    {
                        if (!SimLibOffline(epath, asked) && !SimLibOffline(e.HashPath, asked)) { SimRemoveInvalid(e.Key); removed++; } // 整个图库都不在时只跳过，指纹留着：接回来马上能找到
                        continue;
                    }
                    epath = e.Path;
                }
                ImageRecord rec = null;
                lock (_stateLock)
                {
                    if (e.IsMd5 && byMd5 != null) byMd5.TryGetValue(e.Md5, out rec);
                    if (rec == null && byPath != null) byPath.TryGetValue(epath, out rec);
                }
                if (rec == null) rec = GetOrCreateForeignRecord(e);
                if (rec == null) continue;
                isT = isT || ReferenceEquals(rec, target);
                if (isT) targetSeen = true;
                hits.Add(new SimHit { Rec = rec, Dp = kv.Value, Dd = dds[e], IsTarget = isT });
            }
            if (removed > 0) FlushSimIndex();
            // 目标图是当前图库的图、但还不在全部图库列表里（刚收录还没重建）：放到第一位
            if (!targetSeen && target.origin_tag != "drop" && GetRecordById(target.id) != null)
                hits.Insert(0, new SimHit { Rec = target, Dp = 0, IsTarget = true });
            if (removed > 0) LogInfo("找相似图时去掉了 " + removed + " 条无效索引（文件已经不在了）");
            return hits;
        }

        /// <summary>后台第二段：当前图库算完以后，接着给其它图库里还没算过的图算指纹（最新的先）。</summary>
        private static void RunSimIndexOtherLibraries(int my)
        {
            var g = GetSimGlobal(true);
            var todo = new List<SimEntry>(); var asked = new Dictionary<string, bool>();
            foreach (var e in g) if (!e.Has && !e.Failed && !e.Removed && !SimSkipUnread(e.K, null, e, asked)) todo.Add(e);
            if (todo.Count == 0) return;
            todo.Sort((a, b) => b.T.CompareTo(a.T));
            if (todo.Count > 2) LogInfo("相似图索引：当前图库算完了，接着在后台算其它图库里的 " + todo.Count + " 张");
            RunHashWorkers(my, todo.Count, i => new[] { SimFileOf(todo[i]), todo[i].Path }, i => todo[i].Key, null);
        }

        /// <summary>算指纹读哪个文件：最小的那份；它不在了（QQ 清掉了缩略图）就读显示用的那份。</summary>
        private static string SimFileOf(SimEntry e)
        {
            string small = e.HashPath;
            return e.HashK == e.PathK || File.Exists(small) ? small : e.Path;
        }
    }
}
