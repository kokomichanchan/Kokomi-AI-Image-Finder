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
            // 仅兼容老版带花括号的 {32位HEX}（可跟 _720 等非十六进制后缀）；绝不去除 '-'，避免将 RFC-4122 UUID 误判为 NTQQ MD5
            if (filePath[start] == '{' && end - start >= 34 && filePath[start + 33] == '}' && IsHex32At(filePath, start + 1, start + 33))
                return LowerHex(filePath, start + 1);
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

        /// <summary>识别路径所属 QQ 数据目录类型（pic / file / dataline），非 QQ 数据目录一律返回 folder。</summary>
        private static string GetQqRootKind(string filePath)
        {
            int subStart;
            return GetQqRootKindAndSubpathStart(filePath, out subStart);
        }

        private static string GetQqRootKindAndSubpathStart(string filePath, out int subpathStart)
        {
            subpathStart = -1;
            if (string.IsNullOrEmpty(filePath)) return "folder";
            int len = filePath.Length;
            int i = 0;
            while (i < len)
            {
                while (i < len && (filePath[i] == '/' || filePath[i] == '\\')) i++;
                if (i >= len) break;
                int segStart = i;
                while (i < len && filePath[i] != '/' && filePath[i] != '\\') i++;
                int segLen = i - segStart;
                if (segLen == 7 && string.Compare(filePath, segStart, "nt_data", 0, 7, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    int next = i;
                    while (next < len && (filePath[next] == '/' || filePath[next] == '\\')) next++;
                    if (next >= len) break;
                    int nextEnd = next;
                    while (nextEnd < len && filePath[nextEnd] != '/' && filePath[nextEnd] != '\\') nextEnd++;
                    int nextLen = nextEnd - next;
                    if (nextLen == 3 && string.Compare(filePath, next, "Pic", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        subpathStart = nextEnd;
                        return "pic";
                    }
                    if (nextLen == 4 && string.Compare(filePath, next, "File", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        subpathStart = nextEnd;
                        return "file";
                    }
                    if (nextLen == 8 && string.Compare(filePath, next, "dataline", 0, 8, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        subpathStart = nextEnd;
                        return "dataline";
                    }
                }
            }
            return "folder";
        }

        /// <summary>从后往前找 QQ 子目录内的 Ori / Thumb（dataline 下为 .thumb）；普通文件夹仅在含合法 NTQQ MD5 时做去重优先级比较。</summary>
        private static int GetPathOriginTier(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return 2;
            int subStart;
            string rootKind = GetQqRootKindAndSubpathStart(filePath, out subStart);
            if (rootKind == "folder")
            {
                if (string.IsNullOrEmpty(ExtractNtqqMd5Key(filePath))) return 2;
                subStart = 0;
            }
            int end = Math.Max(filePath.LastIndexOf('\\'), filePath.LastIndexOf('/')); // 文件名前的分隔符
            while (end > subStart)
            {
                int prev = Math.Max(filePath.LastIndexOf('\\', end - 1), filePath.LastIndexOf('/', end - 1));
                if (prev < subStart && rootKind != "folder") prev = subStart - 1;
                int len = end - prev - 1;
                if (rootKind == "dataline")
                {
                    if ((len == 6 && string.Compare(filePath, prev + 1, ".thumb", 0, 6, StringComparison.OrdinalIgnoreCase) == 0) ||
                        (len == 5 && string.Compare(filePath, prev + 1, "Thumb", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)) return 1;
                }
                else
                {
                    if (len == 3 && string.Compare(filePath, prev + 1, "Ori", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) return 3;
                    if (len == 5 && string.Compare(filePath, prev + 1, "Thumb", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return 1;
                }
                if (prev < 0) break;
                end = prev;
            }
            return 2;
        }

        private static string GetOriginTag(string filePath)
        {
            if (GetQqRootKind(filePath) == "folder") return "";
            int tier = GetPathOriginTier(filePath);
            return tier == 3 ? "ori" : (tier == 1 ? "thumb" : "");
        }

        private static bool FindNtDataSegmentEnd(string path, out int ntDataEnd)
        {
            ntDataEnd = -1;
            if (string.IsNullOrEmpty(path)) return false;
            int len = path.Length;
            int i = 0;
            while (i < len)
            {
                while (i < len && (path[i] == '/' || path[i] == '\\')) i++;
                if (i >= len) break;
                int segStart = i;
                while (i < len && path[i] != '/' && path[i] != '\\') i++;
                if (i - segStart == 7 && string.Compare(path, segStart, "nt_data", 0, 7, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    ntDataEnd = i;
                    return true;
                }
            }
            return false;
        }

        private static bool IsTempOrBlockedQqSegment(string path, int start, int len, bool allowDotThumb)
        {
            if (len <= 0) return false;
            if (len == 4 && string.Compare(path, start, ".tmp", 0, 4, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (len == 3 && string.Compare(path, start, "tmp", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (len == 4 && string.Compare(path, start, "temp", 0, 4, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (len == 9 && string.Compare(path, start, "ThumbTemp", 0, 9, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (len == 5 && string.Compare(path, start, "cache", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (len == 6 && string.Compare(path, start, ".cache", 0, 6, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (path[start] == '.')
            {
                if (allowDotThumb && len == 6 && string.Compare(path, start, ".thumb", 0, 6, StringComparison.OrdinalIgnoreCase) == 0)
                    return false;
                return true;
            }
            return false;
        }

        /// <summary>扫描与监控共用的 QQ 目录白名单：nt_data 下仅允许 Pic/File/dataline；File 下仅 Ori/Thumb 子树（跳过 ThumbTemp）；dataline 跳过 .tmp/temp。</summary>
        private static bool IsQqDirectoryWhitelisted(string dirPath)
        {
            int ntEnd;
            if (!FindNtDataSegmentEnd(dirPath, out ntEnd)) return true;
            int len = dirPath.Length;
            while (len > ntEnd && (dirPath[len - 1] == '/' || dirPath[len - 1] == '\\')) len--;
            if (len <= ntEnd) return true; // nt_data 本体

            int i = ntEnd;
            while (i < len && (dirPath[i] == '/' || dirPath[i] == '\\')) i++;
            if (i >= len) return true;
            int seg1Start = i;
            while (i < len && dirPath[i] != '/' && dirPath[i] != '\\') i++;
            int seg1Len = i - seg1Start;

            bool isPic = seg1Len == 3 && string.Compare(dirPath, seg1Start, "Pic", 0, 3, StringComparison.OrdinalIgnoreCase) == 0;
            bool isFile = !isPic && seg1Len == 4 && string.Compare(dirPath, seg1Start, "File", 0, 4, StringComparison.OrdinalIgnoreCase) == 0;
            bool isDataline = !isPic && !isFile && seg1Len == 8 && string.Compare(dirPath, seg1Start, "dataline", 0, 8, StringComparison.OrdinalIgnoreCase) == 0;
            if (!isPic && !isFile && !isDataline) return false; // 跳过 nt_db / Emoji 等无关目录

            if (i >= len) return true; // nt_data/Pic、nt_data/File、nt_data/dataline 根目录
            if (isPic) return true;

            int segIdx = 2;
            while (i < len)
            {
                while (i < len && (dirPath[i] == '/' || dirPath[i] == '\\')) i++;
                if (i >= len) break;
                int s = i;
                while (i < len && dirPath[i] != '/' && dirPath[i] != '\\') i++;
                int sl = i - s;
                if (isFile)
                {
                    if (segIdx == 2)
                    {
                        bool okSub = (sl == 3 && string.Compare(dirPath, s, "Ori", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
                            || (sl == 5 && string.Compare(dirPath, s, "Thumb", 0, 5, StringComparison.OrdinalIgnoreCase) == 0);
                        if (!okSub) return false;
                    }
                    else if (IsTempOrBlockedQqSegment(dirPath, s, sl, false)) return false;
                }
                else // dataline
                {
                    if (IsTempOrBlockedQqSegment(dirPath, s, sl, true)) return false;
                }
                segIdx++;
            }
            return true;
        }

        /// <summary>扫描与监控共用的 QQ 文件路径白名单：nt_data/File 下必须位于 Ori/Thumb 内，dataline/Pic 遵循目录白名单。</summary>
        private static bool IsQqFilePathWhitelisted(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            int slash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
            if (slash <= 0) return true;
            string dir = filePath.Substring(0, slash);
            int ntEnd;
            if (!FindNtDataSegmentEnd(dir, out ntEnd)) return true;
            if (dir.Length <= ntEnd) return false; // nt_data 根目录下的散落文件不纳入

            int i = ntEnd;
            while (i < dir.Length && (dir[i] == '/' || dir[i] == '\\')) i++;
            if (i >= dir.Length) return false;
            int seg1Start = i;
            while (i < dir.Length && dir[i] != '/' && dir[i] != '\\') i++;
            int seg1Len = i - seg1Start;
            bool isFile = seg1Len == 4 && string.Compare(dir, seg1Start, "File", 0, 4, StringComparison.OrdinalIgnoreCase) == 0;
            if (isFile)
            {
                while (i < dir.Length && (dir[i] == '/' || dir[i] == '\\')) i++;
                if (i >= dir.Length) return false; // nt_data/File 根目录下的散落文件（未进 Ori/Thumb）
            }
            return IsQqDirectoryWhitelisted(dir);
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
            bool cPr = !string.IsNullOrEmpty(cand.prompt);
            bool bPr = !string.IsNullOrEmpty(best.prompt);
            if (cPr != bPr) return cPr;
            int t1 = GetPathOriginTier(cand.path), t2 = GetPathOriginTier(best.path);
            if (t1 != t2) return t1 > t2;
            if (cand.size != best.size) return cand.size > best.size;
            int r1 = GetThumbResolutionScore(cand.path), r2 = GetThumbResolutionScore(best.path);
            if (r1 != r2) return r1 > r2;
            int e1 = GetExtPriority(Path.GetExtension(cand.path)), e2 = GetExtPriority(Path.GetExtension(best.path));
            if (e1 != e2) return e1 > e2;
            long d1 = DisplayTimeOf(cand), d2 = DisplayTimeOf(best);
            return d1 != d2 ? d1 > d2 : cand.mtime > best.mtime;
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
            // 按显示时间新→旧（先取出时间再排，v3.3）
            var arr = merged.ToArray();
            var keys = new long[arr.Length];
            for (int i = 0; i < arr.Length; i++) keys[i] = -DisplayTimeOf(arr[i]);
            Array.Sort(keys, arr);
            return new List<ImageRecord>(arr);
        }
    }
}
