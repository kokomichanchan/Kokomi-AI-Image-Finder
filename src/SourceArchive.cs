using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
            public long Qq;     // 图片的发送者：直接发送 = 发消息的人；被引用 = 被引用消息的原发送者；合并转发 = 转发记录里的原作者
            public long Group;  // 在哪个群里看到（私聊为 0）
            public long Time;   // Unix 秒（被引用时为原消息时间）
            public char Kind;   // 'd' 直接发送 / 'q' 被引用 / 'f' 出现在合并转发里
            public long Actor;  // 引用者 / 转发者（直接发送为 0）
            public long FileSize; // 仅 type == "file" 导出时记录的字节数（0 = 未指定）
            public string FileExt; // 仅 type == "file" 导出时记录的扩展名（如 ".png"，空 = 不限制）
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
        private static readonly Regex QceFileGroupRe = new Regex(@"^(group|friend|private|c2c)_.*_(\d{5,12})_\d{8}_\d+\.json$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> ImageFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".jfif" };

        private static string SourcesTsvPath { get { return Path.Combine(AppDir, "image_sources.tsv"); } }
        private static string PeoplePath { get { return Path.Combine(AppDir, "qq_people.json"); } }
        private static string GroupsPath { get { return Path.Combine(AppDir, "qq_groups.json"); } }

        private static bool HasSourceArchiveData()
        {
            lock (_srcLock)
            {
                if (_srcPendingRows.Count > 0) return true;
                if (_srcByMd5 != null && _srcByMd5.Count > 0) return true;
            }
            try
            {
                if (!File.Exists(SourcesTsvPath)) return false;
                return new FileInfo(SourcesTsvPath).Length > 0;
            }
            catch { return false; }
        }

        private static string ComputeFileContentMd5(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return "";
            try
            {
                using (var md5 = MD5.Create())
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
                {
                    byte[] hash = md5.ComputeHash(fs);
                    var sb = new StringBuilder(32);
                    for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        // ---------- 载入 ----------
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
                        if (!keys.Add(SightingKey(c[0], c[6], c[4][0], qq, a))) continue;
                        long fileSize = 0;
                        string fileExt = "";
                        if (c.Length >= 8) long.TryParse(c[7], out fileSize);
                        if (c.Length >= 9 && !string.IsNullOrEmpty(c[8])) fileExt = c[8].Trim().ToLowerInvariant();
                        AddSightingToIndex(byMd5, c[0], new Sighting
                        {
                            Qq = qq,
                            Group = g,
                            Time = t,
                            Kind = c[4][0],
                            Actor = a,
                            FileSize = fileSize > 0 ? fileSize : 0,
                            FileExt = fileExt
                        });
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

        /// <summary>出现记录去重键（64 位 FNV-1a）：同一条消息里的同一张图、同一种出现方式只记一次。</summary>
        private static long SightingKey(string md5, string msgId, char kind, long qq, long actor)
        {
            string s = md5 + "|" + msgId + "|" + kind + "|" + qq + "|" + actor;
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
                    if (!exists) sw.WriteLine("#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id");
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

        // ---------- 导入（由逐行解析 QCE 导出时调用） ----------
        private sealed class SourceImport
        {
            public long Group;
            public string GroupName = "";
            public bool IsGroup = true;
            public readonly List<string> NewRows = new List<string>();
            public int Messages;
        }

        private static SourceImport BeginSourceImport(string filePath)
        {
            var ctx = new SourceImport();
            var m = QceFileGroupRe.Match(Path.GetFileName(filePath));
            if (m.Success)
            {
                ctx.IsGroup = m.Groups[1].Value.Equals("group", StringComparison.OrdinalIgnoreCase);
                if (ctx.IsGroup) long.TryParse(m.Groups[2].Value, out ctx.Group);
            }
            return ctx;
        }

        /// <summary>QCE 导出头部的 "chatInfo":{...} 行：取群名、群号（peerUid）与会话类型。</summary>
        private static void SourceImportChatInfo(SourceImport ctx, IDictionary<string, object> chatInfo)
        {
            if (ctx == null || chatInfo == null) return;
            string type = JStr(chatInfo, "type");
            if (type.Length > 0) ctx.IsGroup = type.Equals("group", StringComparison.OrdinalIgnoreCase);
            long g;
            if (ctx.IsGroup && long.TryParse(JStr(chatInfo, "peerUid"), out g) && g > 0) ctx.Group = g;
            if (!ctx.IsGroup) ctx.Group = 0;
            ctx.GroupName = JStr(chatInfo, "name");
        }

        private static long ParseMsgTime(IDictionary<string, object> msg)
        {
            long t;
            if (long.TryParse(ToInvariantString(JGet(msg, "timestamp")), out t) && t > 0) return t > 100000000000L ? t / 1000 : t;
            DateTime dt;
            if (DateTime.TryParse(JStr(msg, "time"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                return (long)(dt - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return 0;
        }

        private static bool IsAcceptableFileMimeType(string mime)
        {
            if (string.IsNullOrEmpty(mime)) return true;
            string low = mime.Trim().ToLowerInvariant();
            return low.StartsWith("image/", StringComparison.Ordinal) || low == "application/octet-stream";
        }

        private static string NormalizeImageExt(string nameOrExt)
        {
            string ext = (Path.GetExtension(nameOrExt) ?? "").Trim().ToLowerInvariant();
            if (ext == ".jpeg" || ext == ".jfif") return ".jpg";
            return ext;
        }

        private static bool IsSameImageExtension(string a, string b)
        {
            string na = NormalizeImageExt(a);
            string nb = NormalizeImageExt(b);
            return na.Length > 0 && nb.Length > 0 && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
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
            string ext = (Path.GetExtension(name) ?? "").Trim().ToLowerInvariant();
            if (requireImageExt)
            {
                if (!ImageFileExts.Contains(ext)) return "";
                string mime = FirstNonEmpty(JStr(d, "mimeType"), JStr(d, "mime"));
                if (!IsAcceptableFileMimeType(mime)) return "";
            }
            string md5 = FirstNonEmpty(JStr(d, "md5"), JStr(d, "fileMd5"), JStr(d, "file_md5")).ToLowerInvariant();
            if (!(md5.Length == 32 && Hex32Re.IsMatch(md5)))
                md5 = ExtractNtqqMd5Key(name);
            if (md5.Length != 32) return "";
            if (requireImageExt)
            {
                fileExt = ext;
                long sz;
                if (long.TryParse(FirstNonEmpty(JStr(d, "fileSize"), JStr(d, "file_size"), JStr(d, "size")), out sz) && sz > 0)
                    fileSize = sz;
            }
            return md5;
        }

        /// <summary>导入一条 QCE 消息（含嵌套的合并转发）。forwarder > 0 表示这是合并转发记录里的消息。</summary>
        private static void SourceImportMessage(SourceImport ctx, IDictionary<string, object> msg, long forwarder, string outerMsgId, int depth)
        {
            if (ctx == null || msg == null || depth > 6) return;
            var sender = JGet(msg, "sender") as IDictionary<string, object>;
            long uin;
            if (!long.TryParse(JStr(sender, "uin"), out uin) || uin <= 0) return;
            long t = ParseMsgTime(msg);
            string msgId = (outerMsgId != null ? outerMsgId + "/" : "") + JStr(msg, "id");
            if (forwarder == 0) ctx.Messages++;
            string nick = JStr(sender, "nickname"), name = JStr(sender, "name");
            UpdatePerson(uin, ctx.Group, name, nick, t, nick.Length == 0);

            var content = JGet(msg, "content") as IDictionary<string, object>;
            var els = JGet(content, "elements") as IList;
            if (els != null)
                foreach (object elObj in els)
                {
                    var el = elObj as IDictionary<string, object>;
                    string type = JStr(el, "type");
                    var data = JGet(el, "data") as IDictionary<string, object>;
                    if (data == null) continue;
                    if (type == "reply")
                    {
                        long orig; long.TryParse(JStr(data, "senderUin"), out orig);
                        long origTime; if (!long.TryParse(JStr(data, "timestamp"), out origTime) || origTime <= 0) origTime = t; else if (origTime > 100000000000L) origTime /= 1000;
                        if (orig > 0) UpdatePerson(orig, ctx.Group, JStr(data, "senderName"), "", origTime, true);
                        var pes = JGet(data, "previewElements") as IList;
                        if (orig > 0 && pes != null)
                            foreach (object pe in pes)
                            {
                                string md5 = ImageMd5Of(pe as IDictionary<string, object>, false);
                                if (md5.Length == 32) AddSighting(ctx, md5, orig, origTime, 'q', uin, msgId);
                            }
                    }
                    else if (type == "forward")
                    {
                        var inner = JGet(data, "messages") as IList;
                        if (inner != null)
                        {
                            long fwd = forwarder > 0 ? forwarder : uin; // 多层转发时，转发者记最外层把记录发进群的人
                            foreach (object im in inner) SourceImportMessage(ctx, im as IDictionary<string, object>, fwd, msgId, depth + 1);
                        }
                    }
                    else if (type == "image" || type == "file")
                    {
                        long fsize;
                        string fext;
                        string md5 = ImageMd5Of(data, type == "file", out fsize, out fext);
                        if (md5.Length == 32) AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, fsize, fext);
                    }
                }
            var res = JGet(msg, "resources") as IList;
            if (res != null)
                foreach (object r in res)
                {
                    var rDict = r as IDictionary<string, object>;
                    bool isFileRes = rDict != null && string.Equals(JStr(rDict, "type"), "file", StringComparison.OrdinalIgnoreCase);
                    long fsize;
                    string fext;
                    string md5 = ImageMd5Of(rDict, isFileRes, out fsize, out fext);
                    if (md5.Length == 32) AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, fsize, fext);
                }
        }

        private static void AddSighting(SourceImport ctx, string md5, long qq, long time, char kind, long actor, string msgId, long fileSize = 0, string fileExt = "")
        {
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                if (!_srcKeys.Add(SightingKey(md5, msgId, kind, qq, actor))) return;
                string normExt = !string.IsNullOrEmpty(fileExt) ? fileExt.Trim().ToLowerInvariant() : "";
                long normSize = fileSize > 0 ? fileSize : 0;
                AddSightingToIndex(_srcByMd5, md5, new Sighting { Qq = qq, Group = ctx.Group, Time = time, Kind = kind, Actor = actor, FileSize = normSize, FileExt = normExt });
                string row = md5 + "\t" + qq + "\t" + ctx.Group + "\t" + time + "\t" + kind + "\t" + actor + "\t" + msgId;
                if (normSize > 0 || normExt.Length > 0) row += "\t" + normSize + "\t" + normExt;
                ctx.NewRows.Add(row);
            }
        }

        /// <summary>
        /// 更新 QQ 名录。nickname 为 QQ 昵称；name 为群名片（与昵称相同时视为未设置群名片）。
        /// weak = 只拿到一个不确定是名片还是昵称的名字（引用 / 转发里的 senderName），仅在没有任何昵称时兜底。
        /// 以消息时间判断新旧，较新的名字覆盖较旧的。
        /// </summary>
        private static void UpdatePerson(long qq, long group, string name, string nickname, long time, bool weak)
        {
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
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
        }

        /// <summary>一份导出解析完后：追加新的出现记录、更新群名录并保存名录。返回新增出现记录数。</summary>
        private static int CommitSourceImport(SourceImport ctx, string filePath)
        {
            if (ctx == null) return 0;
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                if (ctx.IsGroup && ctx.Group > 0)
                {
                    GroupInfo gi;
                    if (!_groups.TryGetValue(ctx.Group, out gi)) _groups[ctx.Group] = gi = new GroupInfo();
                    if (ctx.GroupName.Length > 0) gi.Name = ctx.GroupName;
                    gi.Last = Math.Max(gi.Last, (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                }
                AppendSourceRowsLocked(ctx.NewRows);
                _directoriesDirty = true;
                if ((DateTime.UtcNow - _directoriesSavedAt).TotalSeconds >= 30) SaveDirectoriesLocked();
            }
            RecordSyncFile(filePath, ctx.Messages, ctx.NewRows.Count, SourcePendingRowCount() > 0 ? "来源记录暂时没写进磁盘（会自动重试）" : null, false);
            if (ctx.NewRows.Count > 0) LogInfo("来源档案导入 " + Path.GetFileName(filePath) + "：新增 " + ctx.NewRows.Count + " 条出现记录（" + ctx.Messages + " 条含图消息）");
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

        private static bool IsContentMd5SightingMatch(Sighting s, long fileSize, string filePath)
        {
            if (!string.IsNullOrEmpty(s.FileExt) && !IsSameImageExtension(s.FileExt, filePath)) return false;
            if (s.FileSize > 0 && fileSize > 0 && s.FileSize != fileSize) return false;
            return true;
        }

        private static List<Sighting> GetMatchingSightingsForRecordLocked(string qqMediaKey, string contentMd5, long fileSize, string filePath)
        {
            if (_srcByMd5 == null) return null;
            List<Sighting> list;
            if (!string.IsNullOrEmpty(qqMediaKey))
                return _srcByMd5.TryGetValue(qqMediaKey, out list) && list.Count > 0 ? list : null;
            if (string.IsNullOrEmpty(contentMd5) || !_srcByMd5.TryGetValue(contentMd5, out list) || list.Count == 0)
                return null;
            List<Sighting> matched = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (!IsContentMd5SightingMatch(list[i], fileSize, filePath)) continue;
                if (matched == null) matched = new List<Sighting>(list.Count);
                matched.Add(list[i]);
            }
            return matched;
        }

        private static long PrimarySightingChatTimeTicks(Sighting s)
        {
            long sec = NormalizeChatUnixTime(s.Time);
            if (!IsValidChatUnixTime(sec)) return 0;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).Ticks;
        }

        private static long TryGetPrimaryChatTimeTicksForRecordLocked(string qqMediaKey, string contentMd5, long fileSize, string filePath)
        {
            Sighting s;
            if (!TryGetPrimarySourceForRecordLocked(qqMediaKey, contentMd5, fileSize, filePath, out s)) return 0;
            return PrimarySightingChatTimeTicks(s);
        }

        // ---------- 解析：每张图显示谁 ----------
        private static bool TryGetPrimarySourceLocked(string md5, out Sighting primary)
        {
            return TryGetPrimarySourceForRecordLocked(md5, "", 0, "", out primary);
        }

        private static bool TryGetPrimarySourceForRecordLocked(string qqMediaKey, string contentMd5, long fileSize, string filePath, out Sighting primary)
        {
            primary = new Sighting();
            var list = GetMatchingSightingsForRecordLocked(qqMediaKey, contentMd5, fileSize, filePath);
            if (list == null || list.Count == 0) return false;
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
            GroupInfo g;
            return _groups != null && _groups.TryGetValue(group, out g) && g.Name.Length > 0 ? g.Name : "群 " + group;
        }

        /// <summary>按来源档案给记录补上发送者 / 昵称 / 群；档案里没有的图保留旧映射的 QQ 并标记为 legacy。</summary>
        private static void ApplySourceArchive(IEnumerable<ImageRecord> recs)
        {
            if (recs == null) return;
            var list = recs as IList<ImageRecord> ?? recs.ToList();
            bool hasArchive = HasSourceArchiveData();
            foreach (var r in list)
            {
                if (r == null) continue;
                if (r.md5 == null || r.md5.Length == 0) r.md5 = ExtractNtqqMd5Key(r.path);
                if ((r.md5 == null || r.md5.Length == 0) && hasArchive && GetQqRootKind(r.path) != "folder")
                {
                    if (string.IsNullOrEmpty(r.content_md5)) r.content_md5 = ComputeFileContentMd5(r.path);
                }
            }
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                foreach (var r in list)
                {
                    if (r == null) continue;
                    Sighting s;
                    if (TryGetPrimarySourceForRecordLocked(r.md5, r.content_md5, r.size, r.path, out s))
                    {
                        r.sender_qq = s.Qq.ToString(CultureInfo.InvariantCulture);
                        r.group_id = s.Group;
                        r.source_kind = s.Kind.ToString();
                        r.sender_name = DisplayNameLocked(s.Qq, s.Group);
                        r.chat_time = PrimarySightingChatTimeTicks(s);
                    }
                    else
                    {
                        r.group_id = -1;
                        long q;
                        bool hasQq = long.TryParse(r.sender_qq, out q);
                        r.source_kind = hasQq ? "legacy" : "";
                        r.sender_name = hasQq ? DisplayNameLocked(q, 0) : "";
                        r.chat_time = 0;
                    }
                    r.display_time = ResolveDisplayTime(r);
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
                foreach (var r in _records) before[r.id] = r.sender_qq + "|" + r.sender_name + "|" + r.group_id + "|" + r.display_time;
                ApplySourceArchive(_records);
                var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in _records)
                {
                    string old;
                    if (before.TryGetValue(r.id, out old) && old != r.sender_qq + "|" + r.sender_name + "|" + r.group_id + "|" + r.display_time) changed++;
                    if (!string.IsNullOrEmpty(r.sender_qq)) { int c; qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
                }
                _qqCounts = qqCounts;
                if (changed > 0) _dataVersion++;
            }
            return changed;
        }

        // ---------- 筛选辅助 ----------
        /// <summary>图片是否在某个群里出现过（任意方式）。group = -1 表示「来源未知」（档案里没有记录）。</summary>
        private static bool ImageSeenInGroupLocked(string md5, long group)
        {
            return ImageSeenInGroupForRecordLocked(md5, "", 0, "", group);
        }

        private static bool ImageSeenInGroupForRecordLocked(string qqMediaKey, string contentMd5, long fileSize, string filePath, long group)
        {
            var list = GetMatchingSightingsForRecordLocked(qqMediaKey, contentMd5, fileSize, filePath);
            bool has = list != null && list.Count > 0;
            if (group == -1) return !has;
            if (!has) return false;
            for (int i = 0; i < list.Count; i++) if (list[i].Group == group) return true;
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
            string qmk = string.IsNullOrEmpty(rec.md5) ? ExtractNtqqMd5Key(rec.path) : rec.md5;
            string cmd5 = rec.content_md5 ?? "";
            if (string.IsNullOrEmpty(qmk) && string.IsNullOrEmpty(cmd5) && GetQqRootKind(rec.path) != "folder" && HasSourceArchiveData())
            {
                cmd5 = ComputeFileContentMd5(rec.path);
                if (!string.IsNullOrEmpty(cmd5)) rec.content_md5 = cmd5;
            }
            string md5 = !string.IsNullOrEmpty(qmk) ? qmk : cmd5;
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                var list = GetMatchingSightingsForRecordLocked(qmk, cmd5, rec.size, rec.path);
                if (string.IsNullOrEmpty(md5) || list == null || list.Count == 0)
                {
                    long q; bool legacy = long.TryParse(rec.sender_qq, out q);
                    return new Dictionary<string, object>
                    {
                        { "ok", true }, { "found", false }, { "legacy", legacy },
                        { "qq", legacy ? rec.sender_qq : "" }, { "name", legacy ? DisplayNameLocked(q, 0) : "" }
                    };
                }
                Sighting pri; TryGetPrimarySourceForRecordLocked(qmk, cmd5, rec.size, rec.path, out pri);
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
