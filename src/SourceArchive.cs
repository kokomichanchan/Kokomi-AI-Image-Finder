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
    // 来源档案数据库的 sources 表：每张图（按 MD5）出现过的每一次：谁发的、在哪个群、什么时间、是直接发送 / 被引用 / 合并转发里出现
    // qq_people.json    ：QQ 名录（昵称、各群的群名片、首次 / 最近出现时间）
    // qq_groups.json    ：群名录（群号 → 群名）
    // 规则：同一条消息重复导入只记一次；不覆盖历史，显示谁由解析规则决定（首发者优先）。
    // QQ 对照表（qqmap 表）保留为后备：档案里查不到的图仍按旧映射显示发送者（标记为「旧映射」）。
    internal static partial class Program
    {
        private struct Sighting
        {
            public long Qq;     // 图片的发送者：直接发送 = 发消息的人；被引用 = 被引用消息的原发送者；合并转发 = 转发记录里的原作者
            public long Group;  // 在哪个群里看到（私聊为 0）
            public long Time;   // Unix 秒（被引用时为原消息时间）
            public char Kind;   // 'd' 直接发送 / 'q' 被引用 / 'f' 出现在合并转发里
            public long Actor;  // 引用者 / 转发者（直接发送为 0）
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

        private static string PeoplePath { get { return Path.Combine(AppDir, "qq_people.json"); } }
        private static string GroupsPath { get { return Path.Combine(AppDir, "qq_groups.json"); } }

        // ---------- 载入 ----------
        private static void EnsureSourcesLoadedLocked()
        {
            if (_srcByMd5 != null) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Dictionary<string, List<Sighting>> byMd5; HashSet<long> keys;
            // 没读全（正被别的程序占着）：先用读到的这些，过一会儿由后台再读一遍（ReloadSourcesIfDue）。文件坏了的不用再试，下次启动时修
            if (!ReadSources(out byMd5, out keys) && !_arBroken) _srcReloadAt = unchecked(Environment.TickCount + 15000) | 1;
            _srcByMd5 = byMd5;
            _srcKeys = keys;
            _people = LoadPeople();
            _groups = LoadGroups();
            LogInfo(string.Format("图片来源档案已载入：{0} 条出现记录，{1} 张图，{2} 个 QQ，{3} 个群，耗时 {4} ms",
                keys.Count, byMd5.Count, _people.Count, _groups.Count, sw.ElapsedMilliseconds));
        }

        private static volatile int _srcReloadAt; // 不是 0：来源档案上次没读全，到这个时间再读一遍

        /// <summary>从库里读全部出现记录。读到一半出错返回 false，已经读到的照样给出来。</summary>
        private static bool ReadSources(out Dictionary<string, List<Sighting>> srcByMd5, out HashSet<long> srcKeys)
        {
            var byMd5 = new Dictionary<string, List<Sighting>>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<long>();
            srcByMd5 = byMd5; srcKeys = keys;
            return ArRead(false, "读取来源档案", db =>
            {
                var q = db.Cached("SELECT h,md5,qq,grp,t,kind,actor FROM sources ORDER BY id");
                while (q.Step())
                {
                    if (!keys.Add(q.Long(0))) continue;
                    AddSightingToIndex(byMd5, HexOf(q.Blob(1)), new Sighting { Qq = q.Long(2), Group = q.Long(3), Time = q.Long(4), Kind = (char)q.Int(5), Actor = q.Long(6) });
                }
                return true;
            });
        }

        /// <summary>来源档案启动时没读全：到时间再读一遍，读全了就换上、重新套用到图库。读库在锁外面（几十万条要一两秒，不能让网页等）。</summary>
        private static void ReloadSourcesIfDue()
        {
            int at = _srcReloadAt; if (at == 0 || unchecked(Environment.TickCount - at) < 0) return;
            Dictionary<string, List<Sighting>> byMd5; HashSet<long> keys;
            bool ok = ReadSources(out byMd5, out keys);
            lock (_srcLock)
            {
                if (!ok) { _srcReloadAt = _arBroken ? 0 : unchecked(Environment.TickCount + 15000) | 1; return; }
                foreach (var kv in _srcByMd5) // 这期间新收到的（可能还没写进库）：并进来
                {
                    List<Sighting> had;
                    if (!byMd5.TryGetValue(kv.Key, out had)) { byMd5[kv.Key] = kv.Value; continue; }
                    foreach (var s in kv.Value) if (!had.Exists(x => x.Qq == s.Qq && x.Group == s.Group && x.Time == s.Time && x.Kind == s.Kind && x.Actor == s.Actor)) had.Add(s);
                }
                keys.UnionWith(_srcKeys);
                _srcByMd5 = byMd5; _srcKeys = keys; _srcReloadAt = 0;
            }
            LogInfo("来源档案这次读全了：" + keys.Count + " 条出现记录");
            ClearDataWarning("ar");
            ApplySourceArchiveToLoaded();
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
            int rc = LoadDataFile(PeoplePath, "QQ 名录", text => ParsePeople(text, res));
            if (rc == LoadIoError) { _directoriesWriteBlocked = true; AddDataWarning("people", "QQ 名录文件暂时读不了，本次不显示昵称 / 群名片，也不会保存名录（不影响图片来源档案）。"); }
            return res;
        }

        private static bool ParsePeople(string text, Dictionary<long, PersonInfo> res)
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
        }

        private static Dictionary<long, GroupInfo> LoadGroups()
        {
            var res = new Dictionary<long, GroupInfo>();
            int rc = LoadDataFile(GroupsPath, "群名录", text => ParseGroups(text, res));
            if (rc == LoadIoError) { _directoriesWriteBlocked = true; AddDataWarning("groups", "群名录文件暂时读不了，本次群名显示为群号，也不会保存名录。"); }
            return res;
        }

        private static bool ParseGroups(string text, Dictionary<long, GroupInfo> res)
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

        /// <summary>把行追加进 sources 表；失败时留在补写队列里，之后由后台定时器 / 下一次导入 / 退出时重试。调用方持有 _srcLock。</summary>
        private static bool AppendSourceRowsLocked(List<string> rows)
        {
            int newCount = rows != null ? rows.Count : 0;
            if (newCount > 0) _srcPendingRows.AddRange(rows);
            if (_srcPendingRows.Count == 0) return true;
            if (ArWrite("写入来源档案", db => { foreach (string row in _srcPendingRows) PutSourceIn(db, row.Split('\t')); }))
            {
                if (_srcPendingRows.Count > newCount) LogInfo("来源档案补写成功：" + _srcPendingRows.Count + " 行");
                _srcPendingRows.Clear();
                ClearDataWarning("sources");
                return true;
            }
            LogWarn("写入图片来源档案失败（" + _srcPendingRows.Count + " 行留在内存，稍后重试）");
            AddDataWarning("sources", "图片来源档案暂时写不进去；新记录先保存在内存里，稍后会自动补写。");
            return false;
        }

        /// <summary>c = md5, qq, group, time, kind, actor, msg_id。已经有的（同一条消息里的同一张图）跳过；格式不对返回 false。</summary>
        private static bool PutSourceIn(SqlDb db, string[] c)
        {
            byte[] md5; Sighting v; if (!ParseSourceRow(c, out md5, out v)) return false;
            var s = db.Cached("INSERT OR IGNORE INTO sources(h,md5,qq,grp,t,kind,actor,msg) VALUES(?,?,?,?,?,?,?,?)");
            s.Bind(1, SightingKey(c[0], c[6], v.Kind, v.Qq, v.Actor)).Bind(2, md5).Bind(3, v.Qq).Bind(4, v.Group).Bind(5, v.Time).Bind(6, v.Kind).Bind(7, v.Actor).BindTextOrInt(8, c[6]);
            s.Run(); return true;
        }
        private static bool ParseSourceRow(string[] c, out byte[] md5, out Sighting v)
        {
            md5 = null; v = new Sighting();
            if (c.Length < 7 || c[4].Length != 1 || (md5 = BytesOfHex(c[0])) == null || !long.TryParse(c[1], out v.Qq) || !long.TryParse(c[2], out v.Group) || !long.TryParse(c[3], out v.Time) || !long.TryParse(c[5], out v.Actor)) return false;
            v.Kind = c[4][0]; return true;
        }
        private static byte[] BytesOfHex(string s)
        {
            if (s.Length != 32) return null;
            var b = new byte[16];
            for (int i = 0; i < 32; i++) { if (!IsHexChar(s[i])) return null; b[i >> 1] = (byte)(b[i >> 1] << 4 | HexVal(s[i])); }
            return b;
        }
        private static string HexOf(byte[] b)
        {
            var c = new char[b.Length * 2];
            for (int i = 0; i < b.Length; i++) { c[i * 2] = "0123456789abcdef"[b[i] >> 4]; c[i * 2 + 1] = "0123456789abcdef"[b[i] & 15]; }
            return new string(c);
        }

        private static bool ArchiveHasSources() { return ArRead(true, "读取来源档案", db => db.ScalarLong("SELECT EXISTS(SELECT 1 FROM sources)") != 0); }

        private static void RetryPendingSourceRows()
        {
            lock (_srcLock) { if (_srcPendingRows.Count > 0) AppendSourceRowsLocked(null); }
            ReloadSourcesIfDue();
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

        private static void AddSighting(SourceImport ctx, string md5, long qq, long time, char kind, long actor, string msgId)
        {
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                if (!_srcKeys.Add(SightingKey(md5, msgId, kind, qq, actor))) return;
                AddSightingToIndex(_srcByMd5, md5, new Sighting { Qq = qq, Group = ctx.Group, Time = time, Kind = kind, Actor = actor });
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
            if (qq == HiddenAuthorQq) return;
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                PersonInfo p;
                if (!_people.TryGetValue(qq, out p)) _people[qq] = p = new PersonInfo();
                if (p.First == 0 || (time > 0 && time < p.First)) p.First = time;
                if (weak) // 引用里的名字只拿来垫底，不能推后「最后时间」：不然这个人自己消息里的昵称会被当成更旧的
                {
                    if (p.Nick.Length == 0 && !string.IsNullOrEmpty(name)) p.Nick = name;
                    return;
                }
                bool newer = time >= p.Last;
                if (newer) p.Last = time;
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

        // ---------- 解析：每张图显示谁 ----------
        private static bool TryGetPrimarySourceLocked(string md5, out Sighting primary)
        {
            primary = new Sighting();
            List<Sighting> list;
            if (string.IsNullOrEmpty(md5) || !_srcByMd5.TryGetValue(md5, out list) || list.Count == 0) return false;
            // 首发者优先：最早的直接发送；没有则最早的合并转发原作者；再没有则被引用消息的原发送者；最后才是号码被藏起来的转发原作者
            int best = -1, bestRank = int.MaxValue; long bestTime = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                int rank = s.Kind == 'd' ? 0 : (s.Kind == 'q' ? 2 : (s.Qq == HiddenAuthorQq ? 3 : 1));
                long time = s.Time > 0 ? s.Time : long.MaxValue - 1;
                if (rank < bestRank || (rank == bestRank && time < bestTime)) { best = i; bestRank = rank; bestTime = time; }
            }
            primary = list[best];
            return true;
        }

        // 合并转发里腾讯把原作者的 QQ 号统一换成的占位号（公开资料可查，不是真人）：很多不同的人都是它，不能当成同一个人
        private const long HiddenAuthorQq = 1094950020;
        private const string HiddenAuthorName = "原作者未知";

        private static string DisplayNameLocked(long qq, long group)
        {
            if (qq == HiddenAuthorQq) return HiddenAuthorName;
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
            if (HiddenAuthorName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) res.Add(HiddenAuthorQq.ToString(CultureInfo.InvariantCulture));
            foreach (var kv in _people)
            {
                if (kv.Key == HiddenAuthorQq) continue; // 以前存下的是某一个人的名字，不能拿来找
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
