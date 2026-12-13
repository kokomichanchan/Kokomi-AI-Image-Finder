using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === QCE 集成（2026-12）：只需提供 QCE 目录 ===
    // · 识别版本：Framework 版（napiLoader.bat + napiloader.dll，把 QCE 注入你平时用的 QQ）/ Shell 版（launcher*.bat，单独登录一个无界面 QQ）
    // · 开关与状态：通过「QQ 进程是否加载了 NapCat 模块」区分带 QCE 的 QQ 和普通 QQ；Framework 版启动前会先退出普通 QQ，避免同号两个电脑端互相挤下线
    // · 一键更新：调用 QCE 自己的接口，按群只导出「上次之后的新消息」到导出目录，完成后立即同步进来源档案
    internal static partial class Program
    {
        private sealed class QceInfo
        {
            public bool Exists;
            public string Dir = "";
            public string Edition = "unknown"; // framework / shell / unknown
            public string QceVersion = "", NapcatVersion = "", Launcher = "", QqPath = "";
            public readonly List<string> Accounts = new List<string>();
        }

        private sealed class QqProcState
        {
            public readonly List<int> Injected = new List<int>(); // 加载了 NapCat 的 QQ（= QCE 在运行）
            public readonly List<int> Plain = new List<int>();    // 普通 QQ
        }

        private sealed class QceJob
        {
            public bool Running, Cancel, StartedQce;
            public string Phase = "", Current = "", Message = "", CurrentTaskId = "";
            public int Total, Done, Failed, Messages;
            public long StartedAt, FinishedAt;
            public List<object> Results = new List<object>();
        }

        private const long MaxQceQrBytes = 2L * 1024 * 1024;
        private static readonly TimeSpan QceExternalQrFreshWindow = TimeSpan.FromMinutes(5);
        private static readonly DateTime QceUnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly object _qceJobLock = new object();
        private static readonly object _qceQrLock = new object();
        private static DateTime _qceStartedAtUtc = DateTime.MinValue;
        private static string _qceLaunchDir = "";
        private static Process _qceLauncherProc = null;
        private static QceJob _qceJob = new QceJob();
        private static readonly Dictionary<int, KeyValuePair<bool, DateTime>> _qqInjectCache = new Dictionary<int, KeyValuePair<bool, DateTime>>();
        private static readonly Regex QceReadmeVerRe = new Regex(@"QCE\s*版本\s*[:：]\s*v?([\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatReadmeVerRe = new Regex(@"NapCat\s*版本\s*[:：]\s*(v?[\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatAccountCfgRe = new Regex(@"^napcat_(\d{5,12})\.json$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static string QceStatePath { get { return Path.Combine(AppDir, "qce_export_state.json"); } }

        // ---------- 识别 ----------
        private static QceInfo DetectQce(string dir)
        {
            var info = new QceInfo();
            dir = (dir ?? "").Trim().TrimEnd('\\', '/');
            if (dir.Length == 0 || !Directory.Exists(dir)) return info;
            info.Exists = true; info.Dir = dir;
            Func<string, string> f = n => Path.Combine(dir, n);
            if (File.Exists(f("napiLoader.bat")) && (File.Exists(f("napiloader.dll")) || File.Exists(f("napimain.exe"))))
            { info.Edition = "framework"; info.Launcher = f("napiLoader.bat"); }
            else
            {
                foreach (string n in new[] { "launcher-user.bat", "launcher.bat", "napcat.bat", "NapCatWinBootMain.exe" })
                    if (File.Exists(f(n))) { info.Edition = "shell"; info.Launcher = f(n); break; }
            }
            try
            {
                string readme = File.Exists(f("README.txt")) ? File.ReadAllText(f("README.txt"), Encoding.UTF8) : (File.Exists(f("README.md")) ? File.ReadAllText(f("README.md"), Encoding.UTF8) : "");
                var m1 = QceReadmeVerRe.Match(readme); if (m1.Success) info.QceVersion = m1.Groups[1].Value;
                var m2 = NapcatReadmeVerRe.Match(readme); if (m2.Success) info.NapcatVersion = m2.Groups[1].Value;
                string pkg = Path.Combine(dir, "plugins", "napcat-plugin-qce", "package.json");
                if (info.QceVersion.Length == 0 && File.Exists(pkg))
                {
                    var p = NewJson().DeserializeObject(File.ReadAllText(pkg, Encoding.UTF8)) as IDictionary<string, object>;
                    info.QceVersion = JStr(p, "version");
                }
            }
            catch { }
            try
            {
                string cfg = f("config");
                if (Directory.Exists(cfg))
                {
                    foreach (var fi in new DirectoryInfo(cfg).GetFiles("napcat_*.json").OrderByDescending(x => x.LastWriteTimeUtc))
                    {
                        var m = NapcatAccountCfgRe.Match(fi.Name);
                        if (m.Success) info.Accounts.Add(m.Groups[1].Value);
                    }
                    string qqPathFile = Path.Combine(cfg, "qq_path.txt");
                    if (File.Exists(qqPathFile)) info.QqPath = (File.ReadAllText(qqPathFile, Encoding.Default) ?? "").Trim().Trim('"');
                }
            }
            catch { }
            return info;
        }

        /// <summary>没设置过 QCE 目录时自动推测：旧配置里的启动文件所在目录（及上一级）、正在运行的 QCE 相关进程所在目录。</summary>
        private static string GuessQceDir()
        {
            var cands = new List<string>();
            try
            {
                if (!string.IsNullOrEmpty(_config.qce_launcher_path))
                {
                    string d = Path.GetDirectoryName(_config.qce_launcher_path);
                    if (!string.IsNullOrEmpty(d)) { cands.Add(d); string up = Path.GetDirectoryName(d); if (!string.IsNullOrEmpty(up)) cands.Add(up); }
                }
            }
            catch { }
            foreach (var t in NativeMethods.GetProcessTable())
            {
                string n = t.Item3;
                if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                try { using (var p = Process.GetProcessById(t.Item1)) { string d = Path.GetDirectoryName(p.MainModule.FileName); cands.Add(d); cands.Add(Path.GetDirectoryName(d)); } } catch { }
            }
            foreach (string d in cands) if (!string.IsNullOrEmpty(d) && DetectQce(d).Edition != "unknown") return d;
            return "";
        }

        // ---------- QQ 进程：带 QCE 的 / 普通的 ----------
        private static QqProcState ScanQqProcesses()
        {
            var st = new QqProcState();
            var table = NativeMethods.GetProcessTable();
            var exeOf = new Dictionary<int, string>();
            var parentOf = new Dictionary<int, int>();
            foreach (var t in table) { exeOf[t.Item1] = t.Item3; parentOf[t.Item1] = t.Item2; }
            Func<int, bool> isQq = pid => { string e; return exeOf.TryGetValue(pid, out e) && e.Equals("QQ.exe", StringComparison.OrdinalIgnoreCase); };
            var roots = new List<int>();
            foreach (var t in table) if (isQq(t.Item1) && !isQq(t.Item2)) roots.Add(t.Item1);

            // 辅助信号：qce-server.exe、以及占用 QCE 端口（40653/40654）的进程，其祖先 QQ 一定是带 QCE 的
            var injectedBySignal = new HashSet<int>();
            var signalPids = new List<int>();
            foreach (var t in table) if (t.Item3.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase)) signalPids.Add(t.Item1);
            try { signalPids.AddRange(NativeMethods.GetTcpOwnerPids(QcePort)); signalPids.AddRange(NativeMethods.GetTcpOwnerPids(QcePort + 1)); } catch { }
            foreach (int sp in signalPids)
            {
                int cur = sp, guard = 0;
                while (exeOf.ContainsKey(cur) && guard++ < 16) { if (roots.Contains(cur)) { injectedBySignal.Add(cur); break; } int pp; if (!parentOf.TryGetValue(cur, out pp) || pp == cur) break; cur = pp; }
            }

            lock (_qqInjectCache)
            {
                foreach (int dead in _qqInjectCache.Keys.Where(k => !exeOf.ContainsKey(k)).ToList()) _qqInjectCache.Remove(dead);
                foreach (int pid in roots)
                {
                    bool inj = injectedBySignal.Contains(pid);
                    if (!inj)
                    {
                        KeyValuePair<bool, DateTime> c;
                        // 已确认注入的结果长期缓存；未注入的结果 15 秒后复查（刚启动时注入可能稍晚完成）
                        if (_qqInjectCache.TryGetValue(pid, out c) && (c.Key || (DateTime.UtcNow - c.Value).TotalSeconds < 15)) inj = c.Key;
                        else { inj = QqProcessHasNapcat(pid); _qqInjectCache[pid] = new KeyValuePair<bool, DateTime>(inj, DateTime.UtcNow); }
                    }
                    (inj ? st.Injected : st.Plain).Add(pid);
                }
            }
            return st;
        }

        private static bool QqProcessHasNapcat(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    foreach (ProcessModule m in p.Modules)
                    {
                        string n = m.ModuleName ?? "";
                        if (n.Equals("napiloader.dll", StringComparison.OrdinalIgnoreCase) || n.IndexOf("napcat", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
            }
            catch { }
            return false;
        }

        /// <summary>结束若干进程及其全部子进程（子进程先结束）。只沿「子进程启动时间晚于父进程」的关系向下找，避免 PID 复用误伤。</summary>
        private static void KillProcessTrees(IEnumerable<int> roots)
        {
            var table = NativeMethods.GetProcessTable();
            var children = new Dictionary<int, List<int>>();
            foreach (var t in table) { List<int> l; if (!children.TryGetValue(t.Item2, out l)) children[t.Item2] = l = new List<int>(); l.Add(t.Item1); }
            Func<int, DateTime> started = pid => { try { using (var p = Process.GetProcessById(pid)) return p.StartTime; } catch { return DateTime.MaxValue; } };
            var order = new List<int>();
            var seen = new HashSet<int> { Process.GetCurrentProcess().Id };
            var stack = new Stack<int>(roots);
            while (stack.Count > 0)
            {
                int pid = stack.Pop();
                if (!seen.Add(pid)) continue;
                order.Add(pid);
                List<int> l; DateTime ps = started(pid);
                if (children.TryGetValue(pid, out l)) foreach (int c in l) if (started(c) >= ps) stack.Push(c);
            }
            order.Reverse();
            foreach (int pid in order) { try { using (var p = Process.GetProcessById(pid)) { p.Kill(); p.WaitForExit(3000); } } catch { } }
        }

        // ---------- QCE 接口 ----------
        private static Dictionary<string, object> QceApiCall(string method, string path, object body, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + QcePort + path);
            req.Method = method; req.Proxy = null; req.KeepAlive = false;
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs; req.Accept = "application/json";
            string token = TryReadQceToken();
            if (token.Length > 0) { req.Headers["Authorization"] = "Bearer " + token; req.Headers["X-Access-Token"] = token; }
            if (body != null)
            {
                byte[] b = Encoding.UTF8.GetBytes(NewJson().Serialize(body));
                req.ContentType = "application/json"; req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            HttpWebResponse resp = null;
            try { resp = (HttpWebResponse)req.GetResponse(); }
            catch (WebException wex) { resp = wex.Response as HttpWebResponse; if (resp == null) throw; }
            using (resp)
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string txt = sr.ReadToEnd();
                Dictionary<string, object> d = null;
                try { d = NewJson().DeserializeObject(txt) as Dictionary<string, object>; } catch { }
                if (d == null) d = new Dictionary<string, object> { { "success", false }, { "raw", txt.Length > 300 ? txt.Substring(0, 300) : txt } };
                d["__http"] = (int)resp.StatusCode;
                return d;
            }
        }

        private static bool QceOk(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("success", out v) && v is bool && (bool)v; }
        private static string QceErr(Dictionary<string, object> r)
        {
            if (r == null) return "无响应";
            string msg = JStr(JGet(r, "error") as IDictionary<string, object>, "message");
            if (msg.Length == 0) msg = JStr(r, "message");
            object http; if (msg.Length == 0 && r.TryGetValue("__http", out http)) msg = "HTTP " + http;
            if (ToInvariantString(JGet(r, "__http")) == "401" || ToInvariantString(JGet(r, "__http")) == "403") msg += "（QCE 密钥不对或已失效：请在 QCE 网页重新登录一次）";
            return msg;
        }

        private static void FindQceAccount(object node, int depth, ref string uin, ref string nick)
        {
            var d = node as IDictionary<string, object>;
            if (d == null || depth > 3) return;
            foreach (var kv in d)
            {
                string k = kv.Key.ToLowerInvariant();
                if (uin.Length == 0 && (k == "uin" || k == "selfuin" || k == "account") && PureQqRe.IsMatch(ToInvariantString(kv.Value))) uin = ToInvariantString(kv.Value);
                else if (nick.Length == 0 && (k == "nick" || k == "nickname")) nick = ToInvariantString(kv.Value);
                else if (kv.Value is IDictionary<string, object>) FindQceAccount(kv.Value, depth + 1, ref uin, ref nick);
            }
        }

        // === 网页里显示 QCE 的登录二维码（v1.48，代码来自 GitHub 用户 khkjdfkjhdsfakhds 的合并请求 #4，有调整） ===
        // Shell 版启动后把登录二维码写在 QCE 目录的 cache\qrcode.png；这里只认「QCE 正在运行、QQ 还没登录、二维码是这次启动以后写的」那一张，
        // 网页轮询 /api/qce/status 的 need_qr / qr_mtime，再从 /api/qce/qr 取图。只读 QCE 目录里这几个固定位置的 PNG，不跟随符号链接。
        /// <summary>接口里已经有登录的 QQ 号。</summary>
        private static bool QceHasAccount(Dictionary<string, object> r)
        {
            string uin = "", nick = "";
            FindQceAccount(JGet(r, "data"), 0, ref uin, ref nick);
            return uin.Length >= 5;
        }

        private static bool IsQceOnline(Dictionary<string, object> r)
        {
            if (!QceOk(r)) return false;
            var data = JGet(r, "data") as IDictionary<string, object>;
            var napcat = JGet(data, "napcat") as IDictionary<string, object>;
            if (napcat != null)
            {
                object onVal = JGet(napcat, "online");
                if (onVal is bool) return (bool)onVal;
                string uin = "", nick = "";
                FindQceAccount(data, 0, ref uin, ref nick);
                return uin.Length > 0;
            }
            object rootOn = JGet(data, "online");
            if (rootOn is bool) return (bool)rootOn;
            return true;
        }

        private static bool QceApiReady(int timeoutMs)
        {
            if (!IsTcpPortOpen(QcePort, 200)) return false;
            // 有的版本登录以后 online 仍可能是 false：能看到登录的 QQ 号就算可以用，免得「一键更新」一直等不到
            try { var r = QceApiCall("GET", "/api/system/info", null, timeoutMs); return QceOk(r) && (IsQceOnline(r) || QceHasAccount(r)); } catch { return false; }
        }

        private static void ClearQceLauncherProcLocked()
        {
            if (_qceLauncherProc != null)
            {
                try { _qceLauncherProc.Dispose(); } catch { }
                _qceLauncherProc = null;
            }
        }

        private static bool IsSameQceDir(string a, string b)
        {
            string na = NormalizeDirPrefix(a), nb = NormalizeDirPrefix(b);
            if (na.Length == 0 || nb.Length == 0) return false;
            StringComparison cmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(na, nb, cmp);
        }

        private static bool IsQceLauncherAlive(string qceDir)
        {
            lock (_qceQrLock)
            {
                if (_qceLauncherProc == null) return false;
                try
                {
                    if (!_qceLauncherProc.HasExited)
                        return string.IsNullOrEmpty(qceDir) || IsSameQceDir(_qceLaunchDir, qceDir);
                }
                catch { }
                ClearQceLauncherProcLocked();
                return false;
            }
        }

        private static string NormalizeDirPrefix(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return "";
            string trimmed = dirPath.Trim();
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return "";
            if (!Path.IsPathRooted(trimmed)) return "";
            try
            {
                string full = Path.GetFullPath(trimmed);
                if (!Directory.Exists(full)) return "";
                string sep = Path.DirectorySeparatorChar.ToString();
                string alt = Path.AltDirectorySeparatorChar.ToString();
                if (!full.EndsWith(sep, StringComparison.Ordinal) && !full.EndsWith(alt, StringComparison.Ordinal))
                    full += sep;
                return full;
            }
            catch { return ""; }
        }

        private static bool IsPathInsideDir(string filePath, string dirPath)
        {
            string prefix = NormalizeDirPrefix(dirPath);
            if (prefix.Length == 0 || string.IsNullOrWhiteSpace(filePath)) return false;
            try
            {
                string full = Path.GetFullPath(filePath.Trim());
                StringComparison cmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return full.Length > prefix.Length && full.StartsWith(prefix, cmp);
            }
            catch { return false; }
        }

        private static bool HasQceRuntimeProcess(QceInfo info, out DateTime earliestStartUtc)
        {
            earliestStartUtc = DateTime.MinValue;
            bool found = false;
            string qceDir = info != null ? info.Dir : "";
            if (IsQceLauncherAlive(qceDir))
            {
                found = true;
                lock (_qceQrLock)
                {
                    if (_qceLauncherProc != null)
                    {
                        try
                        {
                            DateTime st = _qceLauncherProc.StartTime.ToUniversalTime();
                            if (earliestStartUtc == DateTime.MinValue || st < earliestStartUtc) earliestStartUtc = st;
                        }
                        catch { }
                    }
                }
            }
            try
            {
                foreach (var t in NativeMethods.GetProcessTable())
                {
                    string n = t.Item3 ?? "";
                    if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                    try
                    {
                        using (var p = Process.GetProcessById(t.Item1))
                        {
                            if (info.Exists && IsPathInsideDir(p.MainModule.FileName, info.Dir))
                            {
                                found = true;
                                try
                                {
                                    DateTime st = p.StartTime.ToUniversalTime();
                                    if (earliestStartUtc == DateTime.MinValue || st < earliestStartUtc) earliestStartUtc = st;
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return found;
        }

        private static DateTime GetEarliestProcessStartUtc(IEnumerable<int> pids)
        {
            DateTime earliest = DateTime.MinValue;
            if (pids == null) return earliest;
            foreach (int pid in pids)
            {
                try
                {
                    using (var p = Process.GetProcessById(pid))
                    {
                        DateTime st = p.StartTime.ToUniversalTime();
                        if (earliest == DateTime.MinValue || st < earliest) earliest = st;
                    }
                }
                catch { }
            }
            return earliest;
        }

        private static bool HasPngMagic(byte[] data, int len)
        {
            return data != null && len >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
        }

        private static long ToUnixMilliseconds(DateTime utc)
        {
            return (long)(utc.ToUniversalTime() - QceUnixEpochUtc).TotalMilliseconds;
        }

        private static string ResolveSafeQceQrCandidate(string dirPrefix, string candidatePath)
        {
            if (dirPrefix.Length == 0 || string.IsNullOrWhiteSpace(candidatePath)) return "";
            try
            {
                string full = Path.GetFullPath(candidatePath);
                if (!full.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return "";
                StringComparison cmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (full.Length <= dirPrefix.Length || !full.StartsWith(dirPrefix, cmp)) return "";
                string cur = Path.GetDirectoryName(full);
                while (!string.IsNullOrEmpty(cur) && cur.Length > dirPrefix.Length)
                {
                    var di = new DirectoryInfo(cur);
                    if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) != 0) return "";
                    cur = Path.GetDirectoryName(cur);
                }
                var fi = new FileInfo(full);
                if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0) return "";
                if (fi.Length < 8 || fi.Length > MaxQceQrBytes) return "";
                return full;
            }
            catch { return ""; }
        }

        private static string FindFreshQceQrPath(QceInfo info, bool qceRunning, bool online, DateTime earliestRuntimeStartUtc, out long qrMtimeMs)
        {
            qrMtimeMs = 0L;
            if (!qceRunning || online || info == null || !info.Exists || info.Edition == "unknown") return "";
            string dirPrefix = NormalizeDirPrefix(info.Dir);
            if (dirPrefix.Length == 0) return "";

            DateTime startedUtc = DateTime.MinValue;
            DateTime nowUtc = DateTime.UtcNow;
            lock (_qceQrLock)
            {
                if (_qceStartedAtUtc != DateTime.MinValue && (string.IsNullOrEmpty(_qceLaunchDir) || IsSameQceDir(_qceLaunchDir, info.Dir)))
                    startedUtc = _qceStartedAtUtc;
            }

            DateTime freshCutoffUtc;
            if (startedUtc != DateTime.MinValue)
            {
                freshCutoffUtc = startedUtc.AddSeconds(-1);
            }
            else
            {
                freshCutoffUtc = nowUtc - QceExternalQrFreshWindow;
                if (earliestRuntimeStartUtc != DateTime.MinValue)
                {
                    DateTime procCutoff = earliestRuntimeStartUtc.AddSeconds(-5);
                    if (procCutoff > freshCutoffUtc) freshCutoffUtc = procCutoff;
                }
            }

            string[] relCandidates = new string[]
            {
                Path.Combine("cache", "qrcode.png"),
                "qrcode.png",
                Path.Combine("napcat", "cache", "qrcode.png")
            };

            string bestPath = "";
            DateTime bestWriteUtc = DateTime.MinValue;
            foreach (string rel in relCandidates)
            {
                string safePath = ResolveSafeQceQrCandidate(dirPrefix, Path.Combine(dirPrefix, rel));
                if (safePath.Length == 0) continue;
                try
                {
                    var fi = new FileInfo(safePath);
                    if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (fi.Length < 8 || fi.Length > MaxQceQrBytes) continue;
                    DateTime writeUtc = fi.LastWriteTimeUtc;
                    if (writeUtc < freshCutoffUtc) continue;

                    byte[] magic = new byte[4];
                    using (var fs = new FileStream(safePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        int got = 0;
                        while (got < 4)
                        {
                            int r = fs.Read(magic, got, 4 - got);
                            if (r <= 0) break;
                            got += r;
                        }
                        if (got < 4 || !HasPngMagic(magic, got)) continue;
                    }

                    if (bestPath.Length == 0 || writeUtc > bestWriteUtc)
                    {
                        bestPath = safePath;
                        bestWriteUtc = writeUtc;
                    }
                }
                catch { }
            }

            if (bestPath.Length == 0) return "";
            long mtime = ToUnixMilliseconds(bestWriteUtc);
            if (mtime <= 0L) return "";
            qrMtimeMs = mtime;
            return bestPath;
        }

        private static string ResolveActiveQceQrPath(QceInfo info, bool portUp, bool apiOk, bool online, QqProcState procs, out bool qceRunning, out long qrMtime)
        {
            qceRunning = apiOk || portUp || (procs != null && procs.Injected.Count > 0);
            qrMtime = 0L;
            if (info == null || !info.Exists || info.Edition == "unknown") return "";

            if (online)
            {
                lock (_qceQrLock)
                {
                    _qceStartedAtUtc = DateTime.UtcNow;
                    _qceLaunchDir = info.Dir;
                }
                return "";
            }

            DateTime runtimeStartUtc;
            bool runtimeRunning = HasQceRuntimeProcess(info, out runtimeStartUtc);
            qceRunning = qceRunning || runtimeRunning;
            if (runtimeStartUtc == DateTime.MinValue && procs != null && procs.Injected.Count > 0)
                runtimeStartUtc = GetEarliestProcessStartUtc(procs.Injected);

            lock (_qceQrLock)
            {
                if (!qceRunning && _qceStartedAtUtc != DateTime.MinValue && (DateTime.UtcNow - _qceStartedAtUtc).TotalSeconds > 15)
                {
                    _qceStartedAtUtc = DateTime.MinValue;
                    _qceLaunchDir = "";
                }
            }
            return FindFreshQceQrPath(info, qceRunning, online, runtimeStartUtc, out qrMtime);
        }

        private static byte[] TryReadQceQrPng()
        {
            var info = DetectQce(_config.qce_dir);
            if (!info.Exists || info.Edition == "unknown") return null;

            bool portUp = IsTcpPortOpen(QcePort, 150), apiOk = false, online = false;
            if (portUp)
            {
                try
                {
                    var r = QceApiCall("GET", "/api/system/info", null, 1500);
                    apiOk = QceOk(r);
                    online = apiOk && IsQceOnline(r);
                }
                catch { }
            }
            bool qceRunning; long dummyMtime;
            string qrPath = ResolveActiveQceQrPath(info, portUp, apiOk, online, ScanQqProcesses(), out qceRunning, out dummyMtime);
            if (qrPath.Length == 0) return null;

            try
            {
                var fi = new FileInfo(qrPath);
                if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                if (fi.Length < 8 || fi.Length > MaxQceQrBytes) return null;
                using (var fs = new FileStream(qrPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[16384];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (ms.Length + n > MaxQceQrBytes) return null;
                        ms.Write(buf, 0, n);
                    }
                    byte[] data = ms.ToArray();
                    if (data.Length < 8 || !HasPngMagic(data, data.Length)) return null;
                    return data;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // ---------- 状态 ----------
        private static Dictionary<string, object> GetQceStatus()
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            bool portUp = IsTcpPortOpen(QcePort, 150), apiOk = false, online = false;
            string uin = "", nick = "", apiError = "";
            if (portUp)
            {
                try
                {
                    var r = QceApiCall("GET", "/api/system/info", null, 1500);
                    apiOk = QceOk(r);
                    if (apiOk)
                    {
                        online = IsQceOnline(r);
                        FindQceAccount(JGet(r, "data"), 0, ref uin, ref nick);
                    }
                    else apiError = QceErr(r);
                }
                catch (Exception ex) { apiError = ex.Message; }
            }
            bool qceRunning; long qrMtime;
            ResolveActiveQceQrPath(info, portUp, apiOk, online, procs, out qceRunning, out qrMtime);
            bool needQr = !online && qceRunning && qrMtime > 0L;
            Dictionary<string, object> job;
            lock (_qceJobLock)
            {
                var j = _qceJob;
                job = new Dictionary<string, object>
                {
                    { "running", j.Running }, { "phase", j.Phase }, { "current", j.Current }, { "message", j.Message },
                    { "total", j.Total }, { "done", j.Done }, { "failed", j.Failed }, { "messages", j.Messages },
                    { "started_at", j.StartedAt }, { "finished_at", j.FinishedAt }, { "results", new List<object>(j.Results) }
                };
            }
            return new Dictionary<string, object>
            {
                { "configured", info.Exists && info.Edition != "unknown" }, { "dir", info.Dir }, { "edition", info.Edition },
                { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts },
                { "qq_path_known", info.QqPath.Length > 0 && File.Exists(info.QqPath) }, { "token_found", TryReadQceToken().Length > 0 },
                { "port_up", portUp }, { "api_ok", apiOk }, { "online", online }, { "api_error", apiError }, { "uin", uin }, { "nick", nick },
                { "need_qr", needQr }, { "qr_mtime", qrMtime },
                { "injected_qq", procs.Injected.Count }, { "plain_qq", procs.Plain.Count },
                { "running", qceRunning }, { "export_dir", _config.qce_export_dir ?? "" },
                { "auto_close", _config.qce_auto_close }, { "new_group_days", _config.qce_new_group_days }, { "job", job }, { "auto_control", QceAutoControlOn }
            };
        }

        // ---------- 开关 ----------
        /// <summary>closeQq：已确认先退出普通 QQ；keepQq：已确认不退出普通 QQ（Shell 版用小号时）。</summary>
        private static Dictionary<string, object> StartQce(bool closeQq, bool keepQq)
        {
            var info = DetectQce(_config.qce_dir);
            if (!info.Exists) return new Dictionary<string, object> { { "error", "请先在「QCE 设置」里选择 QCE 所在目录" } };
            if (info.Edition == "unknown") return new Dictionary<string, object> { { "error", "这个目录里没有找到 QCE 的启动程序（napiLoader.bat 或 launcher.bat），请确认选的是 QCE 解压后的文件夹" } };
            var procs = ScanQqProcesses();
            if (procs.Injected.Count > 0 || QceApiReady(1500)) return new Dictionary<string, object> { { "ok", true }, { "msg", "QCE 已经在运行" } };
            // 刚启动、还在等登录：不要再开第二个。启动很久了却既没接口也没 QQ 的，是上次没关干净的残留，照常重新启动
            DateTime runSince;
            if (HasQceRuntimeProcess(info, out runSince) && runSince != DateTime.MinValue && (DateTime.UtcNow - runSince).TotalMinutes < 5)
                return new Dictionary<string, object> { { "ok", true }, { "msg", "QCE 正在启动，等 QQ 登录后就能用（Shell 版需要扫码）" } };
            if (procs.Plain.Count > 0 && !keepQq)
            {
                if (!closeQq) return new Dictionary<string, object> { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", procs.Plain.Count } };
                LogInfo("启动 QCE 前退出普通 QQ（" + procs.Plain.Count + " 个进程树）");
                KillProcessTrees(procs.Plain);
                for (int i = 0; i < 20 && ScanQqProcesses().Plain.Count > 0; i++) Thread.Sleep(300);
            }
            var psi = new ProcessStartInfo(info.Launcher) { WorkingDirectory = info.Dir, UseShellExecute = true };
            // Framework 版且已保存 QQ 路径时，批处理不会再提问，隐藏黑框窗口；否则保持可见以便首次选择 QQ 路径 / Shell 版扫码登录
            if (info.Edition == "framework" && info.QqPath.Length > 0 && File.Exists(info.QqPath)) psi.WindowStyle = ProcessWindowStyle.Hidden;
            lock (_qceQrLock)
            {
                _qceStartedAtUtc = DateTime.UtcNow;
                _qceLaunchDir = info.Dir;
                ClearQceLauncherProcLocked();
            }
            try
            {
                Process launched = Process.Start(psi);
                lock (_qceQrLock) { _qceLauncherProc = launched; }
            }
            catch (Exception ex)
            {
                lock (_qceQrLock)
                {
                    _qceStartedAtUtc = DateTime.MinValue;
                    _qceLaunchDir = "";
                    ClearQceLauncherProcLocked();
                }
                LogError("启动 QCE 失败", ex);
                return new Dictionary<string, object> { { "error", "启动 QCE 失败：" + ex.Message } };
            }
            LogInfo("已启动 QCE（" + info.Edition + "）：" + info.Launcher);
            return new Dictionary<string, object> { { "ok", true }, { "started", true }, { "msg", info.Edition == "framework" ? "正在启动带 QCE 的 QQ，如出现登录界面请正常登录" : "已启动 QCE（Shell 版），正在等待扫码登录" } };
        }

        private static Dictionary<string, object> StopQce(bool reopenQq)
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            var targets = new List<int>(procs.Injected);
            lock (_qceQrLock)
            {
                _qceStartedAtUtc = DateTime.MinValue;
                _qceLaunchDir = "";
                if (_qceLauncherProc != null)
                {
                    try { if (!_qceLauncherProc.HasExited && !targets.Contains(_qceLauncherProc.Id)) targets.Add(_qceLauncherProc.Id); } catch { }
                }
                ClearQceLauncherProcLocked();
            }
            foreach (var t in NativeMethods.GetProcessTable())
            {
                string n = t.Item3;
                if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                try { using (var p = Process.GetProcessById(t.Item1)) if (info.Exists && IsPathInsideDir(p.MainModule.FileName, info.Dir) && !targets.Contains(t.Item1)) targets.Add(t.Item1); } catch { }
            }
            if (targets.Count == 0 && !QceApiReady(800)) return new Dictionary<string, object> { { "ok", true }, { "msg", "QCE 没有在运行" } };
            LogInfo("关闭 QCE：结束 " + targets.Count + " 个进程树");
            KillProcessTrees(targets);
            for (int i = 0; i < 20 && IsTcpPortOpen(QcePort, 100); i++) Thread.Sleep(300);
            bool reopened = false;
            if (reopenQq && info.Edition == "framework" && info.QqPath.Length > 0 && File.Exists(info.QqPath))
            {
                try { Process.Start(new ProcessStartInfo(info.QqPath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(info.QqPath) }); reopened = true; }
                catch (Exception ex) { LogError("重新打开普通 QQ 失败", ex); }
            }
            return new Dictionary<string, object> { { "ok", true }, { "reopened", reopened }, { "msg", reopened ? "已关闭 QCE，并用普通方式重新打开了 QQ" : "已关闭 QCE" } };
        }

        // ---------- 群列表 / 设置 ----------
        private static List<KeyValuePair<string, Dictionary<string, object>>> FetchQceGroups()
        {
            var res = new List<KeyValuePair<string, Dictionary<string, object>>>();
            for (int page = 1; page <= 60; page++)
            {
                var r = QceApiCall("GET", "/api/groups?page=" + page + "&limit=100", null, 15000);
                if (!QceOk(r)) throw new Exception("获取群列表失败：" + QceErr(r));
                var data = JGet(r, "data") as IDictionary<string, object>;
                var groups = JGet(data, "groups") as IList;
                if (groups != null)
                    foreach (object g in groups)
                    {
                        var gd = g as Dictionary<string, object>;
                        string code = FirstNonEmpty(JStr(gd, "groupCode"), JStr(gd, "groupId"), JStr(gd, "peerUid"));
                        if (code.Length > 0) res.Add(new KeyValuePair<string, Dictionary<string, object>>(code, gd));
                    }
                if (!(JGet(data, "hasNext") is bool) || !(bool)JGet(data, "hasNext")) break;
            }
            return res;
        }

        private static Dictionary<string, Dictionary<string, object>> LoadQceExportState()
        {
            var res = new Dictionary<string, Dictionary<string, object>>();
            try
            {
                if (!File.Exists(QceStatePath)) return res;
                var root = NewJson().DeserializeObject(File.ReadAllText(QceStatePath, Encoding.UTF8)) as IDictionary<string, object>;
                var groups = JGet(root, "groups") as IDictionary<string, object>;
                if (groups != null) foreach (var kv in groups) { var d = kv.Value as Dictionary<string, object>; if (d != null) res[kv.Key] = d; }
            }
            catch (Exception ex) { LogError("读取 QCE 导出进度失败", ex); }
            return res;
        }

        private static void SaveQceExportState(Dictionary<string, Dictionary<string, object>> state)
        {
            try { WriteFileAtomic(QceStatePath, NewJson().Serialize(new Dictionary<string, object> { { "version", 1 }, { "groups", state } })); }
            catch (Exception ex) { LogError("保存 QCE 导出进度失败", ex); }
        }

        private static List<string> DefaultQceExportGroups()
        {
            if (_config.qce_groups_set) return new List<string>(_config.qce_export_groups ?? new List<string>());
            lock (_srcLock) { EnsureSourcesLoadedLocked(); return _groups.Keys.Where(k => k > 0).Select(k => k.ToString(CultureInfo.InvariantCulture)).ToList(); }
        }

        private static Dictionary<string, object> GetQceGroupsForUi()
        {
            var selected = new HashSet<string>(DefaultQceExportGroups());
            var state = LoadQceExportState();
            var byCode = new Dictionary<string, Dictionary<string, object>>();
            string apiError = "";
            bool apiUp = QceApiReady(1500);
            if (apiUp)
            {
                try
                {
                    foreach (var kv in FetchQceGroups())
                        byCode[kv.Key] = new Dictionary<string, object> { { "code", kv.Key }, { "name", FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key) }, { "members", ToInvariantString(JGet(kv.Value, "memberCount")) }, { "in_qce", true } };
                }
                catch (Exception ex) { apiError = ex.Message; }
            }
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                foreach (var g in _groups)
                {
                    if (g.Key <= 0) continue;
                    string code = g.Key.ToString(CultureInfo.InvariantCulture);
                    Dictionary<string, object> d;
                    if (!byCode.TryGetValue(code, out d)) byCode[code] = d = new Dictionary<string, object> { { "code", code }, { "name", g.Value.Name }, { "members", "" }, { "in_qce", false } };
                    d["known"] = true;
                }
            }
            foreach (var d in byCode.Values)
            {
                string code = (string)d["code"];
                d["checked"] = selected.Contains(code);
                if (!d.ContainsKey("known")) d["known"] = false;
                Dictionary<string, object> s;
                long lastEnd = 0;
                if (state.TryGetValue(code, out s)) long.TryParse(ToInvariantString(JGet(s, "last_end")), out lastEnd);
                d["last_export"] = lastEnd > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(lastEnd).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
            }
            var list = byCode.Values.OrderByDescending(d => (bool)d["checked"]).ThenByDescending(d => (bool)d["known"]).ThenBy(d => (string)d["name"], StringComparer.CurrentCulture).Cast<object>().ToList();
            return new Dictionary<string, object> { { "api_up", apiUp }, { "api_error", apiError }, { "groups", list } };
        }

        private static Dictionary<string, object> SaveQceSettings(Dictionary<string, object> body)
        {
            if (body.ContainsKey("qce_dir"))
            {
                string dir = GetBodyStr(body, "qce_dir", "").Trim();
                if (dir.Length > 0 && !Directory.Exists(dir)) return new Dictionary<string, object> { { "error", "QCE 目录不存在：" + dir } };
                _config.qce_dir = dir;
            }
            if (body.ContainsKey("export_dir")) { string ed = GetBodyStr(body, "export_dir", "").Trim(); if (ed.Length > 0) _config.qce_export_dir = ed; }
            if (body.ContainsKey("groups"))
            {
                var groups = new List<string>();
                var arr = JGet(body, "groups") as IList;
                if (arr != null) foreach (object o in arr) { string s = ToInvariantString(o); if (PureQqRe.IsMatch(s) && !groups.Contains(s)) groups.Add(s); }
                _config.qce_export_groups = groups;
                _config.qce_groups_set = true;
            }
            if (body.ContainsKey("new_group_days")) _config.qce_new_group_days = Math.Max(0, GetBodyInt(body, "new_group_days", 30));
            if (body.ContainsKey("auto_close")) _config.qce_auto_close = GetBodyBool(body, "auto_close", false);
            if (body.ContainsKey("auto_control")) _config.qce_auto_control = GetBodyBool(body, "auto_control", false);
            SaveConfig();
            var info = DetectQce(_config.qce_dir);
            return new Dictionary<string, object> { { "ok", true }, { "edition", info.Edition }, { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts } };
        }

        // ---------- 一键更新：（必要时启动 QCE）→ 按群导出新消息 → 同步 →（可选）关闭 ----------
        private static Dictionary<string, object> StartQceUpdate(bool closeQq, bool keepQq, List<string> groups)
        {
            lock (_qceJobLock) { if (_qceJob.Running) return new Dictionary<string, object> { { "error", "已有一个更新任务在进行中" } }; }
            var info = DetectQce(_config.qce_dir);
            if (!info.Exists || info.Edition == "unknown") return new Dictionary<string, object> { { "error", "请先在「QCE 设置」里选择有效的 QCE 目录" } };
            var targets = (groups != null && groups.Count > 0) ? groups : DefaultQceExportGroups();
            if (targets.Count == 0) return new Dictionary<string, object> { { "error", "还没有要导出的群：请在「QCE 设置」里勾选" } };
            bool apiUp = QceApiReady(1500);
            if (!apiUp)
            {
                var procs = ScanQqProcesses();
                if (procs.Injected.Count == 0 && procs.Plain.Count > 0 && !closeQq && !keepQq)
                    return new Dictionary<string, object> { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", procs.Plain.Count } };
            }
            var job = new QceJob { Running = true, Phase = apiUp ? "exporting" : "starting", StartedAt = UnixNow(), Total = targets.Count, Message = apiUp ? "准备导出…" : "正在启动 QCE…" };
            lock (_qceJobLock) { _qceJob = job; }
            var th = new Thread(() => RunQceUpdate(job, info, !apiUp, closeQq, keepQq, targets)) { IsBackground = true, Name = "QceUpdate" };
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "groups", targets.Count }, { "starting", !apiUp } };
        }

        private static long UnixNow() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        private static void SetJob(QceJob job, string phase, string message)
        {
            lock (_qceJobLock) { if (phase != null) job.Phase = phase; if (message != null) job.Message = message; }
        }

        private static void RunQceUpdate(QceJob job, QceInfo info, bool needStart, bool closeQq, bool keepQq, List<string> targets)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (needStart)
                {
                    var r = StartQce(closeQq, keepQq);
                    if (r.ContainsKey("error")) throw new Exception((string)r["error"]);
                    job.StartedQce = r.ContainsKey("started");
                    SetJob(job, "starting", "等待 QCE 就绪（如弹出 QQ 登录界面请正常登录）…");
                    bool ready = false;
                    for (int i = 0; i < 90 && !job.Cancel; i++) { if (QceApiReady(1500)) { ready = true; break; } Thread.Sleep(2000); }
                    if (!ready) throw new Exception(job.Cancel ? "已取消" : "等待 3 分钟 QCE 仍未就绪：请确认 QQ 已登录，或在 QCE 网页检查状态");
                }

                SetJob(job, "exporting", "正在读取群列表…");
                var qceGroups = new Dictionary<string, string>();
                try { foreach (var kv in FetchQceGroups()) qceGroups[kv.Key] = FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key); }
                catch (Exception ex) { LogWarn("获取 QCE 群列表失败，按已知群名导出：" + ex.Message); }

                var state = LoadQceExportState();
                var latest = new Dictionary<long, long>();
                lock (_srcLock)
                {
                    EnsureSourcesLoadedLocked();
                    foreach (var list in _srcByMd5.Values) foreach (var s in list) { long cur; if (!latest.TryGetValue(s.Group, out cur) || s.Time > cur) latest[s.Group] = s.Time; }
                }
                string outDir = (_config.qce_export_dir ?? "").Trim();

                foreach (string code in targets)
                {
                    if (job.Cancel) break;
                    string name = code;
                    if (qceGroups.ContainsKey(code)) name = qceGroups[code];
                    else lock (_srcLock) { long g; GroupInfo gi; if (long.TryParse(code, out g) && _groups.TryGetValue(g, out gi) && gi.Name.Length > 0) name = gi.Name; }
                    lock (_qceJobLock) { job.Current = name; job.Message = "正在导出「" + name + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）"; }
                    var result = new Dictionary<string, object> { { "code", code }, { "name", name } };
                    if (qceGroups.Count > 0 && !qceGroups.ContainsKey(code))
                    {
                        result["status"] = "skipped"; result["error"] = "QQ 群列表里没有这个群（可能已退群）";
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        continue;
                    }

                    // 导出范围：上次导出结束时间（无则用来源档案里该群最新一条图片的时间）往前留 10 分钟重叠；新群按设置的天数
                    long now = UnixNow(), lastEnd = 0, start = 0;
                    Dictionary<string, object> st;
                    if (state.TryGetValue(code, out st)) long.TryParse(ToInvariantString(JGet(st, "last_end")), out lastEnd);
                    long gcode; long arch = 0;
                    if (long.TryParse(code, out gcode)) latest.TryGetValue(gcode, out arch);
                    if (lastEnd > 0) start = lastEnd - 600;
                    else if (arch > 0) start = arch - 600;
                    else if (_config.qce_new_group_days > 0) start = now - _config.qce_new_group_days * 86400L;
                    result["range_from"] = start > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(start).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "全部历史";

                    try
                    {
                        // 出错自动重试（v1.48）：最多再试 2 次，导出范围不变——缩短范围虽然容易成功，但中间那段消息以后就再也补不上了
                        string status = "", fileName = "", taskErr = ""; int msgCount = 0;
                        for (int attempt = 0; ; attempt++)
                        {
                            status = RunOneQceExport(job, code, name, outDir, start, now, out msgCount, out fileName, out taskErr);
                            if ((status != "failed" && status != "error") || job.Cancel || attempt >= 2 || IsQceNoMoreMsg(taskErr)) break;
                            int wait = attempt == 0 ? 5 : 15;
                            LogWarn("QCE 导出「" + name + "」出错，" + wait + " 秒后重试（第 " + (attempt + 1) + " 次）：" + taskErr);
                            SetJob(job, null, "导出「" + name + "」出错，" + wait + " 秒后自动重试（第 " + (attempt + 1) + " 次）" + (taskErr.Length > 0 ? "：" + taskErr : ""));
                            for (int i = 0; i < wait * 2 && !job.Cancel; i++) Thread.Sleep(500);
                            if (job.Cancel) { status = "cancelled"; break; }
                        }
                        result["status"] = status; result["messages"] = msgCount; result["file"] = fileName;
                        if (status == "completed" || status == "success")
                        {
                            state[code] = new Dictionary<string, object> { { "name", name }, { "last_end", now }, { "last_export", UnixNow() }, { "messages", msgCount }, { "file", fileName } };
                            SaveQceExportState(state);
                            lock (_qceJobLock) { job.Done++; job.Messages += msgCount; job.Results.Add(result); }
                        }
                        else
                        {
                            result["error"] = status == "timeout" ? "等待超过 60 分钟" : IsQceNoMoreMsg(taskErr) ? "QCE 说没有更多消息了（这段时间可能没有新消息，或者建群不久）" : taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status;
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        }
                    }
                    catch (Exception ex)
                    {
                        result["status"] = "failed"; result["error"] = ex.Message;
                        LogWarn("QCE 导出「" + name + "」失败：" + ex.Message);
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                    }
                }

                SetJob(job, "syncing", "正在把新导出的记录同步进来源档案…");
                Thread.Sleep(2500); // 等导出文件写完（同步会跳过 1.5 秒内仍在变化的文件）
                var sr = SyncQceExportDir(true);
                string syncText = ToInvariantString(JGet(sr, "files")) == "0" ? "" : "，同步 " + ToInvariantString(JGet(sr, "files")) + " 个文件";

                if (_config.qce_auto_close && job.StartedQce && !job.Cancel)
                {
                    SetJob(job, "closing", "正在关闭 QCE…");
                    StopQce(true);
                }
                string summary = string.Format("一键更新完成：{0} 个群导出成功{1}，共 {2} 条新消息{3}（{4:F0} 秒）", job.Done, job.Failed > 0 ? "、" + job.Failed + " 个失败" : "", job.Messages, syncText, sw.Elapsed.TotalSeconds);
                if (job.Cancel) summary = "已取消一键更新（已完成 " + job.Done + " 个群）";
                lock (_qceJobLock) { job.Phase = "done"; job.Message = summary; }
                lock (_stateLock) { _lastSyncNotice = summary; _dataVersion++; }
                LogInfo(summary);
            }
            catch (Exception ex)
            {
                LogError("一键更新失败", ex);
                lock (_qceJobLock) { job.Phase = "error"; job.Message = "一键更新失败：" + ex.Message; }
            }
            finally
            {
                lock (_qceJobLock) { job.Running = false; job.FinishedAt = UnixNow(); job.Current = ""; }
            }
        }

        private static bool IsQceNoMoreMsg(string err)
        {
            return !string.IsNullOrEmpty(err) && (err.IndexOf("2004000", StringComparison.Ordinal) >= 0 || err.IndexOf("no any more msg", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>
        /// 让 QCE 导出一个群的一段消息并等它做完。返回任务状态：completed / success / failed / error / cancelled / timeout；err = 失败原因。
        /// skipDownloadResourceTypes：只要消息记录，不让 QCE 再把聊天里的图片、视频、语音、文件各下载一份到它自己的文件夹（思路来自合并请求 #2）——
        /// 图片的 MD5 在消息里就有，来源档案用不到那些文件。
        /// </summary>
        private static string RunOneQceExport(QceJob job, string code, string name, string outDir, long start, long end, out int msgCount, out string fileName, out string err)
        {
            msgCount = 0; fileName = ""; err = "";
            var filter = new Dictionary<string, object> { { "endTime", end }, { "includeRecalled", false } };
            if (start > 0) filter["startTime"] = start;
            var options = new Dictionary<string, object>
            {
                { "batchSize", 5000 }, { "includeResourceLinks", true }, { "includeSystemMessages", false }, { "filterPureImageMessages", false },
                { "skipDownloadResourceTypes", new[] { "image", "video", "audio", "file" } },
                { "prettyFormat", true }, { "exportAsZip", false }, { "embedAvatarsAsBase64", false }, { "embedResourcesAsDataUri", false },
                { "preferGroupMemberName", true }, { "debugExport", false }
            };
            if (outDir.Length > 0) options["outputDir"] = outDir;
            var body = new Dictionary<string, object>
            {
                { "peer", new Dictionary<string, object> { { "chatType", 2 }, { "peerUid", code }, { "peerUin", code }, { "guildId", "" } } },
                { "sessionName", name }, { "format", "JSON" }, { "filter", filter }, { "options", options }
            };
            string taskId;
            try
            {
                var cr = QceApiCall("POST", "/api/messages/export", body, 30000);
                if (!QceOk(cr)) { err = "创建导出任务失败：" + QceErr(cr); return "failed"; }
                taskId = JStr(JGet(cr, "data") as IDictionary<string, object>, "taskId");
            }
            catch (Exception ex) { err = "连不上 QCE：" + ex.Message; return "failed"; }
            if (taskId.Length == 0) { err = "QCE 没有返回任务编号"; return "failed"; }
            lock (_qceJobLock) { job.CurrentTaskId = taskId; }
            Action cancelTask = () => { try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { } };
            var waitStart = DateTime.UtcNow; int pollErrors = 0;
            while (true)
            {
                Thread.Sleep(1500);
                if (job.Cancel) { cancelTask(); return "cancelled"; }
                if ((DateTime.UtcNow - waitStart).TotalMinutes > 60) { cancelTask(); return "timeout"; }
                Dictionary<string, object> tr;
                try { tr = QceApiCall("GET", "/api/tasks/" + Uri.EscapeDataString(taskId), null, 15000); pollErrors = 0; }
                catch (Exception ex)
                {
                    // 偶尔一次问不到进度不算失败（QCE 正忙）；连着 5 次都问不到才放弃
                    if (++pollErrors < 5) { Thread.Sleep(2000); continue; }
                    cancelTask(); err = "问不到导出进度：" + ex.Message; return "failed";
                }
                var td = (JGet(tr, "data") as IDictionary<string, object>) ?? tr;
                string status = JStr(td, "status");
                int.TryParse(ToInvariantString(JGet(td, "messageCount")), out msgCount);
                fileName = FirstNonEmpty(JStr(td, "fileName"), Path.GetFileName(JStr(td, "filePath")));
                string prog = ToInvariantString(JGet(td, "progress")), tmsg = FirstNonEmpty(JStr(td, "message"), JStr(td, "progressMessage"));
                SetJob(job, null, "正在导出「" + name + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）" + (prog.Length > 0 ? " " + prog + "%" : "") + (tmsg.Length > 0 ? " · " + tmsg : ""));
                if (status == "completed" || status == "success" || status == "cancelled") return status;
                if (status == "failed" || status == "error")
                {
                    var eo = JGet(td, "error") as IDictionary<string, object>;
                    err = eo != null ? JStr(eo, "message") : FirstNonEmpty(JGet(td, "error") as string ?? "", JStr(td, "errorMessage"), tmsg);
                    return status;
                }
            }
        }

        private static Dictionary<string, object> CancelQceUpdate()
        {
            lock (_qceJobLock) { if (!_qceJob.Running) return new Dictionary<string, object> { { "ok", true }, { "msg", "没有进行中的任务" } }; _qceJob.Cancel = true; }
            return new Dictionary<string, object> { { "ok", true }, { "msg", "正在取消…" } };
        }
    }
}
