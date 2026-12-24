using System;
using System.Collections.Generic;

namespace TiefseeFilterApp
{
    // === 指纹、动图、参数、分组这几张小表（以前各是一个 .tsv）===
    // 都是后台慢慢算出来的：攒一批写一次，没写进去的留着下次再写。键的写法和原来一样，k 是它的 64 位指纹。
    internal static partial class Program
    {
        // ---------- 键 → 一段文字（prm / same / tomato / tomato_meta） ----------
        private static void LoadKv(string table, string valCol, Action<string, string> each)
        {
            IxRead(false, "读取 " + table, db =>
            {
                var q = db.Cached("SELECT key," + valCol + " FROM " + table);
                while (q.Step()) each(q.Text(0), q.Text(1));
                return true;
            });
        }
        private static void PutKvIn(SqlDb db, string table, string valCol, long k, string key, string val)
        {
            var s = db.Cached("INSERT OR REPLACE INTO " + table + "(k,key," + valCol + ") VALUES(?,?,?)");
            s.Bind(1, k).Bind(2, key).Bind(3, val); s.Run();
        }
        private static bool PutKv(string table, string valCol, string key, string val) { return IxWrite("写入 " + table, db => PutKvIn(db, table, valCol, TextKey(key), key, val)); }

        /// <summary>攒着的一批写进去；写成功才清空。一直写不进去时最多留 2 万条（都能重新算出来）。</summary>
        private static void FlushBatch<T>(List<T> pending, string what, Action<SqlDb, T> put)
        {
            if (pending.Count == 0 || IxWaiting && pending.Count <= 20000 && _running) return; // 刚写失败过：先攒着，十几秒后再试（RetryIxWrites）
            if (IxWrite(what, db => { foreach (var x in pending) put(db, x); }) || pending.Count > 20000) pending.Clear();
        }

        // ---------- 相似图指纹 ----------
        private struct SimVal { public ulong P, D; public bool Ok; }
        private sealed class SimPending { public string Key; public SimVal Val; public bool Remove; }
        private static readonly Dictionary<long, SimPending> _simPending = new Dictionary<long, SimPending>(); // 还没写进库里的（在 _simLock 里用）

        /// <summary>「m:MD5」用 MD5 的前一半，其它的算一个指纹。</summary>
        private static long SimKeyHash(string key)
        {
            if (key.Length != 34 || !key.StartsWith("m:", StringComparison.Ordinal)) return TextKey(key);
            ulong h = 0; for (int i = 2; i < 18; i++) h = h << 4 | (uint)HexVal(key[i]);
            return (long)h;
        }

        private sealed class SimTable
        {
            internal long[] K; internal SimVal[] V;
            internal bool TryGet(long k, out SimVal v) { int i = Array.BinarySearch(K, k); v = i >= 0 ? V[i] : default(SimVal); return i >= 0; }
        }
        private static SimVal ReadSimVal(SqlStmt q, int c) { return q.IsNull(c) ? new SimVal() : new SimVal { P = (ulong)q.Long(c), D = (ulong)q.Long(c + 1), Ok = true }; }

        /// <summary>整张指纹表的临时副本（刚启动、整份重做列表时用，用完就放掉）。</summary>
        private static SimTable LoadSimTableLocked()
        {
            FlushSimPendingLocked();
            return IxRead(new SimTable { K = new long[0], V = new SimVal[0] }, "读取相似图指纹", db =>
            {
                var k = new List<long>(1024); var v = new List<SimVal>(1024);
                var q = db.Cached("SELECT k,p,d FROM sim ORDER BY k");
                while (q.Step()) { k.Add(q.Long(0)); v.Add(ReadSimVal(q, 1)); }
                return new SimTable { K = k.ToArray(), V = v.ToArray() };
            });
        }

        private static bool SimLookupLocked(long k, out SimVal v)
        {
            SimPending p; v = default(SimVal);
            if (_simPending.TryGetValue(k, out p)) { v = p.Val; return !p.Remove; }
            SimVal got = v;
            bool ok = IxRead(false, "查相似图指纹", db =>
            {
                var q = db.Cached("SELECT p,d FROM sim WHERE k=?"); q.Bind(1, k);
                bool has = q.Step(); if (has) got = ReadSimVal(q, 0); q.Reset(); return has;
            });
            v = got; return ok;
        }

        private static void FlushSimPendingLocked()
        {
            if (_simPending.Count == 0 || IxWaiting && _simPending.Count <= 20000 && _running) return;
            bool ok = IxWrite("写入相似图指纹", db =>
            {
                foreach (var kv in _simPending)
                {
                    if (kv.Value.Remove) { var d = db.Cached("DELETE FROM sim WHERE k=?"); d.Bind(1, kv.Key); d.Run(); }
                    else PutSimIn(db, kv.Key, kv.Value.Key, kv.Value.Val);
                }
            });
            if (ok || _simPending.Count > 20000) _simPending.Clear();
        }
        private static void PutSimIn(SqlDb db, long k, string key, SimVal v)
        {
            var s = db.Cached("INSERT OR REPLACE INTO sim(k,key,p,d) VALUES(?,?,?,?)"); s.Bind(1, k).Bind(2, key);
            if (v.Ok) s.Bind(3, (long)v.P).Bind(4, (long)v.D); else s.Bind(3, (string)null).Bind(4, (string)null);
            s.Run();
        }

        private static long SimK(ImageRecord r)
        {
            ulong m1, m2; string m = r.md5;
            if (string.IsNullOrEmpty(m)) m = ExtractNtqqMd5Key(r.path);
            return m.Length == 32 && ParseMd5Key(m, out m1, out m2) ? (long)m1 : TextKey(SimKey(r));
        }

