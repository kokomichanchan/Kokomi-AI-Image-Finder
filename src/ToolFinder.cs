using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TiefseeFilterApp
{
    // === 自动查找 Tiefsee 和 QCE（v2.3，2026-12-03）===
    // 「绑定 Tiefsee」先自动找、找不到再让用户手动选；QCE 引导先检测这台电脑上有没有解压好的 QCE。
    // 都只读：进程列表、注册表里系统记下的「运行过的程序」、快捷方式、卸载信息、常见目录，最后才限时浅搜各个本地磁盘。
    internal static partial class Program
    {
        private static readonly HashSet<string> SkipScanDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "$WinREAgent",
            "node_modules", ".git", "WindowsApps", "WinSxS", "thumb_cache", "backup", "backup_auto", "nt_qq", "Tencent Files", "AppData", "site-packages", "__pycache__"
        };

        /// <summary>
        /// 限时浅搜：额外目录 + 各个本地磁盘一起按层往下找（先把所有盘的第一层看完再看第二层，不会在 C 盘深处耗光时间），
        /// 名字符合 nameMatch 的文件夹交给 check 判断，最多 maxDepth 层。
        /// </summary>
        private static void ScanDrivesForDirs(Func<string, bool> nameMatch, Action<string> check, int maxDepth, int budgetMs, IEnumerable<string> extraRoots)
        {
            var sw = Stopwatch.StartNew();
            var level = new List<string>();
            if (extraRoots != null) level.AddRange(extraRoots.Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r)));
            foreach (var drive in DriveInfo.GetDrives())
            {
                try { if (drive.DriveType == DriveType.Fixed && drive.IsReady) level.Add(drive.RootDirectory.FullName); } catch { }
            }
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int depth = 0; depth < maxDepth && level.Count > 0; depth++)
            {
                var next = new List<string>();
                foreach (string dir in level)
                {
                    if (sw.ElapsedMilliseconds > budgetMs) return;
                    if (!visited.Add(dir)) continue;
                    string[] subs;
                    try { subs = Directory.GetDirectories(dir); } catch { continue; }
                    foreach (string s in subs)
                    {
                        string name = Path.GetFileName(s);
                        if (SkipScanDirs.Contains(name)) continue;
                        if (nameMatch(name)) { try { check(s); } catch { } }
                        next.Add(s);
                    }
                }
                level = next;
            }
        }

        /// <summary>读快捷方式指向的程序（WScript.Shell，后期绑定）。</summary>
        private static string ReadLnkTarget(string lnkPath)
        {
            object shell = null, lnk = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                shell = Activator.CreateInstance(t);
                lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                return lnk.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, lnk, null) as string;
            }
            catch { return null; }
            finally
            {
                try { if (lnk != null && Marshal.IsComObject(lnk)) Marshal.ReleaseComObject(lnk); } catch { }
                try { if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { }
            }
        }

        private static IEnumerable<string> ShortcutDirs()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar")
            };
        }

        /// <summary>系统记下的「运行过的程序」：MuiCache 与兼容性助手记录（只取文件名匹配的、文件还在的）。</summary>
        private static IEnumerable<string> RanExePaths(string exeName)
        {
            var res = new List<string>();
            string suffix = "\\" + exeName;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"))
                    if (k != null)
                        foreach (string n in k.GetValueNames())
                        {
                            int dot = n.LastIndexOf(".exe.", StringComparison.OrdinalIgnoreCase);
                            string p = dot > 0 ? n.Substring(0, dot + 4) : n;
                            if (p.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) res.Add(p);
                        }
            }
            catch { }
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"))
                    if (k != null)
                        foreach (string n in k.GetValueNames()) if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) res.Add(n);
            }
            catch { }
            return res;
        }

        private static IEnumerable<RegistryKey> UninstallKeys()
        {
            var list = new List<RegistryKey>();
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                foreach (string sub in new[] { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
                {
                    try { var k = hive.OpenSubKey(sub); if (k != null) list.Add(k); } catch { }
                }
            return list;
        }

        // ---------------------------------------------------------------- Tiefsee

        /// <summary>
        /// 找 Tiefsee.exe：正在运行的 → 系统记下运行过的 → 快捷方式 → 卸载信息 / App Paths → 微软商店版 → 常见目录 →（都没有且 allowDiskScan）限时浅搜磁盘。
        /// </summary>
        internal static string _tiefseeOnlyForTest;   // 测试用：命令行 --tiefsee-only=文件夹，只认这个文件夹里的 Tiefsee（模拟没装过）

        /// <summary>没解压、直接在压缩包里双击运行的：程序在临时文件夹里，一会儿就没了，不能绑定。</summary>
        private static bool InsideOpenedArchive(string path)
        {
            string tmp = Path.GetTempPath().TrimEnd('\\') + "\\";
            if (!path.StartsWith(tmp, StringComparison.OrdinalIgnoreCase)) return false;
            string first = path.Substring(tmp.Length).Split('\\')[0];
            return first.IndexOf(".zip", StringComparison.OrdinalIgnoreCase) >= 0 || first.StartsWith("Rar$", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith("7z", StringComparison.OrdinalIgnoreCase) || first.StartsWith("BNZ", StringComparison.OrdinalIgnoreCase);
        }

        private static List<Dictionary<string, object>> FindTiefseeCandidates(bool allowDiskScan)
        {
            var found = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> add = (path, how) =>
            {
                try
                {
                    if (string.IsNullOrEmpty(path)) return;
                    string p = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                    int comma = p.IndexOf(".exe,", StringComparison.OrdinalIgnoreCase);   // DisplayIcon 可能是「xxx.exe,0」
                    if (comma > 0) p = p.Substring(0, comma + 4);
                    if (!p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(p)) return;
                    p = Path.GetFullPath(p);
                    if (InsideOpenedArchive(p) || !seen.Add(p)) return;
                    if (_tiefseeOnlyForTest != null && !p.StartsWith(_tiefseeOnlyForTest, StringComparison.OrdinalIgnoreCase)) return;
                    string ver = "";
                    try { var vi = FileVersionInfo.GetVersionInfo(p); ver = vi.ProductVersion ?? vi.FileVersion ?? ""; } catch { }
                    found.Add(new Dictionary<string, object> { { "path", p }, { "how", how }, { "version", ver } });
                }
                catch { }
            };

            // ① 正在运行（Tiefsee 平时常驻在托盘里）
            foreach (var t in NativeMethods.GetProcessTable())
            {
                if (!t.Item3.Equals("Tiefsee.exe", StringComparison.OrdinalIgnoreCase)) continue;
                try { using (var pr = Process.GetProcessById(t.Item1)) add(pr.MainModule.FileName, "正在运行的 Tiefsee"); } catch { }
            }
            // ② 系统记下的运行过的程序
            foreach (string p in RanExePaths("Tiefsee.exe")) add(p, "以前运行过");
            // ③ 快捷方式（桌面、开始菜单、任务栏）
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs), commonPrograms = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            foreach (string dir in ShortcutDirs())
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    // 开始菜单才往子文件夹里找；桌面只看最外层（桌面上放了大文件夹时，递归一遍要好几秒，审查 B1）
                    bool deep = string.Equals(dir, programs, StringComparison.OrdinalIgnoreCase) || string.Equals(dir, commonPrograms, StringComparison.OrdinalIgnoreCase);
                    foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", deep ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                        if (Path.GetFileNameWithoutExtension(lnk).IndexOf("tiefsee", StringComparison.OrdinalIgnoreCase) >= 0) add(ReadLnkTarget(lnk), "快捷方式");
                }
                catch { }
            }
            // ④ 卸载信息 / App Paths
            foreach (var k in UninstallKeys())
                using (k)
                    foreach (string sub in k.GetSubKeyNames())
                    {
                        try
                        {
                            using (var e = k.OpenSubKey(sub))
                            {
                                string name = e == null ? null : e.GetValue("DisplayName") as string;
                                if (name == null || name.IndexOf("Tiefsee", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                string loc = e.GetValue("InstallLocation") as string;
                                if (!string.IsNullOrEmpty(loc)) add(Path.Combine(loc, "Tiefsee.exe"), "安装信息");
                                add(e.GetValue("DisplayIcon") as string, "安装信息");
                            }
                        }
                        catch { }
                    }
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try { using (var k = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\Tiefsee.exe")) if (k != null) add(k.GetValue("") as string, "安装信息"); } catch { }
            }
            // ⑤ 微软商店版：应用执行别名 / 包目录
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string p in StoreTiefseeExes()) add(p, "微软商店版");
            // ⑥ 常见目录（含本程序旁边）
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            foreach (string d in new[] { AppDir, Path.Combine(AppDir, "Tiefsee"), Path.Combine(localApp, "Programs", "Tiefsee"), Path.Combine(pf, "Tiefsee"), Path.Combine(pf86 ?? pf, "Tiefsee"), Path.Combine(Path.GetDirectoryName(AppDir) ?? AppDir, "Tiefsee") })
                add(Path.Combine(d, "Tiefsee.exe"), "常见位置");
            // ⑦ 都没有：限时浅搜（名字含 tiefsee 的文件夹，最多 4 层、5 秒）
            if (found.Count == 0 && allowDiskScan)
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                ScanDrivesForDirs(n => n.IndexOf("tiefsee", StringComparison.OrdinalIgnoreCase) >= 0,
                    d => add(Path.Combine(d, "Tiefsee.exe"), "在磁盘上找到"), 4, 5000,
                    new[] { Path.Combine(profile, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(localApp, "Programs") });
            }
            return found;
        }

        /// <summary>微软商店版的程序位置：在 WindowsApps 的包文件夹里（4.x 是 TiefseeNativeHost 子文件夹），文件夹名带版本号，商店更新后会变。</summary>
        private static List<string> StoreTiefseeExes()
        {
            var res = new List<string>();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            if (sub.IndexOf("Tiefsee", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            using (var e = k.OpenSubKey(sub))
                            {
                                string root = e == null ? null : e.GetValue("PackageRootFolder") as string;
                                if (string.IsNullOrEmpty(root)) continue;
                                foreach (string dir in new[] { "TiefseeNativeHost", "Tiefsee", "" })
                                {
                                    string p = Path.Combine(root, dir, "Tiefsee.exe");
                                    try { if (File.Exists(p)) { res.Add(p); break; } } catch { }
                                }
                            }
                        }
            }
            catch { }
            return res;
        }

        private static Dictionary<string, object> DetectTiefseeForUi(bool quick)
        {
            var sw = Stopwatch.StartNew();
            string cur = (_config.tiefsee_exe ?? "").Trim();
            var cands = FindTiefseeCandidates(!quick);
            if (!quick) LogInfo("查找 Tiefsee：找到 " + cands.Count + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
            return new Dictionary<string, object> { { "ok", true }, { "current", cur }, { "current_ok", cur.Length > 0 && File.Exists(cur) }, { "candidates", cands } };
        }

        private static Dictionary<string, object> SetTiefseePath(string path)
        {
            string p = (path ?? "").Trim().Trim('"');
            if (p.Length == 0 || !Path.IsPathRooted(p) || p.StartsWith("\\\\") || !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(p))
                return new Dictionary<string, object> { { "error", "找不到这个程序：" + p } };
            _config.tiefsee_exe = Path.GetFullPath(p);
            _tiefseeMissUntil = DateTime.MinValue;
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "path", _config.tiefsee_exe } };
        }

        /// <summary>要用 Tiefsee 打开但还没绑定（或绑定的程序已经不在了）：先自动找一次，找到就直接用并记住（不搜磁盘，免得点一下卡几秒）。</summary>
        private static DateTime _tiefseeMissUntil = DateTime.MinValue;   // 自动找过没找到：10 分钟内不再找（以前没装 Tiefsee 时每打开一张图都要找一遍，审查 B1）

        private static string EnsureTiefseeExe()
        {
            string exe = (_config.tiefsee_exe ?? "").Trim();
            if (exe.Length > 0 && File.Exists(exe)) return exe;
            if (DateTime.UtcNow < _tiefseeMissUntil) return null;
            try
            {
                var c = FindTiefseeCandidates(false);
                if (c.Count == 0) { _tiefseeMissUntil = DateTime.UtcNow.AddMinutes(10); return null; }
                _config.tiefsee_exe = (string)c[0]["path"];
                SaveConfig();
                LogInfo("自动绑定 Tiefsee：" + _config.tiefsee_exe + "（" + c[0]["how"] + "）");
                return _config.tiefsee_exe;
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------- QCE

        /// <summary>找解压好的 QCE（Framework / Shell 包）：已设置的目录 → 正在运行的 QCE → 常见位置与各磁盘里名字带 QCE / NapCat / ChatExporter 的文件夹（最多 4 层、6 秒）。</summary>
        private static Dictionary<string, object> FindQceForUi()
        {
            var sw = Stopwatch.StartNew();
            var found = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, string> add = (dir, how) =>
            {
                try
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                    var info = DetectQce(dir);
                    if (info.Edition == "unknown" || !seen.Add(info.Dir)) return;
                    found.Add(new Dictionary<string, object>
                    {
                        { "dir", info.Dir }, { "how", how }, { "edition", info.Edition }, { "qce_version", info.QceVersion },
                        { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts }
                    });
                }
                catch { }
            };
            add(_config.qce_dir, "当前设置");
            try { add(GuessQceDir(), "正在运行的 QCE"); } catch { }
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Func<string, bool> nameMatch = n => n.IndexOf("qce", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("napcat", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("chatexporter", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("chat-exporter", StringComparison.OrdinalIgnoreCase) >= 0;
            ScanDrivesForDirs(nameMatch, d => add(d, "在磁盘上找到"), 4, 6000,
                new[] { Path.Combine(profile, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Path.Combine(localApp, "Programs") });
            bool usedBefore = Directory.Exists(Path.Combine(profile, ".qq-chat-exporter"));
            LogInfo("查找 QCE：找到 " + found.Count + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
            return new Dictionary<string, object> { { "ok", true }, { "current", _config.qce_dir ?? "" }, { "candidates", found }, { "used_before", usedBefore } };
        }
    }
}
