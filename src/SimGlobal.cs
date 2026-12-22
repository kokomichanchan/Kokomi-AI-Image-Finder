using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 找相似图：在「已有图库」里的全部图片中找（发行 v1.0 之后，用户要求默认按全部已导入图库找）===
    // · 内存里只有当前图库的记录，所以全部图库的候选来自元数据缓存（所有扫描过的图片都在里面），
    //   只取路径在「已有图库」列表里某个文件夹下的；同一张图（NTQQ 同一 MD5 / 同一路径）只留一份：
    //   显示用「有元数据 > 文件更大」的那份，算指纹用最小的那份。列表按需重建（图库列表变了 / 扫描或收录新图后）。
    // · 指纹在后台分两段算：先当前图库（SimIndex.cs），算完再接着算其它图库里还没算的（最新的先）。
    // · 结果里不在当前图库的图做成临时记录（和拖入查看的图一样，id 照常递增，不进图库），可以照常看大图、看提示词。
    internal static partial class Program
    {
        private sealed class SimEntry
        {
            public string Key, Path, HashPath; public CacheEntry Ce; public long HashSize;
            public ulong P, D; public ulong[] H; public bool Has, Failed, Removed; public int Lib;
        }
        private static readonly object _simGlobalLock = new object();
        private static List<SimEntry> _simGlobal;
        private static Dictionary<string, SimEntry> _simGlobalByKey;
        private static List<string> _simGlobalLibNames = new List<string>();
        private static string _simGlobalRootsSig = "";
        private static volatile bool _simGlobalDirty = true;
        private static volatile bool _simGlobalMust; // 删图 / 还原 / 移动 / 重查过：看星标也必须等新的列表（只是收了新图时先用旧的，见 SimGlobalForStars）
        private static int _simAllDone, _simAllTotal;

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
                var roots = new List<string>();
                foreach (var f in FolderFavsSnapshot()) if (f != null && !string.IsNullOrEmpty(f.path)) roots.Add(f.path.Trim().TrimEnd('\\', '/') + "\\");
                if (string.Join("|", roots.ToArray()).ToLowerInvariant() == _simGlobalRootsSig) return g;
            }
            return GetSimGlobal(false);
        }

        /// <summary>全部图库的候选列表（同一张图一份）。需要时重建：第一次用、图库列表变了、扫描 / 收录新图之后。</summary>
        private static List<SimEntry> GetSimGlobal(bool force)
        {
            lock (_simGlobalLock)
            {
                var favs = FolderFavsSnapshot();
                var roots = new List<string>(); var names = new List<string>();
                foreach (var f in favs)
                {
                    if (f == null || string.IsNullOrEmpty(f.path)) continue;
                    roots.Add(f.path.Trim().TrimEnd('\\', '/') + "\\"); names.Add(string.IsNullOrEmpty(f.name) ? f.path : f.name);
                }
                string sig = string.Join("|", roots.ToArray()).ToLowerInvariant();
                if (_simGlobal != null && !force && !_simGlobalDirty && sig == _simGlobalRootsSig) return _simGlobal;

                var byKey = new Dictionary<string, SimEntry>(StringComparer.Ordinal);
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (var kv in mem)
                    {
                        string p = kv.Key; CacheEntry ce = TomatoCe(kv.Key, kv.Value); // 混淆图按还原后读出来的参数算
                        int li = -1;
                        for (int i = 0; i < roots.Count; i++) if (p.StartsWith(roots[i], StringComparison.OrdinalIgnoreCase)) { li = i; break; }
                        if (li < 0 || IsTrashed(p)) continue; // 放进回收站的不参与（看全部图库的星标、找相似图）
                        string m = ExtractNtqqMd5Key(p);
                        string key = !string.IsNullOrEmpty(m) ? "m:" + m.ToLowerInvariant() : "p:" + p.ToLowerInvariant() + "|" + ce.t + "|" + ce.s;
                        SimEntry e;
                        if (!byKey.TryGetValue(key, out e)) { byKey[key] = new SimEntry { Key = key, Path = p, Ce = ce, HashPath = p, HashSize = ce.s, Lib = li }; continue; }
                        if (ce.s < e.HashSize) { e.HashPath = p; e.HashSize = ce.s; }
                        bool curMeta = e.Ce.src != "none", newMeta = ce.src != "none";
                        if ((newMeta && !curMeta) || (newMeta == curMeta && ce.s > e.Ce.s)) { e.Path = p; e.Ce = ce; e.Lib = li; }
                    }
                }
                int done = 0;
                lock (_simLock)
                {
                    EnsureSimIndexLoadedLocked();
                    foreach (var e in byKey.Values)
                    {
                        ulong[] h;
                        if (_simIndex.TryGetValue(e.Key, out h)) { if (h != null) { e.P = h[0]; e.D = h[1]; e.H = h; e.Has = true; } else e.Failed = true; done++; }
                    }
                    _simGlobal = new List<SimEntry>(byKey.Values);
                    _simGlobalByKey = byKey;
                }
                _simGlobalLibNames = names; _simGlobalRootsSig = sig; _simGlobalDirty = false; _simGlobalMust = false;
                _simAllTotal = _simGlobal.Count; _simAllDone = done;
                return _simGlobal;
            }
        }

        /// <summary>SimRemember 调用（持有 _simLock）：新算出的指纹同步到全部图库列表里。</summary>
        private static void SimGlobalUpdateLocked(string key, ulong[] h)
        {
            var map = _simGlobalByKey;
            SimEntry e;
            if (map == null || !map.TryGetValue(key, out e)) return;
            bool was = e.Has || e.Failed;
            if (h != null) { e.P = h[0]; e.D = h[1]; e.H = h; e.Has = true; e.Failed = false; } else e.Failed = true;
            if (!was) Interlocked.Increment(ref _simAllDone);
        }

        private static ImageRecord GetOrCreateForeignRecord(SimEntry e)
        {
            lock (_foreignLock)
            {
                int id; ImageRecord r;
                if (_foreignByPath.TryGetValue(e.Path, out id) && _foreignRecords.TryGetValue(id, out r)) return r;
            }
            var fi = new FileInfo(e.Path);
            if (!fi.Exists) return null;
            var rec = NewRecordFromCache(fi, e.Ce, e.Ce.qq ?? "");
            rec.id = Interlocked.Increment(ref _nextRecordId);
            rec.simP = e.P; rec.simD = e.D; rec.simHashed = e.Has;
            string lib = e.Lib >= 0 && e.Lib < _simGlobalLibNames.Count ? _simGlobalLibNames[e.Lib] : "";
            lock (_foreignLock)
            {
                _foreignRecords[rec.id] = rec; _foreignByPath[e.Path] = rec.id; _foreignLib[rec.id] = lib; _foreignOrder.Add(rec.id);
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
            string targetKey = target.origin_tag == "drop" ? null : SimKey(target);
            var raw = new List<KeyValuePair<SimEntry, int>>();
            var dds = new Dictionary<SimEntry, int>();
            foreach (var e in g)
            {
                if (e.Removed) continue;
                total++;
                if (!e.Has) { if (e.Failed) hashed++; continue; }
                hashed++;
                int dd = 0;
                int dp = e.Key == targetKey ? 0 : q.Distance(e.P, e.D, out dd);
                if (dp < 0) continue;
                raw.Add(new KeyValuePair<SimEntry, int>(e, dp)); dds[e] = dd;
            }
            raw.Sort((a, b) =>
            {
                bool ta = a.Key.Key == targetKey, tb = b.Key.Key == targetKey;
                if (ta != tb) return ta ? -1 : 1;
                int c = a.Value.CompareTo(b.Value);
                if (c != 0) return c;
                c = dds[a.Key].CompareTo(dds[b.Key]);
                return c != 0 ? c : b.Key.Ce.t.CompareTo(a.Key.Ce.t);
            });
            // 当前图库里有的用当前图库的记录（同一 MD5 用去重后留下的那份），其余做成临时记录；文件已经不在的去掉索引
            Dictionary<string, ImageRecord> byPath, byMd5;
            lock (_stateLock) { byPath = _recByPath; byMd5 = _recByMd5; }
            bool targetSeen = false;
            foreach (var kv in raw)
            {
                if (hits.Count >= 2000) break;
                var e = kv.Key;
                bool isT = targetKey != null && e.Key == targetKey;
                if (!isT && !File.Exists(e.Path))
                {
                    if (e.HashPath != e.Path && File.Exists(e.HashPath)) e.Path = e.HashPath;
                    else { SimRemoveInvalid(e.Key); removed++; continue; }
                }
                ImageRecord rec = null;
                lock (_stateLock)
                {
                    if (e.Key.StartsWith("m:") && byMd5 != null) byMd5.TryGetValue(e.Key.Substring(2), out rec);
                    if (rec == null && byPath != null) byPath.TryGetValue(e.Path, out rec);
                }
                if (rec == null) rec = GetOrCreateForeignRecord(e);
                if (rec == null) continue;
                isT = isT || ReferenceEquals(rec, target);
                if (isT) targetSeen = true;
                hits.Add(new SimHit { Rec = rec, Dp = kv.Value, Dd = dds[e], IsTarget = isT });
            }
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
            var todo = new List<SimEntry>();
            foreach (var e in g) if (!e.Has && !e.Failed && !e.Removed) todo.Add(e);
            if (todo.Count == 0) return;
            todo.Sort((a, b) => b.Ce.t.CompareTo(a.Ce.t));
            LogInfo("相似图索引：当前图库算完了，接着在后台算其它图库里的 " + todo.Count + " 张");
            RunHashWorkers(my, todo.Count, i => todo[i].HashPath, i => todo[i].Key, null);
        }
    }
}
