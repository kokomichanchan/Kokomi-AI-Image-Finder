using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp
{
    // === 已有图库：扫描过的图库自动加入列表；删除图库时连带删掉它的缓存数据（v2.4，2026-12-03）===
    // 列表仍存在配置 folder_favs 里（v2.1 叫「图库收藏」）。删除 = 从列表去掉 + 删掉只属于这个图库的：
    //   · 索引（图片索引数据库里路径在该文件夹下的条目，在一个事务里删）
    //   · 星标（非 NTQQ 文件的「path:」键；NTQQ 的 MD5 键只有别的图库里都没有这张图时才删）
    //   · 缩略图（按 路径|修改时间|大小 算出 thumb_cache 里的文件名）
    // 和列表里其它图库（或正在打开的图库）重叠的部分（例如「全部月份」和其中某个月）一律保留。
    // 不删：原图文件、聊天记录档案（来源档案数据库 / qq_people / qq_groups）、QQ 映射表。正在打开的图库不能删。
    internal static partial class Program
    {
        private sealed class LibraryPurgePlan
        {
            public string Target = "";
            public List<int> Dirs = new List<int>(); public bool ReadOk; // 要删的文件夹（编号）；索引完整读出来了没有
            public bool IsCurrent;
            public int TotalUnder;                 // 缓存里在这个文件夹下的条目
            public int Shared;                     // 其中和别的图库重叠、会保留的
            public List<string> SharedWith = new List<string>();
            public List<CacheEntry> Entries = new List<CacheEntry>();   // 要删的缓存条目
            public List<string> StarKeys = new List<string>();          // 要删的星标键
            public List<string> ThumbFiles = new List<string>();        // 存在的缩略图文件
            public long ThumbBytes;
            public bool ThumbEstimated;            // 文件太多、统计超时：按比例估算
            public int ThumbEstimate;
        }

        /// <summary>用来比较两个文件夹是不是同一个（结尾不带反斜杠，盘根是「D:」）。要存下来、拿去扫描的路径用 CleanFolderPath。</summary>
        private static string NormDir(string p)
        {
            string s = (p ?? "").Trim().Trim('"');
            if (s.Length == 2 && s[1] == ':') s += "\\";   // 只写「D:」会被当成那个盘的当前文件夹
            try { return Path.GetFullPath(s).TrimEnd('\\', '/'); } catch { return (p ?? "").Trim().TrimEnd('\\', '/'); }
        }

        /// <summary>
        /// 图库路径统一成一种写法：去掉两头的空格和引号、正斜杠换成反斜杠、算掉「..」、去掉结尾的反斜杠（盘根「D:\」保留）。
        /// 扫描出来的图按「图库路径 + \」认子文件夹、还原和删掉的图，写法不一样就对不上。不是完整路径（「..」「D:abc」「\abc」）返回空。
        /// </summary>
        private static string CleanFolderPath(string p)
        {
            string s = (p ?? "").Trim().Trim('"').Trim().Replace('/', '\\');
            if (s.Length == 2 && s[1] == ':') s += "\\";
            if (!s.StartsWith("\\\\") && !(s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':' && s[2] == '\\')) return "";
            try { s = Path.GetFullPath(s); } catch { return s; }   // 有不允许的字符：原样返回，后面会当成「不存在」
            string t = s.TrimEnd('\\');
            return t.Length == 2 ? t + "\\" : t;
        }

        private static bool PathUnder(string path, string dirPrefix) // dirPrefix 以 \ 结尾
        {
            return path != null && path.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 扫描时自动加入「已有图库」：已在列表里就不加（检查和加入在同一把锁里，两处同时调用也不会重复）；
        /// 已有的 QQ 图库名字还是「QQ 号码 · …」而现在能查到昵称时，顺便补上昵称（用户改过的名字不动）。
        /// </summary>
        private static void AutoAddLibrary(string folder, string kindChoice = "")
        {
            try
            {
                string p = NormDir(folder);
                if (p.Length == 0 || !Directory.Exists(p)) return;
                if (kindChoice != "qq" && kindChoice != "folder") kindChoice = "";
                var fav = BuildFolderFav(p, kindChoice);   // 可能要查昵称，放在锁外
                bool changed = false;
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var same = _config.folder_favs.FirstOrDefault(f => f != null && string.Equals(NormDir(f.path), p, StringComparison.OrdinalIgnoreCase));
                    if (same != null)
                    {
                        if (kindChoice.Length > 0 && same.kind != kindChoice)
                        { same.kind = kindChoice; same.qq = fav.qq; same.name = fav.name; changed = true; }   // 用户在引导里换了类型：照这次选的
                        else if (same.kind == "qq" && fav.kind == "qq" && same.name != fav.name && same.name.StartsWith("QQ " + same.qq + " · ", StringComparison.Ordinal) && !fav.name.StartsWith("QQ ", StringComparison.Ordinal))
                        { same.name = fav.name; changed = true; }
                    }
                    else if (_config.folder_favs.Count < 100) { _config.folder_favs.Add(fav); changed = true; }
                    if (changed && string.Equals(NormDir(_currentFolder ?? ""), p, StringComparison.OrdinalIgnoreCase)) _isQqLibrary = CurrentLibraryIsQqLocked();   // 正在看的就是它：马上按新的类型显示
                }
                if (!changed) return;
                SaveConfig(); System.Threading.Interlocked.Increment(ref _libsVersion); // 已经开着的网页据此重新取一份「已有图库」
                LogInfo("已有图库更新：" + fav.name + "（" + p + "）");
            }
            catch (Exception ex) { LogError("自动加入已有图库失败", ex); }
        }

        /// <summary>载入配置时合并重复的图库（v2.4 刚上线时启动瞬间可能加重两条）：同一路径只留一条，优先留名字更完整的。</summary>
        private static void DedupeFolderFavs()
        {
            if (_config.folder_favs == null) { _config.folder_favs = new List<FolderFav>(); return; }
            var res = new List<FolderFav>();
            foreach (var f in _config.folder_favs)
            {
                if (f == null || string.IsNullOrEmpty(f.path)) continue;
                int i = res.FindIndex(x => string.Equals(NormDir(x.path), NormDir(f.path), StringComparison.OrdinalIgnoreCase));
                if (i < 0) res.Add(f);
                else if ((f.name ?? "").Length > (res[i].name ?? "").Length && (res[i].name ?? "").StartsWith("QQ ", StringComparison.Ordinal)) res[i] = f;
            }
            _config.folder_favs = res;
        }

        private static LibraryPurgePlan PlanLibraryPurge(string target, int thumbBudgetMs)
        {
            var plan = new LibraryPurgePlan { Target = NormDir(target) };
            string prefix = plan.Target + "\\";
            string cur;
            List<FolderFav> favs;
            lock (_stateLock) { cur = _currentFolder ?? ""; favs = FolderFavsSnapshotLocked(); }
            plan.IsCurrent = cur.Length > 0 && string.Equals(NormDir(cur), plan.Target, StringComparison.OrdinalIgnoreCase);
            // 其它还在的图库（含正在打开的）：和它们重叠的数据保留
            var others = new List<KeyValuePair<string, string>>();   // (前缀, 名字)
            foreach (var f in favs)
            {
                string d = NormDir(f.path);
                if (!string.Equals(d, plan.Target, StringComparison.OrdinalIgnoreCase)) others.Add(new KeyValuePair<string, string>(d + "\\", f.name));
            }
            if (cur.Length > 0 && !plan.IsCurrent && !others.Any(o => string.Equals(o.Key, NormDir(cur) + "\\", StringComparison.OrdinalIgnoreCase)))
                others.Add(new KeyValuePair<string, string>(NormDir(cur) + "\\", "正在打开的图库"));

            // 按文件夹看：整个文件夹要么都和别的图库共用，要么都不共用
            var sharedNames = new HashSet<string>(); var sharedDirs = new HashSet<int>();
            foreach (int d in DirIdsUnder(prefix))
            {
                bool shared = false;
                foreach (var o in others) if (PathUnder(DirOf(d) + "\\x", o.Key)) { shared = true; sharedNames.Add(o.Value); }
                if (shared) sharedDirs.Add(d); else plan.Dirs.Add(d);
            }
            var stars = GetStarKeysSnapshot(); var starMd5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            plan.ReadOk = IxRead(false, "数图片", db =>
            {
                foreach (int d in sharedDirs) { var q = db.Cached("SELECT count(*) FROM files WHERE d=?"); q.Bind(1, d); if (q.Step()) plan.Shared += q.Int(0); }
                foreach (int d in plan.Dirs)
                {
                    var q = db.Cached("SELECT f,t,s FROM files WHERE d=?"); q.Bind(1, d); string dir = DirOf(d);
                    while (q.Step())
                    {
                        string p = JoinDir(dir, q.Text(0));
                        plan.Entries.Add(new CacheEntry { p = p, t = q.Long(1), s = q.Long(2) });
                        if (stars.Count == 0) continue;
                        string m = ExtractNtqqMd5Key(p), k = PathStarKey(p.ToLowerInvariant());
                        if (m.Length > 0 && stars.Contains(m)) starMd5.Add(m);
                        if (stars.Contains(k)) plan.StarKeys.Add(k);
                    }
                }
                return true;
            });
            plan.TotalUnder = plan.Shared + plan.Entries.Count;
            // 同一张 NTQQ 图（同 MD5）在别处还有：星标保留
            if (starMd5.Count > 0)
            {
                var mine = new HashSet<int>(plan.Dirs); var half = StarMd5Halves(starMd5); var elsewhere = new List<string>();
                IxReadParallel("查同一张图的文件", 8, (db, lo, hi, n) =>
                {
                    var q = db.Cached("SELECT d,f FROM files WHERE k BETWEEN ? AND ?"); q.Bind(1, lo).Bind(2, hi); ulong m1, m2;
                    while (q.Step())
                    {
                        if (mine.Contains(q.Int(0))) continue;
                        string f = q.Text(1); if (ParseMd5Key(f, out m1, out m2) && half.Contains(m1)) lock (elsewhere) elsewhere.Add(ExtractNtqqMd5Key(f));
                    }
                });
                foreach (string m in elsewhere) starMd5.Remove(m);
                plan.StarKeys.AddRange(starMd5);
            }
            plan.SharedWith = sharedNames.ToList();
            if (thumbBudgetMs >= 0) CountPlanThumbs(plan, thumbBudgetMs);
            return plan;
        }

        /// <summary>缩略图：按缓存里记的修改时间 / 大小算文件名（与 GetThumbPath 一致）；budgetMs > 0 时限时统计、按比例估算，0 = 全部。</summary>
        private static void CountPlanThumbs(LibraryPurgePlan plan, int thumbBudgetMs)
        {
            var sw = Stopwatch.StartNew();
            int checkedN = 0;
            foreach (var ce in plan.Entries)
            {
                if (thumbBudgetMs > 0 && sw.ElapsedMilliseconds > thumbBudgetMs) { plan.ThumbEstimated = true; break; }
                checkedN++;
                string tp = GetThumbPath(new ImageRecord { path = ce.p, mtime = ce.t, size = ce.s });
                try { var fi = new FileInfo(tp); if (fi.Exists) { plan.ThumbFiles.Add(tp); plan.ThumbBytes += fi.Length; } } catch { }
            }
            plan.ThumbEstimate = plan.ThumbEstimated && checkedN > 0 ? (int)((long)plan.ThumbFiles.Count * plan.Entries.Count / checkedN) : plan.ThumbFiles.Count;
            if (plan.ThumbEstimated && checkedN > 0) plan.ThumbBytes = plan.ThumbBytes * plan.Entries.Count / checkedN;
        }

        private static Dictionary<string, object> PreviewLibraryDelete(string path)
        {
            var plan = PlanLibraryPurge(path, 4000);
            return new Dictionary<string, object>
            {
                { "ok", true }, { "path", plan.Target }, { "is_current", plan.IsCurrent },
                { "index", plan.Entries.Count }, { "shared", plan.Shared }, { "shared_with", plan.SharedWith },
                { "stars", plan.StarKeys.Count }, { "thumbs", plan.ThumbEstimate }, { "thumb_bytes", plan.ThumbBytes }, { "thumbs_estimated", plan.ThumbEstimated }
            };
        }

        private static string _deletingLibrary;   // 正在删除的图库（这期间不允许扫描它，审查 A5）

        /// <summary>正在删除这个文件夹（或它的上级 / 下级）时返回 true：/api/scan 据此拒绝扫描。</summary>
        private static bool IsLibraryBeingDeleted(string folder)
        {
            string d = _deletingLibrary;
            if (string.IsNullOrEmpty(d)) return false;
            string f = NormDir(folder);
            return string.Equals(f, d, StringComparison.OrdinalIgnoreCase) || PathUnder(f + "\\", d + "\\") || PathUnder(d + "\\", f + "\\");
        }

        /// <summary>
        /// 删除图库（v2.4，v2.9 按审查 A5 / B3 改）：
        /// · 只接受「已有图库」列表里的路径；正在打开的、正在扫描时都不能删，开始修改前在锁里再查一次；
        /// · **星标一律保留**（星标按图片 MD5 / 路径记，以后重新扫描这个文件夹星标还在）；
        /// · 先删索引（一个事务），成功后才从列表去掉、再删缩略图；索引没删成就什么都不动，图库留在列表里可以再删。
        /// </summary>
        private static Dictionary<string, object> DeleteLibrary(string path)
        {
            string target = NormDir(CleanFolderPath(path));   // 盘符根目录（「D:\」→「D:」）也能当图库，所以长度只要够 2
            if (target.Length < 2 || !Path.IsPathRooted(target) || target[1] != ':' && !target.StartsWith("\\\\"))
                return new Dictionary<string, object> { { "error", "路径不对：" + path } };
            bool inList;
            lock (_stateLock) { inList = FolderFavsSnapshotLocked().Any(f => string.Equals(NormDir(f.path), target, StringComparison.OrdinalIgnoreCase)); }
            if (!inList) return new Dictionary<string, object> { { "error", "「已有图库」里没有这个图库（可能已经删过了），请刷新页面。" } };

            DropWarmLibraryUnder(target);              // 10 分钟内记住的正好是这个图库：一起放掉（v3.4）
            var plan = PlanLibraryPurge(target, -1);   // 先不算缩略图，删完索引再算（以前要先花几十秒统计缩略图，期间切到这个图库会出事）
            if (!plan.ReadOk) return new Dictionary<string, object> { { "error", "图片索引这次没能完整读取，为了安全这次不删。重启检索器后再试。" } };
            var sw = Stopwatch.StartNew();
            lock (_stateLock)
            {
                if (_scanning) return new Dictionary<string, object> { { "error", "正在扫描，等扫描结束再删除。" } };
                string cur = _currentFolder ?? "";
                if (cur.Length > 0 && string.Equals(NormDir(cur), target, StringComparison.OrdinalIgnoreCase))
                    return new Dictionary<string, object> { { "error", "这是正在打开的图库，先切换到别的图库再删除。" } };
                _deletingLibrary = target;
            }
            try
            {
                // ① 索引：一个事务里删完；失败就全部撤销、什么都不改（图库留在列表里，可以稍后再删）
                int indexRemoved = 0;
                if (plan.Entries.Count > 0)
                {
                    bool done = IxWrite("删除图库的索引", db =>
                    {
                        indexRemoved = 0;
                        foreach (int d in plan.Dirs)
                        {
                            var q = db.Cached("DELETE FROM prompts WHERE k IN (SELECT k FROM files WHERE d=?)"); q.Bind(1, d); q.Run();
                            q = db.Cached("DELETE FROM files WHERE d=?"); q.Bind(1, d); q.Run(); indexRemoved += db.Changes;
                        }
                    });
                    if (!done) return new Dictionary<string, object> { { "error", "图片索引暂时写不进去，这次没有删除（图库还在列表里，稍后再删一次即可）。" } };
                    _simGlobalDirty = _simGlobalMust = true;
                }
                // ② 从列表去掉
                lock (_stateLock)
                {
                    if (_config.folder_favs != null)
                        _config.folder_favs = _config.folder_favs.Where(f => f != null && !string.Equals(NormDir(f.path), target, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (string.Equals(NormDir(_config.last_folder), target, StringComparison.OrdinalIgnoreCase)) _config.last_folder = "";
                }
                SaveConfig();
                // ③ 缩略图（可能比较慢，但这时已经不影响别的数据）
                CountPlanThumbs(plan, 0);
                int thumbsRemoved = 0; long thumbBytes = 0;
                foreach (string tp in plan.ThumbFiles)
                {
                    try { var fi = new FileInfo(tp); if (fi.Exists) { long len = fi.Length; fi.Delete(); thumbsRemoved++; thumbBytes += len; } } catch { }
                }
                if (thumbsRemoved > 0 && _thumbCacheBytes >= 0)
                {
                    _thumbCacheBytes = Math.Max(0, _thumbCacheBytes - thumbBytes);
                    _thumbCacheFiles = Math.Max(0, _thumbCacheFiles - thumbsRemoved);
                }
                LogInfo("删除图库：索引 " + indexRemoved + " 条、缩略图 " + thumbsRemoved + " 个（" + (thumbBytes >> 20) + " MB），星标保留，与其它图库共用而保留 " + plan.Shared + " 条，耗时 " + sw.ElapsedMilliseconds + " ms");
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "index", indexRemoved }, { "stars_kept", plan.StarKeys.Count }, { "thumbs", thumbsRemoved }, { "thumb_bytes", thumbBytes },
                    { "shared", plan.Shared }, { "folder_favs", FolderFavsSnapshot() }
                };
            }
            finally { _deletingLibrary = null; }
        }
    }
}
