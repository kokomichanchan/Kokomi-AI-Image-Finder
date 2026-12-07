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
            public int ReplacedRows, CanonicalRows, UnmappedLegacyRows;
            public long StartedAt, FinishedAt;
            public List<object> Results = new List<object>();
        }

        private static readonly object _qceJobLock = new object();
        private static QceJob _qceJob = new QceJob();
        private static readonly Dictionary<int, KeyValuePair<bool, DateTime>> _qqInjectCache = new Dictionary<int, KeyValuePair<bool, DateTime>>();
        private static readonly Regex QceReadmeVerRe = new Regex(@"QCE\s*版本\s*[:：]\s*v?([\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatReadmeVerRe = new Regex(@"NapCat\s*版本\s*[:：]\s*(v?[\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatAccountCfgRe = new Regex(@"^napcat_(\d{5,12})\.json$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

        private static bool IsQcePortOpen(int timeoutMs) { return IsTcpPortOpen(QcePort, timeoutMs); }

        private static bool TryProbeQceAccount(int timeoutMs, out bool online, out string selfUin, out string selfNick)
        {
            online = false; selfUin = ""; selfNick = "";
            if (!IsQcePortOpen(200)) return false;
            try
            {
                var response = QceApiCall("GET", "/api/system/info", null, timeoutMs);
                if (!QceOk(response)) return false;
                online = true;
                FindQceAccount(JGet(response, "data"), 0, ref selfUin, ref selfNick);
                return true;
            }
            catch { return false; }
        }

        private static bool QceApiReady(int timeoutMs)
        {
            bool dummyOnline; string dummyUin, dummyNick;
            return TryProbeQceAccount(timeoutMs, out dummyOnline, out dummyUin, out dummyNick);
        }

        private static string ResolveEffectiveSelfUin(bool apiUp, string liveSelfUin, string explicitAccountUin, QceExportStateData stateAll)
        {
            if (!string.IsNullOrEmpty(liveSelfUin) && PureQqRe.IsMatch(liveSelfUin)) return liveSelfUin;
            if (!string.IsNullOrEmpty(explicitAccountUin) && PureQqRe.IsMatch(explicitAccountUin)) return explicitAccountUin;
            if (apiUp) return "";
            if (stateAll != null && !string.IsNullOrEmpty(stateAll.LastSelfUin) && PureQqRe.IsMatch(stateAll.LastSelfUin))
                return stateAll.LastSelfUin;
            return "";
        }

        private static QceAccountConfig CloneTopLevelAccountConfig()
        {
            lock (_configLock)
            {
                return new QceAccountConfig
                {
                    groups = new List<string>(_config.qce_export_groups ?? new List<string>()),
                    groups_set = _config.qce_groups_set,
                    include_friends = _config.qce_include_friends,
                    friends = new List<string>(_config.qce_export_friends ?? new List<string>()),
                    new_group_days = _config.qce_new_group_days >= 0 ? _config.qce_new_group_days : 30,
                    quick_login_uin = _config.qce_quick_login_uin ?? ""
                };
            }
        }

        private static QceAccountConfig CloneAccountConfig(QceAccountConfig src)
        {
            if (src == null) return new QceAccountConfig();
            return new QceAccountConfig
            {
                groups = new List<string>(src.groups ?? new List<string>()),
                groups_set = src.groups_set,
                include_friends = src.include_friends,
                friends = new List<string>(src.friends ?? new List<string>()),
                new_group_days = src.new_group_days >= 0 ? src.new_group_days : 30,
                quick_login_uin = src.quick_login_uin ?? ""
            };
        }

        private static void MirrorAccountConfigToTopLevel(QceAccountConfig acct)
        {
            if (acct == null) return;
            lock (_configLock)
            {
                _config.qce_export_groups = new List<string>(acct.groups ?? new List<string>());
                _config.qce_groups_set = acct.groups_set;
                _config.qce_include_friends = acct.include_friends;
                _config.qce_export_friends = new List<string>(acct.friends ?? new List<string>());
                _config.qce_new_group_days = acct.new_group_days >= 0 ? acct.new_group_days : 30;
                _config.qce_quick_login_uin = acct.quick_login_uin ?? "";
            }
        }

        private static QceAccountConfig GetEffectiveQceAccountConfig(string effectiveSelfUin, QceExportStateData stateAll, bool hadUnclaimedWithoutOwner, out bool fromLegacyTopLevel)
        {
            fromLegacyTopLevel = false;
            lock (_configLock)
            {
                if (!string.IsNullOrEmpty(effectiveSelfUin))
                {
                    QceAccountConfig acct;
                    if (_config.qce_accounts != null && _config.qce_accounts.TryGetValue(effectiveSelfUin, out acct) && acct != null)
                        return CloneAccountConfig(acct);
                    if (_config.qce_accounts != null && _config.qce_accounts.Count > 0)
                        return new QceAccountConfig();
                    if (stateAll != null && (stateAll.Accounts.Count > 0 && !stateAll.Accounts.ContainsKey(effectiveSelfUin)))
                        return new QceAccountConfig();
                    if (stateAll != null && !string.IsNullOrEmpty(stateAll.LastSelfUin) && !string.Equals(stateAll.LastSelfUin, effectiveSelfUin, StringComparison.Ordinal))
                        return new QceAccountConfig();
                    if (hadUnclaimedWithoutOwner || (stateAll != null && stateAll.Unclaimed.Groups.Count > 0 && string.IsNullOrEmpty(stateAll.LastSelfUin)))
                        return new QceAccountConfig();
                    fromLegacyTopLevel = _config.qce_groups_set;
                    return CloneTopLevelAccountConfig();
                }
                fromLegacyTopLevel = _config.qce_groups_set;
                return CloneTopLevelAccountConfig();
            }
        }

        private static QceAccountConfig GetEffectiveQceAccountConfig(string effectiveSelfUin, QceExportStateData stateAll, bool hadUnclaimedWithoutOwner = false)
        {
            bool dummy;
            return GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll, hadUnclaimedWithoutOwner, out dummy);
        }

        // ---------- 状态 ----------
        private static Dictionary<string, object> GetQceStatus(string explicitAccountUin = "")
        {
            string qceDirSnap, exportDirSnap;
            bool autoCloseSnap;
            lock (_configLock)
            {
                qceDirSnap = _config.qce_dir ?? "";
                exportDirSnap = _config.qce_export_dir ?? "";
                autoCloseSnap = _config.qce_auto_close;
            }
            var info = DetectQce(qceDirSnap);
            var procs = ScanQqProcesses();
            bool portUp = IsQcePortOpen(150), apiOk = false;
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
                    { "replaced_rows", j.ReplacedRows }, { "canonical_rows", j.CanonicalRows }, { "unmapped_legacy_rows", j.UnmappedLegacyRows },
                    { "started_at", j.StartedAt }, { "finished_at", j.FinishedAt }, { "results", new List<object>(j.Results) }
                };
            }
            int unmatchedAi;
            lock (_stateLock) { unmatchedAi = _unmatchedAiCount; }
            var stateAll = LoadQceExportStateAll();
            string cleanExplicit = PureQqRe.IsMatch((explicitAccountUin ?? "").Trim()) ? explicitAccountUin.Trim() : "";
            string effectiveSelfUin = ResolveEffectiveSelfUin(apiOk, uin, cleanExplicit, stateAll);
            var acctCfg = GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll);
            int backfillCount = CountQceBackfillTargets(effectiveSelfUin, apiOk, acctCfg, stateAll);
            return new Dictionary<string, object>
            {
                { "configured", info.Exists && info.Edition != "unknown" }, { "dir", info.Dir }, { "edition", info.Edition },
                { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts },
                { "qq_path_known", info.QqPath.Length > 0 && File.Exists(info.QqPath) }, { "token_found", TryReadQceToken().Length > 0 },
                { "port_up", portUp }, { "api_ok", apiOk }, { "api_error", apiError }, { "uin", uin }, { "nick", nick },
                { "effective_uin", effectiveSelfUin }, { "quick_login_uin", acctCfg.quick_login_uin ?? "" },
                { "injected_qq", procs.Injected.Count }, { "plain_qq", procs.Plain.Count },
                { "running", apiOk || procs.Injected.Count > 0 }, { "export_dir", exportDirSnap },
                { "auto_close", autoCloseSnap }, { "new_group_days", acctCfg.new_group_days }, { "job", job }, { "auto_control", QceAutoControlOn },
                { "include_friends", acctCfg.include_friends }, { "unmatched_ai_count", unmatchedAi }, { "backfill_count", backfillCount }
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

        private sealed class QceFriendInfo
        {
            public string Key = "";
            public string Uid = "";
            public string Uin = "";
            public string Name = "";
        }

        private sealed class QceTarget
        {
            public bool IsFriend;
            public string ConfigKey = "";
            public string StateKey = "";
            public string PeerUid = "";
            public string PeerUin = "";
            public string Name = "";
            public string DisplayName { get { return IsFriend ? "私聊 · " + Name : Name; } }
        }

        private static List<QceFriendInfo> FetchQceFriends()
        {
            var res = new List<QceFriendInfo>();
            var r = QceApiCall("GET", "/api/friends", null, 15000);
            if (!QceOk(r)) throw new Exception("获取好友列表失败：" + QceErr(r));
            var dataObj = JGet(r, "data");
            var dataDict = dataObj as IDictionary<string, object>;
            var friends = (dataDict != null ? (JGet(dataDict, "friends") as IList ?? JGet(dataDict, "list") as IList) : null) ?? dataObj as IList;
            if (friends != null)
            {
                foreach (object f in friends)
                {
                    var fd = f as IDictionary<string, object>;
                    if (fd == null) continue;
                    string uid = FirstNonEmpty(JStr(fd, "uid"), JStr(fd, "peerUid"), JStr(fd, "uin"), JStr(fd, "peerUin"));
                    string uin = FirstNonEmpty(JStr(fd, "uin"), JStr(fd, "peerUin"), JStr(fd, "qq"), PureQqRe.IsMatch(uid) ? uid : "");
                    string key = uin.Length > 0 ? uin : uid;
                    if (key.Length == 0) continue;
                    string name = FirstNonEmpty(JStr(fd, "remark"), JStr(fd, "nick"), JStr(fd, "nickname"), JStr(fd, "name"), uin, uid);
                    res.Add(new QceFriendInfo { Key = key, Uid = uid.Length > 0 ? uid : key, Uin = uin.Length > 0 ? uin : key, Name = name });
                }
            }
            return res;
        }

        private static void SaveQceExportState(QceExportStateData state)
        {
            lock (_qceStateLock) { SaveQceExportStateLocked(state); }
        }

        private static Dictionary<string, object> LookupGroupCheckpoint(QceExportStateData stateAll, string selfUin, string code)
        {
            if (stateAll == null || string.IsNullOrEmpty(code)) return null;
            Dictionary<string, object> st;
            stateAll.GetGroupsMap(selfUin, false).TryGetValue(code, out st);
            return st;
        }

        private static Dictionary<string, object> LookupFriendCheckpoint(QceExportStateData stateAll, string selfUin, params string[] keys)
        {
            if (stateAll == null || keys == null) return null;
            var friendsMap = stateAll.GetFriendsMap(selfUin, false);
            foreach (string k in keys)
            {
                if (string.IsNullOrEmpty(k)) continue;
                Dictionary<string, object> st;
                if (friendsMap.TryGetValue(k, out st)) return st;
                if (!string.IsNullOrEmpty(selfUin) && friendsMap.TryGetValue(selfUin + ":" + k, out st)) return st;
            }
            foreach (var kv in friendsMap)
            {
                string uid = JStr(kv.Value, "uid");
                string uin = JStr(kv.Value, "uin");
                foreach (string k in keys)
                {
                    if (string.IsNullOrEmpty(k)) continue;
                    if (string.Equals(uid, k, StringComparison.OrdinalIgnoreCase) || string.Equals(uin, k, StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
                }
            }
            return null;
        }

        private static Dictionary<string, object> LookupFriendCheckpointForDisplay(QceExportStateData stateAll, string peerKey)
        {
            if (stateAll == null || string.IsNullOrEmpty(peerKey)) return null;
            if (!string.IsNullOrEmpty(stateAll.LastSelfUin))
            {
                var st = LookupFriendCheckpoint(stateAll, stateAll.LastSelfUin, peerKey);
                if (st != null) return st;
            }
            foreach (string uin in stateAll.Accounts.Keys)
            {
                var st = LookupFriendCheckpoint(stateAll, uin, peerKey);
                if (st != null) return st;
            }
            return LookupFriendCheckpoint(stateAll, "", peerKey);
        }

        private static QceExportStateData ClaimUnclaimedAndMergeAliases(string selfUin, ICollection<string> liveGroupCodes, List<QceFriendInfo> liveFriends)
        {
            lock (_qceStateLock)
            {
                var stateAll = LoadQceExportStateAll();
                if (string.IsNullOrEmpty(selfUin)) return stateAll;
                bool changed = false;
                if (liveGroupCodes != null && liveGroupCodes.Count > 0 && stateAll.Unclaimed.Groups.Count > 0)
                {
                    var liveSet = new HashSet<string>(liveGroupCodes, StringComparer.OrdinalIgnoreCase);
                    var acctGroups = stateAll.GetGroupsMap(selfUin, true);
                    foreach (string code in stateAll.Unclaimed.Groups.Keys.ToList())
                    {
                        if (!liveSet.Contains(code)) continue;
                        Dictionary<string, object> st = stateAll.Unclaimed.Groups[code];
                        stateAll.Unclaimed.Groups.Remove(code);
                        if (st != null)
                        {
                            NormalizeMigratedCheckpointDict(st, true);
                            st["self_uin"] = selfUin;
                            if (!acctGroups.ContainsKey(code)) acctGroups[code] = st;
                        }
                        changed = true;
                    }
                }
                if (liveFriends != null && liveFriends.Count > 0)
                {
                    var acctFriends = stateAll.GetFriendsMap(selfUin, true);
                    foreach (var fi in liveFriends)
                    {
                        if (fi == null || string.IsNullOrEmpty(fi.Key)) continue;
                        var candKeys = new List<string>();
                        foreach (string cand in new[] { fi.Key, fi.Uin, fi.Uid })
                        {
                            if (string.IsNullOrEmpty(cand)) continue;
                            if (!candKeys.Contains(cand, StringComparer.OrdinalIgnoreCase)) candKeys.Add(cand);
                            string prefixed = selfUin + ":" + cand;
                            if (!candKeys.Contains(prefixed, StringComparer.OrdinalIgnoreCase)) candKeys.Add(prefixed);
                        }
                        Dictionary<string, object> merged = null;
                        bool touchedThisFriend = false;
                        foreach (string ck in candKeys)
                        {
                            Dictionary<string, object> uncSt;
                            if (stateAll.Unclaimed.Friends.TryGetValue(ck, out uncSt))
                            {
                                stateAll.Unclaimed.Friends.Remove(ck);
                                NormalizeMigratedCheckpointDict(uncSt, true);
                                merged = MergeFriendCheckpointDicts(merged, uncSt, selfUin, fi.Key, fi.Uid, fi.Uin, fi.Name);
                                touchedThisFriend = true;
                            }
                        }
                        var matchingAcctKeys = new List<string>();
                        foreach (string ak in acctFriends.Keys.ToList())
                        {
                            var ad = acctFriends[ak];
                            string auid = JStr(ad, "uid"), auin = JStr(ad, "uin");
                            bool match = candKeys.Contains(ak, StringComparer.OrdinalIgnoreCase)
                                || (!string.IsNullOrEmpty(auid) && candKeys.Contains(auid, StringComparer.OrdinalIgnoreCase))
                                || (!string.IsNullOrEmpty(auin) && candKeys.Contains(auin, StringComparer.OrdinalIgnoreCase));
                            if (match) matchingAcctKeys.Add(ak);
                        }
                        if (matchingAcctKeys.Count > 1 || (matchingAcctKeys.Count == 1 && !string.Equals(matchingAcctKeys[0], fi.Key, StringComparison.OrdinalIgnoreCase)) || touchedThisFriend)
                        {
                            foreach (string ak in matchingAcctKeys)
                            {
                                merged = MergeFriendCheckpointDicts(merged, acctFriends[ak], selfUin, fi.Key, fi.Uid, fi.Uin, fi.Name);
                                acctFriends.Remove(ak);
                            }
                            if (merged != null)
                            {
                                acctFriends[fi.Key] = merged;
                                changed = true;
                            }
                        }
                    }
                }
                if (changed) SaveQceExportStateLocked(stateAll);
                return stateAll;
            }
        }

        private static long GetStateLong(IDictionary<string, object> st, string key, long defVal)
        {
            if (st == null) return defVal;
            long v;
            return long.TryParse(ToInvariantString(JGet(st, key)), out v) ? v : defVal;
        }

        private static int GetStateInt(IDictionary<string, object> st, string key, int defVal)
        {
            if (st == null) return defVal;
            int v;
            return int.TryParse(ToInvariantString(JGet(st, key)), out v) ? v : defVal;
        }

        private static bool GetStateBool(IDictionary<string, object> st, string key, bool defVal)
        {
            if (st == null) return defVal;
            object v = JGet(st, key);
            if (v is bool) return (bool)v;
            bool b;
            return v != null && bool.TryParse(v.ToString(), out b) ? b : defVal;
        }

        private static long GetStateLatestDone(IDictionary<string, object> st)
        {
            long v = GetStateLong(st, "latest_done", 0);
            return v > 0 ? v : GetStateLong(st, "last_end", 0);
        }

        private static bool HasStatePendingGap(IDictionary<string, object> st)
        {
            if (st == null) return false;
            long gs = GetStateLong(st, "pending_gap_start", 0);
            long ge = GetStateLong(st, "pending_gap_end", 0);
            return ge > 0 && ge > gs;
        }

        private static bool NeedsQceBackfill(IDictionary<string, object> st)
        {
            if (st == null) return true;
            if (!GetStateBool(st, "history_complete", false)) return true;
            if (HasStatePendingGap(st)) return true;
            if (!string.IsNullOrEmpty(JStr(st, "last_error"))) return true;
            return GetStateLatestDone(st) <= 0;
        }

        private static int CountQceBackfillTargets(string effectiveSelfUin, bool apiOk, QceAccountConfig acctCfg, QceExportStateData stateAll)
        {
            if (stateAll == null) stateAll = LoadQceExportStateAll();
            if (acctCfg == null) acctCfg = GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll);
            int count = 0;
            foreach (string code in DefaultQceExportGroupsForAccount(effectiveSelfUin, acctCfg, stateAll, null))
            {
                var st = LookupGroupCheckpoint(stateAll, effectiveSelfUin, code);
                if (NeedsQceBackfill(st)) count++;
            }
            if (acctCfg.include_friends && acctCfg.friends != null)
            {
                foreach (string f in acctCfg.friends)
                {
                    if (string.IsNullOrEmpty(f)) continue;
                    var st = LookupFriendCheckpoint(stateAll, effectiveSelfUin, f);
                    if (NeedsQceBackfill(st)) count++;
                }
            }
            return count;
        }

        private static List<string> DefaultQceExportGroupsForAccount(string effectiveSelfUin, QceAccountConfig acctCfg, QceExportStateData stateAll, ICollection<string> liveGroupCodes, bool fromLegacyTopLevel = false)
        {
            if (acctCfg != null && acctCfg.groups_set)
            {
                var groups = new List<string>(acctCfg.groups ?? new List<string>());
                if (fromLegacyTopLevel && liveGroupCodes != null)
                {
                    var liveSet = new HashSet<string>(liveGroupCodes, StringComparer.OrdinalIgnoreCase);
                    groups = groups.Where(g => liveSet.Contains(g)).ToList();
                }
                return groups;
            }
            lock (_configLock)
            {
                if (_config.qce_accounts != null && _config.qce_accounts.Count > 0)
                {
                    if (string.IsNullOrEmpty(effectiveSelfUin) || !_config.qce_accounts.ContainsKey(effectiveSelfUin))
                        return new List<string>();
                }
            }
            if (stateAll != null && !string.IsNullOrEmpty(effectiveSelfUin) && stateAll.Accounts.Count > 0 && !stateAll.Accounts.ContainsKey(effectiveSelfUin))
                return new List<string>();
            if (stateAll != null && stateAll.Unclaimed.Groups.Count > 0 && string.IsNullOrEmpty(stateAll.LastSelfUin))
                return new List<string>();
            List<string> archiveGroups;
            lock (_srcLock) { EnsureDirectoriesLoadedLocked(); archiveGroups = _groups.Keys.Where(k => k > 0).Select(k => k.ToString(CultureInfo.InvariantCulture)).ToList(); }
            if (liveGroupCodes != null)
            {
                var liveSet = new HashSet<string>(liveGroupCodes, StringComparer.OrdinalIgnoreCase);
                archiveGroups = archiveGroups.Where(g => liveSet.Contains(g)).ToList();
            }
            return archiveGroups;
        }

        private static List<string> DefaultQceExportGroups()
        {
            var stateAll = LoadQceExportStateAll();
            var acctCfg = GetEffectiveQceAccountConfig(stateAll.LastSelfUin, stateAll);
            return DefaultQceExportGroupsForAccount(stateAll.LastSelfUin, acctCfg, stateAll, null);
        }

        private static string FormatUnixMinute(long ts)
        {
            return ts > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ts).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
        }

        private static void PopulateStateSummary(Dictionary<string, object> item, Dictionary<string, object> st)
        {
            long earliest = 0, latest = 0, lastExport = 0;
            bool complete = false;
            string lastErr = "";
            if (st != null)
            {
                earliest = GetStateLong(st, "earliest_done", 0);
                latest = GetStateLatestDone(st);
                lastExport = GetStateLong(st, "last_export", 0);
                if (lastExport <= 0) lastExport = latest;
                complete = GetStateBool(st, "history_complete", false);
                lastErr = JStr(st, "last_error");
            }
            item["last_export"] = FormatUnixMinute(lastExport);
            item["earliest_done"] = earliest;
            item["latest_done"] = latest;
            item["history_complete"] = complete;
            item["last_error"] = lastErr;
        }

        private static Dictionary<string, object> GetQceGroupsForUi(bool includeFriendsParam = false, string explicitAccountUin = "")
        {
            var stateAll = LoadQceExportStateAll();
            bool hadUnclaimedWithoutOwner = stateAll.Unclaimed.Groups.Count > 0 && string.IsNullOrEmpty(stateAll.LastSelfUin);
            var byCode = new Dictionary<string, Dictionary<string, object>>();
            string apiError = "";
            bool dummyOnline; string liveSelfUin, dummyNick;
            bool apiUp = TryProbeQceAccount(1500, out dummyOnline, out liveSelfUin, out dummyNick);
            string cleanExplicit = PureQqRe.IsMatch((explicitAccountUin ?? "").Trim()) ? explicitAccountUin.Trim() : "";
            string effectiveSelfUin = ResolveEffectiveSelfUin(apiUp, liveSelfUin, cleanExplicit, stateAll);
            var preAcctCfg = GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll, hadUnclaimedWithoutOwner);
            bool fetchFriends = includeFriendsParam || preAcctCfg.include_friends;
            var friendsList = new List<QceFriendInfo>();
            bool groupsFetched = false;
            bool friendsFetched = false;
            if (apiUp)
            {
                try
                {
                    foreach (var kv in FetchQceGroups())
                        byCode[kv.Key] = new Dictionary<string, object> { { "code", kv.Key }, { "name", FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key) }, { "members", ToInvariantString(JGet(kv.Value, "memberCount")) }, { "in_qce", true } };
                    groupsFetched = true;
                    if (fetchFriends) { friendsList = FetchQceFriends(); friendsFetched = true; }
                }
                catch (Exception ex) { apiError = ex.Message; }
            }
            if (apiUp && !string.IsNullOrEmpty(effectiveSelfUin))
                stateAll = ClaimUnclaimedAndMergeAliases(effectiveSelfUin, groupsFetched ? (ICollection<string>)byCode.Keys : null, friendsFetched ? friendsList : null);

            bool fromLegacyTopLevel;
            var acctCfg = GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll, hadUnclaimedWithoutOwner, out fromLegacyTopLevel);
            var selected = new HashSet<string>(DefaultQceExportGroupsForAccount(effectiveSelfUin, acctCfg, stateAll, groupsFetched ? (ICollection<string>)byCode.Keys : null, fromLegacyTopLevel));
            var state = stateAll.GetGroupsMap(effectiveSelfUin, false);
            lock (_srcLock)
            {
                EnsureDirectoriesLoadedLocked();
                foreach (var g in _groups)
                {
                    if (g.Key <= 0) continue;
                    string code = g.Key.ToString(CultureInfo.InvariantCulture);
                    Dictionary<string, object> d;
                    if (!byCode.TryGetValue(code, out d)) byCode[code] = d = new Dictionary<string, object> { { "code", code }, { "name", g.Value.Name }, { "members", "" }, { "in_qce", false } };
                    d["known"] = true;
                }
            }
            int backfillCount = 0;
            foreach (var d in byCode.Values)
            {
                string code = (string)d["code"];
                bool chk = selected.Contains(code);
                d["checked"] = chk;
                if (!d.ContainsKey("known")) d["known"] = false;
                Dictionary<string, object> s;
                state.TryGetValue(code, out s);
                PopulateStateSummary(d, s);
                if (chk && NeedsQceBackfill(s)) backfillCount++;
            }
            var list = byCode.Values.OrderByDescending(d => (bool)d["checked"]).ThenByDescending(d => (bool)d["known"]).ThenBy(d => (string)d["name"], StringComparer.CurrentCulture).Cast<object>().ToList();
            var res = new Dictionary<string, object>
            {
                { "api_up", apiUp }, { "api_error", apiError }, { "groups", list },
                { "include_friends", acctCfg.include_friends }, { "new_group_days", acctCfg.new_group_days },
                { "quick_login_uin", acctCfg.quick_login_uin ?? "" }, { "self_uin", effectiveSelfUin }, { "account_uin", effectiveSelfUin }
            };
            if (fetchFriends)
            {
                var selectedFriends = new HashSet<string>(acctCfg.friends ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var byFriend = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in friendsList)
                {
                    bool chk = selectedFriends.Contains(f.Key) || selectedFriends.Contains(f.Uid) || selectedFriends.Contains(f.Uin);
                    byFriend[f.Key] = new Dictionary<string, object>
                    {
                        { "code", f.Key }, { "uid", f.Uid }, { "uin", f.Uin }, { "name", f.Name }, { "in_qce", true }, { "checked", chk }
                    };
                }
                foreach (string sk in selectedFriends)
                {
                    if (string.IsNullOrEmpty(sk) || byFriend.ContainsKey(sk)) continue;
                    if (byFriend.Values.Any(fd => string.Equals(JStr(fd, "uid"), sk, StringComparison.OrdinalIgnoreCase) || string.Equals(JStr(fd, "uin"), sk, StringComparison.OrdinalIgnoreCase))) continue;
                    var fs = LookupFriendCheckpoint(stateAll, effectiveSelfUin, sk);
                    string sname = fs != null ? FirstNonEmpty(JStr(fs, "name"), sk) : sk;
                    byFriend[sk] = new Dictionary<string, object>
                    {
                        { "code", sk }, { "uid", sk }, { "uin", sk }, { "name", sname }, { "in_qce", false }, { "checked", true }
                    };
                }
                foreach (var fd in byFriend.Values)
                {
                    string fcode = (string)fd["code"];
                    var fs = LookupFriendCheckpoint(stateAll, effectiveSelfUin, fcode, JStr(fd, "uid"), JStr(fd, "uin"));
                    PopulateStateSummary(fd, fs);
                    if ((bool)fd["checked"] && NeedsQceBackfill(fs)) backfillCount++;
                }
                res["friends"] = byFriend.Values.OrderByDescending(d => (bool)d["checked"]).ThenBy(d => (string)d["name"], StringComparer.CurrentCulture).Cast<object>().ToList();
            }
            res["backfill_count"] = backfillCount;
            return res;
        }

        private static Dictionary<string, object> SaveQceSettings(Dictionary<string, object> body)
        {
            lock (_qceJobLock)
            {
                if (_qceJob.Running) return new Dictionary<string, object> { { "error", "正在更新聊天记录，请等任务结束后再修改 QCE 设置。" } };
                return SaveQceSettingsCore(body);
            }
        }

        private static Dictionary<string, object> SaveQceSettingsCore(Dictionary<string, object> body)
        {
            string newQceDir = null;
            if (body.ContainsKey("qce_dir"))
            {
                string dir = GetBodyStr(body, "qce_dir", "").Trim();
                if (dir.Length > 0 && !Directory.Exists(dir)) return new Dictionary<string, object> { { "error", "QCE 目录不存在：" + dir } };
                newQceDir = dir;
            }
            string explicitAccountUin = GetBodyStr(body, "account_uin", "").Trim();
            string cleanExplicit = PureQqRe.IsMatch(explicitAccountUin) ? explicitAccountUin : "";
            if (body.ContainsKey("quick_login_uin"))
            {
                string qUin = GetBodyStr(body, "quick_login_uin", "").Trim();
                if (qUin.Length > 0 && !PureQqRe.IsMatch(qUin))
                    return new Dictionary<string, object> { { "error", "快速登录 QQ 号格式不对。" } };
            }
            bool dummyOnline; string liveSelfUin, dummyNick;
            bool apiUp = TryProbeQceAccount(1500, out dummyOnline, out liveSelfUin, out dummyNick);
            if (apiUp && !string.IsNullOrEmpty(liveSelfUin) && !string.IsNullOrEmpty(cleanExplicit) &&
                !string.Equals(cleanExplicit, liveSelfUin, StringComparison.OrdinalIgnoreCase))
            {
                return new Dictionary<string, object>
                {
                    { "error", "当前 QCE 登录账号已切换（弹窗打开时为 " + cleanExplicit + "，当前为 " + liveSelfUin + "），请刷新群/好友列表后再保存。" }
                };
            }
            var stateAll = LoadQceExportStateAll();
            string effectiveSelfUin = ResolveEffectiveSelfUin(apiUp, liveSelfUin, cleanExplicit, stateAll);

            string savedQceDir;
            lock (_configLock)
            {
                if (newQceDir != null) _config.qce_dir = newQceDir;
                if (body.ContainsKey("export_dir")) { string ed = GetBodyStr(body, "export_dir", "").Trim(); if (ed.Length > 0) _config.qce_export_dir = ed; }

                QceAccountConfig acct = null;
                if (!string.IsNullOrEmpty(effectiveSelfUin))
                {
                    if (_config.qce_accounts == null) _config.qce_accounts = new Dictionary<string, QceAccountConfig>();
                    if (!_config.qce_accounts.TryGetValue(effectiveSelfUin, out acct) || acct == null)
                    {
                        acct = CloneAccountConfig(GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll));
                        _config.qce_accounts[effectiveSelfUin] = acct;
                    }
                }

                if (body.ContainsKey("groups"))
                {
                    var groups = new List<string>();
                    var arr = JGet(body, "groups") as IList;
                    if (arr != null) foreach (object o in arr) { string s = ToInvariantString(o); if (PureQqRe.IsMatch(s) && !groups.Contains(s)) groups.Add(s); }
                    if (acct != null) { acct.groups = groups; acct.groups_set = true; }
                    else { _config.qce_export_groups = groups; _config.qce_groups_set = true; }
                }
                if (body.ContainsKey("qce_include_friends") || body.ContainsKey("include_friends"))
                {
                    bool inc = GetBodyBool(body, body.ContainsKey("qce_include_friends") ? "qce_include_friends" : "include_friends", false);
                    if (acct != null) acct.include_friends = inc; else _config.qce_include_friends = inc;
                }
                if (body.ContainsKey("friends"))
                {
                    var friends = new List<string>();
                    var farr = JGet(body, "friends") as IList;
                    if (farr != null) foreach (object o in farr) { string s = ToInvariantString(o).Trim(); if (s.Length > 0 && !friends.Contains(s)) friends.Add(s); }
                    if (acct != null) acct.friends = friends; else _config.qce_export_friends = friends;
                }
                if (body.ContainsKey("new_group_days"))
                {
                    int nd = Math.Max(0, GetBodyInt(body, "new_group_days", 30));
                    if (acct != null) acct.new_group_days = nd; else _config.qce_new_group_days = nd;
                }
                if (body.ContainsKey("quick_login_uin"))
                {
                    string qUin = GetBodyStr(body, "quick_login_uin", "").Trim();
                    if (acct != null) acct.quick_login_uin = qUin; else _config.qce_quick_login_uin = qUin;
                }
                if (acct != null && (apiUp || string.IsNullOrEmpty(cleanExplicit) || effectiveSelfUin == stateAll.LastSelfUin))
                    MirrorAccountConfigToTopLevel(acct);
                if (body.ContainsKey("auto_close")) _config.qce_auto_close = GetBodyBool(body, "auto_close", false);
                if (body.ContainsKey("auto_control")) _config.qce_auto_control = GetBodyBool(body, "auto_control", false);
                SaveConfig();
                savedQceDir = _config.qce_dir ?? "";
            }
            var info = DetectQce(savedQceDir);
            return new Dictionary<string, object> { { "ok", true }, { "edition", info.Edition }, { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts }, { "self_uin", effectiveSelfUin } };
        }

        // ---------- 一键更新：（必要时启动 QCE）→ 按群/好友分块导出新消息 → 即时同步 →（可选）关闭 ----------
        private static Dictionary<string, object> StartQceUpdate(bool closeQq, bool keepQq, List<string> groups, List<string> friends = null, string mode = "", string explicitAccountUin = "", string quickLoginUin = "", string expectedAccountUin = "", long recleanseStartOpt = 0, int recleanseDaysOpt = 0, bool useNewGroupDaysForRecleanse = false)
        {
            lock (_qceJobLock) { if (_qceJob.Running) return new Dictionary<string, object> { { "error", "已有一个更新任务在进行中" } }; }
            string qceDirectory;
            lock (_configLock) { qceDirectory = _config.qce_dir ?? ""; }
            var info = DetectQce(qceDirectory);
            if (!info.Exists || info.Edition == "unknown") return new Dictionary<string, object> { { "error", "请先在「QCE 设置」里选择有效的 QCE 目录" } };
            string normMode = (mode ?? "").Trim().ToLowerInvariant();
            bool isBackfill = normMode == "backfill";
            bool isRecleanse = normMode == "recleanse";
            bool semiAuto = normMode == "incremental" || isBackfill || isRecleanse;

            bool dummyOnline; string liveSelfUin, dummyNick;
            bool apiUp = TryProbeQceAccount(1500, out dummyOnline, out liveSelfUin, out dummyNick);
            var stateAll = LoadQceExportStateAll();
            string cleanExplicit = PureQqRe.IsMatch((explicitAccountUin ?? "").Trim()) ? explicitAccountUin.Trim() : "";
            string cleanExpected = PureQqRe.IsMatch((expectedAccountUin ?? "").Trim()) ? expectedAccountUin.Trim() : "";
            if (apiUp && !string.IsNullOrEmpty(liveSelfUin) && !string.IsNullOrEmpty(cleanExplicit) &&
                !string.Equals(cleanExplicit, liveSelfUin, StringComparison.OrdinalIgnoreCase))
            {
                return new Dictionary<string, object>
                {
                    { "error", "当前 QCE 登录账号已切换（请求针对 " + cleanExplicit + "，当前为 " + liveSelfUin + "），请刷新后再开始更新。" }
                };
            }
            string effectiveSelfUin = ResolveEffectiveSelfUin(apiUp, liveSelfUin, cleanExplicit, stateAll);
            if (!string.IsNullOrEmpty(cleanExpected))
            {
                string observedUin = apiUp && !string.IsNullOrEmpty(liveSelfUin) ? liveSelfUin : effectiveSelfUin;
                if (!string.IsNullOrEmpty(observedUin) && !string.Equals(cleanExpected, observedUin, StringComparison.OrdinalIgnoreCase))
                    return new Dictionary<string, object> { { "error", "当前 QCE 登录账号已切换（请求针对 " + cleanExpected + "，当前为 " + observedUin + "），请刷新后再开始更新。" } };
            }
            var acctCfg = GetEffectiveQceAccountConfig(effectiveSelfUin, stateAll);

            bool hasExplicit = (groups != null && groups.Count > 0) || (friends != null && friends.Count > 0);
            var targetGroups = hasExplicit ? (groups ?? new List<string>()) : DefaultQceExportGroupsForAccount(effectiveSelfUin, acctCfg, stateAll, null);
            var targetFriends = hasExplicit ? (friends ?? new List<string>()) : (acctCfg.include_friends ? new List<string>(acctCfg.friends ?? new List<string>()) : new List<string>());

            var targets = new List<QceTarget>();
            foreach (string g in targetGroups)
                if (!string.IsNullOrEmpty(g)) targets.Add(new QceTarget { IsFriend = false, ConfigKey = g, StateKey = g, PeerUid = g, PeerUin = g, Name = g });
            foreach (string f in targetFriends)
                if (!string.IsNullOrEmpty(f)) targets.Add(new QceTarget { IsFriend = true, ConfigKey = f, StateKey = f, PeerUid = f, PeerUin = f, Name = f });

            if (!apiUp)
            {
                var procs = ScanQqProcesses();
                if (procs.Injected.Count == 0 && procs.Plain.Count > 0 && !closeQq && !keepQq)
                    return new Dictionary<string, object> { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", procs.Plain.Count } };
            }
            else
            {
                if (targets.Count == 0)
                    return new Dictionary<string, object> { { "error", acctCfg.include_friends ? "还没有要导出的群或好友：请在「QCE 设置」里勾选" : "还没有要导出的群：请在「QCE 设置」里勾选" } };

                if (isBackfill)
                {
                    targets = targets.Where(t =>
                    {
                        if (!t.IsFriend)
                            return string.IsNullOrEmpty(effectiveSelfUin)
                                ? true
                                : NeedsQceBackfill(LookupGroupCheckpoint(stateAll, effectiveSelfUin, t.ConfigKey));
                        if (string.IsNullOrEmpty(effectiveSelfUin)) return true;
                        return NeedsQceBackfill(LookupFriendCheckpoint(stateAll, effectiveSelfUin, t.ConfigKey, t.PeerUid));
                    }).ToList();
                    if (targets.Count == 0)
                        return new Dictionary<string, object> { { "error", "没有需要补拉的缺失或断层会话" } };
                }
            }
            var job = new QceJob { Running = true, Phase = apiUp ? "exporting" : "starting", StartedAt = UnixNow(), Total = targets.Count, Message = apiUp ? "准备导出…" : "正在启动 QCE…" };
            lock (_qceJobLock)
            {
                if (_qceJob.Running) return new Dictionary<string, object> { { "error", "已有一个更新任务在进行中" } };
                _qceJob = job;
            }
            string resolvedQuickLogin = PureQqRe.IsMatch((quickLoginUin ?? "").Trim()) ? quickLoginUin.Trim() : (acctCfg.quick_login_uin ?? "");
            var th = new Thread(() => RunQceUpdate(job, info, !apiUp, closeQq, keepQq, targets, isBackfill, semiAuto, hasExplicit, resolvedQuickLogin, isRecleanse, cleanExpected, recleanseStartOpt, recleanseDaysOpt, useNewGroupDaysForRecleanse)) { IsBackground = true, Name = "QceUpdate" };
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "groups", targets.Count }, { "starting", !apiUp } };
        }

        private static long UnixNow() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        private static void SetJob(QceJob job, string phase, string message)
        {
            lock (_qceJobLock) { if (phase != null) job.Phase = phase; if (message != null) job.Message = message; }
        }

        private static void RunQceUpdate(QceJob job, QceInfo info, bool needStart, bool closeQq, bool keepQq, List<QceTarget> targets, bool isBackfill, bool semiAuto, bool hasExplicit = false, string quickLoginUin = "", bool isRecleanse = false, string expectedAccountUin = "", long recleanseStartOpt = 0, int recleanseDaysOpt = 0, bool useNewGroupDaysForRecleanse = false)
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

                bool activeOnline; string activeSelfUin, activeNick;
                TryProbeQceAccount(1500, out activeOnline, out activeSelfUin, out activeNick);
                if (!string.IsNullOrEmpty(expectedAccountUin) && !string.IsNullOrEmpty(activeSelfUin) &&
                    !string.Equals(expectedAccountUin, activeSelfUin, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("QCE 当前登录账号已切换为 " + activeSelfUin + "（与预期账号 " + expectedAccountUin + " 不符），已中止。");
                var state = LoadQceExportStateAll();
                bool fromLegacyTopLevel;
                var activeCfg = GetEffectiveQceAccountConfig(activeSelfUin, state, false, out fromLegacyTopLevel);

                var qceGroups = new Dictionary<string, string>();
                bool needGroupList = needStart || targets.Any(t => !t.IsFriend) || !string.IsNullOrEmpty(activeSelfUin);
                if (needGroupList)
                {
                    SetJob(job, "exporting", "正在读取群列表…");
                    try { foreach (var kv in FetchQceGroups()) qceGroups[kv.Key] = FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key); }
                    catch (Exception ex) { LogWarn("获取 QCE 群列表失败，按已知群名导出：" + ex.Message); }
                }
                var qceFriends = new List<QceFriendInfo>();
                bool needFriendList = targets.Any(t => t.IsFriend) || (needStart && !hasExplicit && activeCfg.include_friends);
                if (needFriendList)
                {
                    SetJob(job, "exporting", "正在读取好友列表…");
                    try { qceFriends = FetchQceFriends(); }
                    catch (Exception ex) { LogWarn("获取 QCE 好友列表失败，按已知信息导出：" + ex.Message); }
                }

                if (!string.IsNullOrEmpty(activeSelfUin))
                    state = ClaimUnclaimedAndMergeAliases(activeSelfUin, qceGroups.Count > 0 ? (ICollection<string>)qceGroups.Keys : null, qceFriends.Count > 0 ? qceFriends : null);

                if (!hasExplicit && !string.IsNullOrEmpty(activeSelfUin) && (needStart || (fromLegacyTopLevel && qceGroups.Count > 0)))
                {
                    activeCfg = GetEffectiveQceAccountConfig(activeSelfUin, state, false, out fromLegacyTopLevel);
                    var rGroups = DefaultQceExportGroupsForAccount(activeSelfUin, activeCfg, state, qceGroups.Count > 0 ? (ICollection<string>)qceGroups.Keys : null, fromLegacyTopLevel);
                    var rFriends = activeCfg.include_friends ? new List<string>(activeCfg.friends ?? new List<string>()) : new List<string>();
                    var resolvedTargets = new List<QceTarget>();
                    foreach (string g in rGroups)
                        if (!string.IsNullOrEmpty(g)) resolvedTargets.Add(new QceTarget { IsFriend = false, ConfigKey = g, StateKey = g, PeerUid = g, PeerUin = g, Name = g });
                    foreach (string f in rFriends)
                        if (!string.IsNullOrEmpty(f)) resolvedTargets.Add(new QceTarget { IsFriend = true, ConfigKey = f, StateKey = f, PeerUid = f, PeerUin = f, Name = f });
                    if (isBackfill)
                    {
                        resolvedTargets = resolvedTargets.Where(t =>
                            !t.IsFriend
                                ? NeedsQceBackfill(LookupGroupCheckpoint(state, activeSelfUin, t.ConfigKey))
                                : NeedsQceBackfill(LookupFriendCheckpoint(state, activeSelfUin, t.ConfigKey, t.PeerUid))).ToList();
                    }
                    if (resolvedTargets.Count == 0)
                        throw new Exception(isBackfill ? "没有需要补拉的缺失或断层会话" : (activeCfg.include_friends ? "还没有要导出的群或好友：请在「QCE 设置」里勾选" : "还没有要导出的群：请在「QCE 设置」里勾选"));
                    targets = resolvedTargets;
                    lock (_qceJobLock) { job.Total = targets.Count; }
                }
                else if (targets.Count == 0)
                {
                    throw new Exception(isBackfill ? "没有需要补拉的缺失或断层会话" : (activeCfg.include_friends ? "还没有要导出的群或好友：请在「QCE 设置」里勾选" : "还没有要导出的群：请在「QCE 设置」里勾选"));
                }

                string outDir;
                lock (_configLock) { outDir = (_config.qce_export_dir ?? "").Trim(); }
                if (string.IsNullOrEmpty(outDir)) outDir = DefaultQceExportsDir;

                BeginQceQqMapBatch();
                bool deferRecleanseRebuild = isRecleanse && targets.Count > 1;
                bool recleanseCommittedAny = false;
                bool recleanseRebuildFailed = false;
                try
                {
                    foreach (var target in targets)
                    {
                        if (job.Cancel) break;
                        string switchedTargetUin;
                        if (!VerifyQceActiveAccountUnchanged(activeSelfUin, out switchedTargetUin))
                        {
                            var swRes = new Dictionary<string, object> { { "code", target.ConfigKey }, { "name", target.DisplayName }, { "status", "failed" }, { "error", "导出过程中 QCE 登录账号已切换为 " + switchedTargetUin + "，已中止" } };
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(swRes); }
                            break;
                        }
                        if (!target.IsFriend)
                        {
                            if (qceGroups.ContainsKey(target.ConfigKey)) target.Name = qceGroups[target.ConfigKey];
                            else lock (_srcLock) { long g; GroupInfo gi; if (long.TryParse(target.ConfigKey, out g) && _groups.TryGetValue(g, out gi) && gi.Name.Length > 0) target.Name = gi.Name; }
                        }
                        else
                        {
                            var matched = qceFriends.FirstOrDefault(fi =>
                                string.Equals(fi.Uin, target.ConfigKey, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fi.Uid, target.ConfigKey, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fi.Key, target.ConfigKey, StringComparison.OrdinalIgnoreCase));
                            string peerKey = target.ConfigKey;
                            if (matched != null)
                            {
                                target.PeerUid = matched.Uid;
                                target.PeerUin = matched.Uin;
                                target.Name = matched.Name;
                                peerKey = matched.Key;
                            }
                            target.StateKey = peerKey;
                            if (isBackfill && needStart)
                            {
                                var friendSt = LookupFriendCheckpoint(state, activeSelfUin, peerKey, target.ConfigKey, target.PeerUid);
                                if (!NeedsQceBackfill(friendSt))
                                {
                                    lock (_qceJobLock) { job.Total = Math.Max(0, job.Total - 1); }
                                    continue;
                                }
                            }
                        }

                        lock (_qceJobLock) { job.Current = target.DisplayName; job.Message = "正在导出「" + target.DisplayName + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）"; }
                        var result = new Dictionary<string, object> { { "code", target.ConfigKey }, { "name", target.DisplayName } };
                        if (!target.IsFriend && qceGroups.Count > 0 && !qceGroups.ContainsKey(target.ConfigKey))
                        {
                            result["status"] = "unavailable"; result["error"] = "QQ 群列表里没有这个群（可能已退群）";
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                            continue;
                        }
                        if (target.IsFriend && qceFriends.Count > 0 && qceFriends.All(fi =>
                            !string.Equals(fi.Uin, target.ConfigKey, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(fi.Uid, target.ConfigKey, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(fi.Key, target.ConfigKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            result["status"] = "unavailable"; result["error"] = "好友列表里没有这个好友";
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                            continue;
                        }

                        try
                        {
                            if (ExportTargetReverseChunked(job, target, activeSelfUin, outDir, state, activeCfg.new_group_days, isBackfill, result, isRecleanse, deferRecleanseRebuild, recleanseStartOpt, recleanseDaysOpt, useNewGroupDaysForRecleanse))
                                recleanseCommittedAny = true;
                        }
                        catch (Exception ex)
                        {
                            result["status"] = "failed"; result["error"] = ex.Message;
                            LogWarn("QCE 导出「" + target.DisplayName + "」失败：" + ex.Message);
                            lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        }
                        if (!job.Cancel && !_devMode) Thread.Sleep(300);
                    }
                }
                finally
                {
                    EndQceQqMapBatch();
                    if (deferRecleanseRebuild && recleanseCommittedAny)
                    {
                        if (!FinalizeDeferredRecleanseRebuild())
                        {
                            recleanseRebuildFailed = true;
                            lock (_qceJobLock) { job.Failed++; }
                        }
                    }
                }

                FlushDirectoriesIfDirty(true);

                SetJob(job, "syncing", isRecleanse ? (recleanseRebuildFailed ? "事务重洗已提交，但重建映射表失败…" : "已完成事务重洗并重建映射…") : "正在把新导出的记录同步进来源档案…");
                if (job.Done > 0 && !isRecleanse) Thread.Sleep(_devMode ? 200 : 1600);
                var sr = isRecleanse ? new Dictionary<string, object> { { "files", 0 } } : SyncQceExportDir(true);
                string syncText = ToInvariantString(JGet(sr, "files")) == "0" ? "" : "，同步 " + ToInvariantString(JGet(sr, "files")) + " 个文件";

                bool autoCloseCfg;
                lock (_configLock) { autoCloseCfg = _config.qce_auto_close; }
                bool shouldAutoClose = autoCloseCfg || (semiAuto && job.StartedQce);
                if (shouldAutoClose && job.StartedQce && !job.Cancel)
                {
                    SetJob(job, "closing", "正在关闭 QCE…");
                    StopQce(true);
                }
                string summary = string.Format("一键更新完成：{0} 个会话导出成功{1}，共 {2} 条新消息{3}（{4:F0} 秒）", job.Done, job.Failed > 0 ? "、" + job.Failed + " 个失败" : "", job.Messages, syncText, sw.Elapsed.TotalSeconds);
                if (job.Cancel) summary = "已取消一键更新（已完成 " + job.Done + " 个会话）";
                if (recleanseRebuildFailed)
                    summary += "；批量重洗后重建 QQ 映射表失败";
                lock (_qceJobLock)
                {
                    job.Phase = recleanseRebuildFailed ? "error" : "done";
                    job.Message = summary;
                }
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

        private sealed class ChunkRunProgress
        {
            public long EarliestDone;
            public long LatestDone;
            public long EarliestSeq;
            public long LatestSeq;
            public long LastExport;
            public long PendingGapStart;
            public long PendingGapEnd;
            public long PendingTailEnd;
            public long ActiveWindowStart;
            public long ContiguousBase;
            public bool GapPriorComplete;
            public bool GapClearedThisRun;
            public string SelfUin = "";
            public string ActiveMidRunError = "";
            public int TotalMsgs;
            public int SessionMsgs;
            public int ChunksSucceeded;
            public string LastFile = "";
            public bool HitNoMoreFloor;
            public bool HitWindowNoMore;
            public bool HadFailure;
            public string LastStatus = "";
            public string FatalErr = "";
            public string PauseNote = "";
            public bool HasPendingGap { get { return PendingGapEnd > 0 && PendingGapEnd > PendingGapStart; } }
        }

        private static void ApplyTargetCheckpointEntry(QceExportStateData targetState, QceTarget target, ChunkRunProgress cp, Dictionary<string, object> entry)
        {
            if (targetState == null) return;
            var map = target.IsFriend ? targetState.GetFriendsMap(cp.SelfUin, true) : targetState.GetGroupsMap(cp.SelfUin, true);
            if (target.IsFriend)
            {
                foreach (string alias in new[] { target.ConfigKey, target.PeerUid, target.PeerUin, !string.IsNullOrEmpty(cp.SelfUin) ? cp.SelfUin + ":" + target.StateKey : "", !string.IsNullOrEmpty(cp.SelfUin) ? cp.SelfUin + ":" + target.PeerUid : "" })
                {
                    if (!string.IsNullOrEmpty(alias) && !string.Equals(alias, target.StateKey, StringComparison.OrdinalIgnoreCase))
                        map.Remove(alias);
                }
            }
            map[target.StateKey] = entry;
            if (!string.IsNullOrEmpty(cp.SelfUin))
                targetState.LastSelfUin = cp.SelfUin;
        }

        private static void SaveTargetCheckpoint(QceExportStateData state, QceTarget target, ChunkRunProgress cp, bool historyComplete, string lastError)
        {
            lock (_qceStateLock)
            {
                var freshState = LoadQceExportStateAll();
                bool hasGap = cp.HasPendingGap;
                bool verifiedComplete = !hasGap && historyComplete;
                var entry = new Dictionary<string, object>
                {
                    { "name", target.Name },
                    { "earliest_done", cp.EarliestDone },
                    { "latest_done", cp.LatestDone },
                    { "last_end", cp.LatestDone },
                    { "history_complete", verifiedComplete },
                    { "history_complete_verified", verifiedComplete },
                    { "last_error", lastError ?? "" },
                    { "last_export", cp.LastExport },
                    { "messages", cp.TotalMsgs },
                    { "file", cp.LastFile ?? "" }
                };
                if (!string.IsNullOrEmpty(cp.SelfUin))
                    entry["self_uin"] = cp.SelfUin;
                if (cp.EarliestSeq > 0)
                    entry["earliest_seq"] = cp.EarliestSeq;
                if (cp.LatestSeq > 0)
                    entry["latest_seq"] = cp.LatestSeq;
                if (target.IsFriend)
                {
                    if (!string.IsNullOrEmpty(target.PeerUid)) entry["uid"] = target.PeerUid;
                    if (!string.IsNullOrEmpty(target.PeerUin)) entry["uin"] = target.PeerUin;
                }
                if (hasGap)
                {
                    entry["pending_gap_start"] = cp.PendingGapStart;
                    entry["pending_gap_end"] = cp.PendingGapEnd;
                    entry["pending_tail_end"] = cp.PendingTailEnd;
                    entry["gap_prior_complete"] = cp.GapPriorComplete;
                }
                ApplyTargetCheckpointEntry(freshState, target, cp, entry);
                if (state != null && !ReferenceEquals(state, freshState))
                    ApplyTargetCheckpointEntry(state, target, cp, new Dictionary<string, object>(entry, StringComparer.Ordinal));
                SaveQceExportStateLocked(freshState);
            }
        }

        private static void ClearPendingGapAndPromoteTail(ChunkRunProgress cp)
        {
            if (!cp.HasPendingGap) return;
            long promoted = Math.Max(cp.LatestDone, cp.PendingTailEnd);
            if (promoted > cp.LatestDone) cp.LatestDone = promoted;
            cp.PendingGapStart = 0;
            cp.PendingGapEnd = 0;
            cp.PendingTailEnd = 0;
            cp.GapClearedThisRun = true;
        }

        private static bool ExportTargetReverseChunked(QceJob job, QceTarget target, string activeSelfUin, string outDir, QceExportStateData state,
            int newGroupDays, bool isBackfill, Dictionary<string, object> result, bool isRecleanse = false, bool deferRecleanseRebuild = false,
            long recleanseStartOpt = 0, int recleanseDaysOpt = 0, bool useNewGroupDaysForRecleanse = false)
        {
            Dictionary<string, object> st = null;
            if (target.IsFriend)
                st = LookupFriendCheckpoint(state, activeSelfUin, target.ConfigKey, target.PeerUin, target.PeerUid);
            else
                st = LookupGroupCheckpoint(state, activeSelfUin, target.StateKey);

            long prevEarliest = GetStateLong(st, "earliest_done", 0);
            long prevLatest = GetStateLatestDone(st);
            bool prevComplete = GetStateBool(st, "history_complete", false) && GetStateBool(st, "history_complete_verified", false);
            string prevError = JStr(st, "last_error");
            long prevGapStart = GetStateLong(st, "pending_gap_start", 0);
            long prevGapEnd = GetStateLong(st, "pending_gap_end", 0);
            long prevTailEnd = GetStateLong(st, "pending_tail_end", 0);
            bool hasPrevGap = prevGapEnd > 0 && prevGapEnd > prevGapStart;
            if (hasPrevGap && prevTailEnd < prevGapEnd) prevTailEnd = prevGapEnd;
            long now = UnixNow();

            if (isRecleanse)
            {
                long recleanseStart = 0;
                if (recleanseStartOpt > 0)
                    recleanseStart = Math.Min(recleanseStartOpt, now);
                else if (recleanseDaysOpt > 0)
                    recleanseStart = Math.Max(1, now - (long)recleanseDaysOpt * 86400L);
                else if (useNewGroupDaysForRecleanse && newGroupDays > 0)
                    recleanseStart = Math.Max(1, now - (long)newGroupDays * 86400L);
                bool isWindowedRecleanse = recleanseStart > 0;

                var rcp = new ChunkRunProgress
                {
                    SelfUin = activeSelfUin ?? "",
                    LastFile = ""
                };
                var staging = new RecleanseStaging
                {
                    IsGroup = !target.IsFriend,
                    GroupName = target.Name ?? "",
                    IsFullRange = !isWindowedRecleanse,
                    RangeStart = recleanseStart,
                    RangeEnd = now
                };
                if (!target.IsFriend)
                {
                    long g;
                    if (long.TryParse(target.PeerUid, out g) && g > 0) staging.Group = g;
                }
                else
                {
                    string rawUin = FirstNonEmpty(target.PeerUin, PureQqRe.IsMatch(target.ConfigKey) ? target.ConfigKey : "");
                    long p;
                    if (long.TryParse(rawUin, out p) && p >= 2) staging.Group = -p;
                    else if (!string.IsNullOrEmpty(target.PeerUid)) staging.Group = DmPeerHashId(target.PeerUid);
                }
                long su;
                if (!string.IsNullOrEmpty(activeSelfUin) && long.TryParse(activeSelfUin.Trim(), out su) && su > 0) staging.SelfUin = su;

                result["range_from"] = isWindowedRecleanse
                    ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(recleanseStart).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "起（重洗）"
                    : "全部历史（重洗）";
                RunReverseChunkWindow(job, target, outDir, state, rcp, recleanseStart, now, staging);
                result["messages"] = rcp.SessionMsgs;
                result["file"] = rcp.LastFile;

                if (job.Cancel)
                {
                    result["status"] = rcp.LastStatus.Length > 0 ? rcp.LastStatus : "cancelled";
                    lock (_qceJobLock) { job.Messages += rcp.SessionMsgs; job.Results.Add(result); }
                    return false;
                }
                if (rcp.HadFailure)
                {
                    result["status"] = "failed";
                    result["error"] = rcp.FatalErr;
                    lock (_qceJobLock) { job.Failed++; job.Messages += rcp.SessionMsgs; job.Results.Add(result); }
                    return false;
                }

                if (isWindowedRecleanse)
                {
                    staging.IsFullRange = false;
                    staging.RangeStart = !rcp.HasPendingGap
                        ? (rcp.EarliestDone > 0 ? Math.Min(recleanseStart, rcp.EarliestDone) : recleanseStart)
                        : (rcp.EarliestDone > 0 ? rcp.EarliestDone : staging.RangeEnd);
                }
                else
                {
                    staging.IsFullRange = rcp.HitNoMoreFloor && !rcp.HasPendingGap;
                    if (!staging.IsFullRange)
                        staging.RangeStart = rcp.EarliestDone > 0 ? rcp.EarliestDone : staging.RangeEnd;
                }

                string switchedBeforeRecleanse;
                if (!VerifyQceActiveAccountUnchanged(activeSelfUin, out switchedBeforeRecleanse))
                {
                    result["status"] = "failed";
                    result["error"] = "重洗提交前 QCE 登录账号已切换为 " + switchedBeforeRecleanse + "，已中止";
                    lock (_qceJobLock) { job.Failed++; job.Messages += rcp.SessionMsgs; job.Results.Add(result); }
                    return false;
                }

                int replacedRows, canonicalRows, unmappedLegacyRows, changedRows;
                if (!CommitRecleansePeerTransaction(staging, activeSelfUin, out replacedRows, out canonicalRows, out unmappedLegacyRows, out changedRows, deferRecleanseRebuild))
                {
                    result["status"] = "failed";
                    result["error"] = "来源档案事务重洗提交失败";
                    lock (_qceJobLock) { job.Failed++; job.Messages += rcp.SessionMsgs; job.Results.Add(result); }
                    return false;
                }

                long prevEarliestSeq = GetStateLong(st, "earliest_seq", 0);
                long prevLatestSeq = GetStateLong(st, "latest_seq", 0);
                int prevMsgs = (int)GetStateLong(st, "messages", 0);
                rcp.LatestDone = Math.Max(Math.Max(rcp.LatestDone, now), prevLatest);
                if (isWindowedRecleanse)
                {
                    if (prevEarliest > 0 && (rcp.EarliestDone <= 0 || prevEarliest < rcp.EarliestDone))
                        rcp.EarliestDone = prevEarliest;
                    else if (rcp.EarliestDone <= 0)
                        rcp.EarliestDone = recleanseStart;
                    if (prevEarliestSeq > 0 && (rcp.EarliestSeq == 0 || prevEarliestSeq < rcp.EarliestSeq))
                        rcp.EarliestSeq = prevEarliestSeq;
                    if (prevLatestSeq > rcp.LatestSeq)
                        rcp.LatestSeq = prevLatestSeq;
                    if (prevMsgs > rcp.TotalMsgs)
                        rcp.TotalMsgs = prevMsgs;
                }
                else
                {
                    if (rcp.EarliestDone <= 0) rcp.EarliestDone = now;
                }
                rcp.LastExport = now;
                bool recleanseComplete = isWindowedRecleanse
                    ? (!rcp.HasPendingGap && prevComplete)
                    : (!rcp.HasPendingGap && rcp.HitNoMoreFloor);
                SaveTargetCheckpoint(state, target, rcp, recleanseComplete, recleanseComplete ? "" : rcp.PauseNote);

                result["status"] = "completed";
                result["replaced_rows"] = replacedRows;
                result["canonical_rows"] = canonicalRows;
                result["unmapped_legacy_rows"] = unmappedLegacyRows;
                result["changed_rows"] = changedRows;
                lock (_qceJobLock)
                {
                    job.Done++;
                    job.Messages += rcp.SessionMsgs;
                    job.ReplacedRows += replacedRows;
                    job.CanonicalRows += canonicalRows;
                    job.UnmappedLegacyRows += unmappedLegacyRows;
                    job.Results.Add(result);
                }
                return true;
            }

            var cp = new ChunkRunProgress
            {
                EarliestDone = prevEarliest,
                LatestDone = prevLatest,
                EarliestSeq = GetStateLong(st, "earliest_seq", 0),
                LatestSeq = GetStateLong(st, "latest_seq", 0),
                LastExport = GetStateLong(st, "last_export", 0),
                PendingGapStart = hasPrevGap ? prevGapStart : 0,
                PendingGapEnd = hasPrevGap ? prevGapEnd : 0,
                PendingTailEnd = hasPrevGap ? prevTailEnd : 0,
                GapPriorComplete = hasPrevGap ? GetStateBool(st, "gap_prior_complete", false) : prevComplete,
                SelfUin = activeSelfUin ?? "",
                ActiveMidRunError = prevComplete ? "" : prevError,
                TotalMsgs = GetStateInt(st, "messages", 0),
                LastFile = JStr(st, "file")
            };

            Func<long, string> formatRangeFrom = s => s > 0
                ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "全部历史";

            bool willMarkComplete = false;
            if (isBackfill)
            {
                long desiredFloor = 0;
                result["range_from"] = formatRangeFrom(desiredFloor);
                if (prevLatest == 0)
                {
                    cp.ContiguousBase = 0;
                    cp.ActiveWindowStart = desiredFloor;
                    RunReverseChunkWindow(job, target, outDir, state, cp, desiredFloor, now);
                }
                else
                {
                    if (!cp.GapPriorComplete && (prevEarliest == 0 || prevEarliest > desiredFloor))
                    {
                        long oldEnd = prevEarliest == 0 ? prevLatest : prevEarliest;
                        cp.ContiguousBase = 0;
                        cp.ActiveWindowStart = desiredFloor;
                        RunReverseChunkWindow(job, target, outDir, state, cp, desiredFloor, oldEnd);
                    }
                    if (!cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                    {
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = cp.PendingGapStart;
                        bool gapCompleted = RunReverseChunkWindow(job, target, outDir, state, cp, cp.PendingGapStart, cp.PendingGapEnd);
                        if (gapCompleted && !cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                            ClearPendingGapAndPromoteTail(cp);
                    }
                    if (!cp.HadFailure && !job.Cancel && !cp.HasPendingGap && cp.LatestDone > 0 &&
                        (now - cp.LatestDone >= 600 || (cp.GapPriorComplete && !string.IsNullOrEmpty(prevError) && !cp.GapClearedThisRun)))
                    {
                        long tailStart = Math.Max(0, cp.LatestDone - 600);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = tailStart;
                        RunReverseChunkWindow(job, target, outDir, state, cp, tailStart, now);
                    }
                }
                willMarkComplete = !cp.HadFailure && !job.Cancel && !cp.HasPendingGap &&
                    (cp.GapPriorComplete || cp.HitNoMoreFloor);
            }
            else
            {
                if (prevLatest > 0)
                {
                    if (cp.HasPendingGap)
                    {
                        result["range_from"] = formatRangeFrom(cp.PendingGapStart);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = cp.PendingGapStart;
                        bool gapCompleted = RunReverseChunkWindow(job, target, outDir, state, cp, cp.PendingGapStart, cp.PendingGapEnd);
                        if (gapCompleted && !cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                            ClearPendingGapAndPromoteTail(cp);
                    }
                    if (!cp.HadFailure && !job.Cancel && !cp.HasPendingGap)
                    {
                        long start = Math.Max(0, cp.LatestDone - 600);
                        if (!result.ContainsKey("range_from")) result["range_from"] = formatRangeFrom(start);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = start;
                        if (now > start)
                            RunReverseChunkWindow(job, target, outDir, state, cp, start, now);
                    }
                    willMarkComplete = cp.GapPriorComplete && !cp.HadFailure && !job.Cancel && !cp.HasPendingGap;
                }
                else
                {
                    long start = newGroupDays > 0 ? Math.Max(0, now - newGroupDays * 86400L) : 0;
                    cp.ContiguousBase = 0;
                    cp.ActiveWindowStart = start;
                    result["range_from"] = formatRangeFrom(start);
                    RunReverseChunkWindow(job, target, outDir, state, cp, start, now);
                    willMarkComplete = !cp.HadFailure && !job.Cancel && !cp.HasPendingGap && cp.HitNoMoreFloor;
                }
            }

            result["messages"] = cp.SessionMsgs;
            result["file"] = cp.LastFile;

            if (job.Cancel)
            {
                if (cp.ChunksSucceeded > 0 || cp.GapClearedThisRun)
                {
                    bool cancelComplete = !cp.HasPendingGap && cp.GapPriorComplete;
                    string cancelErr = cancelComplete ? "" : prevError;
                    SaveTargetCheckpoint(state, target, cp, cancelComplete, cancelErr);
                }
                result["status"] = cp.LastStatus.Length > 0 ? cp.LastStatus : "cancelled";
                lock (_qceJobLock) { job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return false;
            }

            if (cp.HadFailure)
            {
                SaveTargetCheckpoint(state, target, cp, false, cp.FatalErr);
                result["status"] = "failed";
                result["error"] = cp.FatalErr;
                lock (_qceJobLock) { job.Failed++; job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return false;
            }

            if (prevLatest == 0 && cp.ChunksSucceeded == 0 && cp.HitNoMoreFloor)
            {
                cp.LatestDone = now;
                if (cp.EarliestDone == 0) cp.EarliestDone = now;
                cp.LastExport = now;
                cp.TotalMsgs = 0;
                SaveTargetCheckpoint(state, target, cp, true, "");
                result["status"] = "completed";
                lock (_qceJobLock) { job.Done++; job.Results.Add(result); }
                return false;
            }

            if (cp.ChunksSucceeded > 0 || cp.GapClearedThisRun ||
                (prevLatest > 0 && isBackfill && (cp.HitNoMoreFloor || willMarkComplete)))
            {
                string saveErr = willMarkComplete ? "" : (!string.IsNullOrEmpty(cp.PauseNote) ? cp.PauseNote : prevError);
                SaveTargetCheckpoint(state, target, cp, willMarkComplete, saveErr);
                result["status"] = "completed";
                lock (_qceJobLock) { job.Done++; job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return false;
            }

            if (cp.HitNoMoreFloor || cp.HitWindowNoMore)
            {
                result["status"] = "skipped";
                result["error"] = (cp.HitNoMoreFloor && prevLatest == 0)
                    ? "该群近期无消息或建群时间较短（QCE 返回 no any more msg）"
                    : "该会话近期无新消息";
                lock (_qceJobLock) job.Results.Add(result);
                return false;
            }

            result["status"] = "completed";
            lock (_qceJobLock) { job.Done++; job.Results.Add(result); }
            return false;
        }

        private static bool RunReverseChunkWindow(QceJob job, QceTarget target, string outDir, QceExportStateData state,
            ChunkRunProgress cp, long rangeStart, long rangeEnd, RecleanseStaging recleanseStaging = null)
        {
            const long DaySec = 86400L;
            const long MaxChunkSec = 30L * DaySec;
            const long MinHistoryEpoch = 946684800L; // 2000-01-01
            long curEnd = rangeEnd;
            long maxSpan = MaxChunkSec;
            int consecutiveEmptyChunks = 0;
            long consecutiveEmptySpan = 0;

            while (curEnd > rangeStart && !job.Cancel)
            {
                if (rangeStart == 0 && curEnd <= MinHistoryEpoch) { cp.HitNoMoreFloor = true; break; }
                string switchedPreChunk;
                if (!VerifyQceActiveAccountUnchanged(cp.SelfUin, out switchedPreChunk))
                {
                    cp.HadFailure = true;
                    cp.FatalErr = "导出过程中 QCE 登录账号已切换为 " + switchedPreChunk + "，已中止";
                    return false;
                }
                long span = rangeStart > 0 ? Math.Min(maxSpan, curEnd - rangeStart) : maxSpan;
                long chunkStart = Math.Max(rangeStart, curEnd - span);

                int msgCount; string fileName, filePath, taskErr;
                string status = RunSingleQceExport(job, target, outDir, chunkStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                {
                    Thread.Sleep(_devMode ? 50 : 5000);
                    if (!job.Cancel)
                        status = RunSingleQceExport(job, target, outDir, chunkStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                }

                cp.LastStatus = status;
                if (status == "completed" || status == "success")
                {
                    if (!CommitChunkCompletion(outDir, state, target, cp, chunkStart, curEnd, msgCount, fileName, filePath, recleanseStaging))
                        return false;
                    if (msgCount == 0)
                    {
                        consecutiveEmptyChunks++;
                        consecutiveEmptySpan += (curEnd - chunkStart);
                    }
                    else
                    {
                        consecutiveEmptyChunks = 0;
                        consecutiveEmptySpan = 0;
                    }
                    curEnd = chunkStart;
                    if (maxSpan < MaxChunkSec)
                        maxSpan = Math.Min(MaxChunkSec, maxSpan * 2);
                    if (rangeStart == 0 && consecutiveEmptyChunks >= 3 && consecutiveEmptySpan >= 90L * DaySec)
                    {
                        cp.PauseNote = "连续 90 天导出 0 条消息，已暂停回溯（未取得官方触底证据）";
                        break;
                    }
                    continue;
                }
                if (status == "cancelled" && job.Cancel) break;

                if ((status == "failed" || status == "error") && (IsQceNoMoreMsgError(taskErr) || IsQceRetryLimitError(taskErr)))
                {
                    bool outerWasRetryLimit = IsQceRetryLimitError(taskErr);
                    string outerRetryErr = outerWasRetryLimit ? taskErr : "";
                    long lastFailedSpan = curEnd - chunkStart;
                    bool splitSucceeded = false;
                    foreach (long days in new long[] { 14, 7, 1 })
                    {
                        if (job.Cancel) break;
                        long subSpan = days * DaySec;
                        if (subSpan >= lastFailedSpan) continue;
                        if (IsQceRetryLimitError(taskErr))
                        {
                            Thread.Sleep(_devMode ? 50 : 3000);
                            if (job.Cancel) break;
                        }
                        string switchedSubUin;
                        if (!VerifyQceActiveAccountUnchanged(cp.SelfUin, out switchedSubUin))
                        {
                            cp.HadFailure = true;
                            cp.FatalErr = "导出过程中 QCE 登录账号已切换为 " + switchedSubUin + "，已中止";
                            return false;
                        }
                        long subStart = Math.Max(rangeStart, curEnd - subSpan);
                        status = RunSingleQceExport(job, target, outDir, subStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                        if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                        {
                            Thread.Sleep(_devMode ? 50 : 5000);
                            if (!job.Cancel)
                                status = RunSingleQceExport(job, target, outDir, subStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                        }
                        cp.LastStatus = status;
                        if (status == "completed" || status == "success")
                        {
                            if (!CommitChunkCompletion(outDir, state, target, cp, subStart, curEnd, msgCount, fileName, filePath, recleanseStaging))
                                return false;
                            if (msgCount == 0)
                            {
                                consecutiveEmptyChunks++;
                                consecutiveEmptySpan += (curEnd - subStart);
                            }
                            else
                            {
                                consecutiveEmptyChunks = 0;
                                consecutiveEmptySpan = 0;
                            }
                            curEnd = subStart;
                            maxSpan = Math.Min(maxSpan, subSpan);
                            splitSucceeded = true;
                            break;
                        }
                        if (status == "cancelled" && job.Cancel) break;
                        if (!IsQceNoMoreMsgError(taskErr) && !IsQceRetryLimitError(taskErr))
                        {
                            cp.HadFailure = true;
                            cp.FatalErr = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                            return false;
                        }
                        lastFailedSpan = curEnd - subStart;
                    }
                    if (job.Cancel) break;
                    if (splitSucceeded)
                    {
                        if (rangeStart == 0 && consecutiveEmptyChunks >= 3 && consecutiveEmptySpan >= 90L * DaySec)
                        {
                            cp.PauseNote = "连续 90 天导出 0 条消息，已暂停回溯（未取得官方触底证据）";
                            break;
                        }
                        continue;
                    }
                    if (IsQceNoMoreMsgError(taskErr) && !outerWasRetryLimit)
                    {
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        else cp.HitWindowNoMore = true;
                        break;
                    }
                    cp.HadFailure = true;
                    string failMsg = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                    if (outerWasRetryLimit && IsQceNoMoreMsgError(taskErr) && !string.IsNullOrEmpty(outerRetryErr))
                        failMsg = outerRetryErr;
                    cp.FatalErr = failMsg;
                    break;
                }

                cp.HadFailure = true;
                cp.FatalErr = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                break;
            }
            return !cp.HadFailure && !job.Cancel && curEnd <= rangeStart;
        }

        private static bool VerifyQceActiveAccountUnchanged(string expectedSelfUin, out string actualSelfUin)
        {
            actualSelfUin = "";
            if (string.IsNullOrEmpty(expectedSelfUin)) return true;
            bool dummyOnline; string dummyNick;
            if (!TryProbeQceAccount(1500, out dummyOnline, out actualSelfUin, out dummyNick)) return true;
            if (string.IsNullOrEmpty(actualSelfUin)) return true;
            return string.Equals(expectedSelfUin, actualSelfUin, StringComparison.OrdinalIgnoreCase);
        }

        private static bool CommitChunkCompletion(string outDir, QceExportStateData state, QceTarget target, ChunkRunProgress cp,
            long chunkStart, long chunkEnd, int msgCount, string fileName, string filePath, RecleanseStaging recleanseStaging = null)
        {
            string switchedUin;
            if (!VerifyQceActiveAccountUnchanged(cp.SelfUin, out switchedUin))
            {
                cp.HadFailure = true;
                cp.FatalErr = "导出提交前 QCE 登录账号已切换为 " + switchedUin + "，已中止以避免跨账号混淆";
                return false;
            }
            string resolved = !string.IsNullOrEmpty(filePath) ? filePath : (!string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(outDir) ? Path.Combine(outDir, fileName) : "");
            if (!string.IsNullOrEmpty(resolved))
            {
                bool needValidMsgs = msgCount > 0;
                bool syncedOk = recleanseStaging != null
                    ? StageSingleQceFileForRecleanse(resolved, recleanseStaging, needValidMsgs)
                    : SyncSingleQceFile(resolved, true, needValidMsgs);
                if (!syncedOk)
                {
                    cp.HadFailure = true;
                    cp.FatalErr = "导出文件缺失或同步入库失败：" + Path.GetFileName(resolved);
                    return false;
                }
            }
            else if (msgCount > 0)
            {
                cp.HadFailure = true;
                cp.FatalErr = "QCE 返回导出完成（" + msgCount + " 条消息），但未提供导出文件路径";
                return false;
            }
            cp.ChunksSucceeded++;
            cp.SessionMsgs += msgCount;
            cp.TotalMsgs += msgCount;
            if (cp.ContiguousBase > 0)
            {
                if (chunkStart > cp.ContiguousBase)
                {
                    cp.PendingGapStart = cp.ActiveWindowStart;
                    cp.PendingGapEnd = chunkStart;
                    if (chunkEnd > cp.PendingTailEnd) cp.PendingTailEnd = chunkEnd;
                }
                else
                {
                    long promoted = Math.Max(chunkEnd, cp.PendingTailEnd);
                    if (promoted > cp.LatestDone) cp.LatestDone = promoted;
                    if (cp.HasPendingGap) cp.GapClearedThisRun = true;
                    cp.PendingGapStart = 0;
                    cp.PendingGapEnd = 0;
                    cp.PendingTailEnd = 0;
                    if (chunkStart > 0 && (cp.EarliestDone == 0 || chunkStart < cp.EarliestDone)) cp.EarliestDone = chunkStart;
                }
            }
            else
            {
                if (chunkStart > 0 && (cp.EarliestDone == 0 || chunkStart < cp.EarliestDone)) cp.EarliestDone = chunkStart;
                if (chunkEnd > cp.LatestDone && !cp.HasPendingGap) cp.LatestDone = chunkEnd;
            }
            cp.LastExport = UnixNow();
            if (!string.IsNullOrEmpty(fileName)) cp.LastFile = fileName;
            if (recleanseStaging == null)
                SaveTargetCheckpoint(state, target, cp, false, cp.ActiveMidRunError ?? "");
            return true;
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

        private static string RunSingleQceExport(QceJob job, QceTarget target, string outDir, long start, long endTime,
            out int msgCount, out string fileName, out string filePath, out string taskErr)
        {
            msgCount = 0; fileName = ""; filePath = ""; taskErr = "";
            var filter = new Dictionary<string, object> { { "endTime", endTime }, { "includeRecalled", false } };
            if (start > 0) filter["startTime"] = start;
            var options = new Dictionary<string, object>
            {
                { "batchSize", 5000 }, { "includeResourceLinks", true }, { "includeSystemMessages", false }, { "filterPureImageMessages", false },
                { "prettyFormat", true }, { "exportAsZip", false }, { "embedAvatarsAsBase64", false }, { "embedResourcesAsDataUri", false },
                { "preferGroupMemberName", true }, { "debugExport", false }
            };
            if (outDir.Length > 0) options["outputDir"] = outDir;
            var body = new Dictionary<string, object>
            {
                { "peer", new Dictionary<string, object> { { "chatType", target.IsFriend ? 1 : 2 }, { "peerUid", target.PeerUid }, { "peerUin", target.PeerUin }, { "guildId", "" } } },
                { "sessionName", target.Name }, { "format", "JSON" }, { "filter", filter }, { "options", options }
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
                filePath = JStr(td, "filePath");
                fileName = FirstNonEmpty(JStr(td, "fileName"), Path.GetFileName(filePath));
                taskErr = FirstNonEmpty(JStr(td, "error"), JStr(td, "errorMessage"),
                    JStr(JGet(td, "error") as IDictionary<string, object>, "message"));
                string prog = ToInvariantString(JGet(td, "progress")), tmsg = FirstNonEmpty(JStr(td, "message"), JStr(td, "progressMessage"));
                SetJob(job, null, "正在导出「" + target.DisplayName + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）" + (prog.Length > 0 ? " " + prog + "%" : "") + (tmsg.Length > 0 ? " · " + tmsg : ""));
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
