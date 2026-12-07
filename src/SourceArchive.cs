using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 图片来源档案（2026-12）===
    // image_sources.tsv ：每张图（按 MD5）出现过的每一次：谁发的、在哪个群、什么时间、是直接发送 / 被引用 / 合并转发里出现
    // qq_people.json    ：QQ 名录（昵称、各群的群名片、首次 / 最近出现时间）
    // qq_groups.json    ：群名录（群号 → 群名）
    // 规则：同一条消息重复导入只记一次；不覆盖历史，显示谁由解析规则决定（首发者优先）。
    // 旧的 qq_map.json 保留为后备：档案里查不到的图仍按旧映射显示发送者（标记为「旧映射」）。
    internal static partial class Program
    {
        private struct Sighting
        {
            public long Qq;        // 图片的发送者：直接发送 = 发消息的人；被引用 = 被引用消息的原发送者；合并转发 = 转发记录里的原作者
            public long Group;     // 在哪个群里看到（私聊为 0，好友私聊 <= -2）
            public long Time;      // Unix 秒（被引用时为原消息时间）
            public char Kind;      // 'd' 直接发送 / 'q' 被引用 / 'f' 出现在合并转发里
            public long Actor;     // 引用者 / 转发者（直接发送为 0）
            public string MsgId;   // 外层/内层消息 ID
            public long FileSize;  // 仅 type == "file" 导出时记录的字节数（0 = 未指定）
            public string FileExt; // 仅 type == "file" 导出时记录的扩展名（如 ".png"，空 = 不限制）
            public long SelfUin;   // 本条记录所属当前登录账号 QQ（0 = 未知/旧数据）
            public string ElemPath;// 消息元素路径（如 e0、e0/p0、e1/m0/e0）
        }

        private sealed class PersonInfo
        {
            public string Nick = "";
            public readonly Dictionary<long, string> Cards = new Dictionary<long, string>();
            public long First, Last;
        }

        private sealed class GroupInfo { public string Name = ""; public long Last; }

        private const string SourceArchiveVersion = "1";
        private const string SourceArchiveVersionKey = "__source_archive_version";
        private static readonly object _srcLock = new object();
        private static Dictionary<string, List<Sighting>> _srcByMd5;
        private static HashSet<long> _srcKeys;
        private static Dictionary<long, PersonInfo> _people;
        private static Dictionary<long, GroupInfo> _groups;
        private static readonly Regex QceFileGroupRe = new Regex(@"^(group|friend|private|c2c)_(.*)_(\d{5,12})_\d{8}_\d+(?:\.(?:jsonl?|html?|txt|csv))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> ImageFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".jfif" };

        private static string SourcesTsvPath { get { return Path.Combine(AppDir, "image_sources.tsv"); } }
        private static string PeoplePath { get { return Path.Combine(AppDir, "qq_people.json"); } }
        private static string GroupsPath { get { return Path.Combine(AppDir, "qq_groups.json"); } }

        // ---------- 载入 ----------
        private static void EnsureDirectoriesLoadedLocked() { EnsureSourcesLoadedLocked(); }
        private static void EnsureSourceImportKeysLocked() { EnsureSourcesLoadedLocked(); }
        private static void ReleaseSourceImportKeys() { }

        private static void EnsureSourcesLoadedLocked()
        {
            if (_srcByMd5 != null) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var byMd5 = new Dictionary<string, List<Sighting>>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<long>();
            int rows = 0, bad = 0;
            if (File.Exists(SourcesTsvPath))
            {
                try
                {
                    foreach (string line in File.ReadLines(SourcesTsvPath, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] c = line.Split('\t');
                        long qq, g, t, a;
                        if (c.Length < 7 || c[0].Length != 32 || c[4].Length != 1 || !long.TryParse(c[1], out qq) || !long.TryParse(c[2], out g) || !long.TryParse(c[3], out t) || !long.TryParse(c[5], out a)) { bad++; continue; }
                        string md5 = c[0].ToLowerInvariant();
                        char kind = c[4][0];
                        string msgId = c[6] ?? "";
                        long fileSize = 0;
                        string fileExt = "";
                        long selfUin = 0;
                        string elemPath = "";
                        if (c.Length >= 8) long.TryParse(c[7], out fileSize);
                        if (c.Length >= 9 && !string.IsNullOrEmpty(c[8])) fileExt = c[8].Trim().ToLowerInvariant();
                        if (c.Length >= 10) long.TryParse(c[9], out selfUin);
                        if (c.Length >= 11 && !string.IsNullOrEmpty(c[10])) elemPath = c[10].Trim();
                        var s = new Sighting
                        {
                            Qq = qq,
                            Group = g,
                            Time = t,
                            Kind = kind,
                            Actor = a,
                            MsgId = msgId,
                            FileSize = fileSize > 0 ? fileSize : 0,
                            FileExt = fileExt,
                            SelfUin = selfUin > 0 ? selfUin : 0,
                            ElemPath = elemPath
                        };
                        if (!keys.Add(SightingKey(md5, g, msgId, kind, qq, a, s.SelfUin, elemPath))) continue;
                        AddSightingToIndex(byMd5, md5, s);
                        rows++;
                    }
                }
                catch (Exception ex) { LogError("读取图片来源档案失败", ex); }
            }
            _srcByMd5 = byMd5;
            _srcKeys = keys;
            _people = LoadPeople();
            _groups = LoadGroups();
            LogInfo(string.Format("图片来源档案已载入：{0} 条出现记录，{1} 张图，{2} 个 QQ，{3} 个群{4}，耗时 {5} ms",
                rows, byMd5.Count, _people.Count, _groups.Count, bad > 0 ? "（跳过损坏行 " + bad + "）" : "", sw.ElapsedMilliseconds));
        }

        private static void AddSightingToIndex(Dictionary<string, List<Sighting>> byMd5, string md5, Sighting s)
        {
            List<Sighting> list;
            if (!byMd5.TryGetValue(md5, out list)) byMd5[md5] = list = new List<Sighting>(2);
            list.Add(s);
        }

        /// <summary>出现记录去重键（64 位 FNV-1a）：同一账号、同一群、同一消息路径下的同一张图只记一次。</summary>
        private static long SightingKey(string md5, long group, string msgId, char kind, long qq, long actor, long selfUin, string elemPath)
        {
            string s = (md5 ?? "").ToLowerInvariant() + "|" + group.ToString(CultureInfo.InvariantCulture) + "|" + (msgId ?? "") + "|" + kind + "|" + qq.ToString(CultureInfo.InvariantCulture) + "|" + actor.ToString(CultureInfo.InvariantCulture) + "|" + selfUin.ToString(CultureInfo.InvariantCulture) + "|" + (elemPath ?? "");
            ulong h = 14695981039346656037UL;
            foreach (char ch in s) { h ^= ch; h *= 1099511628211UL; }
            return (long)h;
        }

        // 名录读不了（被占用）时本次运行不写名录，免得用空表覆盖全部昵称 / 群名片（审查 D6）
        private static bool _directoriesWriteBlocked = false;
        private static bool _directoriesDirty = false;
        private static DateTime _directoriesSavedAt = DateTime.MinValue;

        private static Dictionary<long, PersonInfo> LoadPeople()
        {
            var res = new Dictionary<long, PersonInfo>();
            int rc = LoadDataFile(PeoplePath, "QQ 名录", delegate(string text)
            {
                var root = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (root == null) return false;
                res.Clear();
                var people = JGet(root, "people") as IDictionary<string, object>;
                if (people != null)
                    foreach (var kv in people)
                    {
                        long qq; var d = kv.Value as IDictionary<string, object>;
                        if (!long.TryParse(kv.Key, out qq) || d == null) continue;
                        var p = new PersonInfo { Nick = JStr(d, "nick") };
                        long.TryParse(JStr(d, "first"), out p.First);
                        long.TryParse(JStr(d, "last"), out p.Last);
                        var cards = JGet(d, "cards") as IDictionary<string, object>;
                        if (cards != null) foreach (var c in cards) { long g; if (long.TryParse(c.Key, out g)) p.Cards[g] = ToInvariantString(c.Value); }
                        res[qq] = p;
                    }
                return true;
            });
            if (rc == LoadIoError) { _directoriesWriteBlocked = true; AddDataWarning("people", "QQ 名录文件暂时读不了，本次不显示昵称 / 群名片，也不会保存名录（不影响图片来源档案）。"); }
            return res;
        }

        private static Dictionary<long, GroupInfo> LoadGroups()
        {
            var res = new Dictionary<long, GroupInfo>();
            int rc = LoadDataFile(GroupsPath, "群名录", delegate(string text)
            {
                var root = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (root == null) return false;
                res.Clear();
                var groups = JGet(root, "groups") as IDictionary<string, object>;
                if (groups != null)
                    foreach (var kv in groups)
                    {
                        long g; var d = kv.Value as IDictionary<string, object>;
                        if (!long.TryParse(kv.Key, out g) || d == null) continue;
                        var gi = new GroupInfo { Name = JStr(d, "name") };
                        long.TryParse(JStr(d, "last"), out gi.Last);
                        res[g] = gi;
                    }
                return true;
            });
            if (rc == LoadIoError) { _directoriesWriteBlocked = true; AddDataWarning("groups", "群名录文件暂时读不了，本次群名显示为群号，也不会保存名录。"); }
            return res;
        }

        private static void SaveDirectoriesLocked()
        {
            if (_directoriesWriteBlocked) return;
            try
            {
                var people = new Dictionary<string, object>();
                foreach (var kv in _people)
                {
                    var cards = new Dictionary<string, object>();
                    foreach (var c in kv.Value.Cards) cards[c.Key.ToString(CultureInfo.InvariantCulture)] = c.Value;
                    people[kv.Key.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object> { { "nick", kv.Value.Nick }, { "cards", cards }, { "first", kv.Value.First }, { "last", kv.Value.Last } };
                }
                WriteTextAtomic(PeoplePath, NewJson().Serialize(new Dictionary<string, object> { { "version", 1 }, { "people", people } }), true);
                var groups = new Dictionary<string, object>();
                foreach (var kv in _groups) groups[kv.Key.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object> { { "name", kv.Value.Name }, { "last", kv.Value.Last } };
                WriteTextAtomic(GroupsPath, NewJson().Serialize(new Dictionary<string, object> { { "version", 1 }, { "groups", groups } }), true);
                _directoriesDirty = false;
                _directoriesSavedAt = DateTime.UtcNow;
            }
            catch (Exception ex) { LogError("保存 QQ / 群名录失败", ex); }
        }

        /// <summary>名录有改动时保存。force = false 时 30 秒内最多存一次（全量重建时每份导出都改名录，以前每份都重写一次，审查 P9）。</summary>
        private static void FlushDirectoriesIfDirty(bool force)
        {
            lock (_srcLock)
            {
                if (!_directoriesDirty || _people == null) return;
                if (!force && (DateTime.UtcNow - _directoriesSavedAt).TotalSeconds < 30) return;
                SaveDirectoriesLocked();
            }
        }

        // ---------- 来源档案追加失败时的补写队列（审查 D8） ----------
        private static readonly List<string> _srcPendingRows = new List<string>();

        private static int SourcePendingRowCount() { lock (_srcLock) { return _srcPendingRows.Count; } }

        /// <summary>把行追加进 image_sources.tsv；失败时留在补写队列里，之后由后台定时器 / 下一次导入 / 退出时重试。调用方持有 _srcLock。</summary>
        private static bool AppendSourceRowsLocked(List<string> rows)
        {
            int newCount = rows != null ? rows.Count : 0;
            if (newCount > 0) _srcPendingRows.AddRange(rows);
            if (_srcPendingRows.Count == 0) return true;
            try
            {
                bool exists = File.Exists(SourcesTsvPath);
                bool needNewline = exists && !EndsWithNewline(SourcesTsvPath);
                using (var sw = new StreamWriter(SourcesTsvPath, true, new UTF8Encoding(false)))
                {
                    if (needNewline) sw.WriteLine();
                    if (!exists) sw.WriteLine("#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id\tfile_size\tfile_ext\tself_uin\telem_path");
                    foreach (string row in _srcPendingRows) sw.WriteLine(row);
                }
                if (_srcPendingRows.Count > newCount) LogInfo("来源档案补写成功：" + _srcPendingRows.Count + " 行");
                _srcPendingRows.Clear();
                ClearDataWarning("sources");
                return true;
            }
            catch (Exception ex)
            {
                LogError("写入图片来源档案失败（" + _srcPendingRows.Count + " 行留在内存，稍后重试）", ex);
                AddDataWarning("sources", "图片来源档案（image_sources.tsv）暂时写不进去，可能被 Excel 等程序打开了；新记录先保存在内存里，关闭占用它的程序后会自动补写。");
                return false;
            }
        }

        private static void RetryPendingSourceRows()
        {
            lock (_srcLock) { if (_srcPendingRows.Count > 0) AppendSourceRowsLocked(null); }
        }

        private static void FlushSourceArchiveOnExit(int timeoutMs)
        {
            bool got = false;
            try
            {
                got = System.Threading.Monitor.TryEnter(_srcLock, timeoutMs);
                if (!got) { LogWarn("退出时来源档案正忙，跳过补写"); return; }
                if (_srcPendingRows.Count > 0) AppendSourceRowsLocked(null);
                if (_directoriesDirty && _people != null) SaveDirectoriesLocked();
            }
            catch (Exception ex) { LogError("退出时保存来源档案", ex); }
            finally { if (got) System.Threading.Monitor.Exit(_srcLock); }
        }

        // ---------- 导入（由流式 / 逐行解析 QCE 导出时调用） ----------
        private struct BufferedPerson
        {
            public long Qq;
            public string Name;
            public string Nick;
            public long Time;
            public bool Weak;
        }

        private struct BufferedSighting
        {
            public string Md5;
            public long Qq;
            public long Time;
            public char Kind;
            public long Actor;
            public string MsgId;
            public long FileSize;
            public string FileExt;
            public long SelfUin;
            public string ElemPath;
        }

        private sealed class SourceImport
        {
            public long Group;
            public string GroupName = "";
            public bool IsGroup = true;
            public long SelfUin;
            public readonly List<string> NewRows = new List<string>();
            public readonly List<BufferedPerson> BufferedPeople = new List<BufferedPerson>();
            public readonly List<BufferedSighting> BufferedSightings = new List<BufferedSighting>();
            public int Messages;
            public int MsgSeq;
        }

        private static long DmPeerHashId(string uid)
        {
            ulong h = 2166136261U;
            foreach (char ch in uid) { h ^= ch; h *= 16777619U; }
            return -1000000000000L - (long)(h & 0x7FFFFFFFU);
        }

        private static SourceImport BeginSourceImport(string filePath)
        {
            var ctx = new SourceImport();
            var m = QceFileGroupRe.Match(Path.GetFileName(filePath));
            if (m.Success)
            {
                ctx.IsGroup = m.Groups[1].Value.Equals("group", StringComparison.OrdinalIgnoreCase);
                long p;
                if (long.TryParse(m.Groups[3].Value, out p))
                {
                    if (ctx.IsGroup && p > 0) { ctx.Group = p; ctx.GroupName = m.Groups[2].Value; }
                    else if (!ctx.IsGroup && p >= 2) { ctx.Group = -p; ctx.GroupName = m.Groups[2].Value; }
                }
            }
            return ctx;
        }

        /// <summary>QCE 导出头部的 "chatInfo":{...} 行：取群名、群号（peerUid）与会话类型。</summary>
        private static void SourceImportChatInfo(SourceImport ctx, IDictionary<string, object> chatInfo)
        {
            if (ctx == null || chatInfo == null) return;
            SourceImportSetChatInfo(
                ctx,
                JStr(chatInfo, "type"),
                JStr(chatInfo, "peerUid"),
                JStr(chatInfo, "peerUin"),
                JStr(chatInfo, "groupId"),
                JStr(chatInfo, "groupCode"),
                JStr(chatInfo, "uin"),
                JStr(chatInfo, "name"),
                JStr(chatInfo, "groupName"),
                FirstNonEmpty(JStr(chatInfo, "selfUin"), JStr(chatInfo, "self_uin"), JStr(chatInfo, "account"))
            );
        }

        private static void SourceImportSetChatInfo(
            SourceImport ctx,
            string type,
            string peerUid,
            string peerUin,
            string groupId,
            string groupCode,
            string uin,
            string name,
            string groupName,
            string selfUinRaw)
        {
            if (ctx == null) return;
            if (!string.IsNullOrEmpty(type)) ctx.IsGroup = type.Equals("group", StringComparison.OrdinalIgnoreCase);
            if (ctx.IsGroup)
            {
                long g;
                if (long.TryParse(FirstNonEmpty(peerUid ?? "", groupId ?? "", groupCode ?? "", peerUin ?? ""), out g) && g > 0)
                    ctx.Group = g;
            }
            else
            {
                string rawUid = peerUid ?? "";
                string rawUin = FirstNonEmpty(peerUin ?? "", uin ?? "", rawUid);
                long p;
                if (long.TryParse(rawUin, out p) && p >= 2) ctx.Group = -p;
                else if (rawUid.Length > 0) ctx.Group = DmPeerHashId(rawUid);
                else ctx.Group = 0;
            }
            ctx.GroupName = FirstNonEmpty(name ?? "", groupName ?? "", ctx.GroupName);
            SourceImportSetSelfUin(ctx, selfUinRaw);
        }

        private static void SourceImportSetSelfUin(SourceImport ctx, string rawSelfUin)
        {
            if (ctx == null || string.IsNullOrEmpty(rawSelfUin)) return;
            long su;
            if (long.TryParse(rawSelfUin.Trim(), out su) && su > 0) ctx.SelfUin = su;
        }

        private static long ParseTimestampOrTime(string timestampRaw, string timeStr)
        {
            long t;
            if (!string.IsNullOrEmpty(timestampRaw) && long.TryParse(timestampRaw.Trim(), out t) && t > 0)
                return t > 100000000000L ? t / 1000 : t;
            DateTime dt;
            if (!string.IsNullOrEmpty(timeStr) && DateTime.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                return (long)(dt - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return 0;
        }

        private static long ParseMsgTime(IDictionary<string, object> msg)
        {
            return ParseTimestampOrTime(ToInvariantString(JGet(msg, "timestamp")), JStr(msg, "time"));
        }

        private static bool IsAcceptableFileMimeType(string mime)
        {
            if (string.IsNullOrEmpty(mime)) return true;
            string low = mime.Trim().ToLowerInvariant();
            return low.StartsWith("image/", StringComparison.Ordinal) || low == "application/octet-stream";
        }

        private static string ResolveImageMd5(string name, string mime, string rawMd5, string rawFileSize, bool requireImageExt, out long fileSize, out string fileExt)
        {
            fileSize = 0;
            fileExt = "";
            string safeName = name ?? "";
            string ext = (Path.GetExtension(safeName) ?? "").Trim().ToLowerInvariant();
            if (requireImageExt)
            {
                if (!ImageFileExts.Contains(ext)) return "";
                if (!IsAcceptableFileMimeType(mime)) return "";
            }
            string md5 = (rawMd5 ?? "").Trim().ToLowerInvariant();
            if (!(md5.Length == 32 && Hex32Re.IsMatch(md5)))
                md5 = ExtractNtqqMd5Key(safeName);
            if (md5.Length != 32) return "";
            if (requireImageExt)
            {
                fileExt = ext;
                long sz;
                if (!string.IsNullOrEmpty(rawFileSize) && long.TryParse(rawFileSize.Trim(), out sz) && sz > 0)
                    fileSize = sz;
            }
            return md5;
        }

        private static string ImageMd5Of(IDictionary<string, object> d, bool requireImageExt)
        {
            long ignoredSize;
            string ignoredExt;
            return ImageMd5Of(d, requireImageExt, out ignoredSize, out ignoredExt);
        }

        private static string ImageMd5Of(IDictionary<string, object> d, bool requireImageExt, out long fileSize, out string fileExt)
        {
            fileSize = 0;
            fileExt = "";
            if (d == null) return "";
            string name = FirstNonEmpty(JStr(d, "filename"), JStr(d, "fileName"), JStr(d, "name"));
            string mime = FirstNonEmpty(JStr(d, "mimeType"), JStr(d, "mime"));
            string md5 = FirstNonEmpty(JStr(d, "md5"), JStr(d, "fileMd5"), JStr(d, "file_md5"));
            string sizeStr = FirstNonEmpty(JStr(d, "fileSize"), JStr(d, "file_size"), JStr(d, "size"));
            return ResolveImageMd5(name, mime, md5, sizeStr, requireImageExt, out fileSize, out fileExt);
        }

        private static string SanitizeTsvField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf('\t') < 0 && s.IndexOf('\r') < 0 && s.IndexOf('\n') < 0) return s;
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string ResolveElementMd5WithEnrichment(
            string name, string mime, string rawMd5, string rawFileSize,
            string elemId, string resId, bool isFile, bool allowNameEnrich,
            IList resList, out long fileSize, out string fileExt)
        {
            string md5 = ResolveImageMd5(name, mime, rawMd5, rawFileSize, isFile, out fileSize, out fileExt);
            if (resList == null || resList.Count == 0) return md5;

            IDictionary<string, object> matchedRes = null;
            if (!string.IsNullOrEmpty(elemId) || !string.IsNullOrEmpty(resId))
            {
                for (int i = 0; i < resList.Count; i++)
                {
                    var rd = resList[i] as IDictionary<string, object>;
                    if (rd == null) continue;
                    string rEid = FirstNonEmpty(JStr(rd, "elementId"), JStr(rd, "id"));
                    string rRid = JStr(rd, "resourceId");
                    if ((!string.IsNullOrEmpty(elemId) && string.Equals(elemId, rEid, StringComparison.Ordinal)) ||
                        (!string.IsNullOrEmpty(resId) && string.Equals(resId, rRid, StringComparison.Ordinal)))
                    {
                        matchedRes = rd;
                        break;
                    }
                }
            }
            if (matchedRes == null && md5.Length == 32)
            {
                for (int i = 0; i < resList.Count; i++)
                {
                    var rd = resList[i] as IDictionary<string, object>;
                    if (rd == null) continue;
                    string rMd5 = FirstNonEmpty(JStr(rd, "md5"), JStr(rd, "fileMd5"), JStr(rd, "file_md5")).ToLowerInvariant();
                    if (string.Equals(rMd5, md5, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedRes = rd;
                        break;
                    }
                }
            }
            if (matchedRes == null && md5.Length != 32 && allowNameEnrich && !string.IsNullOrEmpty(name))
            {
                int hits = 0;
                for (int i = 0; i < resList.Count; i++)
                {
                    var rd = resList[i] as IDictionary<string, object>;
                    if (rd == null) continue;
                    string rName = FirstNonEmpty(JStr(rd, "filename"), JStr(rd, "fileName"), JStr(rd, "name"));
                    if (string.Equals(rName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedRes = rd;
                        hits++;
                    }
                }
                if (hits != 1) matchedRes = null;
            }
            if (matchedRes == null) return md5;

            string eName = FirstNonEmpty(name, JStr(matchedRes, "filename"), JStr(matchedRes, "fileName"), JStr(matchedRes, "name"));
            string eMime = FirstNonEmpty(mime, JStr(matchedRes, "mimeType"), JStr(matchedRes, "mime"));
            string eMd5 = FirstNonEmpty(rawMd5, JStr(matchedRes, "md5"), JStr(matchedRes, "fileMd5"), JStr(matchedRes, "file_md5"));
            string eSize = FirstNonEmpty(rawFileSize, JStr(matchedRes, "fileSize"), JStr(matchedRes, "file_size"), JStr(matchedRes, "size"));
            return ResolveImageMd5(eName, eMime, eMd5, eSize, isFile, out fileSize, out fileExt);
        }

        /// <summary>导入一条 QCE 消息（含嵌套的合并转发）。forwarder > 0 表示这是合并转发记录里的消息。</summary>
        private static void SourceImportMessage(SourceImport ctx, IDictionary<string, object> msg, long forwarder, string outerMsgId, int depth, string parentElemPath = "")
        {
            if (ctx == null || msg == null || depth > 6) return;
            var sender = JGet(msg, "sender") as IDictionary<string, object>;
            long uin;
            if (!long.TryParse(JStr(sender, "uin"), out uin) || uin <= 0) return;
            long t = ParseMsgTime(msg);
            long msgSelfUin = 0;
            long.TryParse(FirstNonEmpty(JStr(msg, "selfUin"), JStr(msg, "self_uin")), out msgSelfUin);
            string rawId = JStr(msg, "id");
            if (string.IsNullOrEmpty(rawId) && forwarder == 0)
                rawId = "anon-" + uin.ToString(CultureInfo.InvariantCulture) + "-" + t.ToString(CultureInfo.InvariantCulture) + "-" + (++ctx.MsgSeq).ToString(CultureInfo.InvariantCulture);
            string msgId = (outerMsgId != null ? outerMsgId + "/" : "") + rawId;
            if (forwarder == 0) ctx.Messages++;
            string nick = JStr(sender, "nickname"), name = JStr(sender, "name");
            SourceImportAddPerson(ctx, uin, name, nick, t, nick.Length == 0);

            var content = JGet(msg, "content") as IDictionary<string, object>;
            var els = (JGet(content, "elements") ?? JGet(msg, "elements")) as IList;
            var res = JGet(msg, "resources") as IList;
            bool hasReplyOrForward = false;
            if (els != null)
            {
                for (int i = 0; i < els.Count; i++)
                {
                    var el = els[i] as IDictionary<string, object>;
                    if (el == null) continue;
                    string type = JStr(el, "type");
                    if (string.Equals(type, "reply", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "forward", StringComparison.OrdinalIgnoreCase))
                    {
                        hasReplyOrForward = true;
                        break;
                    }
                }
                for (int i = 0; i < els.Count; i++)
                {
                    var el = els[i] as IDictionary<string, object>;
                    if (el == null) continue;
                    string type = JStr(el, "type");
                    var data = JGet(el, "data") as IDictionary<string, object>;
                    if (data == null) continue;
                    string elemPath = string.IsNullOrEmpty(parentElemPath)
                        ? "e" + i.ToString(CultureInfo.InvariantCulture)
                        : parentElemPath + "/e" + i.ToString(CultureInfo.InvariantCulture);
                    if (string.Equals(type, "reply", StringComparison.OrdinalIgnoreCase))
                    {
                        long orig; long.TryParse(JStr(data, "senderUin"), out orig);
                        long origTime = ParseTimestampOrTime(ToInvariantString(JGet(data, "timestamp")), JStr(data, "time"));
                        if (orig > 0) SourceImportAddPerson(ctx, orig, JStr(data, "senderName"), "", origTime, true);
                        var pes = JGet(data, "previewElements") as IList;
                        if (orig > 0 && pes != null)
                            for (int j = 0; j < pes.Count; j++)
                            {
                                var pe = pes[j] as IDictionary<string, object>;
                                var peData = (JGet(pe, "data") as IDictionary<string, object>) ?? pe;
                                bool isPeFile = string.Equals(JStr(pe, "type"), "file", StringComparison.OrdinalIgnoreCase);
                                long psize; string pext;
                                string md5 = ImageMd5Of(peData, isPeFile, out psize, out pext);
                                if (md5.Length == 32)
                                    AddSighting(ctx, md5, orig, origTime, 'q', uin, msgId, psize, pext, msgSelfUin, elemPath + "/p" + j.ToString(CultureInfo.InvariantCulture));
                            }
                    }
                    else if (string.Equals(type, "forward", StringComparison.OrdinalIgnoreCase))
                    {
                        var inner = JGet(data, "messages") as IList;
                        if (inner != null)
                        {
                            long fwd = forwarder > 0 ? forwarder : uin; // 多层转发时，转发者记最外层把记录发进群的人
                            for (int j = 0; j < inner.Count; j++)
                                SourceImportMessage(ctx, inner[j] as IDictionary<string, object>, fwd, msgId, depth + 1, elemPath + "/m" + j.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    else if (string.Equals(type, "image", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "file", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isFile = string.Equals(type, "file", StringComparison.OrdinalIgnoreCase);
                        string elemId = FirstNonEmpty(JStr(el, "elementId"), JStr(el, "id"), JStr(data, "elementId"), JStr(data, "id"));
                        string resId = JStr(data, "resourceId");
                        string dName = FirstNonEmpty(JStr(data, "filename"), JStr(data, "fileName"), JStr(data, "name"));
                        string dMime = FirstNonEmpty(JStr(data, "mimeType"), JStr(data, "mime"));
                        string dMd5 = FirstNonEmpty(JStr(data, "md5"), JStr(data, "fileMd5"), JStr(data, "file_md5"));
                        string dSize = FirstNonEmpty(JStr(data, "fileSize"), JStr(data, "file_size"), JStr(data, "size"));
                        long fsize; string fext;
                        string md5 = ResolveElementMd5WithEnrichment(dName, dMime, dMd5, dSize, elemId, resId, isFile, !hasReplyOrForward, res, out fsize, out fext);
                        if (md5.Length == 32)
                            AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, fsize, fext, msgSelfUin, elemPath);
                    }
                }
            }
            if (els == null && !hasReplyOrForward && forwarder == 0 && res != null)
                for (int i = 0; i < res.Count; i++)
                {
                    var rDict = res[i] as IDictionary<string, object>;
                    bool isFileRes = rDict != null && string.Equals(JStr(rDict, "type"), "file", StringComparison.OrdinalIgnoreCase);
                    long fsize; string fext;
                    string md5 = ImageMd5Of(rDict, isFileRes, out fsize, out fext);
                    if (md5.Length == 32)
                        AddSighting(ctx, md5, uin, t, 'd', 0, msgId, fsize, fext, msgSelfUin, "r" + i.ToString(CultureInfo.InvariantCulture));
                }
        }

        private static void SourceImportAddPerson(SourceImport ctx, long qq, string name, string nick, long time, bool weak)
        {
            if (ctx == null || qq <= 0) return;
            ctx.BufferedPeople.Add(new BufferedPerson { Qq = qq, Name = name ?? "", Nick = nick ?? "", Time = time, Weak = weak });
        }

        private static void AddSighting(SourceImport ctx, string md5, long qq, long time, char kind, long actor, string msgId, long fileSize = 0, string fileExt = "", long selfUin = 0, string elemPath = "")
        {
            if (ctx == null || string.IsNullOrEmpty(md5) || md5.Length != 32 || qq <= 0) return;
            ctx.BufferedSightings.Add(new BufferedSighting
            {
                Md5 = md5.ToLowerInvariant(),
                Qq = qq,
                Time = time,
                Kind = kind,
                Actor = actor,
                MsgId = msgId ?? "",
                FileSize = fileSize > 0 ? fileSize : 0,
                FileExt = !string.IsNullOrEmpty(fileExt) ? fileExt.Trim().ToLowerInvariant() : "",
                SelfUin = selfUin > 0 ? selfUin : 0,
                ElemPath = elemPath ?? ""
            });
        }

        /// <summary>
        /// 更新 QQ 名录。nickname 为 QQ 昵称；name 为群名片（与昵称相同时视为未设置群名片）。
        /// weak = 只拿到一个不确定是名片还是昵称的名字（引用 / 转发里的 senderName），仅在没有任何昵称时兜底。
        /// 以消息时间判断新旧，较新的名字覆盖较旧的。
        /// </summary>
        private static void UpdatePersonLocked(long qq, long group, string name, string nickname, long time, bool weak)
        {
            PersonInfo p;
            if (!_people.TryGetValue(qq, out p)) _people[qq] = p = new PersonInfo();
            if (p.First == 0 || (time > 0 && time < p.First)) p.First = time;
            bool newer = time >= p.Last;
            if (newer) p.Last = time;
            if (weak)
            {
                if (p.Nick.Length == 0 && !string.IsNullOrEmpty(name)) p.Nick = name;
                return;
            }
            if (!string.IsNullOrEmpty(nickname) && (newer || p.Nick.Length == 0)) p.Nick = nickname;
            if (group > 0 && (newer || !p.Cards.ContainsKey(group)))
            {
                if (!string.IsNullOrEmpty(name) && name != nickname) p.Cards[group] = name;
                else if (newer) p.Cards.Remove(group); // 最新消息里名片等于昵称：说明已清除群名片
            }
        }

        private struct ExtractedWinner
        {
            public long Qq;
            public int Rank;
            public long Time;
        }

        /// <summary>一份导出解析完后：追加新的出现记录、更新群名录并保存名录。返回新增出现记录数。</summary>
        private static int CommitSourceImport(SourceImport ctx, string filePath)
        {
            return CommitSourceImport(ctx, filePath, null);
        }

        private static int CommitSourceImport(SourceImport ctx, string filePath, Dictionary<string, string> extracted)
        {
            if (ctx == null) return 0;
            Dictionary<string, ExtractedWinner> winners = extracted != null
                ? new Dictionary<string, ExtractedWinner>(StringComparer.OrdinalIgnoreCase)
                : null;
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                if ((ctx.IsGroup && ctx.Group > 0) || (!ctx.IsGroup && ctx.Group <= -2))
                {
                    GroupInfo gi;
                    if (!_groups.TryGetValue(ctx.Group, out gi)) _groups[ctx.Group] = gi = new GroupInfo();
                    if (ctx.GroupName.Length > 0) gi.Name = ctx.GroupName;
                    gi.Last = Math.Max(gi.Last, (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                }
                for (int i = 0; i < ctx.BufferedPeople.Count; i++)
                {
                    var bp = ctx.BufferedPeople[i];
                    UpdatePersonLocked(bp.Qq, ctx.Group, bp.Name, bp.Nick, bp.Time, bp.Weak);
                }
                if (ctx.BufferedSightings.Count > 0)
                {
                    for (int i = 0; i < ctx.BufferedSightings.Count; i++)
                    {
                        var bs = ctx.BufferedSightings[i];
                        if (winners != null)
                        {
                            int rank = bs.Kind == 'd' ? 0 : (bs.Kind == 'f' ? 1 : 2);
                            long normT = NormalizeChatUnixTime(bs.Time);
                            long cmpT = IsValidChatUnixTime(normT) ? normT : long.MaxValue - 1;
                            ExtractedWinner prev;
                            if (!winners.TryGetValue(bs.Md5, out prev) || rank < prev.Rank || (rank == prev.Rank && cmpT < prev.Time))
                                winners[bs.Md5] = new ExtractedWinner { Qq = bs.Qq, Rank = rank, Time = cmpT };
                        }
                        long effSelf = bs.SelfUin > 0 ? bs.SelfUin : ctx.SelfUin;
                        string safeMsgId = SanitizeTsvField(bs.MsgId);
                        string safeExt = SanitizeTsvField(bs.FileExt);
                        string safeElem = SanitizeTsvField(bs.ElemPath);
                        if (!_srcKeys.Add(SightingKey(bs.Md5, ctx.Group, safeMsgId, bs.Kind, bs.Qq, bs.Actor, effSelf, safeElem))) continue;
                        AddSightingToIndex(_srcByMd5, bs.Md5, new Sighting
                        {
                            Qq = bs.Qq, Group = ctx.Group, Time = bs.Time, Kind = bs.Kind, Actor = bs.Actor,
                            MsgId = safeMsgId, FileSize = bs.FileSize, FileExt = safeExt,
                            SelfUin = effSelf, ElemPath = safeElem
                        });
                        string row = bs.Md5 + "\t" + bs.Qq + "\t" + ctx.Group + "\t" + bs.Time + "\t" + bs.Kind + "\t" + bs.Actor + "\t" + safeMsgId;
                        if (effSelf > 0 || safeElem.Length > 0)
                            row += "\t" + bs.FileSize + "\t" + safeExt + "\t" + effSelf + "\t" + safeElem;
                        else if (bs.FileSize > 0 || safeExt.Length > 0)
                            row += "\t" + bs.FileSize + "\t" + safeExt;
                        ctx.NewRows.Add(row);
                    }
                }
                AppendSourceRowsLocked(ctx.NewRows);
                _directoriesDirty = true;
                if ((DateTime.UtcNow - _directoriesSavedAt).TotalSeconds >= 30) SaveDirectoriesLocked();
            }
            if (winners != null && extracted != null)
            {
                foreach (var kv in winners)
                    extracted[kv.Key] = kv.Value.Qq.ToString(CultureInfo.InvariantCulture);
            }
            RecordSyncFile(filePath, ctx.Messages, ctx.NewRows.Count, SourcePendingRowCount() > 0 ? "来源记录暂时没写进磁盘（会自动重试）" : null, false);
            if (ctx.NewRows.Count > 0) LogInfo("来源档案导入 " + QceLogFile(filePath) + "：新增 " + ctx.NewRows.Count + " 条出现记录（" + ctx.Messages + " 条含图消息）");
            return ctx.NewRows.Count;
        }

        private const long MinValidChatUnixSeconds = 1420070400L; // 2015-01-01T00:00:00Z
        private const long MaxValidChatUnixSeconds = 4102444800L; // 2100-01-01T00:00:00Z

        private static long NormalizeChatUnixTime(long rawTime)
        {
            return rawTime > 100000000000L ? rawTime / 1000 : rawTime;
        }

        private static bool IsValidChatUnixTime(long unixSeconds)
        {
            return unixSeconds >= MinValidChatUnixSeconds && unixSeconds <= MaxValidChatUnixSeconds;
        }

        // ---------- 解析：每张图显示谁 ----------
        private static bool TryGetPrimarySourceLocked(string md5, out Sighting primary)
        {
            primary = new Sighting();
            List<Sighting> list;
            if (string.IsNullOrEmpty(md5) || !_srcByMd5.TryGetValue(md5, out list) || list.Count == 0) return false;
            // 首发者优先：最早的直接发送；没有则最早的合并转发原作者；再没有则被引用消息的原发送者
            int best = -1, bestRank = int.MaxValue; long bestTime = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                int rank = s.Kind == 'd' ? 0 : (s.Kind == 'f' ? 1 : 2);
                long normTime = NormalizeChatUnixTime(s.Time);
                long time = IsValidChatUnixTime(normTime) ? normTime : long.MaxValue - 1;
                if (rank < bestRank || (rank == bestRank && time < bestTime)) { best = i; bestRank = rank; bestTime = time; }
            }
            primary = list[best];
            return true;
        }

        private static string DisplayNameLocked(long qq, long group)
        {
            PersonInfo p;
            if (_people == null || !_people.TryGetValue(qq, out p)) return "";
            string card;
            if (group > 0 && p.Cards.TryGetValue(group, out card) && card.Length > 0) return card;
            return p.Nick;
        }

        private static string GroupNameLocked(long group)
        {
            if (group == 0) return "私聊";
            GroupInfo g = null;
            bool has = _groups != null && _groups.TryGetValue(group, out g) && g.Name.Length > 0;
            if (group <= -2)
            {
                if (has) return g.Name.StartsWith("私聊 · ", StringComparison.Ordinal) ? g.Name : "私聊 · " + g.Name;
                long abs = -group;
                return abs < 1000000000000L ? "私聊 · " + abs : "私聊";
            }
            return has ? g.Name : "群 " + group;
        }

        /// <summary>按来源档案给记录补上发送者 / 昵称 / 群；档案里没有的图保留旧映射的 QQ 并标记为 legacy。</summary>
        private static void ApplySourceArchive(IEnumerable<ImageRecord> recs)
        {
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                foreach (var r in recs)
                {
                    if (r == null) continue;
                    if (r.md5 == null || r.md5.Length == 0) r.md5 = ExtractNtqqMd5Key(r.path);
                    Sighting s;
                    if (TryGetPrimarySourceLocked(r.md5, out s))
                    {
                        r.sender_qq = s.Qq.ToString(CultureInfo.InvariantCulture);
                        r.group_id = s.Group;
                        r.source_kind = s.Kind.ToString();
                        r.sender_name = DisplayNameLocked(s.Qq, s.Group);
                    }
                    else
                    {
                        r.group_id = -1;
                        long q;
                        bool hasQq = long.TryParse(r.sender_qq, out q);
                        r.source_kind = hasQq ? "legacy" : "";
                        r.sender_name = hasQq ? DisplayNameLocked(q, 0) : "";
                    }
                }
            }
        }

        /// <summary>导入后把档案结果应用到当前已加载的图片并刷新计数。</summary>
        private static int ApplySourceArchiveToLoaded()
        {
            int changed = 0;
            lock (_stateLock)
            {
                var before = new Dictionary<int, string>(_records.Count);
                foreach (var r in _records) before[r.id] = r.sender_qq + "|" + r.sender_name + "|" + r.group_id;
                ApplySourceArchive(_records);
                var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in _records)
                {
                    string old;
                    if (before.TryGetValue(r.id, out old) && old != r.sender_qq + "|" + r.sender_name + "|" + r.group_id) changed++;
                    if (!string.IsNullOrEmpty(r.sender_qq)) { int c; qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
                }
                _qqCounts = qqCounts;
                if (changed > 0) _dataVersion++;
            }
            return changed;
        }

        // ---------- 筛选辅助 ----------
        private static bool RecordMatchesSenderQqLocked(ImageRecord r, HashSet<string> targetQqs)
        {
            if (r == null || targetQqs == null || targetQqs.Count == 0) return false;
            if (!string.IsNullOrEmpty(r.sender_qq) && targetQqs.Contains(r.sender_qq)) return true;
            string md5 = string.IsNullOrEmpty(r.md5) ? ExtractNtqqMd5Key(r.path) : r.md5;
            List<Sighting> list;
            if (!string.IsNullOrEmpty(md5) && _srcByMd5 != null && _srcByMd5.TryGetValue(md5, out list) && list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Kind == 'q') continue;
                    string sq = list[i].Qq.ToString(CultureInfo.InvariantCulture);
                    if (targetQqs.Contains(sq)) return true;
                }
            }
            return false;
        }

        private static void AccumulateRecordFavMatchesLocked(ImageRecord r, HashSet<string> favSet, Dictionary<string, int> counts)
        {
            if (r == null || favSet == null || favSet.Count == 0) return;
            string matchedSingle = null;
            HashSet<string> matchedMulti = null;
            if (!string.IsNullOrEmpty(r.sender_qq) && favSet.Contains(r.sender_qq))
                matchedSingle = r.sender_qq;
            string md5 = string.IsNullOrEmpty(r.md5) ? ExtractNtqqMd5Key(r.path) : r.md5;
            List<Sighting> list;
            if (!string.IsNullOrEmpty(md5) && _srcByMd5 != null && _srcByMd5.TryGetValue(md5, out list) && list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Kind == 'q') continue;
                    string sq = list[i].Qq.ToString(CultureInfo.InvariantCulture);
                    if (!favSet.Contains(sq)) continue;
                    if (matchedSingle == null) matchedSingle = sq;
                    else if (!string.Equals(matchedSingle, sq, StringComparison.OrdinalIgnoreCase))
                    {
                        if (matchedMulti == null) { matchedMulti = new HashSet<string>(StringComparer.OrdinalIgnoreCase); matchedMulti.Add(matchedSingle); }
                        matchedMulti.Add(sq);
                    }
                }
            }
            if (matchedMulti != null) { foreach (string k in matchedMulti) counts[k] = counts[k] + 1; }
            else if (matchedSingle != null) counts[matchedSingle] = counts[matchedSingle] + 1;
        }

        /// <summary>图片是否在某个群里出现过（任意方式）。group = -1 表示「来源未知」（档案里没有记录）。</summary>
        private static bool ImageSeenInGroupLocked(string md5, long group)
        {
            List<Sighting> list;
            bool has = !string.IsNullOrEmpty(md5) && _srcByMd5.TryGetValue(md5, out list) && list.Count > 0;
            if (group == -1) return !has;
            if (!has) return false;
            foreach (var s in _srcByMd5[md5]) if (s.Group == group) return true;
            return false;
        }

        /// <summary>按昵称 / 群名片模糊查找 QQ 号（不区分大小写）。</summary>
        private static List<string> FindQqByNameLocked(string token)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(token) || _people == null) return res;
            foreach (var kv in _people)
            {
                var p = kv.Value;
                bool hit = p.Nick.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!hit) foreach (var c in p.Cards.Values) if (c.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
                if (hit) res.Add(kv.Key.ToString(CultureInfo.InvariantCulture));
            }
            return res;
        }

        // ---------- 右侧面板：一张图的完整来源 ----------
        private static Dictionary<string, object> GetImageSources(ImageRecord rec)
        {
            if (rec == null) return new Dictionary<string, object> { { "error", "记录不存在，请刷新后重试" } };
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                string md5 = string.IsNullOrEmpty(rec.md5) ? ExtractNtqqMd5Key(rec.path) : rec.md5;
                List<Sighting> list;
                if (string.IsNullOrEmpty(md5) || !_srcByMd5.TryGetValue(md5, out list) || list.Count == 0)
                {
                    long q; bool legacy = long.TryParse(rec.sender_qq, out q);
                    return new Dictionary<string, object>
                    {
                        { "ok", true }, { "found", false }, { "legacy", legacy },
                        { "qq", legacy ? rec.sender_qq : "" }, { "name", legacy ? DisplayNameLocked(q, 0) : "" }
                    };
                }
                Sighting pri; TryGetPrimarySourceLocked(md5, out pri);
                Func<long, string> ts = t => { long sec = NormalizeChatUnixTime(t); return IsValidChatUnixTime(sec) ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : ""; };
                var groups = list.GroupBy(s => s.Group).Select(g => (object)new Dictionary<string, object> { { "id", g.Key.ToString(CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(g.Key) }, { "count", g.Count() } }).ToList();
                var senders = list.Where(s => s.Kind != 'q').GroupBy(s => s.Qq).OrderBy(g => g.Min(s => { long nt = NormalizeChatUnixTime(s.Time); return IsValidChatUnixTime(nt) ? nt : long.MaxValue; }))
                    .Select(g => (object)new Dictionary<string, object> { { "qq", g.Key.ToString(CultureInfo.InvariantCulture) }, { "name", DisplayNameLocked(g.Key, g.First().Group) }, { "count", g.Count() }, { "first", ts(g.Min(s => { long nt = NormalizeChatUnixTime(s.Time); return IsValidChatUnixTime(nt) ? nt : long.MaxValue; })) } }).ToList();
                var quotes = list.Where(s => s.Kind == 'q').OrderBy(s => s.Time).Take(30)
                    .Select(s => (object)new Dictionary<string, object> { { "by_qq", s.Actor.ToString(CultureInfo.InvariantCulture) }, { "by_name", DisplayNameLocked(s.Actor, s.Group) }, { "group", GroupNameLocked(s.Group) }, { "orig_time", ts(s.Time) } }).ToList();
                var forwards = list.Where(s => s.Kind == 'f').OrderBy(s => s.Time).Take(30)
                    .Select(s => (object)new Dictionary<string, object> { { "by_qq", s.Actor.ToString(CultureInfo.InvariantCulture) }, { "by_name", DisplayNameLocked(s.Actor, s.Group) }, { "author_qq", s.Qq.ToString(CultureInfo.InvariantCulture) }, { "author_name", DisplayNameLocked(s.Qq, s.Group) }, { "group", GroupNameLocked(s.Group) }, { "time", ts(s.Time) } }).ToList();
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "found", true }, { "md5", md5 }, { "total", list.Count },
                    { "primary", new Dictionary<string, object> { { "qq", pri.Qq.ToString(CultureInfo.InvariantCulture) }, { "name", DisplayNameLocked(pri.Qq, pri.Group) }, { "group", GroupNameLocked(pri.Group) }, { "time", ts(pri.Time) }, { "kind", pri.Kind.ToString() } } },
                    { "groups", groups }, { "senders", senders }, { "quotes", quotes }, { "quote_count", list.Count(s => s.Kind == 'q') },
                    { "forwards", forwards }, { "forward_count", list.Count(s => s.Kind == 'f') }
                };
            }
        }
    }
}
