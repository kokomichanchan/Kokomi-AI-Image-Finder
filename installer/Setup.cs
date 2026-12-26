// 扣扣米原图检索器 安装 / 升级程序（单个 exe）。
// 由 build.ps1 编译到「发布\扣扣米原图检索器_安装升级.exe」，内嵌当次编译好的 扣扣米原图检索器.exe。
// 只带程序本体：不含任何缓存、配置、星标、来源档案。目标目录里已有这些数据就原样沿用（从不改动），没有就全新部署。
// 命令行（测试 / 自动化用）：--dir=目录  --auto（打开即执行，装好自动关闭；没装成就停在说明上，带了 --log 时照样直接关；退出码 0=成功，1=安装失败，2=目录不可用）  --no-launch  --no-shortcuts  --log=日志文件
// 安全规则：不直接装进桌面 / 下载 / 文档 / 盘符根目录等公共位置（自动改用其下的「扣扣米原图检索器」子文件夹）；绝不关闭 / 覆盖安装包自己；
// 程序文件名从 v2.12 起固定叫「扣扣米原图检索器.exe」，不带版本号：Windows 防火墙按路径和文件名认程序，每个版本换名字就会每次更新都弹一次「是否允许」。安装包自己的文件名照样带版本号。
// 直接盖在旧版上：先把旧版复制成「扣扣米原图检索器.exe.bak」，新版写坏、被删或一启动就崩溃时自动换回；从 v2.11 及以前（文件名带版本号）升级时，旧文件在新版核对、启动正常后才处理——最新的一个改名成「原文件名.bak」留作一代备份，其余删除；
// 同版本重装：程序文件一模一样就不替换也不备份；版本号相同、内容不同时，装好后有更早版本的备份就只留那份（数据转换不成时要靠它「先用回旧版」）。写入后逐字节核对，被杀毒软件删掉时自动换回旧版。快捷方式（含任务栏固定的）都改指向新文件。
// 注意：C# 5（系统自带 csc），不要用字符串插值、?. 等新语法。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace KokomiSetup
{
    internal sealed class SetupError : Exception
    {
        public SetupError(string message) : base(message) { }
    }

    internal sealed class Options
    {
        public string Dir;
        public bool Auto;
        public bool NoLaunch;
        public bool NoShortcuts;
        public string LogPath;
    }

    internal sealed class RunningApp
    {
        public int Pid;
        public string ExePath;
        public string CommandLine;
        public DateTime StartTime = DateTime.MinValue;   // 进程启动时间：结束进程前用来核对 PID 没被系统复用（MinValue = 读不到）

        public string Dir
        {
            get
            {
                try { return string.IsNullOrEmpty(ExePath) ? null : Path.GetDirectoryName(ExePath); }
                catch { return null; }
            }
        }

        /// <summary>检索器默认端口 18742，隔离测试时可能带 --port=N。</summary>
        public int Port
        {
            get
            {
                if (!string.IsNullOrEmpty(CommandLine))
                {
                    var m = Regex.Match(CommandLine, @"--port=(\d{1,5})", RegexOptions.IgnoreCase);
                    int p;
                    if (m.Success && int.TryParse(m.Groups[1].Value, out p) && p > 0 && p < 65536) return p;
                }
                return Setup.DefaultPort;
            }
        }
    }

    internal enum SetupMode { Fresh, ReuseData, Upgrade, SameVersion, Downgrade }

    internal sealed class DirInfo
    {
        public string Dir;
        public string RedirectedFrom;   // 选的是桌面 / 下载 / 盘符根目录这类公共位置 → Dir 改成了它下面的「扣扣米原图检索器」子文件夹
        public string Problem;
        public bool Exists;
        public string ExePath;
        public bool IsOldName;
        public Version OldVersion;
        public string OldVersionText;
        public string DesktopLinkTarget;
        public List<string> DataLines = new List<string>();
        public List<RunningApp> RunningHere = new List<RunningApp>();
        public List<RunningApp> RunningElsewhere = new List<RunningApp>();
        public SetupMode Mode;
    }

    internal static class Setup
    {
        public const string AppName = "扣扣米原图检索器";
        // 固定的文件名（v2.12 起）；v1.8 ~ v2.11 带版本号，如「扣扣米原图检索器_v2.11.exe」。不要再加版本号，否则每次更新防火墙都会弹一次
        public const string ExeName = AppName + ".exe";
        public static readonly string[] OldExeNames = { "Tiefsee筛选器.exe" };   // 改名前的程序名
        // 任意版本的检索器程序文件名（安装包「…_安装升级…」不算）
        private static readonly Regex AppExeRe = new Regex("^" + Regex.Escape(AppName) + @"(_v\d+(\.\d+){1,2})?\.exe$", RegexOptions.IgnoreCase);
        public const int DefaultPort = 18742;
        private const string PayloadResource = "KokomiSetup.payload.exe";
        private const string IconResource = "KokomiSetup.app.ico";

        // 检索器的数据文件：安装 / 升级从不改动，只用来判断「目录里有没有旧数据」并显示给用户看
        private static readonly string[,] DataFiles =
        {
            { "tiefsee_filter_config.json", "配置" },
            { "kokomi_index.db", "图片索引" },            // v2.10 起的数据库；下面的 .jsonl / .tsv / qq_map.json 是更早的版本用的
            { "kokomi_archive.db", "来源档案和 QQ 对照表" },
            { "tiefsee_filter_cache.jsonl", "图片元数据缓存" },
            { "image_stars.json", "星标" },
            { "image_sources.tsv", "图片来源档案" },
            { "qq_people.json", "QQ 昵称 / 群名片" },
            { "qq_groups.json", "群名" },
            { "qq_map.json", "QQ 映射表" },
            { "qce_synced_files.json", "QCE 同步记录" },
            { "qce_export_state.json", "QCE 导出进度" },
        };
        private const string ThumbCacheDir = "thumb_cache";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

        [STAThread]
        private static int Main(string[] args)
        {
            var opt = ParseArgs(args);
            try { if (Environment.OSVersion.Version.Major >= 6) SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new SetupForm(opt);
            Application.Run(form);
            return form.ExitCode;
        }

        private static Options ParseArgs(string[] args)
        {
            var o = new Options();
            if (args == null) return o;
            foreach (string raw in args)
            {
                string a = (raw ?? "").Trim();
                if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase)) o.Dir = a.Substring(6).Trim('"');
                else if (a.StartsWith("--log=", StringComparison.OrdinalIgnoreCase)) o.LogPath = a.Substring(6).Trim('"');
                else if (a.Equals("--auto", StringComparison.OrdinalIgnoreCase)) o.Auto = true;
                else if (a.Equals("--no-launch", StringComparison.OrdinalIgnoreCase)) o.NoLaunch = true;
                else if (a.Equals("--no-shortcuts", StringComparison.OrdinalIgnoreCase)) o.NoShortcuts = true;
            }
            return o;
        }

        // ---------------------------------------------------------------- 版本

        public static string PayloadVersionText { get { return "v" + KokomiBuild.BuildInfo.AppVersion + "（" + KokomiBuild.BuildInfo.BuiltAt + " 编译）"; } }

        /// <summary>旧程序的产品版本：v1.0 起为「v1.0 (2026-12-02 16:27)」；v1.0 之前的几版只有编译时间。</summary>
        private static string FormatOldVersion(string productVersion)
        {
            string v = (productVersion ?? "").Trim();
            var m = Regex.Match(v, @"^v(\d+(?:\.\d+)*)\s*\((.+)\)$");
            if (m.Success) return "v" + m.Groups[1].Value + "（" + m.Groups[2].Value + " 编译）";
            if (Regex.IsMatch(v, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$")) return v + " 编译的版本（还没有版本号）";
            return v;
        }

        public static Version PayloadVersion
        {
            get
            {
                Version v;
                return Version.TryParse(KokomiBuild.BuildInfo.Version, out v) ? v : new Version(0, 0);
            }
        }

        // ---------------------------------------------------------------- 路径工具

        public static string Norm(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string s;
            try { s = Path.GetFullPath(path).TrimEnd('\\'); }
            catch { s = path.TrimEnd('\\'); }
            if (s.Length == 2 && s[1] == ':') s += "\\";   // 盘符根目录保留反斜杠（"C:" 在 Windows 里表示 C 盘的当前目录）
            return s;
        }

        public static bool SameDir(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnder(string path, string root)
        {
            string p = Norm(path), r = Norm(root);
            if (p.Length == 0 || r.Length == 0) return false;
            string prefix = r.EndsWith("\\") ? r : r + "\\";
            return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetDownloadsDir()
        {
            IntPtr p = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
                    return Marshal.PtrToStringUni(p);
            }
            catch { }
            finally { if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        }

        /// <summary>完整路径：「D:\…」「D:」或「\\服务器\共享」。相对路径、「\abc」、「D:abc」（相对 D 盘当前目录）都不算。</summary>
        public static bool IsFullPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            if (p.StartsWith("\\\\")) return p.Length > 2;
            if (p.Length >= 2 && char.IsLetter(p[0]) && p[1] == ':')
                return p.Length == 2 || p[2] == '\\' || p[2] == '/';
            return false;
        }

        public static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>安装包自己的进程编号与路径：安装包被改名成「扣扣米原图检索器.exe」时，绝不能把自己当成检索器去关闭 / 覆盖。</summary>
        public static readonly int OwnPid = Process.GetCurrentProcess().Id;
        public static string OwnExePath { get { return Norm(Application.ExecutablePath); } }

        private static bool IsOwnExe(string path) { return SamePath(path, OwnExePath); }

        /// <summary>文件名是不是检索器程序（任意版本，含改名前的旧名）。</summary>
        public static bool IsAppExeName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (AppExeRe.IsMatch(fileName)) return true;
            foreach (string old in OldExeNames) if (fileName.Equals(old, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>目录里所有版本的检索器程序（不含安装包自己），新的在前（按文件版本，其次修改时间）。</summary>
        public static List<string> FindAppExes(string dir)
        {
            var res = new List<string>();
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return res;
                foreach (string f in Directory.GetFiles(dir, "*.exe"))
                    if (IsAppExeName(Path.GetFileName(f)) && !IsOwnExe(f)) res.Add(f);
            }
            catch { }
            res.Sort((a, b) =>
            {
                Version va = ReadFileVersion(a), vb = ReadFileVersion(b);
                int c = (vb ?? new Version(0, 0)).CompareTo(va ?? new Version(0, 0));
                return c != 0 ? c : File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
            });
            return res;
        }

        private static Version ReadFileVersion(string path)
        {
            try { Version v; return Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion ?? "", out v) && v.Major > 0 ? v : null; }
            catch { return null; }
        }

        private static bool LooksInstalled(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
                if (FindAppExes(dir).Count > 0) return true;   // 任意版本的检索器（安装包自己改名成了检索器的名字时不算）
                for (int i = 0; i < DataFiles.GetLength(0); i++)
                    if (File.Exists(Path.Combine(dir, DataFiles[i, 0]))) return true;
            }
            catch { }
            return false;
        }

        private static string SafeFolder(Environment.SpecialFolder sf)
        {
            try { return Environment.GetFolderPath(sf) ?? ""; } catch { return ""; }
        }

        /// <summary>
        /// 桌面 / 下载 / 文档 / 图片等用户文件夹、用户目录本身、盘符根目录、临时目录本身这类公共位置。
        /// 检索器会在安装目录里生成配置、缓存、缩略图文件夹，直接装在这里会散落一地，所以要改装到其下的「扣扣米原图检索器」子文件夹。
        /// （只看目录本身，不含它下面的子文件夹。）
        /// </summary>
        public static bool IsGenericDir(string dir)
        {
            string d = Norm(dir);
            if (d.Length == 0) return false;
            try { if (SameDir(Path.GetPathRoot(d), d)) return true; } catch { }
            string profile = SafeFolder(Environment.SpecialFolder.UserProfile);
            var list = new List<string>
            {
                SafeFolder(Environment.SpecialFolder.Desktop),
                SafeFolder(Environment.SpecialFolder.DesktopDirectory),
                SafeFolder(Environment.SpecialFolder.CommonDesktopDirectory),
                SafeFolder(Environment.SpecialFolder.MyDocuments),
                SafeFolder(Environment.SpecialFolder.CommonDocuments),
                SafeFolder(Environment.SpecialFolder.MyPictures),
                SafeFolder(Environment.SpecialFolder.MyMusic),
                SafeFolder(Environment.SpecialFolder.MyVideos),
                profile,
                GetDownloadsDir(),
                Environment.GetEnvironmentVariable("OneDrive") ?? "",
            };
            if (profile.Length > 0)
            {
                list.Add(Path.Combine(profile, "Downloads"));
                try { list.Add(Path.GetDirectoryName(Norm(profile)) ?? ""); } catch { }   // C:\Users
            }
            try { list.Add(Path.GetTempPath()); } catch { }
            foreach (string g in list)
                if (!string.IsNullOrEmpty(g) && SameDir(g, d)) return true;
            return false;
        }

        /// <summary>公共位置且里面没有检索器 / 旧数据 → 返回其下的「扣扣米原图检索器」子文件夹；否则返回 null（照原样用）。</summary>
        public static string RedirectGeneric(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !IsGenericDir(dir) || LooksInstalled(dir)) return null;
            return Path.Combine(Norm(dir), AppName);
        }

        // ---------------------------------------------------------------- 默认安装目录

        /// <summary>
        /// 默认目录：命令行 → 安装包所在目录（里面已有检索器或数据，ownIsApp = true，不再弹选择框）
        /// → 以下为「猜测」，打开窗口后会自动弹出文件夹选择框并定位到这里：正在运行的检索器所在目录 → 快捷方式指向的目录
        /// → 安装包所在目录（在临时目录 / QQ·微信接收文件夹 / OneDrive / 桌面·下载·文档等公共位置时，改为 %LOCALAPPDATA%\Programs\扣扣米原图检索器）。
        /// 无论从哪里来的目录，Analyze 都会再做一次公共位置检查，所以不可能直接装进桌面 / 下载本身。
        /// </summary>
        public static string DetectDefaultDir(Options opt, List<RunningApp> running, out string reason, out bool ownIsApp)
        {
            ownIsApp = false;
            if (!string.IsNullOrEmpty(opt.Dir))
            {
                reason = "命令行指定的目录";
                // 相对路径原样交给 Analyze 报「请填写完整路径」：不能按当前目录展开（双击 / 别的程序启动时当前目录是什么都有可能）
                string d = opt.Dir.Trim().Trim('"').Trim();
                return IsFullPath(d) ? Norm(d) : d;
            }

            string own = Norm(Path.GetDirectoryName(Application.ExecutablePath));
            if (LooksInstalled(own)) { ownIsApp = true; reason = "安装包所在的文件夹就是检索器的文件夹"; return own; }

            foreach (var r in running)
                if (!string.IsNullOrEmpty(r.Dir)) { reason = "正在运行的检索器所在的目录"; return Norm(r.Dir); }

            foreach (string lnkDir in ShortcutDirs())
            {
                var names = new List<string> { AppName };   // 快捷方式名不带版本号
                foreach (string o in OldExeNames) names.Add(Path.GetFileNameWithoutExtension(o));
                foreach (string n in names)
                {
                    string target = ReadShortcutTarget(Path.Combine(lnkDir, n + ".lnk"));
                    if (!string.IsNullOrEmpty(target) && File.Exists(target)) { reason = "桌面 / 开始菜单快捷方式指向的目录"; return Norm(Path.GetDirectoryName(target)); }
                }
            }

            // v3.1（审查 B5）：不再默认装到「文档」/ 桌面 / 下载里（Win11 常被 OneDrive 同步，几百 MB 的缓存会被上传、同步时文件被锁），
            // 也不装进 QQ / 微信接收文件的文件夹（从聊天里直接双击安装包时就在那里）：统一默认装到本机程序目录
            string recommended = RecommendedInstallDir();
            if (IsUnder(own, Path.GetTempPath()))
            {
                reason = "安装包在临时目录里（多半是直接从压缩包里打开的），默认装到本机程序目录";
                return recommended;
            }
            if (IsChatOrSyncedDir(own))
            {
                reason = "安装包在 QQ / 微信接收文件的文件夹或 OneDrive 同步文件夹里，不适合放程序和缓存，默认装到本机程序目录";
                return recommended;
            }
            if (IsGenericDir(own))
            {
                reason = "安装包在桌面 / 下载 / 文档这类公共位置，默认装到本机程序目录";
                return recommended;
            }
            reason = "安装包所在的目录";
            return own;
        }

        /// <summary>推荐的安装位置：%LOCALAPPDATA%\Programs\扣扣米原图检索器（不需要管理员权限、不会被 OneDrive 同步）。</summary>
        public static string RecommendedInstallDir()
        {
            string local = SafeFolder(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0) local = Path.Combine(SafeFolder(Environment.SpecialFolder.UserProfile), "AppData", "Local");
            return Path.Combine(local, "Programs", AppName);
        }

        /// <summary>QQ / 微信接收文件的文件夹、OneDrive 同步文件夹（含它们下面的子文件夹）。</summary>
        public static bool IsChatOrSyncedDir(string dir)
        {
            string d = Norm(dir) + "\\";
            foreach (string seg in new[] { "\\Tencent Files\\", "\\WeChat Files\\", "\\xwechat_files\\", "\\QQ Files\\", "\\OneDrive\\" })
                if (d.IndexOf(seg, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            foreach (string env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                string od = Environment.GetEnvironmentVariable(env);
                if (!string.IsNullOrEmpty(od) && IsUnder(dir, od)) return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- 正在运行的检索器

        public static List<RunningApp> ListRunning()
        {
            var list = new List<RunningApp>();
            try
            {
                // 任意版本的文件名都要认（「扣扣米原图检索器.exe」「扣扣米原图检索器_v2.11.exe」、改名前的旧名），再用正则排除安装包
                var sb = new StringBuilder("SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process WHERE Name LIKE '" + AppName + "%'");
                foreach (string old in OldExeNames) sb.Append(" OR Name='").Append(old.Replace("'", "\\'")).Append("'");
                using (var searcher = new ManagementObjectSearcher(sb.ToString()))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject mo in results)
                    {
                        string pname = mo["Name"] as string;
                        if (!IsAppExeName(pname)) { mo.Dispose(); continue; }
                        var r = new RunningApp();
                        r.Pid = Convert.ToInt32(mo["ProcessId"]);
                        r.ExePath = mo["ExecutablePath"] as string;
                        r.CommandLine = mo["CommandLine"] as string;
                        mo.Dispose();
                        if (r.Pid == OwnPid) continue;   // 安装包被改名成检索器的名字时，WMI 会把它自己也查出来
                        if (string.IsNullOrEmpty(r.ExePath)) r.ExePath = TryGetExePath(r.Pid);
                        if (IsOwnExe(r.ExePath)) continue;
                        r.StartTime = GetStartTime(r.Pid);
                        list.Add(r);
                    }
                }
                return list;
            }
            catch { list.Clear(); }

            // WMI 不可用时退回按进程名查找（拿不到命令行，端口按默认值）
            foreach (var p in Process.GetProcesses())
            {
                string pname;
                try { pname = p.ProcessName + ".exe"; } catch { p.Dispose(); continue; }
                if (!IsAppExeName(pname)) { p.Dispose(); continue; }
                var r = new RunningApp();
                r.Pid = p.Id;
                p.Dispose();
                if (r.Pid == OwnPid) continue;
                r.ExePath = TryGetExePath(r.Pid);
                if (IsOwnExe(r.ExePath)) continue;
                r.StartTime = GetStartTime(r.Pid);
                list.Add(r);
            }
            return list;
        }

        /// <summary>进程启动时间（本地时间）；读不到返回 MinValue。先用 Process（快），被拒绝时（管理员身份运行的进程）再问 WMI。</summary>
        private static DateTime GetStartTime(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.StartTime; }
            catch { }
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT CreationDate FROM Win32_Process WHERE ProcessId=" + pid))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject mo in results)
                    {
                        string cd = mo["CreationDate"] as string;
                        mo.Dispose();
                        if (!string.IsNullOrEmpty(cd)) return ManagementDateTimeConverter.ToDateTime(cd);
                    }
                }
            }
            catch { }
            return DateTime.MinValue;
        }

        private static bool IsAppProcessName(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            return IsAppExeName(processName + ".exe");
        }

        /// <summary>
        /// 这个 PID 还是当初列出来的那个检索器吗？进程退出后编号会被系统复用，结束进程前必须核对：
        /// 启动时间一致（最可靠）→ 读不到时间就比程序路径 → 都读不到至少进程名要对。安装包自己永远返回 false。
        /// </summary>
        private static bool StillSameApp(RunningApp a)
        {
            if (a.Pid == OwnPid) return false;
            Process p;
            try { p = Process.GetProcessById(a.Pid); }
            catch { return false; }   // 已经退出
            using (p)
            {
                try { if (p.HasExited) return false; } catch { }
                DateTime st = GetStartTime(a.Pid);
                if (a.StartTime != DateTime.MinValue && st != DateTime.MinValue)
                    return Math.Abs((st - a.StartTime).TotalSeconds) < 2;
                string path = TryGetExePath(a.Pid);
                if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(a.ExePath)) return SamePath(path, a.ExePath) && !IsOwnExe(path);
                string name;
                try { name = p.ProcessName; } catch { return false; }
                return IsAppProcessName(name);
            }
        }

        private static string TryGetExePath(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.MainModule.FileName; }
            catch { return null; }
        }

        private static string HttpLocal(string method, int port, string path, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
                req.Method = method;
                req.Proxy = null;
                req.KeepAlive = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                if (method == "POST")
                {
                    byte[] body = Encoding.UTF8.GetBytes("{}");
                    req.ContentType = "application/json";   // 检索器只接受 JSON 的 POST
                    req.ContentLength = body.Length;
                    using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        /// <summary>这个检索器正在用的端口（问它的 /api/config，进程编号对得上才算）；找不到返回 0。</summary>
        private static int FindPortOf(RunningApp a, int totalRunning)
        {
            bool noPid;
            if (AnswersAs(a, a.Port, out noPid)) return a.Port;
            bool oldOne = noPid && totalRunning == 1;   // 很早的版本没有 pid 字段：只有它一个在跑时才认定是它
            if ((a.CommandLine ?? "").IndexOf("--port=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                // 默认端口被别的软件占着时，检索器会自己换到后面 57 个里的一个（PortGuard.cs），命令行里看不出来：在正被监听的端口里找
                try
                {
                    var tried = new List<int>();
                    foreach (var ep in System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                    {
                        if (ep.Port <= DefaultPort || ep.Port >= DefaultPort + 58 || tried.Contains(ep.Port)) continue;
                        tried.Add(ep.Port);
                        bool x;
                        if (AnswersAs(a, ep.Port, out x)) return ep.Port;
                    }
                }
                catch { }
            }
            return oldOne ? a.Port : 0;
        }

        /// <param name="noPid">有回答，但里面没有进程编号</param>
        private static bool AnswersAs(RunningApp a, int port, out bool noPid)
        {
            string cfg = HttpLocal("GET", port, "/api/config", 1500);
            var m = Regex.Match(cfg ?? "", "\"pid\"\\s*:\\s*(\\d+)");
            noPid = cfg != null && !m.Success;
            int pid;
            return m.Success && int.TryParse(m.Groups[1].Value, out pid) && pid == a.Pid;
        }

        /// <summary>先请求 /api/shutdown 让检索器正常退出（会保存好数据），等不到再强制结束。</summary>
        public static void CloseApps(List<RunningApp> requested, int totalRunning, Action<string> log)
        {
            var apps = new List<RunningApp>();
            foreach (var a in requested)
                if (a.Pid != OwnPid && !IsOwnExe(a.ExePath)) apps.Add(a);   // 绝不关闭安装包自己
            if (apps.Count == 0) return;
            foreach (var a in apps)
            {
                int port = FindPortOf(a, totalRunning);
                if (port > 0 && HttpLocal("POST", port, "/api/shutdown", 2000) != null)
                    log("  已请求 PID " + a.Pid + " 正常退出");
            }
            DateTime deadline = DateTime.Now.AddSeconds(8);
            while (DateTime.Now < deadline)
            {
                bool any = false;
                foreach (var a in apps) if (StillSameApp(a)) { any = true; break; }
                if (!any) break;
                Thread.Sleep(200);
            }
            foreach (var a in apps)
            {
                if (!StillSameApp(a)) continue;   // 已退出，或者 PID 已被别的程序复用：不碰
                try
                {
                    using (var p = Process.GetProcessById(a.Pid)) { p.Kill(); p.WaitForExit(3000); }
                    log("  强制结束了没有响应的 PID " + a.Pid);
                }
                catch (Exception ex) { log("  无法结束 PID " + a.Pid + "：" + ex.Message); }
            }
            log("  已关闭");
        }

        // ---------------------------------------------------------------- 快捷方式（WScript.Shell，后期绑定）

        public static IEnumerable<string> ShortcutDirs()
        {
            var dirs = new List<string>();
            foreach (var sf in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs })
            {
                string d = null;
                try { d = Environment.GetFolderPath(sf); } catch { }
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dirs.Add(d);
            }
            return dirs;
        }

        private static object ComCall(object target, string name, BindingFlags kind, params object[] args)
        {
            return target.GetType().InvokeMember(name, kind, null, target, args);
        }

        private static void ComRelease(object o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
        }

        private static object NewShell()
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            return t == null ? null : Activator.CreateInstance(t);
        }

        public static string ReadShortcutTarget(string lnkPath)
        {
            if (!File.Exists(lnkPath)) return null;
            object shell = null, lnk = null;
            try
            {
                shell = NewShell();
                if (shell == null) return null;
                lnk = ComCall(shell, "CreateShortcut", BindingFlags.InvokeMethod, lnkPath);
                return ComCall(lnk, "TargetPath", BindingFlags.GetProperty) as string;
            }
            catch { return null; }
            finally { ComRelease(lnk); ComRelease(shell); }
        }

        public static void WriteShortcut(string lnkPath, string exe, string workDir)
        {
            object shell = null, lnk = null;
            try
            {
                shell = NewShell();
                if (shell == null) throw new SetupError("系统里没有 WScript.Shell，无法创建快捷方式");
                lnk = ComCall(shell, "CreateShortcut", BindingFlags.InvokeMethod, lnkPath);
                ComCall(lnk, "TargetPath", BindingFlags.SetProperty, exe);
                ComCall(lnk, "WorkingDirectory", BindingFlags.SetProperty, workDir);
                ComCall(lnk, "IconLocation", BindingFlags.SetProperty, exe + ",0");
                ComCall(lnk, "Description", BindingFlags.SetProperty, AppName + "（QQ 群 AI 图片筛选、来源检索）");
                ComCall(lnk, "Save", BindingFlags.InvokeMethod);
            }
            finally { ComRelease(lnk); ComRelease(shell); }
        }

        // ---------------------------------------------------------------- 分析目标目录

        public static DirInfo Analyze(string rawDir, List<RunningApp> running)
        {
            var info = new DirInfo();
            string dir = (rawDir ?? "").Trim().Trim('"').Trim();
            info.Dir = dir;
            if (dir.Length == 0) { info.Problem = "请先选择安装位置。"; return info; }
            try
            {
                if (!IsFullPath(dir)) { info.Problem = "请填写完整路径，例如 D:\\扣扣米原图检索器"; return info; }
                for (int i = 0; i < dir.Length; i++)
                {
                    char c = dir[i];
                    if (c < 32 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*' || (c == ':' && i != 1))
                    { info.Problem = "路径里有不能用的字符（< > : \" | ? *）。"; return info; }
                }
                dir = Norm(dir);
                if (dir.Length == 2 && dir[1] == ':') dir += "\\";   // 盘符根目录
                // 桌面 / 下载 / 文档 / 盘符根目录这类公共位置（里面又没有检索器和旧数据）：改装到其下的「扣扣米原图检索器」子文件夹
                string redirected = RedirectGeneric(dir);
                if (redirected != null) { info.RedirectedFrom = dir; dir = redirected; }
                info.Dir = dir;
            }
            catch { info.Problem = "路径里有不能用的字符。"; return info; }
            if (File.Exists(dir)) { info.Problem = "这个路径是一个文件，不是文件夹。"; return info; }

            // 安装包自己就是目标位置上的检索器文件（被改名成了「扣扣米原图检索器.exe」）：正在运行的文件没法覆盖，也绝不能把自己关掉
            if (IsOwnExe(Path.Combine(dir, ExeName)))
            {
                info.Problem = "这个安装包自己就叫「" + ExeName + "」，而且就放在要安装的文件夹里，没法覆盖正在运行的自己。\r\n\r\n" +
                    "请先把安装包改个名字（例如「" + AppName + "_安装升级.exe」）再双击运行；或者点「更改」换一个安装位置。";
                return info;
            }

            info.Exists = Directory.Exists(dir);
            if (info.Exists)
            {
                // 已装的检索器：任意版本的文件名（新的在前）；改名前的旧名单独标记
                var exes = FindAppExes(dir);
                if (exes.Count > 0)
                {
                    info.ExePath = exes[0];
                    string fn = Path.GetFileName(exes[0]);
                    foreach (string old in OldExeNames) if (fn.Equals(old, StringComparison.OrdinalIgnoreCase)) info.IsOldName = true;
                }
                if (info.ExePath != null)
                {
                    string verText = null;
                    try
                    {
                        var fvi = FileVersionInfo.GetVersionInfo(info.ExePath);
                        Version v;
                        if (Version.TryParse(fvi.FileVersion ?? "", out v) && v.Major > 0)
                        {
                            info.OldVersion = v;
                            verText = string.IsNullOrEmpty(fvi.ProductVersion) ? fvi.FileVersion : fvi.ProductVersion;
                        }
                    }
                    catch { }
                    info.OldVersionText = verText != null
                        ? FormatOldVersion(verText)
                        : "没有版本号的旧版（程序文件日期 " + File.GetLastWriteTime(info.ExePath).ToString("yyyy-MM-dd HH:mm") + "）";
                }

                for (int i = 0; i < DataFiles.GetLength(0); i++)
                {
                    string p = Path.Combine(dir, DataFiles[i, 0]);
                    try
                    {
                        if (File.Exists(p))
                            info.DataLines.Add("  · " + DataFiles[i, 1] + "　" + DataFiles[i, 0] + "　" + FormatSize(new FileInfo(p).Length));
                    }
                    catch { }
                }
                if (Directory.Exists(Path.Combine(dir, ThumbCacheDir))) info.DataLines.Add("  · 缩略图缓存　" + ThumbCacheDir + " 文件夹");
            }

            // 太深的文件夹装得上，但缩略图和每天的自动备份存不进去（最长的文件名后面还要占 65 个字符）。已经装在里面的不拦，否则没法升级
            if (dir.Length > 190 && !LooksInstalled(dir))
            {
                info.Problem = "这个文件夹的路径太长（" + dir.Length + " 个字符），装进去以后缩略图和自动备份会存不下来。\r\n\r\n请点「更改」换一个短一点的位置，例如 D:\\扣扣米原图检索器";
                return info;
            }

            foreach (var r in running)
            {
                if (r.Dir != null && SameDir(r.Dir, dir)) info.RunningHere.Add(r);
                else info.RunningElsewhere.Add(r);
            }

            foreach (string d in ShortcutDirs())
            {
                if (!SameDir(d, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))) continue;
                info.DesktopLinkTarget = ReadShortcutTarget(Path.Combine(d, AppName + ".lnk"));
            }

            if (info.ExePath != null)
            {
                int cmp = info.OldVersion == null ? -1 : info.OldVersion.CompareTo(PayloadVersion);
                info.Mode = cmp < 0 ? SetupMode.Upgrade : (cmp == 0 ? SetupMode.SameVersion : SetupMode.Downgrade);
                if (info.IsOldName && info.Mode != SetupMode.Downgrade) info.Mode = SetupMode.Upgrade;
            }
            else info.Mode = info.DataLines.Count > 0 ? SetupMode.ReuseData : SetupMode.Fresh;
            return info;
        }

        // ---------------------------------------------------------------- 执行安装 / 升级

        /// <summary>没装成的话，把刚才关掉的检索器重新打开（勾了「完成后启动」时）：不然用户只看到托盘图标没了，以为更新把程序弄坏了。</summary>
        public static void Install(DirInfo info, bool shortcuts, bool launch, Action<string> log)
        {
            var closed = new List<RunningApp>();
            // 两个安装包同时装到一个文件夹，会互相删掉对方的临时文件，还可能把旧版备份弄丢：后来的那个先等着
            using (var only = new Mutex(false, "Local\\KokomiSetup_" + StringComparer.OrdinalIgnoreCase.GetHashCode(info.Dir).ToString("x8")))
            {
                bool mine;
                try { mine = only.WaitOne(0); } catch (AbandonedMutexException) { mine = true; }   // 上一个安装包装到一半被结束了
                if (!mine) throw new SetupError("另一个安装窗口正在往这个文件夹里装。等它装好就行，这个窗口可以关掉。");
                try { InstallCore(info, shortcuts, launch, log, closed); }
                catch (Exception ex)
                {
                    throw new SetupError((ex is SetupError ? "" : "意外错误：") + ex.Message + (launch ? ReopenClosed(closed, info.Dir, log) : ""));
                }
                finally { only.ReleaseMutex(); }
            }
        }

        /// <summary>重新打开关掉的那份（旧程序还在的话），返回接在错误说明后面的话。只在托盘里待着、不另开网页，免得盖住安装窗口里的说明。</summary>
        private static string ReopenClosed(List<RunningApp> closed, string dir, Action<string> log)
        {
            try
            {
                RunningApp old = null;
                foreach (var a in closed)
                {
                    if (string.IsNullOrEmpty(a.ExePath) || !File.Exists(a.ExePath) || StillSameApp(a)) continue;
                    if (old == null || SameDir(a.Dir, dir) && !SameDir(old.Dir, dir)) old = a;   // 只能开一份：先开这个文件夹里的
                }
                if (old == null) return "";
                foreach (var r in ListRunning()) if (SameDir(r.Dir, old.Dir)) return "";
                var psi = new ProcessStartInfo(old.ExePath, "--no-browser" + (old.Port != DefaultPort ? " --port=" + old.Port : "")) { UseShellExecute = true, WorkingDirectory = old.Dir };
                using (var p = Process.Start(psi))
                    if (p != null && p.WaitForExit(1500)) return "";
                log("  已重新打开 " + old.ExePath);
                return "\r\n原来的检索器已经重新打开（在右下角托盘里），数据没有受影响。";
            }
            catch (Exception ex) { log("  [警告] 没能重新打开原来的检索器：" + ex.Message); return ""; }
        }

        /// <param name="closed">放进这次请去关掉的检索器：没装成时要重新打开</param>
        private static void InstallCore(DirInfo info, bool shortcuts, bool launch, Action<string> log, List<RunningApp> closed)
        {
            string dir = info.Dir;
            string exe = Path.Combine(dir, ExeName);
            string tmp = exe + ".new";
            string bak = exe + ".bak";   // 上一版程序（只保留一代）：新版被杀毒软件删掉 / 打不开时用来恢复
            if (info.Problem != null) throw new SetupError(info.Problem);
            if (IsGenericDir(dir) && !LooksInstalled(dir)) throw new SetupError("不能直接装在 " + dir + " 这种公共位置，请选一个专用文件夹。");   // Analyze 已经改过，这里只是兜底
            if (IsOwnExe(exe)) throw new SetupError("安装包自己就是 " + exe + "，没法覆盖自己。请把安装包改个名字再运行。");

            log("[1/5] 释放新版程序 ...");
            byte[] payload;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource))
            {
                if (s == null || s.Length < 1024) throw new SetupError("安装包已损坏：找不到内置的程序文件，请重新获取安装包。");
                payload = new byte[s.Length];
                int got = 0, n;
                while (got < payload.Length && (n = s.Read(payload, got, payload.Length - got)) > 0) got += n;
                if (got != payload.Length) throw new SetupError("安装包已损坏：内置的程序文件读不完整，请重新获取安装包。");
            }
            try
            {
                Directory.CreateDirectory(dir);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) fs.Write(payload, 0, payload.Length);
            }
            catch (UnauthorizedAccessException)
            {
                throw new SetupError("没有写入这个目录的权限。请换一个目录（不要放在 C:\\Program Files 这类系统目录里）。");
            }
            catch (IOException ex)
            {
                TryDelete(tmp);   // 硬盘满了时会留下写了一半的
                throw new SetupError("无法写入这个目录：" + ex.Message);
            }
            string tmpProblem = VerifyAgainstPayload(tmp, payload);
            if (tmpProblem != null)
            {
                TryDelete(tmp);
                throw new SetupError("释放出来的新版程序" + tmpProblem + "，多半是被杀毒软件拦截了。\r\n" +
                    "请把安装包加入杀毒软件的信任 / 白名单后点「重试」。原来的程序没有动过。");
            }
            log("  " + tmp + "（" + FormatSize(payload.Length) + "，已核对）");

            log("[2/5] 关闭正在运行的检索器 ...");
            var running = ListRunning();
            var toClose = closed;
            foreach (var r in running)
            {
                bool here = r.Dir != null && SameDir(r.Dir, dir);
                if (here) toClose.Add(r);
                else if (launch)
                {
                    toClose.Add(r);   // 两份检索器用同一个端口，不能同时运行
                    log("  另一个位置的检索器也要关闭（PID " + r.Pid + "，" + (r.ExePath ?? "位置未知") + "）");
                }
            }
            if (toClose.Count == 0) log("  没有需要关闭的");
            else CloseApps(toClose, running.Count, log);

            log("[3/5] " + (info.ExePath == null ? "部署" : "替换") + "程序文件 ...");
            // 文件名不同的旧版（v2.11 及以前，文件名带版本号）：新版核对通过、启动正常后再处理——最新的那个改名成 .bak 留作备份，其余删除
            var otherExes = FindAppExes(dir).FindAll(f => !SamePath(f, exe));
            bool haveBak = false;
            bool hadExe = File.Exists(exe);
            bool same = hadExe && VerifyAgainstPayload(exe, payload) == null;   // 重装同一个安装包：不用替换，也不拿它顶掉更早版本的备份
            if (same) log("  程序文件和安装包里的一样，不用替换");
            else if (hadExe)
            {
                ClearReadOnly(exe); ClearReadOnly(bak);   // 只读的文件覆盖不了
                try { File.Copy(exe, bak, true); haveBak = true; log("  旧程序已备份为 " + bak); }
                catch (Exception ex) { log("  [警告] 备份旧程序失败（继续替换）：" + ex.Message); }
            }
            Exception lastErr = null;
            bool ok = same;
            for (int i = 0; i < 40 && !ok; i++)   // 旧版刚退出，杀毒软件可能还占着它的文件：多等一会儿
            {
                try { File.Copy(tmp, exe, true); ok = true; }
                catch (Exception ex) { lastErr = ex; Thread.Sleep(300); }
            }
            if (!ok)
            {
                bool tmpGone = !File.Exists(tmp);
                TryDelete(tmp);
                if (!hadExe) TryDelete(exe);   // 可能只写了一半
                throw new SetupError("无法写入 " + exe + "\r\n原因：" + lastErr.Message + "\r\n" + CopyFailHint(lastErr, tmpGone) +
                    (File.Exists(exe) && !(haveBak && Differs(exe, bak)) ? "" : RestoreBackup(exe, bak, haveBak, log)));
            }
            TryDelete(tmp);
            // 杀毒软件往往在文件写完后一两秒内才拦截 / 隔离：稍等一下再逐字节核对
            Thread.Sleep(1200);
            string problem = VerifyAgainstPayload(exe, payload);
            if (problem != null)
            {
                if (!hadExe) TryDelete(exe);   // 全新部署：不留下一个损坏的程序文件
                string restored = RestoreBackup(exe, bak, haveBak, log);
                throw new SetupError("新版程序写入后" + problem + "，多半是被杀毒软件拦截 / 隔离了。\r\n" +
                    "请把「" + ExeName + "」和安装包加入杀毒软件的信任 / 白名单后点「重试」。" + restored);
            }
            log("  " + exe + "（已核对，与安装包里的一致）");

            if (shortcuts)
            {
                log("[4/5] 创建 / 更新快捷方式 ...");
                foreach (string d in ShortcutDirs())
                {
                    foreach (string old in OldExeNames)   // 改名前的快捷方式：只删指向这个目录的
                    {
                        string oldLnk = Path.Combine(d, Path.GetFileNameWithoutExtension(old) + ".lnk");
                        string t = ReadShortcutTarget(oldLnk);
                        if (t != null && IsUnder(t, dir))
                        {
                            try { File.Delete(oldLnk); log("  已删除旧快捷方式 " + oldLnk); } catch { }
                        }
                    }
                    string lnk = Path.Combine(d, AppName + ".lnk");
                    try { WriteShortcut(lnk, exe, dir); log("  " + lnk); }
                    catch (Exception ex) { log("  [警告] 无法创建快捷方式 " + lnk + "：" + ex.Message); }
                }
                RetargetShortcuts(dir, exe, log);
                try   // 刷新系统图标缓存，让桌面 / 任务栏尽快显示新图标（失败不影响使用）
                {
                    string ie4 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ie4uinit.exe");
                    if (File.Exists(ie4))
                    {
                        var psi = new ProcessStartInfo(ie4, "-show") { UseShellExecute = false, CreateNoWindow = true };
                        using (var p = Process.Start(psi)) p.WaitForExit(5000);
                    }
                }
                catch { }
            }
            else
            {
                log("[4/5] 不新建快捷方式（没勾选）");
                RetargetShortcuts(dir, exe, log);   // 已有的、指向旧版本文件的快捷方式照样改到新文件，否则会失效
            }

            if (launch)
            {
                log("[5/5] 启动检索器 ...");
                if (!File.Exists(exe))
                {
                    throw new SetupError("新版程序在启动前不见了，多半是被杀毒软件隔离了。\r\n请把「" + ExeName + "」加入杀毒软件的信任 / 白名单后点「重试」。" +
                        RestoreBackup(exe, bak, haveBak, log));
                }
                Process proc;
                try { proc = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir }); }
                catch (Exception ex)
                {
                    throw new SetupError("程序文件已经放好，但启动失败：" + ex.Message + "\r\n" +
                        "如果是杀毒软件拦截，请把「" + ExeName + "」加入信任后自己双击 " + exe + "，或点「重试」。" +
                        (File.Exists(exe) ? "" : RestoreBackup(exe, bak, haveBak, log)));
                }
                if (proc != null)
                {
                    using (proc)
                    {
                        // 等 3 秒：被杀毒软件拦下 / 一启动就崩溃的话进程会马上退出
                        if (proc.WaitForExit(3000))
                        {
                            int code = 0;
                            try { code = proc.ExitCode; } catch { }
                            if (!File.Exists(exe))
                                throw new SetupError("检索器一启动程序文件就被删除了，多半是被杀毒软件隔离了。\r\n请把「" + ExeName + "」加入杀毒软件的信任 / 白名单后点「重试」。" +
                                    RestoreBackup(exe, bak, haveBak, log));
                            if (code != 0 && haveBak)   // 新版盖在了旧版上：换回来，不然连旧版都用不了
                                throw new SetupError("新版启动后马上退出了（退出码 " + code + "），可能是被杀毒软件拦截了。\r\n请把「" + ExeName + "」加入杀毒软件的信任 / 白名单后点「重试」。" +
                                    RestoreBackup(exe, bak, haveBak, log));
                            if (code != 0)
                                throw new SetupError("检索器启动后马上退出了（退出码 " + code + "）。\r\n请自己双击 " + exe + " 看看有什么提示；如果是被杀毒软件拦截，请加入信任后再试。");
                            log("  [提示] 检索器启动后很快就退出了（退出码 0）：多半是已经有一份在运行，它只是帮你打开了网页。");
                        }
                        else log("  已启动（PID " + proc.Id + "）");
                    }
                }
            }
            else log("[5/5] 不启动（没勾选）");
            // 刚做的这份备份不一定是该留的那份：
            // · 版本号相同、内容不同（重装）：它只在替换时有用，有更早的版本就留更早的（数据转换不成时「先用回旧版」要靠它）
            // · 数据一直没转换成新格式：只有 2.0 和更早的程序用得了，有那种就留那种
            if (haveBak)
            {
                var older = AppBaks(dir).FindAll(f => !SamePath(f, bak));
                older.AddRange(otherExes);
                bool again = Equals(AppVersionOf(bak), ParseVersion(KokomiBuild.BuildInfo.AppVersion)) && older.Count > 0;
                if (again || !HasDatabase(dir) && !IsTextEra(bak) && older.Exists(IsTextEra)) { TryDelete(bak); haveBak = false; }
            }
            FinalizeOtherVersions(otherExes, haveBak ? bak : null, log);
            if (haveBak) log("  （上一版程序留作备份：" + bak + "，新版有问题时可以把它改名换回）");
        }

        /// <summary>目录里检索器程序的备份（各版本的「….exe.bak」）。</summary>
        private static List<string> AppBaks(string dir)
        {
            var res = new List<string>();
            try { foreach (string f in Directory.GetFiles(dir, "*.exe.bak")) if (IsAppExeName(Path.GetFileNameWithoutExtension(f))) res.Add(f); } catch { }
            return res;
        }

        private static Version ParseVersion(string text)
        {
            var m = Regex.Match(text ?? "", @"\d+(\.\d+){1,2}");
            Version v;
            return m.Success && Version.TryParse(m.Value, out v) ? v : null;
        }

        /// <summary>程序的版本号（如 2.11），写在文件属性里；读不到再看文件名。文件名现在是固定的，不能只看它。很早的版本两处都没有，返回空。</summary>
        private static Version AppVersionOf(string file)
        {
            Version v = null;
            try { v = ParseVersion(FileVersionInfo.GetVersionInfo(file).ProductVersion); } catch { }
            if (v != null) return v;
            var m = Regex.Match(Path.GetFileName(file), @"_v(\d+(\.\d+){1,2})");
            return m.Success ? ParseVersion(m.Groups[1].Value) : null;
        }

        /// <summary>2.0 及更早的版本（数据存在文本文件里）。</summary>
        private static bool IsTextEra(string file)
        {
            var v = AppVersionOf(file);
            return v == null || v.Major < 2 || v.Major == 2 && v.Minor == 0;
        }

        private static bool HasDatabase(string dir)
        {
            return File.Exists(Path.Combine(dir, "kokomi_index.db")) || File.Exists(Path.Combine(dir, "kokomi_archive.db"));
        }

        /// <summary>新版就位后处理旧版本文件：最新的一个改名成「原文件名.bak」留作一代备份（同版本重装时已有 exe.bak 就不再留），其余删除；顺带清掉更早留下的 .bak。</summary>
        private static void FinalizeOtherVersions(List<string> others, string existingBak, Action<string> log)
        {
            if (others == null) return;
            string keptBak = existingBak;
            // 数据一直没转换成新格式（没有数据库）：只有 2.0 和更早的程序用得了，备份就留那种，不让 2.10 以后的顶掉
            string at = others.Count > 0 ? Path.GetDirectoryName(others[0]) : null;
            if (keptBak == null && at != null && !HasDatabase(at))
            {
                var usable = others.FindAll(IsTextEra);
                if (usable.Count == 0) keptBak = AppBaks(at).Find(IsTextEra);
                usable.AddRange(others.FindAll(f => !IsTextEra(f)));
                others = usable;
            }
            foreach (string f in others)
            {
                if (!File.Exists(f) || IsOwnExe(f)) continue;
                if (keptBak == null)
                {
                    string b = f + ".bak";
                    ClearReadOnly(f); ClearReadOnly(b);
                    try { if (File.Exists(b)) File.Delete(b); File.Move(f, b); keptBak = b; log("  上一版程序留作备份：" + Path.GetFileName(b)); continue; }
                    catch (Exception ex) { log("  [警告] 上一版程序改名备份失败：" + ex.Message); }
                }
                ClearReadOnly(f);
                try { File.Delete(f); log("  已删除旧版本程序 " + Path.GetFileName(f)); }
                catch (Exception ex) { log("  [警告] 删不掉旧版本程序 " + Path.GetFileName(f) + "：" + ex.Message); }
            }
            // 更早留下的检索器 .bak（只保留刚才那一份）
            string dir = others.Count > 0 ? Path.GetDirectoryName(others[0]) : (existingBak != null ? Path.GetDirectoryName(existingBak) : null);
            if (dir == null || keptBak == null) return;   // 这次没留成备份：更早的就先别删
            foreach (string f in AppBaks(dir))
            {
                if (SamePath(f, keptBak)) continue;
                ClearReadOnly(f);
                try { File.Delete(f); log("  已删除更早的备份 " + Path.GetFileName(f)); } catch { }
            }
        }

        /// <summary>桌面 / 开始菜单 / 任务栏里指向这个目录里旧版本程序的快捷方式，改指向新文件（v2.11 及以前的文件名带版本号）。</summary>
        private static void RetargetShortcuts(string dir, string exe, Action<string> log)
        {
            RetargetAutoStart(dir, exe, log);
            var dirs = new List<string>(ShortcutDirs());
            try
            {
                string pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (Directory.Exists(pinned)) dirs.Add(pinned);
            }
            catch { }
            foreach (string d in dirs)
            {
                string[] lnks;
                try { lnks = Directory.GetFiles(d, "*.lnk"); } catch { continue; }
                foreach (string lnk in lnks)
                {
                    string t = ReadShortcutTarget(lnk);
                    if (string.IsNullOrEmpty(t) || SamePath(t, exe) || !IsUnder(t, dir) || !IsAppExeName(Path.GetFileName(t))) continue;
                    try { WriteShortcut(lnk, exe, dir); log("  快捷方式已改为指向 " + Path.GetFileName(exe) + "：" + lnk); }
                    catch (Exception ex) { log("  [警告] 更新快捷方式失败 " + lnk + "：" + ex.Message); }
                }
            }
        }

        /// <summary>开机自动启动（检索器「选项」里打开的，HKCU\...\Run）指向这个目录里的旧版本时，改指向新文件；没开或指向别处的不动。</summary>
        private static void RetargetAutoStart(string dir, string exe, Action<string> log)
        {
            const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run", name = "扣扣米原图检索器";
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKey, true))
                {
                    string v = k == null ? null : k.GetValue(name) as string;
                    if (string.IsNullOrWhiteSpace(v)) return;
                    v = v.Trim();
                    string t = v.StartsWith("\"") && v.IndexOf('"', 1) > 1 ? v.Substring(1, v.IndexOf('"', 1) - 1) : v;
                    if (SamePath(t, exe) || !IsUnder(t, dir) || !IsAppExeName(Path.GetFileName(t))) return;
                    k.SetValue(name, "\"" + exe + "\" --no-browser --autostart", Microsoft.Win32.RegistryValueKind.String);
                    log("  开机自动启动已改为指向 " + Path.GetFileName(exe));
                }
            }
            catch (Exception ex) { log("  [警告] 更新开机自动启动失败：" + ex.Message); }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) { ClearReadOnly(path); File.Delete(path); } } catch { }
        }

        /// <summary>去掉只读属性：只读的程序文件覆盖不了、删不掉。</summary>
        private static void ClearReadOnly(string path)
        {
            try
            {
                var at = File.GetAttributes(path);
                if ((at & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, at & ~FileAttributes.ReadOnly);
            }
            catch { }
        }

        /// <summary>程序文件和刚做的备份不一样 = 覆盖到一半失败，原来的已经被写坏（大小可能正好相同，要比内容）。</summary>
        private static bool Differs(string exe, string bak)
        {
            try { return VerifyAgainstPayload(exe, File.ReadAllBytes(bak)) != null; } catch { return false; }
        }

        /// <summary>新版程序放不进去时该怎么办：按原因说，不要一律叫人去退出检索器。</summary>
        private static string CopyFailHint(Exception ex, bool tmpGone)
        {
            int code = ex.HResult & 0xFFFF;
            if (tmpGone) return "刚释放出来的新版程序不见了，多半是被杀毒软件删掉了。请把安装包加入杀毒软件的信任 / 白名单后点「重试」。";
            if (ex is IOException && (code == 112 || code == 39)) return "硬盘空间不够，请清出一些空间后点「重试」。";
            if (ex is IOException && (code == 32 || code == 33)) return "这个文件正被别的程序占用：多半是杀毒软件正在检查它，或者还有一个检索器没退出（可以在任务管理器里结束 " + ExeName + "）。等一会儿再点「重试」。";
            return "请检查这个文件夹能不能写入，或者换一个位置后点「重试」。";
        }

        /// <summary>和内置的程序逐字节比较（比哈希更直接，也不受系统 FIPS 设置影响）。返回 null = 一致；否则返回问题描述（接在「新版程序…」后面）。</summary>
        private static string VerifyAgainstPayload(string path, byte[] payload)
        {
            string lastErr = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) Thread.Sleep(400);
                try
                {
                    if (!File.Exists(path)) return "不见了";
                    byte[] got;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length != payload.Length) return "大小不对（" + fs.Length + " 字节，应为 " + payload.Length + " 字节）";
                        got = new byte[payload.Length];
                        int n = 0, r;
                        while (n < got.Length && (r = fs.Read(got, n, got.Length - n)) > 0) n += r;
                        if (n != got.Length) return "读不完整";
                    }
                    for (int i = 0; i < got.Length; i++)
                        if (got[i] != payload[i]) return "内容和安装包里的不一致";
                    return null;
                }
                catch (Exception ex) { lastErr = ex.Message; }   // 杀毒软件正在扫描时可能短暂打不开，重试
            }
            return "读不出来（" + lastErr + "）";
        }

        /// <summary>新版程序不见了 / 损坏时换回上一版。返回接在错误信息后面的说明。</summary>
        private static string RestoreBackup(string exe, string bak, bool haveBak, Action<string> log)
        {
            if (!haveBak || !File.Exists(bak))
            {
                if (File.Exists(exe)) return "";
                foreach (string other in FindAppExes(Path.GetDirectoryName(exe)))   // 文件名带版本号的旧版要等新版就位后才处理，这时还在
                {
                    if (SamePath(other, exe)) continue;
                    RetargetShortcuts(Path.GetDirectoryName(exe), other, log);   // 快捷方式可能已经改到新版上了（启动时才被杀毒软件删掉）：改回来，不然点了没反应
                    return "\r\n原来的 " + Path.GetFileName(other) + " 还在，可以照常使用。";
                }
                if (!File.Exists(bak))   // 有的话是上一次装的时候留的（点「重试」时新版已经放好、没有再备份），照样能换回
                    return "\r\n（没有可用的旧版备份，无法自动换回；数据文件没有受影响，处理好杀毒软件后点「重试」即可。）";
            }
            try
            {
                for (int i = 0; ; i++)   // 新版刚退出时文件可能还被占着
                    try { File.Copy(bak, exe, true); break; } catch (IOException) { if (i >= 9) throw; Thread.Sleep(300); }
                log("  已用备份恢复旧程序：" + exe);
                return "\r\n已经换回原来的旧版程序，可以照常使用。";
            }
            catch (Exception ex)
            {
                return "\r\n换回旧版也失败了（" + ex.Message + "）。旧版备份在 " + bak + "，可以手动把它改名成 " + ExeName + " 使用。";
            }
        }

        public static Icon LoadIcon(int size)
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(IconResource))
                    if (s != null) return size > 0 ? new Icon(s, size, size) : new Icon(s);
            }
            catch { }
            return null;
        }
    }

    // ==================================================================== 新式文件夹选择框（IFileOpenDialog，失败时退回旧的 FolderBrowserDialog）

    internal static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogCoClass { }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        // IModalWindow::Show + IFileDialog 方法 + IFileOpenDialog 方法（顺序必须与 vtable 一致）
        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem ppv);

        private const uint FOS_NOCHANGEDIR = 0x8, FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_PATHMUSTEXIST = 0x800;
        private const uint SIGDN_FILESYSPATH = 0x80058000;
        private const int HR_CANCELLED = unchecked((int)0x800704C7);

        /// <summary>返回 true = 选好了。initial 存在时打开它的上一级并预先选中它（直接点确定即可）；不存在时打开最近的已存在上级。</summary>
        public static bool Pick(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            try { return PickModern(owner, title, initial, out path); }
            catch (Exception) { return PickLegacy(owner, title, initial, out path); }
        }

        private static IShellItem ItemFor(string dir)
        {
            IShellItem item;
            SHCreateItemFromParsingName(dir, IntPtr.Zero, typeof(IShellItem).GUID, out item);
            return item;
        }

        private static string NearestExisting(string dir)
        {
            try
            {
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                return dir;
            }
            catch { return null; }
        }

        private static bool PickModern(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            var dlg = (IFileOpenDialog)new FileOpenDialogCoClass();
            try
            {
                uint opts;
                dlg.GetOptions(out opts);
                dlg.SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
                dlg.SetTitle(title);
                dlg.SetOkButtonLabel("选择这个文件夹");
                try
                {
                    if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                    {
                        string parent = Path.GetDirectoryName(Setup.Norm(initial));
                        if (!string.IsNullOrEmpty(parent))
                        {
                            dlg.SetFolder(ItemFor(parent));
                            dlg.SetFileName(Path.GetFileName(Setup.Norm(initial)));
                        }
                        else dlg.SetFolder(ItemFor(initial));
                    }
                    else
                    {
                        string near = NearestExisting(initial);
                        if (!string.IsNullOrEmpty(near)) dlg.SetFolder(ItemFor(near));
                    }
                }
                catch { }   // 定位失败不影响选择
                int hr = dlg.Show(owner == null ? IntPtr.Zero : owner.Handle);
                if (hr == HR_CANCELLED) return false;
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                IShellItem result;
                dlg.GetResult(out result);
                IntPtr p;
                result.GetDisplayName(SIGDN_FILESYSPATH, out p);
                try { path = Marshal.PtrToStringUni(p); }
                finally { Marshal.FreeCoTaskMem(p); }
                return !string.IsNullOrEmpty(path);
            }
            finally { Marshal.ReleaseComObject(dlg); }
        }

        private static bool PickLegacy(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = title;
                dlg.ShowNewFolderButton = true;
                string near = NearestExisting(initial);
                if (!string.IsNullOrEmpty(near)) dlg.SelectedPath = near;
                if (dlg.ShowDialog(owner) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return false;
                path = dlg.SelectedPath;
                return true;
            }
        }
    }

    // ==================================================================== 窗口

    internal sealed class SetupForm : Form
    {
        private readonly Options _opt;
        public int ExitCode;

        private readonly TextBox _dirBox;
        private readonly Button _btnPick;
        private readonly TextBox _status;
        private readonly CheckBox _chkShortcut;
        private readonly CheckBox _chkLaunch;
        private readonly Button _btnGo;
        private readonly Button _btnClose;
        private readonly System.Windows.Forms.Timer _debounce;

        private List<RunningApp> _running = new List<RunningApp>();
        private DirInfo _info;
        private string _detectedDir;
        private string _detectReason;
        private bool _pickCanceled;
        private string _redirectNote;   // 用户在选择框里选了公共位置（如桌面），输入框已改成其下的子文件夹
        private bool _busy;
        private bool _done;
        /// <summary>网页里点的更新（--auto）没装成：停在说明上，让用户看到原因、能重试。带了 --log 的是测试，照旧直接关。</summary>
        private bool CloseOnError { get { return _opt.Auto && !string.IsNullOrEmpty(_opt.LogPath); } }
        private readonly StringBuilder _runLog = new StringBuilder();

        public SetupForm(Options opt)
        {
            _opt = opt;
            ExitCode = opt.Auto ? 1 : 0;
            Text = Setup.AppName + " v" + KokomiBuild.BuildInfo.AppVersion + " 安装 / 升级";
            Font = new Font("Microsoft YaHei UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            var ico = Setup.LoadIcon(0);
            if (ico != null) Icon = ico;

            int fh = Font.Height;
            ClientSize = new Size(fh * 42, fh * 35);
            // 高缩放（125%~200%）时按字体算出来的窗口可能比屏幕工作区还高，底部「开始」按钮会跑到屏幕外：
            // 窗口（含最小尺寸）限制在工作区以内，多出来的高度由中间可滚动的状态框让出
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = Math.Min(Width, wa.Width), h = Math.Min(Height, wa.Height);
            MinimumSize = new Size(Math.Min(fh * 32, w), Math.Min(fh * 22, h));
            Size = new Size(w, h);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(fh) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 标题：图标 + 名字 + 版本
            var head = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, fh / 2) };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var pic = new PictureBox { Size = new Size(fh * 3, fh * 3), SizeMode = PictureBoxSizeMode.Zoom, Margin = new Padding(0, 0, fh / 2, 0) };
            foreach (int sz in new[] { 256, 64, 48 })
            {
                try
                {
                    var big = Setup.LoadIcon(sz);
                    if (big == null) continue;
                    pic.Image = big.ToBitmap();
                    break;
                }
                catch { }
            }
            head.Controls.Add(pic, 0, 0);
            head.SetRowSpan(pic, 2);
            var title = new Label { Text = Setup.AppName, AutoSize = true, Font = new Font(Font.FontFamily, 15f, FontStyle.Bold), Margin = new Padding(0, fh / 4, 0, 0) };
            head.Controls.Add(title, 1, 0);
            var sub = new Label { Text = "安装 / 升级程序　·　内含版本 " + Setup.PayloadVersionText + "　·　不含任何缓存和个人数据", AutoSize = true, ForeColor = SystemColors.GrayText };
            head.Controls.Add(sub, 1, 1);
            root.Controls.Add(head, 0, 0);

            root.Controls.Add(new Label { Text = "安装位置（检索器的配置、缓存等数据也会放在这个文件夹里）：", AutoSize = true, Margin = new Padding(0, fh / 4, 0, fh / 4) }, 0, 1);

            var dirRow = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, fh / 2) };
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _dirBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 1, fh / 3, 0) };
            _btnPick = new Button { Text = "更改", AutoSize = true, Margin = new Padding(0) };
            dirRow.Controls.Add(_dirBox, 0, 0);
            dirRow.Controls.Add(_btnPick, 1, 0);
            root.Controls.Add(dirRow, 0, 2);

            _status = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
                BackColor = SystemColors.Window, WordWrap = true, Text = "正在检查 ...",
            };
            root.Controls.Add(_status, 0, 3);

            var opts = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, fh / 2, 0, 0) };
            _chkShortcut = new CheckBox { Text = "创建 / 更新桌面和开始菜单快捷方式", AutoSize = true, Checked = !opt.NoShortcuts };
            _chkLaunch = new CheckBox { Text = "完成后启动", AutoSize = true, Checked = !opt.NoLaunch, Margin = new Padding(fh, 3, 3, 3) };
            opts.Controls.Add(_chkShortcut);
            opts.Controls.Add(_chkLaunch);
            root.Controls.Add(opts, 0, 4);

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, fh / 2, 0, 0) };
            _btnClose = new Button { Text = "关闭", AutoSize = true, MinimumSize = new Size(fh * 6, 0) };
            _btnGo = new Button { Text = "开始", AutoSize = true, MinimumSize = new Size(fh * 8, 0), Enabled = false };
            buttons.Controls.Add(_btnClose);
            buttons.Controls.Add(_btnGo);
            root.Controls.Add(buttons, 0, 5);

            Controls.Add(root);
            AcceptButton = _btnGo;
            CancelButton = _btnClose;

            _debounce = new System.Windows.Forms.Timer { Interval = 450 };
            _debounce.Tick += delegate { _debounce.Stop(); if (!_busy && !_done) Reanalyze(); };   // 安装中途绝不重新分析（会改掉按钮和目录信息）
            _dirBox.TextChanged += delegate { if (!_busy && !_done) { _debounce.Stop(); _debounce.Start(); } };
            _chkShortcut.CheckedChanged += delegate { if (!_busy && !_done) Reanalyze(); };
            _chkLaunch.CheckedChanged += delegate { if (!_busy && !_done) Reanalyze(); };
            _btnPick.Click += delegate { PickDir(false); };
            _btnGo.Click += delegate { StartInstall(); };
            _btnClose.Click += delegate { Close(); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Cursor = Cursors.WaitCursor;
            Application.DoEvents();
            bool ownIsApp = false;
            try
            {
                _running = Setup.ListRunning();
                _detectedDir = Setup.DetectDefaultDir(_opt, _running, out _detectReason, out ownIsApp);
                _dirBox.Text = _detectedDir;
                _debounce.Stop();
                Reanalyze();
            }
            finally { Cursor = Cursors.Default; }
            _dirBox.SelectionStart = _dirBox.TextLength;
            if (_opt.Auto) BeginInvoke((MethodInvoker)StartInstall);
            // 安装包不在检索器的文件夹里：直接弹出文件夹选择框（定位到猜测的位置），不让用户对着猜测结果误点
            else if (string.IsNullOrEmpty(_opt.Dir) && !ownIsApp) BeginInvoke((MethodInvoker)delegate { PickDir(true); });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        private void PickDir(bool firstPrompt)
        {
            if (_busy || _done) return;
            string title = firstPrompt
                ? "请选择检索器所在的文件夹（升级）；全新部署选一个空文件夹，选桌面 / 下载 / 盘符时会自动在里面建「" + Setup.AppName + "」文件夹"
                : "选择安装位置：检索器所在的文件夹（升级），或一个空文件夹（全新部署）";
            string picked;
            if (FolderPicker.Pick(this, title, (_dirBox.Text ?? "").Trim().Trim('"'), out picked))
            {
                _detectedDir = null;   // 用户亲自选的，不再显示「已自动选择」
                // 选的是桌面 / 下载 / 盘符根目录这类公共位置：输入框直接显示真正要装进去的子文件夹，状态框里说明原因
                string redirected = Setup.RedirectGeneric(picked);
                _redirectNote = redirected != null ? Setup.Norm(picked) : null;
                _dirBox.Text = redirected ?? picked;
                _debounce.Stop();
                Reanalyze();
            }
            else if (firstPrompt)
            {
                _pickCanceled = true;
                Reanalyze();
            }
        }

        private void Reanalyze()
        {
            if (_busy) return;
            _info = Setup.Analyze(_dirBox.Text, _running);
            _status.Text = BuildStatusText(_info);
            if (_info.Problem != null) { _btnGo.Text = "开始"; _btnGo.Enabled = false; return; }
            switch (_info.Mode)
            {
                case SetupMode.Fresh: _btnGo.Text = "全新部署"; break;
                case SetupMode.ReuseData: _btnGo.Text = "部署（沿用旧数据）"; break;
                case SetupMode.Upgrade: _btnGo.Text = "开始升级"; break;
                case SetupMode.SameVersion: _btnGo.Text = "重新安装"; break;
                default: _btnGo.Text = "换成这个版本"; break;
            }
            _btnGo.Enabled = true;
        }

        private string BuildStatusText(DirInfo info)
        {
            var sb = new StringBuilder();
            if (info.Problem != null) { sb.AppendLine(info.Problem); return sb.ToString(); }
            string genericFrom = info.RedirectedFrom;
            if (genericFrom == null && _redirectNote != null && Setup.SameDir(info.Dir, Path.Combine(_redirectNote, Setup.AppName))) genericFrom = _redirectNote;
            if (genericFrom != null)
            {
                sb.AppendLine("【实际安装位置】" + info.Dir);
                sb.AppendLine("「" + genericFrom + "」是桌面 / 下载 / 文档 / 盘符根目录这类公共位置，不能直接装在里面（程序、配置、缓存和缩略图文件夹会散落一地），");
                sb.AppendLine("所以会装进它里面的「" + Setup.AppName + "」文件夹" + (info.Exists ? "。" : "（部署时自动创建）。"));
                sb.AppendLine();
            }
            if (_detectedDir != null && Setup.SameDir(_detectedDir, info.Dir) && !string.IsNullOrEmpty(_detectReason))
            {
                if (_pickCanceled)
                    sb.AppendLine("（没有选择文件夹，先填上了自动猜的位置：" + _detectReason + "。不对的话点「更改」重新选，或直接改上面的路径）").AppendLine();
                else
                    sb.AppendLine("（已自动选择：" + _detectReason + "）").AppendLine();
            }

            switch (info.Mode)
            {
                case SetupMode.Fresh:
                    if (!info.Exists) sb.AppendLine("这个文件夹还不存在，部署时会自动创建。");
                    sb.AppendLine("这里没有检索器，也没有旧数据 → 全新部署。");
                    sb.AppendLine("第一次打开后在网页左上角点「添加图库」，选好图片再扫描即可；配置、缓存等数据会在使用中自动生成在这个文件夹里。");
                    break;
                case SetupMode.ReuseData:
                    sb.AppendLine("这里没有程序，但有以前留下的数据 → 部署后直接沿用这些数据。");
                    break;
                case SetupMode.Upgrade:
                    sb.AppendLine("这里已经装了检索器：" + info.OldVersionText);
                    if (info.IsOldName) sb.AppendLine("（是改名前的 Tiefsee筛选器.exe，升级后会删掉这个旧文件）");
                    sb.AppendLine("→ 升级到 " + Setup.PayloadVersionText + "。");
                    break;
                case SetupMode.SameVersion:
                    sb.AppendLine("这里已经是同一个版本（" + info.OldVersionText + "）→ 可以重新安装，覆盖程序文件。");
                    break;
                case SetupMode.Downgrade:
                    sb.AppendLine("【注意】这里的版本（" + info.OldVersionText + "）比安装包里的（" + Setup.PayloadVersionText + "）新。");
                    sb.AppendLine("继续的话会换成安装包里这个较旧的版本。");
                    break;
            }

            if (info.DataLines.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("下面这些数据原样保留，不会改动：");
                foreach (string l in info.DataLines) sb.AppendLine(l);
            }

            if (info.RunningHere.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("这里的检索器正在运行（PID " + JoinPids(info.RunningHere) + "），开始后会先让它正常退出。");
            }
            if (info.RunningElsewhere.Count > 0)
            {
                sb.AppendLine();
                foreach (var r in info.RunningElsewhere)
                    sb.AppendLine("另一个位置的检索器正在运行：" + (r.ExePath ?? "位置未知") + "（PID " + r.Pid + "）");
                sb.AppendLine(_chkLaunch.Checked
                    ? "两份检索器用同一个端口，不能同时运行：完成后启动前会先把它关掉。"
                    : "两份检索器用同一个端口，不能同时运行：要用这里的这份时，先在托盘里退出那一份。");
            }

            if (_chkShortcut.Checked && !string.IsNullOrEmpty(info.DesktopLinkTarget))
            {
                string target = info.DesktopLinkTarget;
                // 旧版的文件名带版本号：只看快捷方式是不是指向这个文件夹
                if (!Setup.SameDir(Path.GetDirectoryName(target) ?? "", info.Dir))
                {
                    sb.AppendLine();
                    sb.AppendLine("桌面快捷方式「" + Setup.AppName + "」现在指向：" + target);
                    sb.AppendLine("勾着「创建 / 更新快捷方式」的话，会改为指向这里。");
                }
            }
            return sb.ToString();
        }

        private static string DescribeMode(DirInfo info)
        {
            switch (info.Mode)
            {
                case SetupMode.Fresh: return "全新部署到 " + info.Dir;
                case SetupMode.ReuseData: return "部署到 " + info.Dir + "（沿用里面的旧数据）";
                case SetupMode.Upgrade: return "升级 " + info.Dir + "：" + info.OldVersionText + " → " + Setup.PayloadVersionText;
                case SetupMode.SameVersion: return "重新安装 " + info.Dir + "（同一版本 " + Setup.PayloadVersionText + "）";
                default: return "换成较旧的版本 " + info.Dir + "：" + info.OldVersionText + " → " + Setup.PayloadVersionText;
            }
        }

        private static string JoinPids(List<RunningApp> list)
        {
            var parts = new List<string>();
            foreach (var r in list) parts.Add(r.Pid.ToString());
            return string.Join("、", parts.ToArray());
        }

        private void StartInstall()
        {
            if (_busy) return;
            if (_done) { Close(); return; }
            _debounce.Stop();
            _running = Setup.ListRunning();
            _info = Setup.Analyze(_dirBox.Text, _running);
            if (_info.Problem != null)
            {
                _status.Text = BuildStatusText(_info);
                if (_opt.Auto)   // 记下原因；测试时以非 0 退出码结束，不要一直挂着等
                {
                    lock (_runLog) _runLog.AppendLine("[失败] 目录不可用：" + (_info.Dir ?? "") + "\r\n" + _info.Problem);
                    ExitCode = 2;
                    WriteRunLog();
                    if (CloseOnError) Close(); else ComeForward();
                }
                return;
            }
            if (_info.Mode == SetupMode.Downgrade && !_opt.Auto)
            {
                var r = MessageBox.Show(this, "这里的检索器（" + _info.OldVersionText + "）比安装包里的（" + Setup.PayloadVersionText + "）新。\r\n\r\n确定要换成较旧的版本吗？数据不受影响。",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return;
            }

            _busy = true;
            _dirBox.ReadOnly = true;
            _btnPick.Enabled = _btnGo.Enabled = _btnClose.Enabled = false;
            _chkShortcut.Enabled = _chkLaunch.Enabled = false;
            _status.Clear();
            _runLog.Length = 0;
            var info = _info;
            bool shortcuts = _chkShortcut.Checked, launch = _chkLaunch.Checked;
            Log(DescribeMode(info));
            if (info.RedirectedFrom != null)
            {
                _dirBox.Text = info.Dir;   // _busy 已置位，不会触发重新分析
                Log("（「" + info.RedirectedFrom + "」是公共位置，不能直接装在里面，已改为装进其中的「" + Setup.AppName + "」文件夹）");
            }

            var th = new Thread(delegate()
            {
                string error = null;
                try { Setup.Install(info, shortcuts, launch, Log); }
                catch (SetupError ex) { error = ex.Message; }
                catch (Exception ex) { error = "意外错误：" + ex.Message; }
                try { BeginInvoke((MethodInvoker)delegate { Finish(error, info); }); } catch { }
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);   // 快捷方式用 COM
            th.Start();
        }

        private void Log(string line)
        {
            lock (_runLog) _runLog.AppendLine(line);
            if (InvokeRequired) { try { BeginInvoke((MethodInvoker)delegate { AppendStatus(line); }); } catch { } }
            else AppendStatus(line);
        }

        private void AppendStatus(string line)
        {
            _status.AppendText(line + "\r\n");
        }

        private void Finish(string error, DirInfo info)
        {
            _busy = false;
            if (error == null)
            {
                Log("");
                switch (info.Mode)
                {
                    case SetupMode.Fresh:
                    case SetupMode.ReuseData: Log("部署完成！"); break;
                    case SetupMode.Upgrade: Log("升级完成！"); break;
                    case SetupMode.SameVersion: Log("重新安装完成！"); break;
                    default: Log("已换成 " + Setup.PayloadVersionText + "！"); break;
                }
                if (info.DataLines.Count > 0) Log("目录里原有的数据都没有动过。");
                Log("以后要升级：拿到新的安装包，双击运行，确认位置后点「开始升级」即可。");
                _done = true;
                ExitCode = 0;
                _btnGo.Text = "完成";
                _btnGo.Enabled = true;
                _btnGo.Focus();
                _btnClose.Enabled = true;
            }
            else
            {
                Log("");
                Log("[失败] " + error);
                ExitCode = 1;
                _dirBox.ReadOnly = false;
                _btnPick.Enabled = _btnClose.Enabled = true;
                _chkShortcut.Enabled = _chkLaunch.Enabled = true;
                _btnGo.Text = "重试";
                _btnGo.Enabled = true;
            }
            WriteRunLog();
            if (error == null ? _opt.Auto : CloseOnError) Close();
            else if (error != null) ComeForward();
        }

        /// <summary>从网页里启动的安装窗口可能在浏览器后面：出错时放到最前面来，不然没人看见。</summary>
        private void ComeForward()
        {
            try
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                TopMost = true; TopMost = false;
                Activate();
            }
            catch { }
        }

        private void WriteRunLog()
        {
            if (string.IsNullOrEmpty(_opt.LogPath)) return;
            try { lock (_runLog) File.AppendAllText(_opt.LogPath, _runLog.ToString(), new UTF8Encoding(false)); } catch { }
        }
    }
}
