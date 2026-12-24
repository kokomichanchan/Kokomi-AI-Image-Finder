using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 从另一份检索器合并：把那一份里有、这边没有的星标、图库、来源档案、QQ 对照表、QQ 名录和群名补过来 ===
    // · 只补这边没有的：这边已经有的不改、不删；设置不合并；那一份的内容不改。那一份是新版（数据在库里）还是旧版（文本文件）都行。
    // · 先比对，把数量给用户看，点了「合并」才写；写之前先备份。有一个文件读不出来就整个不合并，免得漏了还以为合并过了。
    // · 那边早就有、这边却没有的星标和图库，多半是用户在这边取消 / 删掉的：单独列出来，默认不带。
    //   「早就有」= 比上次从同一个文件夹合并还早（星标看打星时间，图库看那时记下的列表）。
    // · 中途断了不要紧：每一样都是「没有才加」，再合并一次就接上；全部写完才记下这次合并的时间。
    internal static partial class Program
    {
        private static string _mergeFrom;          // 命令行 --merge-from=
        private static bool _merging;              // 只在界面线程里用
        private static Form _frontForm;            // 正开着的比对 / 合并窗口（只在界面线程里用）
        private static int _libsVersion;           // 合并改了「已有图库」：网页据此重新取一份
        private const string MergeBackupDir = "合并前";
        private const int MaxLibs = 100;

        private sealed class MergePlan
        {
            internal string Src; internal long At; // 开始比对的时间（Unix 毫秒）
            internal readonly Dictionary<string, long> Stars = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase), OldStars = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            internal List<FolderFav> Libs = new List<FolderFav>(); internal readonly HashSet<FolderFav> OldLibs = new HashSet<FolderFav>();
            internal readonly List<string> Sources = new List<string>(); internal Dictionary<string, string> Qq;
            internal readonly Dictionary<long, PersonInfo> People = new Dictionary<long, PersonInfo>(); internal readonly Dictionary<long, GroupInfo> Groups = new Dictionary<long, GroupInfo>();
            internal int PeopleN, GroupsN; internal string LibList;
            internal bool Nothing { get { return Stars.Count + OldStars.Count + Libs.Count + Sources.Count + Qq.Count + PeopleN + GroupsN == 0; } }
        }

        // ---------- 入口：托盘菜单、网页「选项」 ----------
        /// <summary>网页「选项」里的按钮：在电脑上弹出和托盘菜单一样的窗口，马上返回，不等它做完。手机用不了（不在 LanPostPaths 里）。</summary>
        private static Dictionary<string, object> OpenMergeFromPage()
        {
            if (_uiForm == null || _uiForm.IsDisposed) return new Dictionary<string, object> { { "error", "程序界面线程不可用" } };
            _uiForm.BeginInvoke((MethodInvoker)RunMerge);
            return new Dictionary<string, object> { { "ok", true } };
        }

        private static void RunMerge()
        {
            if (_merging) { if (_frontForm != null && !_frontForm.IsDisposed) ToFront(_frontForm); return; } // 已经开着：叫到最前面来
            _merging = true;
            try
            {
                string src = _mergeFrom ?? MergeSource(); _mergeFrom = null;
                while (true)
                {
                    if (string.IsNullOrEmpty(src) && (src = PickMergeSource()) == null) return;
                    MergePlan plan = null; string from = src;
                    var err = RunWithProgress("正在比对两边的数据", null, p => plan = PlanMerge(p, from), "还在比对，现在停下不会改动任何数据。", 0);
                    if (err != null) { MergeSay("没有合并。\n\n" + (err is ImportStopped ? err.Message : "比对时出错：" + err.Message), err); return; }
                    if (plan.Nothing) { MergeSay("没有要合并的：那一份里有的，这边都有了。\n\n那一份在：" + src, null); return; }
                    var r = AskMerge(plan);
                    if (r == DialogResult.Retry) { src = null; continue; }
                    if (r != DialogResult.Yes) return;
                    string msg = null;
                    err = RunWithProgress("正在合并", null, p => msg = DoMerge(p, plan, false), "现在停下不会改动任何数据。", 0);
                    if (err != null) MergeSay(err is ImportStopped ? err.Message : "合并时出错：" + err.Message + "\n\n写进去的都是完整的，稍后再合并一次就会接着补。", err);
                    else MergeSay(msg, null);
                    return;
                }
            }
            finally { _merging = false; }
        }

        /// <summary>从网页点开时浏览器在最前面，新窗口会被压在后面：显示时放到最前面，但不一直压着别的窗口。</summary>
        private static void FrontOnShow(Form f) { _frontForm = f; f.TopMost = true; f.Shown += delegate { ToFront(f); }; }
        private static void ToFront(Form f) { f.TopMost = true; f.TopMost = false; f.Activate(); }

        private static void MergeSay(string msg, Exception err)
        {
            string line = "从另一份检索器合并：" + msg.Replace("\n\n", " ").Replace("\n", "；");
            if (err != null) LogError(line, err is ImportStopped ? null : err); else LogInfo(line);
            if (!_quietForTest && _running) ShowTopMostMessage(msg, AppTitle, MessageBoxButtons.OK, err != null ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        /// <summary>上次合并用的那个文件夹；没有合并过、不在了就返回空，让用户选。</summary>
        private static string MergeSource() { string s = ArRead("", "读取合并记录", db => MergeFromMeta(db)); return HasAppData(s) && !IsAppDir(s) ? s : null; }
        private static string MergeFromMeta(SqlDb db) { return GetDbMeta(db, "merge_from") ?? GetDbMeta(db, "import_from"); }
        private static bool IsAppDir(string dir) { return string.Equals(NormDir(dir), NormDir(AppDir), StringComparison.OrdinalIgnoreCase); }
        private static string ArchiveDbIn(string dir) { return Path.Combine(dir, Path.GetFileName(ArchiveDbPath)); }
        private static bool HasAppData(string dir) { try { return OldFiles(dir).Count > 0 || !string.IsNullOrEmpty(dir) && File.Exists(ArchiveDbIn(dir)); } catch { return false; } }

        private static string PickMergeSource()
        {
            if (_quietForTest) return null;
            while (true)
            {
                string d = PickPathOnUiThread("folder", "", "选另一份检索器所在的文件夹（程序和数据放在一起的那个）");
                if (string.IsNullOrEmpty(d)) return null;
                if (HasAppData(d) && !IsAppDir(d)) return d;
                ShowTopMostMessage(IsAppDir(d) ? "这就是现在这个检索器自己的文件夹，请选另一份。" : "这个文件夹里没有检索器的数据，换一个试试。", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        // ---------- 比对（只读） ----------
        private static MergePlan PlanMerge(ImportProgress p, string src)
        {
            if (!HasAppData(src)) throw new ImportStopped("这个文件夹里没有检索器的数据：\n" + src);
            if (_arBroken) throw new ImportStopped("来源档案的数据库坏了。请先从托盘退出、重新打开程序，修好以后再合并。");
            while (_running) { bool busy; lock (_stateLock) busy = _scanning; if (!busy) break; p.Set("正在等图库扫描完…", 0); Thread.Sleep(300); } // 给扫描让路
            var plan = new MergePlan { Src = src, At = UnixMs(DateTime.UtcNow) };
            long since = 0; var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ArRead(false, "读取合并记录", db =>
            {
                if (!string.Equals(NormDir(MergeFromMeta(db)), NormDir(src), StringComparison.OrdinalIgnoreCase)) return true; // 和上次不是同一个文件夹：没有「早就有」可言
                DateTime t;
                if (!long.TryParse(GetDbMeta(db, "merge_time"), out since) && DateTime.TryParse(GetDbMeta(db, "import_time"), out t)) since = UnixMs(t.ToUniversalTime());
                foreach (string s in (GetDbMeta(db, "merge_libs") ?? "").Split('\n')) if (s.Length > 0) seen.Add(s);
                return true;
            });

            p.Set("正在比对星标和图库…", 3);
            var stars = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); ReadForMerge(src, "image_stars.json", "星标", t => ParseStars(t, stars));
            lock (_starLock)
            {
                var mine = EnsureStarsLoadedLocked(); if (mine == null) throw new ImportStopped("这边的星标文件暂时读不了（可能被别的程序占用），稍后再试一次。");
                foreach (var kv in stars) if (!mine.ContainsKey(kv.Key)) (kv.Value > since ? plan.Stars : plan.OldStars)[kv.Key] = kv.Value;
            }
            AppConfig cfg = null; ReadForMerge(src, Path.GetFileName(ConfigPath), "配置", t => (cfg = NewJson().Deserialize<AppConfig>(t)) != null);
            plan.LibList = LibListText(cfg);
            var have = new HashSet<string>(FolderFavsSnapshot().Select(f => NormDir(f.path)), StringComparer.OrdinalIgnoreCase);
            if (cfg != null && cfg.folder_favs != null)
                foreach (var f in cfg.folder_favs)
                {
                    string d = f == null ? "" : NormDir(f.path);
                    if (d.Length == 0 || !have.Add(d)) continue;
                    plan.Libs.Add(f); if (seen.Contains(d)) plan.OldLibs.Add(f);
                }

            p.Set("正在比对 QQ 名录…", 8);
            ReadForMerge(src, "qq_people.json", "QQ 名录", t => ParsePeople(t, plan.People)); ReadForMerge(src, "qq_groups.json", "群名录", t => ParseGroups(t, plan.Groups));
            lock (_srcLock) { EnsureSourcesLoadedLocked(); MergeDirectoriesLocked(plan, false); }

            PlanArchive(p, plan, cfg);
            LogInfo("从另一份检索器合并，比对好了：" + MergeText(plan, "、") + "；早就有而这边没有的：星标 " + plan.OldStars.Count + "、图库 " + plan.OldLibs.Count);
            return plan;
        }

        /// <summary>来源档案和 QQ 对照表：那边有、这边没有的。那边是新版就读它的库，是旧版（或者自己文件夹里的旧文件，DbUpgrade.cs）就读文本文件。</summary>
        private static void PlanArchive(ImportProgress p, MergePlan plan, AppConfig cfg)
        {
            HashSet<long> keys; lock (_srcLock) { EnsureSourcesLoadedLocked(); keys = new HashSet<long>(_srcKeys); }
            string dbFile = ArchiveDbIn(plan.Src); bool bad = false;
            if (IsAppDir(plan.Src) || !File.Exists(dbFile))
            {
                ReadOldLines(p, Path.Combine(plan.Src, OldSourcesName), "正在比对来源档案", 10, 60, line =>
                {
                    if (line.Length == 0 || line[0] == '#') return;
                    var c = line.Split('\t'); byte[] md5; Sighting v;
                    if (ParseSourceRow(c, out md5, out v) && keys.Add(SightingKey(c[0], c[6], v.Kind, v.Qq, v.Actor))) plan.Sources.Add(line);
                });
                p.Set("正在比对 QQ 对照表…", 65);
                plan.Qq = ReadOldQqMaps(plan.Src, cfg, ref bad); if (bad) throw new ImportStopped("那边的 QQ 对照表读不出来，稍后再试一次。");
            }
            else
                try
                {
                    using (var db = new SqlDb(dbFile, false, false))
                    {
                        db.Exec("PRAGMA query_only=1"); int ver, n = 0;
                        if (!int.TryParse(GetDbMeta(db, "schema"), out ver)) throw new ImportStopped("那边的来源档案打不开：" + dbFile);
                        if (ver > ArchiveSchemaVer) throw new ImportStopped("那一份检索器的版本更新，请先把这边更新到一样的版本再合并。");
                        long all = Math.Max(1, db.ScalarLong("SELECT count(*) FROM sources"));
                        using (var q = db.Prepare("SELECT " + SourceCols + ",h FROM sources ORDER BY id"))
                            while (q.Step())
                            {
                                if (++n % 20000 == 0) p.Set("正在比对来源档案 " + n + " 条…", 10 + (int)(50L * n / all));
                                if (keys.Add(q.Long(7))) plan.Sources.Add(SourceLine(q));
                            }
                        p.Set("正在比对 QQ 对照表…", 65);
                        plan.Qq = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        using (var q = db.Prepare("SELECT key,qq FROM qqmap")) while (q.Step()) plan.Qq[q.Text(0)] = q.TextOrInt(1);
                    }
                }
                catch (SqlError ex) { throw new ImportStopped("那边的来源档案读不出来：" + ex.Message + "\n\n先打开那一份检索器，让它修好，再来合并。"); }
            p.Set("正在比对 QQ 对照表…", 85);
            var ks = ArRead(null, "比对 QQ 对照表", db => { var h = new HashSet<long>(); var q = db.Cached("SELECT k FROM qqmap"); while (q.Step()) h.Add(q.Long(0)); return h; });
            if (ks == null) throw new ImportStopped("这边的 QQ 对照表暂时读不了，稍后再试一次。");
            plan.Qq = plan.Qq.Where(kv => !ks.Contains(UpperKey(kv.Key, 0, kv.Key.Length))).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>文件不存在 = 那边没有这一样；在却读不出来就停下。</summary>
        private static void ReadForMerge(string src, string file, string what, Func<string, bool> parse)
        {
            string path = Path.Combine(src, file);
            if (ReadOldJson(path, what, parse) == null && (File.Exists(path) || File.Exists(path + ".bak"))) throw new ImportStopped("那边的" + what + "文件暂时读不出来，稍后再试一次。");
        }

        private static long UnixMs(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
        private static string LibListText(AppConfig c) { return c == null || c.folder_favs == null ? "" : string.Join("\n", c.folder_favs.Where(f => f != null).Select(f => NormDir(f.path)).ToArray()); }

        /// <summary>名录：没有的人和群加上；已经有的只补空着的昵称、没有的群名片（那一份更旧时不补名片：可能是后来清掉的）。write = false 只数数。</summary>
        private static void MergeDirectoriesLocked(MergePlan plan, bool write)
        {
            plan.PeopleN = plan.GroupsN = 0;
            foreach (var kv in plan.People)
            {
                PersonInfo me;
                if (!_people.TryGetValue(kv.Key, out me)) { plan.PeopleN++; if (write) _people[kv.Key] = kv.Value; continue; }
                bool nick = me.Nick.Length == 0 && kv.Value.Nick.Length > 0;
                var cards = kv.Value.Last < me.Last ? new List<KeyValuePair<long, string>>() : kv.Value.Cards.Where(c => !me.Cards.ContainsKey(c.Key)).ToList();
                if (!nick && cards.Count == 0) continue;
                plan.PeopleN++; if (!write) continue;
                if (nick) me.Nick = kv.Value.Nick;
                foreach (var c in cards) me.Cards[c.Key] = c.Value;
            }
            foreach (var kv in plan.Groups)
            {
                GroupInfo me; bool has = _groups.TryGetValue(kv.Key, out me);
                if (has && (me.Name.Length > 0 || kv.Value.Name.Length == 0)) continue;
                plan.GroupsN++; if (!write) continue;
                if (has) me.Name = kv.Value.Name; else _groups[kv.Key] = kv.Value;
            }
        }

        private static string MergeText(MergePlan p, string sep)
        {
            var s = new List<string>(); Action<string, int, string> add = (what, n, unit) => { if (n > 0) s.Add(what + " " + n + " " + unit); };
            add("星标", p.Stars.Count, "个"); add("图库", p.Libs.Count - p.OldLibs.Count, "个"); add("来源档案", p.Sources.Count, "条"); add("QQ 对照表", p.Qq.Count, "条"); add("QQ 名录", p.PeopleN, "人"); add("群名", p.GroupsN, "个");
            return s.Count == 0 ? "没有新增的" : string.Join(sep, s.ToArray());
        }

        // ---------- 问一声 ----------
        /// <summary>Yes = 合并（plan 里只留下勾选的）；Retry = 换个文件夹；其它 = 不合并。</summary>
        private static DialogResult AskMerge(MergePlan plan)
        {
            if (_quietForTest) { DropUnpicked(plan, plan.Libs.Where(f => !plan.OldLibs.Contains(f)), false); return DialogResult.Yes; }
            using (var f = NewDialog(520))
            {
                FrontOnShow(f);
                int y = 18; CheckedListBox libs = null; CheckBox old = null;
                Action<string, int> label = (t, lines) => { f.Controls.Add(new Label { Left = 20, Top = y, Width = 480, Height = lines * 20 + 4, Text = t }); y += lines * 20 + 10; };
                string what = MergeText(plan, "\r\n· "); int n = what.Split('\n').Length;
                label("从这里的检索器合并：\r\n" + plan.Src, 3);
                label("这次会新增：\r\n· " + what, n + 1);
                if (plan.Libs.Count > 0)
                {
                    label("图库（不想要的去掉勾）：", 1); y -= 6;
                    libs = new CheckedListBox { Left = 20, Top = y, Width = 480, Height = Math.Min(6, plan.Libs.Count) * 22 + 8, CheckOnClick = true, IntegralHeight = false, HorizontalScrollbar = true };
                    foreach (var l in plan.Libs) libs.Items.Add((plan.OldLibs.Contains(l) ? "（以前就有，可能是你在这边删掉的）" : "") + (string.IsNullOrEmpty(l.name) ? l.path : l.name), !plan.OldLibs.Contains(l));
                    f.Controls.Add(libs); y += libs.Height + 10;
                }
                if (plan.OldStars.Count > 0)
                {
                    old = new CheckBox { Left = 20, Top = y, Width = 480, Height = 44, Text = "把 " + plan.OldStars.Count + " 个以前就有的星标也带过来（这边现在没有，多半是你在这边取消的）" };
                    f.Controls.Add(old); y += 50;
                }
                label("这边已经有的不改、不删，设置不合并，那一份的内容不改。\r\n合并前会先备份一份。", 2);
                Action<string, int, int, DialogResult> btn = (t, x, w, r) => { var b = new Button { Text = t, Left = x, Top = y, Width = w, Height = 32, DialogResult = r }; f.Controls.Add(b); if (r == DialogResult.Yes) f.AcceptButton = b; else if (r == DialogResult.Cancel) f.CancelButton = b; };
                btn("合并", 20, 130, DialogResult.Yes); btn("选别的文件夹", 160, 140, DialogResult.Retry); btn("不合并", 310, 130, DialogResult.Cancel);
                f.ClientSize = new Size(520, y + 50);
                var res = f.ShowDialog();
                if (res == DialogResult.Yes) DropUnpicked(plan, plan.Libs.Where((l, i) => libs.GetItemChecked(i)), old != null && old.Checked);
                return res;
            }
        }

        private static void DropUnpicked(MergePlan plan, IEnumerable<FolderFav> libs, bool oldStars)
        {
            plan.Libs = libs.ToList(); plan.OldLibs.Clear();
            if (oldStars) foreach (var kv in plan.OldStars) plan.Stars[kv.Key] = kv.Value;
        }

        // ---------- 写入 ----------
        /// <param name="refill">true = 补自己文件夹里旧文件的记录（DbUpgrade.cs），不是和另一份合并。</param>
        private static string DoMerge(ImportProgress p, MergePlan plan, bool refill)
        {
            if (_configWriteBlocked && plan.Libs.Count > 0) throw new ImportStopped("没有合并：这边的配置文件启动时没读出来，图库存不进去。请重新打开程序再试。");
            if (_directoriesWriteBlocked && plan.PeopleN + plan.GroupsN > 0) throw new ImportStopped("没有合并：这边的 QQ 名录启动时没读出来。请重新打开程序再试。");
            while (!Monitor.TryEnter(_qceSyncLock, 300)) p.Set("正在等 QCE 同步做完…", 0); // 和自动同步共用一把锁（审查 D10）
            try
            {
                p.Set("正在备份…", 5); BackupBeforeMerge();
                p.Set("正在写入…", 20); p.NoCancel = true;
                const int Batch = 20000; int sources = 0, qq = 0, stars = 0, libs = 0, left = 0;
                for (int i = 0; i < plan.Sources.Count; i += Batch) // 分批：每批之间让别的操作能用到来源档案
                {
                    p.Set("正在写入来源档案 " + i + " 条…", 20 + (int)(50L * i / plan.Sources.Count));
                    lock (_srcLock)
                    {
                        var rows = new List<string>();
                        foreach (string line in plan.Sources.Skip(i).Take(Batch))
                        {
                            var c = line.Split('\t'); byte[] md5; Sighting v; ParseSourceRow(c, out md5, out v);
                            if (!_srcKeys.Add(SightingKey(c[0], c[6], v.Kind, v.Qq, v.Actor))) continue; // 比对以后自己同步到了
                            AddSightingToIndex(_srcByMd5, c[0], v); rows.Add(line);
                        }
                        if (!AppendSourceRowsLocked(rows)) throw new ImportStopped("没合并完：来源档案暂时写不进去，可能被别的程序占用。\n\n已经写进去的不会丢，稍后再合并一次就会接着补。");
                        sources += rows.Count;
                    }
                }
                if (plan.Qq.Count > 0)
                {
                    p.Set("正在写入 QQ 对照表…", 72);
                    if (!ArWrite("合并 QQ 对照表", db =>
                    {
                        qq = 0;
                        foreach (var kv in plan.Qq.OrderBy(x => UpperKey(x.Key, 0, x.Key.Length)))
                        {
                            var s = db.Cached("INSERT OR IGNORE INTO qqmap(k,key,qq) VALUES(?,?,?)"); s.Bind(1, UpperKey(kv.Key, 0, kv.Key.Length)).Bind(2, kv.Key).BindTextOrInt(3, kv.Value); s.Run(); qq += (int)db.Changes;
                        }
                    })) throw new ImportStopped("没合并完：QQ 对照表暂时写不进去，可能被别的程序占用。\n\n已经写进去的不会丢，稍后再合并一次就会接着补。");
                    Interlocked.Increment(ref _qqMapVer);
                }
                p.Set("正在写入名录、星标、图库…", 80);
                if (plan.PeopleN + plan.GroupsN > 0)
                    lock (_srcLock) { MergeDirectoriesLocked(plan, true); _directoriesDirty = true; SaveDirectoriesLocked(); if (_directoriesDirty) throw new ImportStopped("没合并完：QQ 名录暂时存不进去，可能被别的程序占用。\n\n稍后再合并一次。"); }
                if (plan.Stars.Count > 0) stars = MergeStars(plan.Stars);
                if (plan.Libs.Count > 0)
                {
                    var added = new List<FolderFav>();
                    lock (_stateLock)
                    {
                        if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                        foreach (var l in plan.Libs)
                        {
                            if (_config.folder_favs.Any(x => x != null && string.Equals(NormDir(x.path), NormDir(l.path), StringComparison.OrdinalIgnoreCase))) continue;
                            if (_config.folder_favs.Count >= MaxLibs) { left++; continue; }
                            _config.folder_favs.Add(l); added.Add(l);
                        }
                    }
                    if (!SaveConfig()) { lock (_stateLock) foreach (var l in added) _config.folder_favs.Remove(l); throw new ImportStopped("没合并完：图库列表没存进去，配置文件可能被别的程序占用。\n\n稍后再合并一次。"); }
                    libs = added.Count; Interlocked.Increment(ref _libsVersion);
                }
                if (!refill && !ArWrite("记下合并时间", db => { SetDbMeta(db, "merge_from", plan.Src); SetDbMeta(db, "merge_time", plan.At.ToString()); SetDbMeta(db, "merge_libs", plan.LibList); }))
                    LogWarn("合并的内容都写好了，只是没记下时间：下次合并时，这边取消过的星标会当成新的列出来");

                p.Set("正在更新页面上的图片…", 90);
                if (qq > 0) ApplyQqMapToLoadedRecords();
                if (sources + qq + plan.PeopleN + plan.GroupsN > 0) ApplySourceArchiveToLoaded(); // 来源档案的结果最后应用，优先于旧映射
                var done = new List<string>(); Action<string, int, string> add = (what, n, unit) => { if (n > 0) done.Add(what + " " + n + " " + unit); };
                add("星标", stars, "个"); add("图库", libs, "个"); add("来源档案", sources, "条"); add("QQ 对照表", qq, "条"); add("QQ 名录", plan.PeopleN, "人"); add("群名", plan.GroupsN, "个");
                if (done.Count == 0) return "没有新增什么。";
                lock (_stateLock) { _dataVersion++; _lastSyncNotice = (refill ? "已补上旧版本里收的记录：" : "已从另一份检索器合并：") + string.Join("，", done.ToArray()); }
                return "合并好了，新增：\n· " + string.Join("\n· ", done.ToArray()) + (left > 0 ? "\n\n还有 " + left + " 个图库没加：已有图库最多 " + MaxLibs + " 个，先删掉一些再合并。" : "") + (libs > 0 ? "\n\n新加的图库第一次打开要读一遍图，会慢一些。" : "");
            }
            finally { Monitor.Exit(_qceSyncLock); }
        }

        private static int MergeStars(Dictionary<string, long> add)
        {
            lock (_starLock)
            {
                var dict = EnsureStarsLoadedLocked(); if (dict == null) throw new ImportStopped("没合并完：这边的星标文件暂时读不了，可能被别的程序占用。\n\n稍后再合并一次。");
                var added = new List<string>();
                foreach (var kv in add) if (!dict.ContainsKey(kv.Key)) { dict[kv.Key] = kv.Value; added.Add(kv.Key); }
                if (added.Count == 0) return 0;
                try { SaveStarsLocked(dict); }
                catch (Exception ex) { foreach (string k in added) dict.Remove(k); LogError("合并星标", ex); throw new ImportStopped("没合并完：星标没存进去，星标文件可能被别的程序占用。\n\n稍后再合并一次。"); }
                return added.Count;
            }
        }

        /// <summary>小数据文件存一份到 backup_auto\合并前\时间\（留最近 5 份）；来源档案今天还没备份过就先备份。备份没做成就不合并。</summary>
        private static void BackupBeforeMerge()
        {
            try
            {
                lock (_srcLock) if (_directoriesDirty) SaveDirectoriesLocked(); // 先把内存里还没存的名录存好，备份里才是最新的
                string root = Path.Combine(AutoBackupRoot, MergeBackupDir), dir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
                Directory.CreateDirectory(dir);
                foreach (string f in SmallDataFiles) if (File.Exists(Path.Combine(AppDir, f))) File.Copy(Path.Combine(AppDir, f), Path.Combine(dir, f), true);
                BackupArchiveNow();
                if (!ArchiveBackedUpToday()) throw new IOException("来源档案没有备份成功");
                foreach (string d in Directory.GetDirectories(root).OrderByDescending(d => d, StringComparer.Ordinal).Skip(5)) try { Directory.Delete(d, true); } catch { }
            }
            catch (Exception ex) { LogError("合并前备份", ex); throw new ImportStopped("没有合并：合并前的备份没做成（" + ex.Message + "）。\n\n没有改动任何数据，稍后再试一次。"); }
        }
    }
}
