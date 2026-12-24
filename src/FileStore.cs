using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 图片索引（SQLite，代替 tiefsee_filter_cache.jsonl 和常驻内存的缓存）===
    // · 扫描：LoadFileTable 把 files 表的定长列读成一张按键排好的表（84 万条约 60 MB，几个连接同时读），扫完就放掉；
    // · 单张：CacheGet(路径)；写入：AppendCacheEntries（名字没改，还是「把新读出来的记下来」）；
    // · 提示词：ImageRecord.prompt 需要时才来 LoadPromptText 取，最近看过的留在一个小缓存里。
    internal static partial class Program
    {
        internal struct FileRow { public long K, T, S, Pk; public int V, Mv, Src, Mdl, Qq, N, D; }

        /// <summary>整张 files 表的临时副本：按 k 分成 8 段，每段排好序。</summary>
        private sealed class FileTable
        {
            internal FileRow[][] Parts; internal string[][] Names; internal int Count, WithPrompt; internal bool Complete;
            internal bool TryGet(long k, out FileRow row)
            {
                var a = Parts[(int)(((ulong)k ^ 0x8000000000000000UL) >> 61)];
                int lo = 0, hi = a.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1; long m = a[mid].K;
                    if (m == k) { row = a[mid]; return true; }
                    if (m < k) lo = mid + 1; else hi = mid - 1;
                }
                row = default(FileRow); return false;
            }
        }

        private const string FileCols = "k,t,s,pk,v,mv,src,mdl,qq,n,d";
        private static FileRow ReadFileRow(SqlStmt q)
        {
            return new FileRow { K = q.Long(0), T = q.Long(1), S = q.Long(2), Pk = q.Long(3), V = q.Int(4), Mv = q.Int(5), Src = q.Int(6), Mdl = q.Int(7), Qq = q.Int(8), N = q.Int(9), D = q.Int(10) };
        }

        private static FileTable LoadFileTable(bool withNames)
        {
            var sw = Stopwatch.StartNew();
            var t = new FileTable { Parts = new FileRow[8][], Names = withNames ? new string[8][] : null };
            for (int i = 0; i < 8; i++) { t.Parts[i] = new FileRow[0]; if (withNames) t.Names[i] = new string[0]; }
            t.Complete = IxReadParallel("读取图片索引", 8, (db, lo, hi, i) =>
            {
                var l = new List<FileRow>(1024); int pr = 0; var names = withNames ? new List<string>(1024) : null;
                var q = db.Cached("SELECT " + FileCols + (withNames ? ",f" : "") + " FROM files WHERE k BETWEEN ? AND ? ORDER BY k");
                q.Bind(1, lo).Bind(2, hi);
                while (q.Step()) { var r = ReadFileRow(q); l.Add(r); if (r.Pk != 0) pr++; if (withNames) names.Add(q.Text(11)); }
                Interlocked.Add(ref t.WithPrompt, pr);
                t.Parts[i] = l.ToArray(); if (withNames) t.Names[i] = names.ToArray();
            });
            foreach (var p in t.Parts) t.Count += p.Length;
            if (!withNames) LogInfo("图片索引已读出：" + t.Count + " 条，耗时 " + sw.ElapsedMilliseconds + " ms" + (t.Complete ? "" : "（有一部分没读出来，对应的图会重新解析）"));
            return t;
        }

        // ---------- 单张 ----------
        /// <summary>这条路径记着的参数；没有返回 null。</summary>
        private static CacheEntry CacheGet(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            long k = PathKey(path);
            return IxRead(null, "查图片", db =>
            {
                FileRow r; var ce = CacheRowOf(db, k, out r);
                if (ce != null) ce.p = path;
                return ce;
            });
        }
        private static CacheEntry CacheGet(long k) { FileRow r; return IxRead(null, "查图片", db => CacheRowOf(db, k, out r)); }

        private static CacheEntry CacheRowOf(SqlDb db, long k, out FileRow r)
        {
            var q = db.Cached("SELECT " + FileCols + ",f FROM files WHERE k=?"); q.Bind(1, k);
            r = default(FileRow);
            if (!q.Step()) return null;
            r = ReadFileRow(q);
            var ce = new CacheEntry { p = JoinDir(DirOf(r.D), q.Text(11)), t = r.T, s = r.S, v = r.V, mv = r.Mv, src = SrcOf(r.Src), mdl = StrOf(r.Mdl), qq = StrOf(r.Qq), promptKey = (ulong)r.Pk };
            q.Reset();
            if (r.Pk != 0) ce.pr = PromptOf(db, k) ?? "";
            return ce;
        }
        private static string SrcOf(int id) { return id == 0 ? "none" : StrOf(id); }

        private static string PromptOf(SqlDb db, long k)
        {
            var q = db.Cached("SELECT pr FROM prompts WHERE k=?"); q.Bind(1, k);
            string s = q.Step() ? q.Text(0) : null; q.Reset(); return s;
        }

        /// <summary>键 → 完整路径；没有返回 ""。</summary>
        private static string PathOfKey(long k)
        {
            return IxRead("", "查路径", db =>
            {
                var q = db.Cached("SELECT d, f FROM files WHERE k=?"); q.Bind(1, k);
                string p = q.Step() ? JoinDir(DirOf(q.Int(0)), q.Text(1)) : ""; q.Reset(); return p;
            });
        }

        // ---------- 写 ----------
        /// <summary>把新读出来的参数记进库里（同一条路径的旧结果被替换）。一批一个事务；没写进去返回 false。</summary>
        private static bool AppendCacheEntries(IEnumerable<CacheEntry> entries)
        {
            var list = entries.Where(ce => ce != null && !string.IsNullOrEmpty(ce.p)).ToList();
            if (list.Count == 0) return true;
            var changed = new List<SimChange>(list.Count);
            bool ok = IxWrite("写入图片索引", db =>
            {
                changed.Clear();
                long n = 0; long.TryParse(GetDbMeta(db, "n") ?? "0", out n);
                foreach (var ce in list) changed.Add(PutFileRow(db, ce, ref n));
                SetDbMeta(db, "n", n.ToString());
            });
            if (ok) SimNoteChanged(changed);
            return ok;
        }

        private static SimChange PutFileRow(SqlDb db, CacheEntry ce, ref long n)
        {
            long k = PathKey(ce.p); var ch = new SimChange { K = k };
            long myN, oldPk = 0;
            var q = db.Cached("SELECT t,s,n,pk FROM files WHERE k=?"); q.Bind(1, k);
            if (q.Step()) { ch.Had = true; ch.OldT = q.Long(0); ch.OldS = q.Long(1); myN = q.Long(2); oldPk = q.Long(3); } else myN = ++n;
            q.Reset();
            string pr = ce.pr ?? ""; long pk = pr.Length == 0 ? 0 : (long)PromptKeyOf(ce);
            BindFileRow(db.Cached(PutFileSql), k, DirId(db, DirPart(ce.p)), NamePart(ce.p), ce, string.IsNullOrEmpty(ce.src) || ce.src == "none" ? 0 : StrId(db, ce.src), StrId(db, ce.mdl), StrId(db, ce.qq), pk, myN).Run();
            if (pk != 0) { var p = db.Cached("INSERT OR REPLACE INTO prompts(k,pr) VALUES(?,?)"); p.Bind(1, k).Bind(2, pr); p.Run(); }
            else if (oldPk != 0) { var p = db.Cached("DELETE FROM prompts WHERE k=?"); p.Bind(1, k); p.Run(); }
            return ch;
        }
        private const string PutFileSql = "INSERT OR REPLACE INTO files(k,d,f,t,s,v,mv,src,mdl,qq,pk,n) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)";
        private static SqlStmt BindFileRow(SqlStmt s, long k, int d, string f, CacheEntry ce, int src, int mdl, int qq, long pk, long n)
        {
            return s.Bind(1, k).Bind(2, d).Bind(3, f).Bind(4, ce.t).Bind(5, ce.s).Bind(6, ce.v).Bind(7, src == 0 ? 0 : ce.mv).Bind(8, src).Bind(9, mdl).Bind(10, qq).Bind(11, pk).Bind(12, n);
        }
        private static string DirPart(string p) { int i = p.LastIndexOf('\\'); return i < 0 ? "" : p.Substring(0, i); }
        private static string NamePart(string p) { return p.Substring(p.LastIndexOf('\\') + 1); }

        // ---------- 提示词原文 ----------
        private sealed class PromptSlot { public long K; public string Text; }
        private static readonly PromptSlot[] _promptSlots = new PromptSlot[512]; // 最近用过的：翻一页、点开大图时同一条会要好几次

        private static string LoadPromptText(long k)
        {
            int i = (int)((ulong)k & 511); var c = _promptSlots[i];
            if (c != null && c.K == k) return c.Text;
            string s = IxRead(null, "读提示词", db => PromptOf(db, k));
            if (s != null) _promptSlots[i] = new PromptSlot { K = k, Text = s };
            return s;
        }
        private static void ForgetPromptText(long k) { int i = (int)((ulong)k & 511); var c = _promptSlots[i]; if (c != null && c.K == k) _promptSlots[i] = null; }

        /// <summary>
        /// ImageRecord.prompt 用：从库里取原文。长度对不上（这张图后来重新读过、这条记录还是旧的）或库里没有了，就用内存里的搜索文本拼一份——
        /// 字都在，只是英文变成了小写。
        /// </summary>
        internal static string PromptTextOf(ImageRecord r)
        {
            string s = LoadPromptText(r.promptDb);
            if (s != null && s.Length == r.promptLen) return s;
            string low = r.prompt_lower ?? "";
            return r.neg_start > 0 && r.neg_start <= low.Length ? low.Substring(0, r.neg_start - 1) + (low.Length > 0 && r.neg_start > 1 && low[r.neg_start - 2] != '\n' ? "\n" : "") + "[UC] " + low.Substring(r.neg_start) : low;
        }

        /// <summary>等会儿要在图库的锁里用到这些图的提示词：先在锁外面读好。</summary>
        private static void PrefetchPrompts(IEnumerable<ImageRecord> recs)
        {
            foreach (var r in recs) { if (r == null) continue; if (r.promptDb != 0) LoadPromptText(r.promptDb); var m = MetaOf(r); if (m != null && !ReferenceEquals(m, r) && m.promptDb != 0) LoadPromptText(m.promptDb); }
        }

        /// <summary>
        /// 扫描：命中索引、有提示词的记录，把搜索用的小写文本补上（原文不留在内存里）。want：键 → 记录。
        /// 库里一共 total 条；要的多就把整张表顺着读一遍（几个连接同时），要的少就一条条查。
        /// </summary>
        private static void FillPrompts(Dictionary<long, ImageRecord> want, int total)
        {
            if (want.Count == 0) return;
            if (want.Count < 2000 || want.Count < total / 8)
            {
                System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, want.Count, Math.Max(64, want.Count / 32 + 1)), range =>
                {
                    var part = want.Skip(range.Item1).Take(range.Item2 - range.Item1).ToList();
                    IxRead(false, "读提示词", db => { foreach (var kv in part) SetPromptFromDb(kv.Value, kv.Key, PromptOf(db, kv.Key)); return true; });
                });
                return;
            }
            IxReadParallel("读提示词", 32, (db, lo, hi, i) =>
            {
                var q = db.Cached("SELECT k, pr FROM prompts WHERE k BETWEEN ? AND ?"); q.Bind(1, lo).Bind(2, hi);
                while (q.Step()) { long k = q.Long(0); ImageRecord r; if (want.TryGetValue(k, out r)) SetPromptFromDb(r, k, q.Text(1)); }
            });
        }

        private static void SetPromptFromDb(ImageRecord r, long k, string pr)
        {
            int neg; r.prompt = pr ?? ""; r.prompt_lower = BuildSearchLower(r.prompt, out neg); r.neg_start = neg;
            r.KeepPromptInDb(k);
        }

        // ---------- 按文件夹数 / 删 ----------
        /// <summary>索引里每个文件夹有多少张图（设置页、月份下拉用）。</summary>
        private static List<KeyValuePair<string, int>> FileCountByDir()
        {
            var l = IxRead(new List<KeyValuePair<int, int>>(), "数图片", db =>
            {
                var res = new List<KeyValuePair<int, int>>(); var q = db.Cached("SELECT d, count(*) FROM files GROUP BY d");
                while (q.Step()) res.Add(new KeyValuePair<int, int>(q.Int(0), q.Int(1)));
                return res;
            });
            return l.Select(kv => new KeyValuePair<string, int>(DirOf(kv.Key), kv.Value)).ToList();
        }

        private static List<int> DirIdsUnder(string rootWithSlash)
        {
            var res = new List<int>();
            foreach (var kv in _dirById) if ((kv.Value + "\\").StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase)) res.Add(kv.Key);
            return res;
        }
    }
}
