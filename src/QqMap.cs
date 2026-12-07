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

        /// <summary>把新提取的映射合并进 qq_map.json（新值覆盖旧值）。changed = 已有条目中发送者被改正的数量。</summary>
        private static string MergeAndSaveQqMap(Dictionary<string, string> extracted, out int added, out int changed, out int total)
        {
            added = 0; changed = 0;
            _qqMapWriteFailed = false;
            string targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(AppDir, "qq_map.json");
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int rc = LoadDataFile(targetMapPath, "QQ 映射表", delegate(string text)
            {
                var oldObj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (oldObj == null) return false;
                merged.Clear();
                foreach (var kv in oldObj) if (kv.Value != null) merged[kv.Key.Trim()] = kv.Value.ToString().Trim();
                return true;
            });
            if (rc == LoadIoError)
            {
                // 读不出旧映射时绝不能覆盖写（否则会只剩本次新增的条目，丢失全部历史映射）
                _qqMapWriteFailed = true;
                total = 0;
                return targetMapPath;
            }
            if (rc == LoadCorrupt) _qqMapNeedsRebuild = true; // 坏文件已改名保留；下次同步重新解析全部导出文件把映射补全
            foreach (var kv in extracted)
            {
                string old;
                if (!merged.TryGetValue(kv.Key, out old)) added++;
                else if (old != kv.Value) changed++;
                merged[kv.Key] = kv.Value;
            }
            if (added > 0 || changed > 0 || !File.Exists(targetMapPath))
            {
                try
                {
                    WriteTextAtomic(targetMapPath, NewJson().Serialize(merged), false);
                    if (!string.Equals(_config.qq_map_path, targetMapPath, StringComparison.OrdinalIgnoreCase)) { _config.qq_map_path = targetMapPath; SaveConfig(); }
                }
                catch (Exception ex)
                {
                    // 写不进去（被占用 / 磁盘满）：只记日志，不让异常把后台线程连同整个程序带走（审查 D7）
                    _qqMapWriteFailed = true;
                    LogError("保存 QQ 映射表失败 " + targetMapPath, ex);
                }
            }
            total = merged.Count;
            return targetMapPath;
        }

        private static bool _qqMapWriteFailed = false;   // 最近一次合并写入失败（调用方据此不标记导出文件为已同步）
        private static bool _qqMapNeedsRebuild = false;  // 映射表损坏后需要全量重新解析

        private static int ApplyQqMapToLoadedRecords()
        {
            string folder;
            lock (_stateLock) { folder = _currentFolder; }
            var qqMap = LoadQqMap(folder);
            if (qqMap.Count == 0) return 0;

            var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var changedEntries = new List<CacheEntry>();
            int updated = 0;
            lock (_stateLock)
            {
                int curVer = GetTargetCacheVer(_currentStealth, _currentFastAlpha);
                var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int unmatched = 0;
                foreach (var r in _records)
                {
                    string mapped = ResolveSenderQq(r.path, emptyChunks, qqMap);
                    if (!string.IsNullOrEmpty(mapped) && mapped != r.sender_qq)
                    {
                        r.sender_qq = mapped;
                        updated++;
                        changedEntries.Add(new CacheEntry { p = r.path, t = r.mtime, s = r.size, v = curVer, mv = CurrentModelVer, src = r.source, mdl = r.model, pr = r.prompt, qq = mapped });
                    }
                    if (!string.IsNullOrEmpty(r.sender_qq))
                    {
                        int c; qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1;
                    }
                    if (IsUnmatchedAiRecord(r)) unmatched++;
                }
                _qqCounts = qqCounts;
                _unmatchedAiCount = unmatched;
            }
            if (changedEntries.Count > 0) AppendCacheEntries(changedEntries);
            return updated;
        }

        // QQ 映射表缓存：按「路径|修改时间|大小」签名复用上次解析结果（24MB 文件解析约 1 秒），文件变动后自动重读。
        // 返回的字典是共享只读对象，调用方不得修改。
        private static readonly object _qqMapLock = new object();
        private static string _qqMapSig;
        private static Dictionary<string, string> _qqMapCached;

        private static Dictionary<string, string> LoadQqMap(string folder)
        {
            var raw = new List<string> { Path.Combine(AppDir, "qq_map.json") };
            if (!string.IsNullOrEmpty(folder)) raw.Add(Path.Combine(folder, "qq_map.json"));
            if (!string.IsNullOrEmpty(_config.qq_map_path)) raw.Add(_config.qq_map_path);

            // 同一文件常被列两次（默认路径 = 配置路径）：只保留最后一次出现的位置，保持原先「后者覆盖前者」的合并顺序
            var full = new List<string>();
            foreach (string p in raw) { try { full.Add(Path.GetFullPath(p)); } catch { } }
            var candidates = new List<string>();
            for (int i = 0; i < full.Count; i++)
            {
                bool laterDup = false;
                for (int j = i + 1; j < full.Count; j++) if (string.Equals(full[i], full[j], StringComparison.OrdinalIgnoreCase)) { laterDup = true; break; }
                if (!laterDup && File.Exists(full[i])) candidates.Add(full[i]);
            }

            var sig = new StringBuilder();
            foreach (string p in candidates) { try { var fi = new FileInfo(p); sig.Append(p).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('|').Append(fi.Length).Append(';'); } catch { } }
            string sigStr = sig.ToString();

            lock (_qqMapLock)
            {
                if (_qqMapCached != null && sigStr == _qqMapSig) return _qqMapCached;
                var sw = Stopwatch.StartNew();
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                bool anyFailed = false;
                foreach (string p in candidates)
                {
                    try
                    {
                        var obj = NewJson().DeserializeObject(File.ReadAllText(p, Encoding.UTF8)) as IDictionary<string, object>;
                        if (obj != null)
                            foreach (var kv in obj)
                                if (kv.Value != null) { string v = kv.Value.ToString().Trim(); if (!string.IsNullOrEmpty(v)) map[kv.Key.Trim()] = string.Intern(v); } // QQ 号大量重复：共用字符串省内存（审查 P1）
                    }
                    catch (Exception ex) { anyFailed = true; LogError("读取 QQ 映射表失败 " + p, ex); }
                }
                // 有文件没读出来时不记签名：下次用到时重读，而不是整次运行都用不完整的映射
                _qqMapCached = map;
                _qqMapSig = anyFailed ? null : sigStr;
                LogInfo("QQ 映射表已载入：" + map.Count + " 条，来自 " + candidates.Count + " 个文件，耗时 " + sw.ElapsedMilliseconds + " ms");
                return map;
            }
        }

        private static readonly string[] SenderMetaKeys = new string[] { "SenderQQ", "sender_qq", "QQ", "qq" };

        private static string ResolveSenderQq(string filePath, Dictionary<string, string> chunks, Dictionary<string, string> qqMap)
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
            string parent = Path.GetFileName(Path.GetDirectoryName(filePath) ?? "");
            return (PureQqRe.IsMatch(parent) && !IsLikelyDate(parent)) ? parent : "";
        }
    }
}
