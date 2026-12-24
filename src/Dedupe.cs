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
        // === NTQQ Ori + Thumb 元数据优先无损去重与 MD5 提取 ===
        // 2026-12-02：扫描时 65 万个文件每个都要算几次，改成手写判断（结果与原正则 ^[0-9a-f]{32}(?:$|[^0-9a-f]) 相同），不再走正则
        private static string ExtractNtqqMd5Key(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return "";
            int slash = Math.Max(filePath.LastIndexOf('\\'), filePath.LastIndexOf('/'));
            int start = slash + 1;
            int dot = filePath.LastIndexOf('.');
            int end = dot > start ? dot : filePath.Length; // 文件名去扩展名的部分 [start, end)
            if (end - start < 32) return "";
            if (IsHex32At(filePath, start, end)) return LowerHex(filePath, start);
            string stem = filePath.Substring(start, end - start);
            if (stem.IndexOf('{') < 0 && stem.IndexOf('}') < 0 && stem.IndexOf('-') < 0) return "";
            string compact = stem.Replace("{", "").Replace("}", "").Replace("-", "");
            if (compact.Length >= 32 && IsHex32At(compact, 0, compact.Length)) return LowerHex(compact, 0);
            return "";
        }

        private static bool IsHexChar(char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'); }

        /// <summary>s[start..start+32) 全是十六进制，且第 33 个字符（若在 end 之前）不是十六进制。</summary>
        private static bool IsHex32At(string s, int start, int end)
        {
            if (end - start < 32) return false;
            for (int i = start; i < start + 32; i++) if (!IsHexChar(s[i])) return false;
            return start + 32 >= end || !IsHexChar(s[start + 32]);
        }

        private static string LowerHex(string s, int start)
        {
            bool lower = true;
            for (int i = start; i < start + 32; i++) { char c = s[i]; if (c >= 'A' && c <= 'F') { lower = false; break; } }
            string sub = s.Substring(start, 32);
            return lower ? sub : sub.ToLowerInvariant();
        }

        /// <summary>从后往前找最近的 Ori / Thumb 目录名（不再整段 Split）。</summary>
        private static int GetPathOriginTier(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return 2;
            int end = Math.Max(filePath.LastIndexOf('\\'), filePath.LastIndexOf('/')); // 文件名前的分隔符
            while (end > 0)
            {
                int prev = Math.Max(filePath.LastIndexOf('\\', end - 1), filePath.LastIndexOf('/', end - 1));
                int len = end - prev - 1;
                if (len == 3 && string.Compare(filePath, prev + 1, "Ori", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) return 3;
                if (len == 5 && string.Compare(filePath, prev + 1, "Thumb", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return 1;
                if (prev < 0) break;
                end = prev;
            }
            return 2;
        }

        private static string GetOriginTag(string filePath)
        {
            int tier = GetPathOriginTier(filePath);
            return tier == 3 ? "ori" : (tier == 1 ? "thumb" : "");
        }

        private static int GetThumbResolutionScore(string filePath)
        {
            string stem = Path.GetFileNameWithoutExtension(filePath) ?? "";
            if (stem.Length == 32) return 200000;
            Match m = ThumbSuffixNumRe.Match(stem);
            if (m.Success)
            {
                int n;
                if (int.TryParse(m.Groups[1].Value, out n)) return n == 0 ? 100000 : n;
            }
            return stem.EndsWith("_0", StringComparison.Ordinal) ? 100000 : 0;
        }

        private static int GetExtPriority(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return 0;
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) return 3;
            if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)) return 2;
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)) return 1;
            return 0;
        }

        private static bool IsBetterImageRecord(ImageRecord cand, ImageRecord best)
        {
            bool cAi = !string.IsNullOrEmpty(cand.source) && cand.source != "none";
            bool bAi = !string.IsNullOrEmpty(best.source) && best.source != "none";
            if (cAi != bAi) return cAi;
            bool cPr = cand.promptLen > 0;
            bool bPr = best.promptLen > 0;
            if (cPr != bPr) return cPr;
            int t1 = GetPathOriginTier(cand.path), t2 = GetPathOriginTier(best.path);
            if (t1 != t2) return t1 > t2;
            if (cand.size != best.size) return cand.size > best.size;
            int r1 = GetThumbResolutionScore(cand.path), r2 = GetThumbResolutionScore(best.path);
            if (r1 != r2) return r1 > r2;
            int e1 = GetExtPriority(Path.GetExtension(cand.path)), e2 = GetExtPriority(Path.GetExtension(best.path));
            if (e1 != e2) return e1 > e2;
            return cand.mtime > best.mtime;
        }

        private static List<ImageRecord> DeduplicateImageRecords(IEnumerable<ImageRecord> rawRecords, out int skippedDuplicates)
        {
            skippedDuplicates = 0;
            // MD5 键都是 ExtractNtqqMd5Key 转好的小写十六进制：用区分大小写的比较就行（比忽略大小写快，v3.3）
            var bestByMd5 = new Dictionary<string, ImageRecord>(StringComparer.Ordinal);
            var nonMd5List = new List<ImageRecord>();
            foreach (var r in rawRecords)
            {
                if (r == null) continue;
                string md5 = !string.IsNullOrEmpty(r.md5) ? r.md5 : ExtractNtqqMd5Key(r.path);
                if (string.IsNullOrEmpty(md5)) { nonMd5List.Add(r); continue; }
                ImageRecord existing;
                if (!bestByMd5.TryGetValue(md5, out existing)) bestByMd5[md5] = r;
                else
                {
                    skippedDuplicates++;
                    if (IsBetterImageRecord(r, existing))
                    {
                        if (string.IsNullOrEmpty(r.sender_qq) && !string.IsNullOrEmpty(existing.sender_qq)) r.sender_qq = existing.sender_qq;
                        bestByMd5[md5] = r;
                    }
                    else if (string.IsNullOrEmpty(existing.sender_qq) && !string.IsNullOrEmpty(r.sender_qq))
                    {
                        existing.sender_qq = r.sender_qq;
                    }
                }
            }
            var merged = new List<ImageRecord>(bestByMd5.Count + nonMd5List.Count);
            merged.AddRange(bestByMd5.Values);
            merged.AddRange(nonMd5List);
            // 按修改时间新→旧（先取出时间再排，v3.3）
            var arr = merged.ToArray();
            var keys = new long[arr.Length];
            for (int i = 0; i < arr.Length; i++) keys[i] = -arr[i].mtime;
            Array.Sort(keys, arr);
            return new List<ImageRecord>(arr);
        }
    }
}
