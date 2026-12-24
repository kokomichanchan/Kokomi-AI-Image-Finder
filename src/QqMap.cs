using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        private static string MergeAndSaveQqMap(Dictionary<string, string> extracted, out int added, out int total)
        {
            int changed;
            return MergeAndSaveQqMap(extracted, out added, out changed, out total);
        }

        /// <summary>把新提取的映射合并进数据库（新值覆盖旧值），一个事务。changed = 已有条目中发送者被改正的数量。</summary>
        private static string MergeAndSaveQqMap(Dictionary<string, string> extracted, out int added, out int changed, out int total)
        {
            int a = 0, c = 0, n = 0;
            bool ok = ArWrite("保存 QQ 映射表", db =>
            {
                a = 0; c = 0;
                foreach (var kv in extracted) { int r = PutQqIn(db, kv.Key.Trim(), (kv.Value ?? "").Trim()); if (r == 1) a++; else if (r == 2) c++; }
                n = (int)db.ScalarLong("SELECT count(*) FROM qqmap");
            });
            _qqMapWriteFailed = !ok; // 没写进去：这批导出文件先不标记为已同步，下次重新解析（审查 D7）
            if (a + c > 0) Interlocked.Increment(ref _qqMapVer);
            added = ok ? a : 0; changed = ok ? c : 0; total = ok ? n : 0;
            return ArchiveDbPath;
        }

        /// <summary>0 = 没变，1 = 新增，2 = 改了。</summary>
        private static int PutQqIn(SqlDb db, string key, string qq)
        {
            long k = UpperKey(key, 0, key.Length);
            var q = db.Cached("SELECT qq FROM qqmap WHERE k=?"); q.Bind(1, k);
            string old = q.Step() ? q.TextOrInt(0) : null; q.Reset();
            if (old == qq) return 0;
            var s = db.Cached("INSERT OR REPLACE INTO qqmap(k,key,qq) VALUES(?,?,?)"); s.Bind(1, k).Bind(2, key).BindTextOrInt(3, qq); s.Run();
            return old == null ? 1 : 2;
        }

        private static bool _qqMapWriteFailed = false;   // 最近一次合并写入失败（调用方据此不标记导出文件为已同步）
        private static bool _qqMapNeedsRebuild = false;  // 映射表损坏后需要全量重新解析（来源档案修复过、没能全部救回来时，DbImport.cs）

        private static int ApplyQqMapToLoadedRecords()
        {
            string folder;
            lock (_stateLock) { folder = _currentFolder; }
            var qqMap = LoadQqMap(folder);
            if (qqMap.Count == 0) return 0;

            var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var changedQq = new List<KeyValuePair<long, string>>();
            int updated = 0;
            lock (_stateLock)
            {
                var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in _records)
                {
                    string mapped = ResolveSenderQq(r.path, emptyChunks, qqMap);
                    if (!string.IsNullOrEmpty(mapped) && mapped != r.sender_qq)
                    {
                        r.sender_qq = mapped;
                        updated++;
                        changedQq.Add(new KeyValuePair<long, string>(PathKey(r.path), mapped));
                    }
                    if (!string.IsNullOrEmpty(r.sender_qq))
                    {
                        int c; qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1;
                    }
                }
                _qqCounts = qqCounts;
            }
            if (changedQq.Count > 0) IxWrite("更新发送者", db =>
            {
                foreach (var kv in changedQq) { var s = db.Cached("UPDATE files SET qq=? WHERE k=?"); s.Bind(1, StrId(db, kv.Value)).Bind(2, kv.Key); s.Run(); }
            });
            return updated;
        }

        /// <summary>整张对照表：键的指纹 → QQ 号。50 万条约 12 MB（以前是字符串字典，66 MB），所以一直留在内存里。</summary>
        private sealed class QqLookup
        {
            private readonly long[] _k; private readonly int[] _v; private readonly int _mask;
            private readonly List<string> _vals = new List<string> { "" };
            private readonly Dictionary<string, int> _ids = new Dictionary<string, int>(StringComparer.Ordinal); private readonly Dictionary<long, int> _nums = new Dictionary<long, int>();
            internal int Count;
            internal QqLookup(int n) { int size = 16; while (size < n * 2L) size *= 2; _k = new long[size]; _v = new int[size]; _mask = size - 1; }
            internal void Put(long k, long qq) { int id; if (!_nums.TryGetValue(qq, out id)) _nums[qq] = id = IdOf(qq.ToString(System.Globalization.CultureInfo.InvariantCulture)); PutId(k, id); }
            internal void Put(long k, string qq) { PutId(k, IdOf(qq)); }
            private int IdOf(string s) { int id; if (!_ids.TryGetValue(s, out id)) { _ids[s] = id = _vals.Count; _vals.Add(string.Intern(s)); } return id; }
            private void PutId(long k, int id)
            {
                int i = (int)k & _mask;
                while (_v[i] != 0 && _k[i] != k) i = (i + 1) & _mask;
                if (_v[i] == 0) Count++;
                _k[i] = k; _v[i] = id;
            }
            internal bool TryGetValue(string key, out string qq)
            {
                qq = null; if (Count == 0) return false;
                long k = UpperKey(key, 0, key.Length); int i = (int)k & _mask;
                while (_v[i] != 0) { if (_k[i] == k) { qq = _vals[_v[i]]; return true; } i = (i + 1) & _mask; }
                return false;
            }
        }

        // 对照表有改动（_qqMapVer）或图库文件夹里那份变了时重读
        private static readonly object _qqMapLock = new object();
        private static string _qqMapSig;
        private static QqLookup _qqMapCached;
        private static int _qqMapVer;

        private static QqLookup LoadQqMap(string folder)
        {
            MergePickedQqMap();
            // 图库文件夹里放了一份的话垫在最下面，数据库里的优先
            string local = ""; long ticks = 0, len = 0;
            try { if (!string.IsNullOrEmpty(folder)) { var fi = new FileInfo(Path.Combine(folder, "qq_map.json")); if (fi.Exists) { local = fi.FullName; ticks = fi.LastWriteTimeUtc.Ticks; len = fi.Length; } } } catch { }
            string sig = _qqMapVer + "|" + local + "|" + ticks + "|" + len;
            lock (_qqMapLock)
            {
                if (_qqMapCached != null && sig == _qqMapSig) return _qqMapCached;
                var sw = Stopwatch.StartNew(); bool failed = false; Dictionary<string, string> extra = null;
                if (local.Length > 0) try { extra = ParseQqMapJson(File.ReadAllText(local, Encoding.UTF8)); } catch (Exception ex) { failed = true; LogError("读取 QQ 映射表失败 " + local, ex); }
                var map = ArRead(null, "读取 QQ 映射表", db =>
                {
                    var m = new QqLookup((int)db.ScalarLong("SELECT count(*) FROM qqmap") + (extra != null ? extra.Count : 0));
                    if (extra != null) foreach (var kv in extra) m.Put(UpperKey(kv.Key, 0, kv.Key.Length), kv.Value);
                    var q = db.Cached("SELECT k,qq FROM qqmap");
                    while (q.Step()) if (q.IsInt(1)) m.Put(q.Long(0), q.Long(1)); else { string v = q.Text(1); if (v.Length > 0) m.Put(q.Long(0), v); }
                    return m;
                });
                if (map == null) { failed = true; map = new QqLookup(0); }
                // 没读全时不记签名：下次用到时重读，而不是整次运行都用不完整的映射
                _qqMapCached = map; _qqMapSig = failed ? null : sig;
                LogInfo("QQ 映射表已载入：" + map.Count + " 条，耗时 " + sw.ElapsedMilliseconds + " ms");
                return map;
            }
        }

        private static Dictionary<string, string> ParseQqMapJson(string text)
        {
            var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
            if (obj == null) throw new InvalidDataException("不是 QQ 映射表");
            var d = new Dictionary<string, string>(obj.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in obj) if (kv.Value != null) { string v = kv.Value.ToString().Trim(); if (v.Length > 0) d[kv.Key.Trim()] = v; }
            return d;
        }

        /// <summary>读用户自己选的那份映射表，只留值是 QQ 号的条目（选成别的 json 时，不把乱码写进自己的对照表）。旧版升级转换和图库文件夹里的那份不筛：里面可能有用户手工填的文字。</summary>
        private static Dictionary<string, string> ReadPickedQqMap(string file, out int skipped)
        {
            var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            skipped = 0;
            foreach (var kv in ParseQqMapJson(File.ReadAllText(file, Encoding.UTF8))) if (PureQqRe.IsMatch(kv.Value)) res[kv.Key] = kv.Value; else skipped++;
            return res;
        }

        /// <summary>刚选好的映射表能不能用；能用返回 null，不能用返回给用户看的原因。</summary>
        private static string CheckPickedQqMap(string file)
        {
            try
            {
                int skipped;
                if (ReadPickedQqMap(file, out skipped).Count > 0) return null;
            }
            catch (IOException ex) { LogError("读取 QQ 映射表失败 " + file, ex); return "这个文件读不出来，可能正被别的程序占用。没有绑定，还是用原来的。"; }
            catch (Exception ex) { LogError("读取 QQ 映射表失败 " + file, ex); }
            return "这个文件不是 QQ 映射表（里面没有「图片 → QQ 号」），没有绑定，还是用原来的。";
        }

        /// <summary>用户自己选过一份 qq_map.json：第一次用、文件变了时合并进数据库（那份文件只读不改）。</summary>
        private static void MergePickedQqMap()
        {
            string p = _config.qq_map_path;
            if (string.IsNullOrEmpty(p)) return;
            try
            {
                var fi = new FileInfo(p); if (!fi.Exists) return;
                string sig = fi.FullName + "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                if (ArRead(sig, "读取 QQ 映射表", db => GetDbMeta(db, "qq_picked")) == sig) return;
                int added, changed, total, skipped;
                MergeAndSaveQqMap(ReadPickedQqMap(p, out skipped), out added, out changed, out total);
                if (!_qqMapWriteFailed) { ArWrite("保存 QQ 映射表", db => SetDbMeta(db, "qq_picked", sig)); LogInfo("选的 QQ 映射表已合并：新增 " + added + "、改正 " + changed + (skipped > 0 ? "，跳过不是 QQ 号的 " + skipped + " 条" : "")); }
            }
            catch (Exception ex) { LogError("读取 QQ 映射表失败 " + p, ex); }
        }

        private static readonly string[] SenderMetaKeys = new string[] { "SenderQQ", "sender_qq", "QQ", "qq" };

        private static string ResolveSenderQq(string filePath, Dictionary<string, string> chunks, QqLookup qqMap)
        {
            string fname = Path.GetFileName(filePath), stem = Path.GetFileNameWithoutExtension(filePath), mapped;
            if (qqMap.TryGetValue(fname, out mapped)) return mapped;
            if (qqMap.TryGetValue(stem, out mapped)) return mapped;
            string md5 = ExtractNtqqMd5Key(filePath);
            if (!string.IsNullOrEmpty(md5) && qqMap.TryGetValue(md5, out mapped)) return mapped;
            if (chunks != null && chunks.Count > 0)
                foreach (string k in SenderMetaKeys) { string mv = GetDict(chunks, k).Trim(); if (!string.IsNullOrEmpty(mv)) return mv; }
            // NTQQ 文件名（32 位 MD5 开头）里不会有 QQ 号：跳过下面三个正则（扫描时 65 万个文件都要走这里）
            if (md5.Length == 32) return "";
            Match m1 = QqExplicitRe.Match(fname); if (m1.Success && !IsLikelyDate(m1.Groups[1].Value)) return m1.Groups[1].Value;
            Match m2 = QqPrefixRe.Match(fname); if (m2.Success && !IsLikelyDate(m2.Groups[1].Value)) return m2.Groups[1].Value;
            string parent = NamePart(DirPart(filePath)); // 不用 Path.GetDirectoryName：路径到 260 个字它就报错
            return (PureQqRe.IsMatch(parent) && !IsLikelyDate(parent)) ? parent : "";
        }
    }
}