        /// <summary>给还没挂上指纹的记录挂上已经算好的；返回还没算过的。调用时持有 _simLock。</summary>
        private static List<ImageRecord> AttachSimLocked(List<ImageRecord> recs)
        {
            var need = new List<ImageRecord>(); var map = _simGlobalByKey;
            foreach (var r in recs)
            {
                if (r.simHashed || r.simFailed) continue;
                SimEntry e;
                if (map != null && map.TryGetValue(SimK(r), out e) && (e.Has || e.Failed)) { if (e.Has) { r.simP = e.P; r.simD = e.D; r.simHashed = true; } else r.simFailed = true; }
                else need.Add(r);
            }
            if (need.Count == 0) return need;
            var table = need.Count > 3000 ? LoadSimTableLocked() : null;
            var todo = new List<ImageRecord>();
            foreach (var r in need)
            {
                SimVal v; long k = SimK(r);
                if (!(table != null ? table.TryGet(k, out v) : SimLookupLocked(k, out v))) { todo.Add(r); continue; }
                if (v.Ok) { r.simP = v.P; r.simD = v.D; r.simHashed = true; } else r.simFailed = true;
            }
            return todo;
        }

        // ---------- 动图 ----------
        private static void PutAnimIn(SqlDb db, long k, char a) { var s = db.Cached("INSERT OR REPLACE INTO anim(k,a) VALUES(?,?)"); s.Bind(1, k).Bind(2, a); s.Run(); }

        /// <summary>给还没识别过的记录填上以前识别的结果；返回还要去看文件的。</summary>
        private static List<ImageRecord> AttachAnim(List<ImageRecord> recs)
        {
            var need = new List<ImageRecord>();
            foreach (var r in recs) if (r.anim == '\0') need.Add(r);
            if (need.Count == 0) return need;
            IxRead(false, "读取动图识别结果", db =>
            {
                if (need.Count > 3000)
                {
                    var all = new Dictionary<long, char>(); var q = db.Cached("SELECT k,a FROM anim");
                    while (q.Step()) all[q.Long(0)] = (char)q.Int(1);
                    foreach (var r in need) { char a; if (all.TryGetValue(TextKey(AnimKey(r)), out a)) r.anim = a; }
                }
                else foreach (var r in need)
                {
                    var q = db.Cached("SELECT a FROM anim WHERE k=?"); q.Bind(1, TextKey(AnimKey(r)));
                    if (q.Step()) r.anim = (char)q.Int(0);
                    q.Reset();
                }
                return true;
            });
            return need.FindAll(r => r.anim == '\0');
        }

        // ---------- 扫描到的全部文件 ----------
        /// <summary>
        /// 当前图库里全部文件的清单（含去重时被合并掉的副本）。只记每条路径的 64 位指纹：七十多万条完整路径要占一百多 MB，
        /// 而平时只问「在不在」；偶尔要路径时按指纹去索引里取。
        /// </summary>
        internal sealed class PathSet
        {
            private readonly HashSet<long> _k;
            internal PathSet() { _k = new HashSet<long>(); }
            internal PathSet(PathSet o) { _k = new HashSet<long>(o._k); }
            internal PathSet(IEnumerable<long> keys) { _k = new HashSet<long>(keys); }
            internal int Count { get { return _k.Count; } }
            internal bool Add(string p) { return _k.Add(PathKey(p)); }
            internal bool Remove(string p) { return _k.Remove(PathKey(p)); }
            internal bool Contains(string p) { return _k.Contains(PathKey(p)); }
            internal bool Contains(long k) { return _k.Contains(k); }
            internal long[] Keys() { var a = new long[_k.Count]; _k.CopyTo(a); return a; }
        }

        /// <summary>清单里有、onDisk 里没有的文件（被删掉的）的路径。在列不出来的文件夹里的不算，kept = 这样的有几个。</summary>
        private static List<string> MissingPaths(PathSet known, PathSet onDisk, UnreadDirs unread, out int kept)
        {
            kept = 0;
            var res = new List<string>(); Dictionary<long, string> recs = null;
            foreach (long k in known.Keys())
            {
                if (onDisk.Contains(k)) continue;
                string p = PathOfKey(k);
                if (p.Length == 0) // 索引里没有（那次没能读出来，所以没记）：从列表里找
                {
                    if (recs == null) { recs = new Dictionary<long, string>(); lock (_stateLock) foreach (var r in _records) recs[PathKey(r.path)] = r.path; }
                    if (!recs.TryGetValue(k, out p)) continue;
                }
                if (unread.Covers(p)) { kept++; continue; }
                res.Add(p);
            }
            return res;
        }

        /// <summary>当前图库里文件名是这几个 MD5 的全部文件（同一张图的各份）。</summary>
        private static List<string> KnownFilesOfMd5(ICollection<string> md5s)
        {
            var want = new HashSet<ulong>(); ulong m1, m2;
            foreach (string m in md5s) if (m != null && m.Length == 32 && ParseMd5Key(m, out m1, out m2)) want.Add(m1);
            var res = new List<string>();
            if (want.Count == 0) return res;
            PathSet known; lock (_stateLock) known = new PathSet(_knownPaths);
            IxReadParallel("查同一张图的文件", 8, (db, lo, hi, i) =>
            {
                var q = db.Cached("SELECT k,d,f FROM files WHERE k BETWEEN ? AND ?"); q.Bind(1, lo).Bind(2, hi);
                while (q.Step())
                {
                    string f = q.Text(2); ulong a, b;
                    if (!ParseMd5Key(f, out a, out b) || !want.Contains(a) || !known.Contains(q.Long(0))) continue;
                    string p = JoinDir(DirOf(q.Int(1)), f);
                    lock (res) res.Add(p);
                }
            });
            return res;
        }
    }
}
