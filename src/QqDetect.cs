using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 首次打开的引导：自动找到这台电脑上 QQ 的数据文件夹（Tencent Files）、列出 QQ 号与月份（v2.1，2026-12-03）===
    // QQ（NTQQ）的图片在「数据文件夹\QQ号\nt_qq\nt_data\Pic\yyyy-MM\Ori|Thumb」。数据文件夹可以在 QQ 设置里改到别的盘，
    // 位置没有写在普通配置文件里，但 QQ 自己的日志 %APPDATA%\QQ\log\*.log 会记下「…\Tencent Files\nt_qq\global\…」这样的路径。
    // 查找顺序：QQ 日志 → 文档\Tencent Files（默认位置）→ 旧版 QQ 的 UserDataInfo.ini → 上次用过的图库 → 各个本地磁盘浅层搜索（限时）。
    internal static partial class Program
    {
        private static readonly Regex QqAccountDirRe = new Regex(@"^[1-9]\d{4,11}$", RegexOptions.Compiled);
        private static readonly Regex TencentFilesInTextRe = new Regex(@"([A-Za-z]:(?:\\\\|\\|/)[^""'\r\n<>|*?]*?Tencent Files)(?=\\\\|\\|/|""|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string NtDataDirOf(string root, string qq) { return Path.Combine(root, qq, "nt_qq", "nt_data"); }
        private static string PicDirOf(string root, string qq) { return Path.Combine(root, qq, "nt_qq", "nt_data", "Pic"); }
        private static string FileDirOf(string root, string qq) { return Path.Combine(root, qq, "nt_qq", "nt_data", "File"); }
        private static string DatalineDirOf(string root, string qq) { return Path.Combine(root, qq, "nt_qq", "nt_data", "dataline"); }

        /// <summary>数据文件夹里有聊天图片/文件图片的 QQ 号（文件夹名是 QQ 号，且有 nt_qq\nt_data\Pic|File|dataline）。</summary>
        private static List<string> QqAccountsUnder(string root)
        {
            var res = new List<string>();
            try
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return res;
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(d);
                    if (QqAccountDirRe.IsMatch(name) && (Directory.Exists(PicDirOf(root, name)) || Directory.Exists(FileDirOf(root, name)) || Directory.Exists(DatalineDirOf(root, name))))
                        res.Add(name);
                }
            }
            catch { }
            return res;
        }

        /// <summary>把用户选的或日志里找到的路径规范成数据文件夹：可以是 Tencent Files 本身、它下面的 QQ 号 / nt_data / Pic / File / dataline / 月份文件夹，或它的上一级。</summary>
        private static string NormalizeQqRoot(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                string p = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');
                string cur = p;
                for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
                {
                    if (QqAccountsUnder(cur).Count > 0) return cur;
                    cur = Path.GetDirectoryName(cur);
                }
                int i = p.IndexOf("\\Tencent Files", StringComparison.OrdinalIgnoreCase);
                if (i >= 0)
                {
                    string root = p.Substring(0, i + "\\Tencent Files".Length);
                    if (QqAccountsUnder(root).Count > 0) return root;
                }
                string inside = Path.Combine(p, "Tencent Files");
                if (QqAccountsUnder(inside).Count > 0) return inside;
            }
            catch { }
            return null;
        }

        private static Dictionary<string, object> DetectQqData()
        {
            var sw = Stopwatch.StartNew();
            var roots = new List<KeyValuePair<string, string>>();   // (数据文件夹, 怎么找到的)
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> add = (path, how) =>
            {
                string r = NormalizeQqRoot(path);
                if (r != null && seen.Add(r)) roots.Add(new KeyValuePair<string, string>(r, how));
            };

            // ① QQ 自己的日志（最新的 20 个）
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (string logDir in new[] { Path.Combine(appData, "QQ", "log"), Path.Combine(appData, "QQ", "logs") })
            {
                try
                {
                    if (!Directory.Exists(logDir)) continue;
                    foreach (var fi in new DirectoryInfo(logDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(20))
                    {
                        string text;
                        try
                        {
                            using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var sr = new StreamReader(fs, Encoding.UTF8))
                            {
                                char[] buf = new char[Math.Min(fs.Length, 4L * 1024 * 1024)];
                                int n = sr.ReadBlock(buf, 0, buf.Length);
                                text = new string(buf, 0, n);
                            }
                        }
                        catch { continue; }
                        foreach (Match m in TencentFilesInTextRe.Matches(text))
                            add(m.Groups[1].Value.Replace("\\\\", "\\").Replace('/', '\\'), "从 QQ 的运行记录里找到");
                        if (roots.Count > 0) break;
                    }
                }
                catch { }
            }
            // ② 默认位置：文档\Tencent Files
            add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Tencent Files"), "QQ 的默认位置");
            // ③ 旧版 QQ 记录的自定义位置
            try
            {
                string ini = Path.Combine(appData, "Tencent", "QQ", "UserDataInfo.ini");
                if (File.Exists(ini))
                    foreach (string line in File.ReadAllLines(ini, Encoding.Default))
                        if (line.StartsWith("UserDataSavePath=", StringComparison.OrdinalIgnoreCase)) add(line.Substring(17), "从旧版 QQ 的设置里找到");
            }
            catch { }
            // ④ 上次用过的图库在 QQ 目录里
            if (!string.IsNullOrEmpty(_config.last_folder)) add(_config.last_folder, "上次用过的图库");
            foreach (var fav in FolderFavsSnapshot()) add(fav.path, "收藏的图库");
            // ⑤ 都没找到：各个本地磁盘浅层搜索「Tencent Files」（最多 3 层、最多 5 秒）
            if (roots.Count == 0) SearchDrivesForTencentFiles(add, 5000);

            var list = new List<object>();
            foreach (var kv in roots) list.Add(new Dictionary<string, object> { { "root", kv.Key }, { "how", kv.Value }, { "accounts", DescribeQqAccounts(kv.Key) } });
            LogInfo("查找 QQ 数据文件夹：找到 " + roots.Count + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
            return new Dictionary<string, object> { { "ok", true }, { "roots", list } };
        }

        private static void SearchDrivesForTencentFiles(Action<string, string> add, int budgetMs)
        {
            var sw = Stopwatch.StartNew();
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "$WinREAgent", "node_modules", ".git" };
            foreach (var drive in DriveInfo.GetDrives())
            {
                try { if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue; } catch { continue; }
                var level = new List<string> { drive.RootDirectory.FullName };
                for (int depth = 0; depth < 3 && level.Count > 0; depth++)
                {
                    var next = new List<string>();
                    foreach (string dir in level)
                    {
                        if (sw.ElapsedMilliseconds > budgetMs) return;
                        string[] subs;
                        try { subs = Directory.GetDirectories(dir); } catch { continue; }
                        foreach (string s in subs)
                        {
                            string name = Path.GetFileName(s);
                            if (skip.Contains(name)) continue;
                            if (name.Equals("Tencent Files", StringComparison.OrdinalIgnoreCase)) { add(s, "在磁盘上找到"); continue; }
                            next.Add(s);
                        }
                    }
                    level = next;
                }
            }
        }

        private static readonly Regex PicMonthRe = new Regex(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

        private static List<object> DescribeQqAccounts(string root)
        {
            var res = new List<object>();
            foreach (string qq in QqAccountsUnder(root))
            {
                string pic = PicDirOf(root, qq);
                string fileDir = FileDirOf(root, qq);
                string datalineDir = DatalineDirOf(root, qq);
                string ntData = NtDataDirOf(root, qq);
                var months = new List<string>();
                DateTime last = DateTime.MinValue;
                try
                {
                    if (Directory.Exists(pic))
                    {
                        foreach (string d in Directory.GetDirectories(pic))
                            if (PicMonthRe.IsMatch(Path.GetFileName(d))) { months.Add(Path.GetFileName(d)); var t = Directory.GetLastWriteTime(d); if (t > last) last = t; }
                    }
                    foreach (string extraDir in new[] { fileDir, Path.Combine(fileDir, "Ori"), Path.Combine(fileDir, "Thumb"), datalineDir })
                    {
                        if (Directory.Exists(extraDir)) { var t = Directory.GetLastWriteTime(extraDir); if (t > last) last = t; }
                    }
                }
                catch { }
                months.Sort(StringComparer.Ordinal);
                string nick = QqNickOf(qq);
                bool hasPic = Directory.Exists(pic);
                res.Add(new Dictionary<string, object>
                {
                    { "qq", qq }, { "nick", nick }, { "pic", hasPic ? pic : ntData }, { "nt_data", ntData }, { "month_count", months.Count },
                    { "first_month", months.Count > 0 ? months[0] : "" }, { "latest_month", months.Count > 0 ? months[months.Count - 1] : "" },
                    { "last_used", last == DateTime.MinValue ? "" : last.ToString("yyyy-MM-dd") }
                });
            }
            // 最近用过的 QQ 号排前面
            return res.OrderByDescending(o => (string)((Dictionary<string, object>)o)["last_used"], StringComparer.Ordinal).ToList();
        }

        /// <summary>某个 QQ 号的各个月份：文件数（Ori + Thumb）与缓存里已读过的数量（0 = 还没扫描过，第一次会慢一些）。</summary>
        private static Dictionary<string, object> DescribeQqMonths(string pic)
        {
            var months = new List<object>();
            string trimmed = (pic ?? "").Trim().TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(trimmed)) return new Dictionary<string, object> { { "error", "找不到这个 QQ 号的图片文件夹：" + pic } };
            string tail = Path.GetFileName(trimmed);
            string ntData = string.Equals(tail, "nt_data", StringComparison.OrdinalIgnoreCase) ? trimmed : (Path.GetDirectoryName(trimmed) ?? trimmed);
            string picDir = string.Equals(tail, "Pic", StringComparison.OrdinalIgnoreCase) ? trimmed : Path.Combine(ntData, "Pic");
            bool hasPic = Directory.Exists(picDir);
            bool hasExtra = Directory.Exists(Path.Combine(ntData, "File")) || Directory.Exists(Path.Combine(ntData, "dataline"));
            string allPath = (hasExtra || !hasPic) && Directory.Exists(ntData) ? ntData : picDir;

            var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string prefix = picDir.TrimEnd('\\') + "\\";
            lock (_cacheFileLock)
            {
                foreach (var key in EnsureCacheLoadedLocked().Keys)
                {
                    if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    int slash = key.IndexOf('\\', prefix.Length);
                    if (slash <= prefix.Length) continue;
                    string seg = key.Substring(prefix.Length, slash - prefix.Length);
                    int c; indexed.TryGetValue(seg, out c); indexed[seg] = c + 1;
                }
            }
            long total = 0;
            try
            {
                if (hasPic)
                {
                    foreach (string d in Directory.GetDirectories(picDir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        string name = Path.GetFileName(d);
                        if (!PicMonthRe.IsMatch(name)) continue;
                        int files = 0;
                        foreach (string sub in new[] { "Ori", "Thumb" })
                        {
                            string sd = Path.Combine(d, sub);
                            try { if (Directory.Exists(sd)) files += Directory.EnumerateFiles(sd).Count(); } catch { }
                        }
                        int idx; indexed.TryGetValue(name, out idx);
                        total += files;
                        months.Add(new Dictionary<string, object> { { "name", name }, { "path", d }, { "files", files }, { "indexed", idx } });
                    }
                }
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "读取月份失败：" + ex.Message } }; }
            return new Dictionary<string, object> { { "ok", true }, { "pic", trimmed }, { "all_path", allPath }, { "months", months }, { "total_files", total } };
        }

        // ===== 图库收藏（顶栏路径框右边的下拉）=====
        private static readonly Regex QqPicPathRe = new Regex(@"\\([1-9]\d{4,11})\\nt_qq\\nt_data\\Pic(?:\\(\d{4}-\d{2}))?\\?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QqDataPathRe = new Regex(@"\\([1-9]\d{4,11})\\nt_qq\\nt_data(?:\\(Pic|File|dataline))?\\?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>是不是「QQ号\nt_qq\nt_data\Pic」或其下某个月份；是的话给出 QQ 号与月份（全部月份时 month = ""）。</summary>
        private static bool ParseQqPicPath(string path, out string qq, out string month)
        {
            qq = ""; month = "";
            if (string.IsNullOrEmpty(path)) return false;
            var m = QqPicPathRe.Match(path.Trim());
            if (!m.Success) return false;
            qq = m.Groups[1].Value; month = m.Groups[2].Success ? m.Groups[2].Value : "";
            return true;
        }

        private static bool ParseQqDataPath(string path, out string qq, out string scope)
        {
            qq = ""; scope = "";
            if (string.IsNullOrEmpty(path)) return false;
            var m = QqDataPathRe.Match(path.Trim());
            if (!m.Success) return false;
            qq = m.Groups[1].Value; scope = m.Groups[2].Success ? m.Groups[2].Value : "all";
            return true;
        }

        private static string QqNickOf(string qq)
        {
            try
            {
                long q;
                if (!long.TryParse(qq, out q)) return "";
                // 不等太久：扫描线程正在载入来源档案时（持有锁约 2 秒）先不取昵称，免得接口卡住
                if (!System.Threading.Monitor.TryEnter(_srcLock, 300)) return "";
                try { EnsureSourcesLoadedLocked(); PersonInfo p; if (_people != null && _people.TryGetValue(q, out p)) return p.Nick ?? ""; }
                finally { System.Threading.Monitor.Exit(_srcLock); }
            }
            catch { }
            return "";
        }

        private static FolderFav BuildFolderFav(string path)
        {
            string p = (path ?? "").Trim().TrimEnd('\\', '/');
            if (p.Length == 2 && p[1] == ':') p += "\\";
            string qq, month;
            if (ParseQqPicPath(p, out qq, out month))
            {
                string nick = QqNickOf(qq);
                return new FolderFav { path = p, kind = "qq", qq = qq, name = (nick.Length > 0 ? nick + "（" + qq + "）" : "QQ " + qq) + " · " + (month.Length > 0 ? month : "全部月份") };
            }
            string scope;
            if (ParseQqDataPath(p, out qq, out scope))
            {
                string nick = QqNickOf(qq);
                string scopeLabel = string.Equals(scope, "File", StringComparison.OrdinalIgnoreCase) ? "群/好友文件"
                    : (string.Equals(scope, "dataline", StringComparison.OrdinalIgnoreCase) ? "数据线" : "全部聊天图片与文件");
                return new FolderFav { path = p, kind = "qq", qq = qq, name = (nick.Length > 0 ? nick + "（" + qq + "）" : "QQ " + qq) + " · " + scopeLabel };
            }
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            // 名字太普通（Ori / Thumb / 2026-11 这类）时带上上一级
            try
            {
                string parent = Path.GetFileName(Path.GetDirectoryName(p) ?? "");
                if (!string.IsNullOrEmpty(parent) && (PicMonthRe.IsMatch(name) || name.Equals("Ori", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumb", StringComparison.OrdinalIgnoreCase) || name.Length <= 2))
                    name = parent + "\\" + name;
            }
            catch { }
            return new FolderFav { path = p, kind = "folder", name = name };
        }

        private static List<FolderFav> FolderFavsSnapshot()
        {
            lock (_stateLock) { return _config.folder_favs != null ? _config.folder_favs.Where(f => f != null && !string.IsNullOrEmpty(f.path)).ToList() : new List<FolderFav>(); }
        }

        /// <summary>新增一个收藏（同一路径已存在时不重复加）；返回新的列表。</summary>
        private static Dictionary<string, object> AddFolderFav(string path)
        {
            string p = (path ?? "").Trim();
            if (p.Length == 0 || !Path.IsPathRooted(p) || p.StartsWith("\\\\") || !Directory.Exists(p))
                return new Dictionary<string, object> { { "error", "这个文件夹不存在：" + p } };
            var fav = BuildFolderFav(p);
            List<FolderFav> list;
            lock (_stateLock)
            {
                if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                list = _config.folder_favs;
                var same = list.FirstOrDefault(f => f != null && string.Equals((f.path ?? "").TrimEnd('\\'), fav.path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                if (same != null) return new Dictionary<string, object> { { "ok", true }, { "exists", true }, { "folder_favs", FolderFavsSnapshotLocked() } };
                if (list.Count >= 100) return new Dictionary<string, object> { { "error", "已有图库最多 100 个，请先删掉一些。" } };
                list.Add(fav);
            }
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "added", fav }, { "folder_favs", FolderFavsSnapshot() } };
        }

        private static List<FolderFav> FolderFavsSnapshotLocked()
        {
            return _config.folder_favs != null ? _config.folder_favs.Where(f => f != null && !string.IsNullOrEmpty(f.path)).ToList() : new List<FolderFav>();
        }

        /// <summary>保存整个收藏列表（改名 / 删除 / 排序）：只接受列表里已有的路径，名字最长 60 字。</summary>
        private static Dictionary<string, object> SaveFolderFavs(object rawList)
        {
            var arr = rawList as System.Collections.IEnumerable;
            if (arr == null || rawList is string) return new Dictionary<string, object> { { "error", "参数不对" } };
            lock (_stateLock)
            {
                var old = FolderFavsSnapshotLocked();
                var next = new List<FolderFav>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object item in arr)
                {
                    var d = item as IDictionary<string, object>;
                    if (d == null) continue;
                    string path = d.ContainsKey("path") && d["path"] != null ? d["path"].ToString() : "";
                    var src = old.FirstOrDefault(f => string.Equals(f.path, path, StringComparison.OrdinalIgnoreCase));
                    if (src == null || !seen.Add(src.path)) continue;
                    string name = d.ContainsKey("name") && d["name"] != null ? d["name"].ToString().Trim() : "";
                    if (name.Length == 0) name = src.name;
                    if (name.Length > 60) name = name.Substring(0, 60);
                    next.Add(new FolderFav { path = src.path, kind = src.kind, qq = src.qq, name = name });
                }
                _config.folder_favs = next;
            }
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "folder_favs", FolderFavsSnapshot() } };
        }

        /// <summary>首次打开：没有用过任何图库（没有上次的图库、没有收藏、后台也没在看任何目录）。</summary>
        private static bool IsFirstRun()
        {
            string cur;
            lock (_stateLock) { cur = _currentFolder; }
            return string.IsNullOrEmpty(_config.last_folder) && string.IsNullOrEmpty(cur) && FolderFavsSnapshot().Count == 0;
        }
    }
}
