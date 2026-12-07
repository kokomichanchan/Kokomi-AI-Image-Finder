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

        private static readonly object _qceJobLock = new object();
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

        private static bool QceApiReady(int timeoutMs)
        {
            if (!IsTcpPortOpen(QcePort, 200)) return false;
            try { return QceOk(QceApiCall("GET", "/api/system/info", null, timeoutMs)); } catch { return false; }
        }

        // ---------- 状态 ----------
        private static Dictionary<string, object> GetQceStatus()
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            bool portUp = IsTcpPortOpen(QcePort, 150), apiOk = false;
            string uin = "", nick = "", apiError = "";
            if (portUp)
            {
                try
                {
                    var r = QceApiCall("GET", "/api/system/info", null, 1500);
                    apiOk = QceOk(r);
                    if (apiOk) FindQceAccount(JGet(r, "data"), 0, ref uin, ref nick); else apiError = QceErr(r);
                }
                catch (Exception ex) { apiError = ex.Message; }
            }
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
            long jsonlBytes, resBytes;
            bool jsonlWarn, resWarn;
            int resFiles;
            InspectQceStorage(out jsonlBytes, out jsonlWarn, out resFiles, out resBytes, out resWarn);
            return new Dictionary<string, object>
            {
                { "configured", info.Exists && info.Edition != "unknown" }, { "dir", info.Dir }, { "edition", info.Edition },
                { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts },
                { "qq_path_known", info.QqPath.Length > 0 && File.Exists(info.QqPath) }, { "token_found", TryReadQceToken().Length > 0 },
                { "port_up", portUp }, { "api_ok", apiOk }, { "api_error", apiError }, { "uin", uin }, { "nick", nick },
                { "resources_jsonl_bytes", jsonlBytes },
                { "resources_jsonl_warn", jsonlWarn },
                { "resources_dir_files", resFiles },
                { "resources_dir_bytes", resBytes },
                { "resources_dir_warn", resWarn },
                { "injected_qq", procs.Injected.Count }, { "plain_qq", procs.Plain.Count },
                { "running", apiOk || procs.Injected.Count > 0 }, { "export_dir", _config.qce_export_dir ?? "" },
                { "auto_close", _config.qce_auto_close }, { "new_group_days", _config.qce_new_group_days }, { "job", job }, { "auto_control", QceAutoControlOn }
            };
        }

        private const long ResourcesJsonlWarnBytes = 50L * 1024 * 1024;
        private static readonly object _resourcesTrimLock = new object();
        private static bool _resourcesTrimInProgress = false;

        private static string ResolveSafeQceBaseDir()
        {
            if (string.IsNullOrEmpty(DefaultQceBaseDir) || !Directory.Exists(DefaultQceBaseDir)) return "";
            if ((File.GetAttributes(DefaultQceBaseDir) & FileAttributes.ReparsePoint) != 0) return "";
            return DefaultQceBaseDir;
        }

        private static void InspectQceStorage(out long jsonlBytes, out bool jsonlWarn, out int resFiles, out long resBytes, out bool resWarn)
        {
            jsonlBytes = 0; jsonlWarn = false; resFiles = 0; resBytes = 0; resWarn = false;
            try
            {
                string baseDir = ResolveSafeQceBaseDir();
                if (string.IsNullOrEmpty(baseDir)) return;
                string jsonlPath = Path.Combine(baseDir, "resources.jsonl");
                if (File.Exists(jsonlPath) && (File.GetAttributes(jsonlPath) & FileAttributes.ReparsePoint) == 0)
                {
                    jsonlBytes = new FileInfo(jsonlPath).Length;
                    jsonlWarn = jsonlBytes > ResourcesJsonlWarnBytes;
                }
                string resDir = Path.Combine(baseDir, "resources");
                if (Directory.Exists(resDir) && (File.GetAttributes(resDir) & FileAttributes.ReparsePoint) == 0)
                {
                    var stack = new Stack<string>();
                    stack.Push(resDir);
                    while (stack.Count > 0)
                    {
                        string cur = stack.Pop();
                        foreach (string fp in Directory.GetFiles(cur))
                        {
                            var fi = new FileInfo(fp);
                            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            resFiles++;
                            resBytes += fi.Length;
                        }
                        foreach (string sub in Directory.GetDirectories(cur))
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                            stack.Push(sub);
                        }
                    }
                    resWarn = resFiles > 0 || resBytes > 0;
                }
            }
            catch { }
        }

        private static Dictionary<string, object> TrimQceResourcesLog(Dictionary<string, object> body)
        {
            lock (_qceJobLock)
            {
                if (_qceJob.Running)
                    return new Dictionary<string, object> { { "error", "正在导出聊天记录，请等任务结束后再清理日志。" } };
                if (_resourcesTrimInProgress)
                    return new Dictionary<string, object> { { "error", "正在清理 resources.jsonl，请稍候。" } };
                _resourcesTrimInProgress = true;
            }
            try
            {
                lock (_resourcesTrimLock)
                {
                    long resBytes; bool resWarn; int resFiles;
                    long dummyJsonlBytes; bool dummyJsonlWarn;
                    InspectQceStorage(out dummyJsonlBytes, out dummyJsonlWarn, out resFiles, out resBytes, out resWarn);

                    if (Directory.Exists(DefaultQceBaseDir) && (File.GetAttributes(DefaultQceBaseDir) & FileAttributes.ReparsePoint) != 0)
                        return new Dictionary<string, object> { { "error", "QCE 数据目录为符号链接，已拒绝清理。" } };
                    string baseDir = ResolveSafeQceBaseDir();
                    if (string.IsNullOrEmpty(baseDir))
                        return new Dictionary<string, object> { { "ok", true }, { "trimmed", false }, { "before_bytes", 0L }, { "after_bytes", 0L }, { "resources_dir_files", resFiles }, { "resources_dir_bytes", resBytes }, { "msg", "未找到 QCE 数据目录，无需清理。" } };
                    string jsonlPath = Path.Combine(baseDir, "resources.jsonl");
                    if (!File.Exists(jsonlPath))
                        return new Dictionary<string, object> { { "ok", true }, { "trimmed", false }, { "before_bytes", 0L }, { "after_bytes", 0L }, { "resources_dir_files", resFiles }, { "resources_dir_bytes", resBytes }, { "msg", "resources.jsonl 不存在，无需清理。" } };
                    if ((File.GetAttributes(jsonlPath) & FileAttributes.ReparsePoint) != 0)
                        return new Dictionary<string, object> { { "error", "resources.jsonl 为符号链接，已拒绝清理。" } };

                    long beforeBytes = new FileInfo(jsonlPath).Length;
                    bool clearAll = GetBodyBool(body, "clear", false);
                    int keepMb = clearAll ? 0 : Math.Max(0, Math.Min(20, GetBodyInt(body, "keep_mb", 5)));
                    long keepBytes = (long)keepMb * 1024L * 1024L;
                    if (!clearAll && beforeBytes <= keepBytes)
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", true }, { "trimmed", false }, { "before_bytes", beforeBytes }, { "after_bytes", beforeBytes },
                            { "resources_dir_files", resFiles }, { "resources_dir_bytes", resBytes },
                            { "msg", "resources.jsonl 体积正常，无需清理。" }
                        };
                    }

                    string tmp = jsonlPath + ".trim.tmp";
                    try
                    {
                        using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                        {
                            if (keepBytes > 0)
                            {
                                using (var inFs = new FileStream(jsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                {
                                    long startPos = Math.Max(0, beforeBytes - keepBytes);
                                    inFs.Seek(startPos, SeekOrigin.Begin);
                                    if (startPos > 0)
                                    {
                                        int b;
                                        while ((b = inFs.ReadByte()) >= 0 && b != '\n') { }
                                    }
                                    byte[] buf = new byte[65536];
                                    int read;
                                    while ((read = inFs.Read(buf, 0, buf.Length)) > 0)
                                        outFs.Write(buf, 0, read);
                                }
                            }
                            outFs.Flush(true);
                        }
                        if ((File.GetAttributes(jsonlPath) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("resources.jsonl 在写入前变成了符号链接");
                        ReplaceFileAtomic(tmp, jsonlPath, false);
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        return new Dictionary<string, object> { { "error", "清理 resources.jsonl 失败：" + ex.Message } };
                    }
                    long afterBytes = File.Exists(jsonlPath) ? new FileInfo(jsonlPath).Length : 0;
                    LogInfo(string.Format(CultureInfo.InvariantCulture, "清理 QCE resources.jsonl：{0} -> {1} 字节", beforeBytes, afterBytes));
                    return new Dictionary<string, object>
                    {
                        { "ok", true }, { "trimmed", true }, { "before_bytes", beforeBytes }, { "after_bytes", afterBytes },
                        { "resources_dir_files", resFiles }, { "resources_dir_bytes", resBytes },
                        { "msg", string.Format(CultureInfo.InvariantCulture, "已将 resources.jsonl 从 {0:F1} MB 裁剪至 {1:F1} MB。", beforeBytes / (1024.0 * 1024.0), afterBytes / (1024.0 * 1024.0)) }
                    };
                }
            }
            finally
            {
                lock (_qceJobLock) { _resourcesTrimInProgress = false; }
            }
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
            try { Process.Start(psi); }
            catch (Exception ex) { LogError("启动 QCE 失败", ex); return new Dictionary<string, object> { { "error", "启动 QCE 失败：" + ex.Message } }; }
            LogInfo("已启动 QCE（" + info.Edition + "）：" + info.Launcher);
            return new Dictionary<string, object> { { "ok", true }, { "started", true }, { "msg", info.Edition == "framework" ? "正在启动带 QCE 的 QQ，如出现登录界面请正常登录" : "已启动 QCE（Shell 版），如需扫码请在弹出的窗口里登录" } };
        }

        private static Dictionary<string, object> StopQce(bool reopenQq)
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            var targets = new List<int>(procs.Injected);
            foreach (var t in NativeMethods.GetProcessTable())
            {
                string n = t.Item3;
                if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                try { using (var p = Process.GetProcessById(t.Item1)) if (info.Exists && p.MainModule.FileName.StartsWith(info.Dir, StringComparison.OrdinalIgnoreCase)) targets.Add(t.Item1); } catch { }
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
                    result["range_from"] = FormatQceRangeFrom(start);

                    try
                    {
                        int msgCount; string fileName, taskErr;
                        string status = RunSingleQceExport(job, code, name, outDir, start, now, out msgCount, out fileName, out taskErr);

                        if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                        {
                            Thread.Sleep(_devMode ? 50 : 5000);
                            if (!job.Cancel)
                                status = RunSingleQceExport(job, code, name, outDir, start, now, out msgCount, out fileName, out taskErr);
                        }

                        if ((status == "failed" || status == "error") && !job.Cancel && (IsQceNoMoreMsgError(taskErr) || IsQceRetryLimitError(taskErr)))
                        {
                            bool exhausted = true;
                            foreach (long days in new long[] { 180, 90, 30, 7, 1 })
                            {
                                if (job.Cancel) { exhausted = false; break; }
                                long candStart = now - days * 86400L;
                                if (start > 0 && candStart <= start) continue;
                                if (IsQceRetryLimitError(taskErr))
                                {
                                    Thread.Sleep(_devMode ? 50 : 3000);
                                    if (job.Cancel) { exhausted = false; break; }
                                }
                                start = candStart;
                                result["range_from"] = FormatQceRangeFrom(candStart);
                                status = RunSingleQceExport(job, code, name, outDir, candStart, now, out msgCount, out fileName, out taskErr);
                                if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                                {
                                    Thread.Sleep(_devMode ? 50 : 5000);
                                    if (!job.Cancel)
                                        status = RunSingleQceExport(job, code, name, outDir, candStart, now, out msgCount, out fileName, out taskErr);
                                }
                                if (status == "completed" || status == "success" || (!IsQceNoMoreMsgError(taskErr) && !IsQceRetryLimitError(taskErr)))
                                {
                                    exhausted = false;
                                    break;
                                }
                            }
                            if (exhausted && !job.Cancel && IsQceNoMoreMsgError(taskErr))
                            {
                                status = "skipped";
                                taskErr = "该群近期无消息或建群时间较短（QCE 返回 no any more msg）";
                            }
                        }

                        result["status"] = status; result["messages"] = msgCount; result["file"] = fileName;
                        if (status == "completed" || status == "success")
                        {
                            state[code] = new Dictionary<string, object> { { "name", name }, { "last_end", now }, { "last_export", UnixNow() }, { "messages", msgCount }, { "file", fileName } };
                            SaveQceExportState(state);
                            lock (_qceJobLock) { job.Done++; job.Messages += msgCount; job.Results.Add(result); }
                        }
                        else if (status == "skipped")
                        {
                            result["error"] = taskErr;
                            lock (_qceJobLock) { job.Results.Add(result); }
                        }
                        else
                        {
                            result["error"] = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        }
                    }
                    catch (Exception ex)
                    {
                        result["status"] = "failed"; result["error"] = ex.Message;
                        LogWarn("QCE 导出「" + name + "」失败：" + ex.Message);
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                    }
                    if (!job.Cancel && !_devMode) Thread.Sleep(300);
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

        private static string FormatQceRangeFrom(long start)
        {
            return start > 0
                ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(start).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "全部历史";
        }

        private static bool IsQceNoMoreMsgError(string err)
        {
            return !string.IsNullOrEmpty(err) &&
                (err.IndexOf("2004000", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 err.IndexOf("no any more msg", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsQceRetryLimitError(string err)
        {
            return !string.IsNullOrEmpty(err) &&
                (err.IndexOf("2004007", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 err.IndexOf("reach max retry time limit", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string RunSingleQceExport(QceJob job, string code, string name, string outDir, long start, long endTime,
            out int msgCount, out string fileName, out string taskErr)
        {
            msgCount = 0; fileName = ""; taskErr = "";
            var filter = new Dictionary<string, object> { { "endTime", endTime }, { "includeRecalled", false } };
            if (start > 0) filter["startTime"] = start;
            var options = new Dictionary<string, object>
            {
                { "batchSize", 5000 }, { "includeResourceLinks", true },
                { "skipDownloadResourceTypes", new string[] { "image", "video", "audio", "file" } },
                { "includeSystemMessages", false }, { "filterPureImageMessages", false },
                { "prettyFormat", false }, { "exportAsZip", false },
                { "embedAvatarsAsBase64", false }, { "embedResourcesAsDataUri", false },
                { "preferGroupMemberName", true }, { "debugExport", false }
            };
            if (outDir.Length > 0) options["outputDir"] = outDir;
            var body = new Dictionary<string, object>
            {
                { "peer", new Dictionary<string, object> { { "chatType", 2 }, { "peerUid", code }, { "peerUin", code }, { "guildId", "" } } },
                { "sessionName", name }, { "format", "JSON" }, { "filter", filter }, { "options", options }
            };

            var cr = QceApiCall("POST", "/api/messages/export", body, 30000);
            if (!QceOk(cr)) throw new Exception("创建导出任务失败：" + QceErr(cr));
            string taskId = JStr(JGet(cr, "data") as IDictionary<string, object>, "taskId");
            if (taskId.Length == 0) throw new Exception("QCE 没有返回任务编号");
            lock (_qceJobLock) { job.CurrentTaskId = taskId; }

            string status = ""; var waitStart = DateTime.UtcNow; int pollErrors = 0;
            while (true)
            {
                Thread.Sleep(1500);
                if (job.Cancel)
                {
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
                    return "cancelled";
                }
                Dictionary<string, object> tr;
                try
                {
                    tr = QceApiCall("GET", "/api/tasks/" + Uri.EscapeDataString(taskId), null, 15000);
                    pollErrors = 0;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is WebException)) throw;
                    pollErrors++;
                    if (pollErrors <= 4 && !job.Cancel)
                    {
                        Thread.Sleep(_devMode ? 200 : 2000);
                        continue;
                    }
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
                    throw;
                }

                var td = (JGet(tr, "data") as IDictionary<string, object>) ?? tr;
                status = JStr(td, "status");
                int.TryParse(ToInvariantString(JGet(td, "messageCount")), out msgCount);
                fileName = FirstNonEmpty(JStr(td, "fileName"), Path.GetFileName(JStr(td, "filePath")));
                taskErr = FirstNonEmpty(JStr(td, "error"), JStr(td, "errorMessage"),
                    JStr(JGet(td, "error") as IDictionary<string, object>, "message"));
                string prog = ToInvariantString(JGet(td, "progress")), tmsg = FirstNonEmpty(JStr(td, "message"), JStr(td, "progressMessage"));
                SetJob(job, null, "正在导出「" + name + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）" + (prog.Length > 0 ? " " + prog + "%" : "") + (tmsg.Length > 0 ? " · " + tmsg : ""));
                if (status == "completed" || status == "success" || status == "failed" || status == "cancelled" || status == "error") break;
                if ((DateTime.UtcNow - waitStart).TotalMinutes > 60)
                {
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
                    taskErr = "等待超过 60 分钟";
                    return "timeout";
                }
            }
            return status;
        }

        private static Dictionary<string, object> CancelQceUpdate()
        {
            lock (_qceJobLock) { if (!_qceJob.Running) return new Dictionary<string, object> { { "ok", true }, { "msg", "没有进行中的任务" } }; _qceJob.Cancel = true; }
            return new Dictionary<string, object> { { "ok", true }, { "msg", "正在取消…" } };
        }
    }
}
