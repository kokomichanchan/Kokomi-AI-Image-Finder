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
            public long Qq;     // 图片的发送者：直接发送 = 发消息的人；被引用 = 被引用消息的原发送者；合并转发 = 转发记录里的原作者
            public long Group;  // 在哪个群里看到（0 = 未知私聊；<= -2 = 好友私聊 QQ 或哈希）
            public long Time;   // Unix 秒（被引用时为原消息时间）
            public char Kind;   // 'd' 直接发送 / 'q' 被引用 / 'f' 出现在合并转发里
            public long Actor;  // 引用者 / 转发者（直接发送为 0）
            public string MsgId;
            public long SelfUin;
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
        private static string QqMapPendingPrunePath { get { return Path.Combine(AppDir, "qq_map_pending_prune.txt"); } }

        private static HashSet<string> LoadPendingQqMapPruneMd5s()
        {
            var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(QqMapPendingPrunePath)) return res;
                foreach (string line in File.ReadLines(QqMapPendingPrunePath, Encoding.UTF8))
                {
                    string clean = (line ?? "").Trim().ToLowerInvariant();
                    if (clean.Length == 32 && Hex32Re.IsMatch(clean)) res.Add(clean);
                }
            }
            catch { }
            return res;
        }

        private static IEnumerable<string> EnumerateSourceLinesLocked(bool swallowErrors)
        {
            if (!File.Exists(SourcesTsvPath)) yield break;
            IEnumerator<string> en = null;
            try { en = File.ReadLines(SourcesTsvPath, Encoding.UTF8).GetEnumerator(); }
            catch (Exception ex)
            {
                if (!swallowErrors) throw;
                LogError("读取图片来源档案失败", ex);
                yield break;
            }
            using (en)
            {
                while (true)
                {
                    string line;
                    try
                    {
                        if (!en.MoveNext()) break;
                        line = en.Current;
                    }
                    catch (Exception ex)
                    {
                        if (!swallowErrors) throw;
                        LogError("读取图片来源档案失败", ex);
                        yield break;
                    }
                    yield return line;
                }
            }
        }

        private static bool TryParseSourceRow(string line, out string md5, out Sighting sighting, out long key)
        {
            md5 = "";
            sighting = new Sighting();
            key = 0;
            if (string.IsNullOrEmpty(line) || line[0] == '#') return false;
            string[] c = line.Split('\t');
            long qq, g, t, a;
            if (c.Length < 7 || c[0].Length != 32 || c[4].Length != 1 ||
                !long.TryParse(c[1], out qq) || !long.TryParse(c[2], out g) ||
                !long.TryParse(c[3], out t) || !long.TryParse(c[5], out a))
                return false;
            long selfUin = 0;
            if (c.Length >= 10) long.TryParse(c[9], out selfUin);
            md5 = c[0];
            sighting = new Sighting { Qq = qq, Group = g, Time = t, Kind = c[4][0], Actor = a, MsgId = c[6], SelfUin = selfUin };
            key = SightingKey(md5, c[6], c[4][0], qq, a);
            return true;
        }

        // ---------- 载入 ----------
        private static void EnsureDirectoriesLoadedLocked()
        {
            if (_people == null) _people = LoadPeople();
            if (_groups == null) _groups = LoadGroups();
        }

        private static void EnsureSourcesLoadedLocked()
        {
            if (_srcByMd5 != null) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var byMd5 = new Dictionary<string, List<Sighting>>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<long>();
            int rows = 0, bad = 0;
            foreach (string line in EnumerateSourceLinesLocked(true))
            {
                if (string.IsNullOrEmpty(line) || line[0] == '#') continue;
                string md5; Sighting s; long key;
                if (!TryParseSourceRow(line, out md5, out s, out key)) { bad++; continue; }
                if (!keys.Add(key)) continue;
                AddSightingToIndex(byMd5, md5, s);
                rows++;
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
        }

        private sealed class SourceImport
        {
            public long Group;
            public string GroupName = "";
            public bool IsGroup = true;
            public long SelfUin;
            public bool StageOnly;
            public readonly List<string> NewRows = new List<string>();
            public readonly List<BufferedPerson> BufferedPeople = new List<BufferedPerson>();
            public readonly List<BufferedSighting> BufferedSightings = new List<BufferedSighting>();
            public int Messages;
        }

        private sealed class RecleanseStaging
        {
            public long Group;
            public string GroupName = "";
            public bool IsGroup = true;
            public long SelfUin;
            public bool IsFullRange;
            public long RangeStart;
            public long RangeEnd;
            public readonly List<BufferedPerson> BufferedPeople = new List<BufferedPerson>();
            public readonly List<BufferedSighting> BufferedSightings = new List<BufferedSighting>();
            public int Messages;

            public void Append(SourceImport ctx)
            {
                if (ctx == null) return;
                if (Group == 0 && ctx.Group != 0) Group = ctx.Group;
                if (string.IsNullOrEmpty(GroupName) && !string.IsNullOrEmpty(ctx.GroupName)) GroupName = ctx.GroupName;
                IsGroup = ctx.IsGroup;
                if (SelfUin == 0 && ctx.SelfUin > 0) SelfUin = ctx.SelfUin;
                BufferedPeople.AddRange(ctx.BufferedPeople);
                BufferedSightings.AddRange(ctx.BufferedSightings);
                Messages += ctx.Messages;
            }
        }

        private static long DmPeerHashId(string uid)
        {
            ulong h = 2166136261U;
            foreach (char ch in (uid ?? "")) { h ^= ch; h *= 16777619U; }
            return -(1000000000000L + (long)(h & 0x7FFFFFFFUL));
        }

        private static SourceImport BeginSourceImport(string filePath, bool stageOnly = false)
        {
            var ctx = new SourceImport { StageOnly = stageOnly };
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
            if (ctx.IsGroup)
            {
                if (long.TryParse(FirstNonEmpty(JStr(chatInfo, "peerUid"), JStr(chatInfo, "groupId"), JStr(chatInfo, "groupCode")), out g) && g > 0) ctx.Group = g;
            }
            else
            {
                string rawUid = JStr(chatInfo, "peerUid");
                string rawUin = FirstNonEmpty(JStr(chatInfo, "peerUin"), JStr(chatInfo, "uin"), rawUid);
                long p;
                if (long.TryParse(rawUin, out p) && p >= 2) ctx.Group = -p;
                else if (rawUid.Length > 0) ctx.Group = DmPeerHashId(rawUid);
                else ctx.Group = 0;
            }
            ctx.GroupName = FirstNonEmpty(JStr(chatInfo, "name"), JStr(chatInfo, "groupName"), ctx.GroupName);
            long su;
            if (long.TryParse(FirstNonEmpty(JStr(chatInfo, "selfUin"), JStr(chatInfo, "self_uin")), out su) && su > 0) ctx.SelfUin = su;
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

        private static string ImageMd5Of(IDictionary<string, object> d, bool requireImageExt)
        {
            if (d == null) return "";
            string name = FirstNonEmpty(JStr(d, "filename"), JStr(d, "fileName"), JStr(d, "name"));
            if (requireImageExt && !ImageFileExts.Contains(Path.GetExtension(name) ?? "")) return "";
            string md5 = JStr(d, "md5").ToLowerInvariant();
            if (md5.Length == 32 && Hex32Re.IsMatch(md5)) return md5;
            string fromName = ExtractNtqqMd5Key(name);
            return fromName;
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
            SourceImportAddPerson(ctx, uin, name, nick, t, nick.Length == 0);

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
                        if (orig > 0) SourceImportAddPerson(ctx, orig, JStr(data, "senderName"), "", origTime, true);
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
                        string md5 = ImageMd5Of(data, type == "file");
                        if (md5.Length == 32) AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId);
                    }
                }
            var res = JGet(msg, "resources") as IList;
            if (res != null)
                foreach (object r in res)
                {
                    string md5 = ImageMd5Of(r as IDictionary<string, object>, false);
                    if (md5.Length == 32) AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId);
                }
        }

        private static void SourceImportAddPerson(SourceImport ctx, long qq, string name, string nick, long time, bool weak)
        {
            if (ctx != null && ctx.StageOnly)
            {
                ctx.BufferedPeople.Add(new BufferedPerson { Qq = qq, Name = name ?? "", Nick = nick ?? "", Time = time, Weak = weak });
                return;
            }
            UpdatePerson(qq, ctx != null ? ctx.Group : 0, name, nick, time, weak);
        }

        private static void AddSighting(SourceImport ctx, string md5, long qq, long time, char kind, long actor, string msgId)
        {
            md5 = (md5 ?? "").ToLowerInvariant();
            if (ctx != null && ctx.StageOnly)
            {
                ctx.BufferedSightings.Add(new BufferedSighting { Md5 = md5, Qq = qq, Time = time, Kind = kind, Actor = actor, MsgId = msgId ?? "" });
                return;
            }
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                if (!_srcKeys.Add(SightingKey(md5, msgId, kind, qq, actor))) return;
                AddSightingToIndex(_srcByMd5, md5, new Sighting { Qq = qq, Group = ctx.Group, Time = time, Kind = kind, Actor = actor, MsgId = msgId ?? "" });
                ctx.NewRows.Add(md5 + "\t" + qq + "\t" + ctx.Group + "\t" + time + "\t" + kind + "\t" + actor + "\t" + msgId);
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
                UpdatePersonLocked(qq, group, name, nickname, time, weak);
            }
        }

        private static void UpdatePersonLocked(long qq, long group, string name, string nickname, long time, bool weak)
        {
            if (_people == null) _people = new Dictionary<long, PersonInfo>();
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

        /// <summary>一份导出解析完后：追加新的出现记录、更新群名录并保存名录。返回新增出现记录数。</summary>
        private static int CommitSourceImport(SourceImport ctx, string filePath)
        {
            if (ctx == null) return 0;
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
                AppendSourceRowsLocked(ctx.NewRows);
                _directoriesDirty = true;
                if ((DateTime.UtcNow - _directoriesSavedAt).TotalSeconds >= 30) SaveDirectoriesLocked();
            }
            RecordSyncFile(filePath, ctx.Messages, ctx.NewRows.Count, SourcePendingRowCount() > 0 ? "来源记录暂时没写进磁盘（会自动重试）" : null, false);
            if (ctx.NewRows.Count > 0) LogInfo("来源档案导入 " + Path.GetFileName(filePath) + "：新增 " + ctx.NewRows.Count + " 条出现记录（" + ctx.Messages + " 条含图消息）");
            return ctx.NewRows.Count;
        }

        private static bool HasValidArchiveMsgId(string msgId)
        {
            if (string.IsNullOrWhiteSpace(msgId)) return false;
            string t = msgId.Trim();
            if (t == "0" || t.Equals("null", StringComparison.OrdinalIgnoreCase) || t.Equals("undefined", StringComparison.OrdinalIgnoreCase))
                return false;
            if (t.StartsWith("anon-", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private static string SanitizeTsvField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static long NormalizeChatUnixTime(long rawTime)
        {
            if (rawTime > 100000000000L) return rawTime / 1000L;
            return rawTime;
        }

        private const long MinValidChatUnixSeconds = 1420070400L; // 2015-01-01T00:00:00Z
        private const long MaxValidChatUnixSeconds = 4102444800L; // 2100-01-01T00:00:00Z

        private static bool IsValidChatUnixTime(long unixSeconds)
        {
            return unixSeconds >= MinValidChatUnixSeconds && unixSeconds <= MaxValidChatUnixSeconds;
        }

        private struct ExtractedWinner
        {
            public long Qq;
            public int Rank;
            public long Time;
        }

        private struct RecleanseRowEntry
        {
            public long Key;
            public long Time;
            public string Row;
            public string MsgId;
            public char Kind;
            public long Qq;
            public long Actor;
            public string Md5;
        }

        private static int CompareRecleanseRows(RecleanseRowEntry a, RecleanseRowEntry b)
        {
            int c = a.Time.CompareTo(b.Time);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.MsgId, b.MsgId);
            if (c != 0) return c;
            c = a.Kind.CompareTo(b.Kind);
            if (c != 0) return c;
            c = a.Qq.CompareTo(b.Qq);
            if (c != 0) return c;
            c = a.Actor.CompareTo(b.Actor);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Md5, b.Md5);
        }

        private static bool RebuildQqMapFromSourceArchiveLocked(HashSet<string> removedMd5s, out string targetMapPath)
        {
            _qqMapWriteFailed = false;
            targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(AppDir, "qq_map.json");
            var archiveWinners = new Dictionary<string, ExtractedWinner>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SourcesTsvPath))
                {
                    foreach (string line in File.ReadLines(SourcesTsvPath, Encoding.UTF8))
                    {
                        string md5; Sighting s; long k;
                        if (!TryParseSourceRow(line, out md5, out s, out k)) continue;
                        int rank = s.Kind == 'd' ? 0 : (s.Kind == 'f' ? 1 : 2);
                        long normT = NormalizeChatUnixTime(s.Time);
                        long cmpT = IsValidChatUnixTime(normT) ? normT : long.MaxValue - 1;
                        ExtractedWinner prev;
                        if (!archiveWinners.TryGetValue(md5, out prev) ||
                            rank < prev.Rank ||
                            (rank == prev.Rank && cmpT < prev.Time) ||
                            (rank == prev.Rank && cmpT == prev.Time && s.Qq < prev.Qq))
                        {
                            archiveWinners[md5.ToLowerInvariant()] = new ExtractedWinner { Qq = s.Qq, Rank = rank, Time = cmpT };
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("重洗后读取来源档案重建映射失败", ex);
                _qqMapWriteFailed = true;
                return false;
            }

            var oldMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int rc = LoadDataFile(targetMapPath, "QQ 映射表", delegate(string text)
            {
                var oldObj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (oldObj == null) return false;
                oldMap.Clear();
                foreach (var kv in oldObj)
                {
                    if (kv.Key != null && kv.Value != null)
                    {
                        string mk = kv.Key.Trim();
                        string mv = kv.Value.ToString().Trim();
                        if (mk.Length > 0 && mv.Length > 0) oldMap[mk] = mv;
                    }
                }
                return true;
            });
            if (rc == LoadIoError)
            {
                _qqMapWriteFailed = true;
                return false;
            }
            if (rc == LoadCorrupt) _qqMapNeedsRebuild = true;

            var effectiveRemoved = LoadPendingQqMapPruneMd5s();
            if (removedMd5s != null)
                foreach (string rm in removedMd5s)
                    if (!string.IsNullOrEmpty(rm)) effectiveRemoved.Add(rm.Trim().ToLowerInvariant());

            var sorted = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in oldMap)
            {
                string keyMd5 = ExtractNtqqMd5Key(kv.Key);
                if (keyMd5.Length == 32 && (effectiveRemoved.Contains(keyMd5) || archiveWinners.ContainsKey(keyMd5)))
                    continue;
                sorted[kv.Key] = kv.Value;
            }
            foreach (var kv in archiveWinners)
                sorted[kv.Key] = kv.Value.Qq.ToString(CultureInfo.InvariantCulture);

            var deterministicDict = new Dictionary<string, string>(sorted.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in sorted) deterministicDict[kv.Key] = kv.Value;

            try
            {
                WriteTextAtomic(targetMapPath, NewJson().Serialize(deterministicDict), false);
                if (!string.Equals(_config.qq_map_path, targetMapPath, StringComparison.OrdinalIgnoreCase))
                {
                    _config.qq_map_path = targetMapPath;
                    SaveConfig();
                }
                try { if (File.Exists(QqMapPendingPrunePath)) File.Delete(QqMapPendingPrunePath); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                _qqMapWriteFailed = true;
                LogError("重洗后写入 QQ 映射表失败 " + targetMapPath, ex);
                return false;
            }
        }

        private static bool CommitRecleansePeerTransaction(
            RecleanseStaging staging,
            string activeSelfUin,
            out int replacedRows,
            out int canonicalRows,
            out int unmappedLegacyRows,
            out int changedRows,
            bool deferPostCommitRebuild = false)
        {
            replacedRows = 0;
            canonicalRows = 0;
            unmappedLegacyRows = 0;
            changedRows = 0;
            if (staging == null || staging.Group == 0) return false;

            long scopeSelfUin = staging.SelfUin;
            if (scopeSelfUin <= 0 && !string.IsNullOrEmpty(activeSelfUin))
                long.TryParse(activeSelfUin.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out scopeSelfUin);
            long scopeGroup = staging.Group;

            string targetMapPath = "";
            bool mapOk = false;
            lock (_qceSyncLock)
            {
                lock (_srcLock)
                {
                    EnsureSourcesLoadedLocked();
                    if ((staging.IsGroup && scopeGroup > 0) || (!staging.IsGroup && scopeGroup <= -2))
                    {
                        GroupInfo gi;
                        if (!_groups.TryGetValue(scopeGroup, out gi)) _groups[scopeGroup] = gi = new GroupInfo();
                        if (staging.GroupName.Length > 0) gi.Name = staging.GroupName;
                        gi.Last = Math.Max(gi.Last, (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                    }
                    for (int i = 0; i < staging.BufferedPeople.Count; i++)
                    {
                        var bp = staging.BufferedPeople[i];
                        UpdatePersonLocked(bp.Qq, scopeGroup, bp.Name, bp.Nick, bp.Time, bp.Weak);
                    }

                    string headerLine = "#md5\tqq\tgroup\ttime\tkind(d=直接发送,q=被引用,f=合并转发)\tactor(引用者/转发者)\tmsg_id";
                    var keptLines = new List<string>();
                    var keptKeys = new HashSet<long>();
                    var removedMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var oldRemovedSignatures = new Dictionary<long, long>();

                    foreach (string rawLine in EnumerateSourceLinesLocked(false))
                    {
                        if (string.IsNullOrEmpty(rawLine)) continue;
                        if (rawLine[0] == '#') { headerLine = rawLine; continue; }
                        string md5; Sighting s; long key;
                        if (!TryParseSourceRow(rawLine, out md5, out s, out key))
                        {
                            keptLines.Add(rawLine);
                            continue;
                        }
                        bool sameGroup = s.Group == scopeGroup;
                        bool sameAccount = s.SelfUin == 0 || (scopeSelfUin > 0 && s.SelfUin == scopeSelfUin);
                        long normTime = NormalizeChatUnixTime(s.Time);
                        bool inRange = staging.IsFullRange || normTime == 0 || !IsValidChatUnixTime(normTime) || (normTime >= staging.RangeStart - 60 && normTime <= staging.RangeEnd + 60);
                        if (sameGroup && sameAccount && inRange)
                        {
                            if (!HasValidArchiveMsgId(s.MsgId))
                            {
                                if (keptKeys.Add(key)) keptLines.Add(rawLine);
                                unmappedLegacyRows++;
                                continue;
                            }
                            replacedRows++;
                            removedMd5s.Add(md5.ToLowerInvariant());
                            oldRemovedSignatures[key] = s.Time;
                            continue;
                        }
                        if (keptKeys.Add(key)) keptLines.Add(rawLine);
                    }

                    var canonicalEntries = new List<RecleanseRowEntry>(staging.BufferedSightings.Count);
                    var seenCanonicalKeys = new HashSet<long>();
                    for (int i = 0; i < staging.BufferedSightings.Count; i++)
                    {
                        var bs = staging.BufferedSightings[i];
                        string safeMsgId = SanitizeTsvField(bs.MsgId);
                        string md5Low = (bs.Md5 ?? "").ToLowerInvariant();
                        long key = SightingKey(md5Low, safeMsgId, bs.Kind, bs.Qq, bs.Actor);
                        if (keptKeys.Contains(key) || !seenCanonicalKeys.Add(key)) continue;
                        string row = md5Low + "\t" + bs.Qq.ToString(CultureInfo.InvariantCulture) + "\t" + scopeGroup.ToString(CultureInfo.InvariantCulture) + "\t" + bs.Time.ToString(CultureInfo.InvariantCulture) + "\t" + bs.Kind + "\t" + bs.Actor.ToString(CultureInfo.InvariantCulture) + "\t" + safeMsgId;
                        canonicalEntries.Add(new RecleanseRowEntry
                        {
                            Key = key,
                            Time = bs.Time,
                            Row = row,
                            MsgId = safeMsgId,
                            Kind = bs.Kind,
                            Qq = bs.Qq,
                            Actor = bs.Actor,
                            Md5 = md5Low
                        });
                    }
                    canonicalEntries.Sort(CompareRecleanseRows);
                    canonicalRows = canonicalEntries.Count;

                    int matchingIdentical = 0;
                    for (int i = 0; i < canonicalEntries.Count; i++)
                    {
                        long prevT;
                        if (oldRemovedSignatures.TryGetValue(canonicalEntries[i].Key, out prevT) && prevT == canonicalEntries[i].Time)
                            matchingIdentical++;
                    }
                    changedRows = (oldRemovedSignatures.Count - matchingIdentical) + (canonicalEntries.Count - matchingIdentical);

                    string tmp = SourcesTsvPath + ".recleanse.tmp";
                    try
                    {
                        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                        using (var sw = new StreamWriter(fs, new UTF8Encoding(false), 65536))
                        {
                            sw.WriteLine(headerLine);
                            for (int i = 0; i < keptLines.Count; i++) sw.WriteLine(keptLines[i]);
                            for (int i = 0; i < canonicalEntries.Count; i++) sw.WriteLine(canonicalEntries[i].Row);
                            sw.Flush();
                            fs.Flush(true);
                        }
                        ReplaceFileAtomic(tmp, SourcesTsvPath, true);
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        LogError("事务性重洗写入来源档案失败", ex);
                        return false;
                    }

                    _srcPendingRows.Clear();
                    _srcKeys = null;
                    _srcByMd5 = null;
                    ClearDataWarning("sources");
                    _directoriesDirty = true;
                    SaveDirectoriesLocked();
                    if (deferPostCommitRebuild)
                    {
                        _qqMapNeedsRebuild = true;
                        mapOk = true;
                    }
                    else
                    {
                        mapOk = RebuildQqMapFromSourceArchiveLocked(removedMd5s, out targetMapPath);
                        if (!mapOk) _qqMapNeedsRebuild = true;
                    }
                }
            }

            if (!deferPostCommitRebuild)
            {
                ApplySourceArchiveToLoaded();
                ApplyQqMapToLoadedRecords();
                if (!mapOk)
                {
                    LogError("事务性重洗后重建 QQ 映射表失败", null);
                    return false;
                }
            }
            LogInfo(string.Format(CultureInfo.InvariantCulture,
                "来源档案事务重洗完成：替换 {0} 条旧行，写入 {1} 条规范行，保留 {2} 条无消息ID旧孤立行（变更 {3} 条）",
                replacedRows, canonicalRows, unmappedLegacyRows, changedRows));
            return true;
        }

        private static bool FinalizeDeferredRecleanseRebuild()
        {
            string targetMapPath = "";
            bool mapOk = false;
            lock (_qceSyncLock)
            {
                lock (_srcLock)
                {
                    mapOk = RebuildQqMapFromSourceArchiveLocked(null, out targetMapPath);
                    _qqMapNeedsRebuild = !mapOk;
                }
            }
            ApplySourceArchiveToLoaded();
            ApplyQqMapToLoadedRecords();
            if (!mapOk)
            {
                LogError("批量重洗后重建 QQ 映射表失败", null);
                return false;
            }
            LogInfo("批量重洗后完成 QQ 映射表与来源索引重建");
            return true;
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
                long time = s.Time > 0 ? s.Time : long.MaxValue - 1;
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
                int unmatched = 0;
                foreach (var r in _records)
                {
                    string old;
                    if (before.TryGetValue(r.id, out old) && old != r.sender_qq + "|" + r.sender_name + "|" + r.group_id) changed++;
                    if (!string.IsNullOrEmpty(r.sender_qq)) { int c; qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
                    if (IsUnmatchedAiRecord(r)) unmatched++;
                }
                _qqCounts = qqCounts;
                _unmatchedAiCount = unmatched;
                if (changed > 0) _dataVersion++;
            }
            return changed;
        }

        // ---------- 筛选辅助 ----------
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
                Func<long, string> ts = t => t > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
                var groups = list.GroupBy(s => s.Group).Select(g => (object)new Dictionary<string, object> { { "id", g.Key.ToString(CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(g.Key) }, { "count", g.Count() } }).ToList();
                var senders = list.Where(s => s.Kind != 'q').GroupBy(s => s.Qq).OrderBy(g => g.Min(s => s.Time))
                    .Select(g => (object)new Dictionary<string, object> { { "qq", g.Key.ToString(CultureInfo.InvariantCulture) }, { "name", DisplayNameLocked(g.Key, g.First().Group) }, { "count", g.Count() }, { "first", ts(g.Min(s => s.Time)) } }).ToList();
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
