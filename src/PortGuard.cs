using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 端口绑定、监听句柄防继承、端口占用健康探测与清理提示 ===
    internal static partial class Program
    {
        private static bool _listenerNoInherit;

        /// <summary>
        /// 返回 true：已成功监听端口，继续启动。
        /// 返回 false：应直接退出（已激活健康的现有实例，或用户放弃清理）。
        /// </summary>
        private static bool AcquireListenerOrResolveConflict(string url)
        {
            while (true)
            {
                if (TryStartListener(1)) return true;

                // 端口被占：1 秒内健康响应 /api/config → 是正常运行的现有实例，激活浏览器即可
                if (ProbeHealthyInstance(Port, 1000))
                {
                    if (_openBrowserOnStart) OpenBrowser(url);
                    return false;
                }
                if (WakeUpgradingInstance()) return false; // 两份几乎同时打开：启动时查的那一次，另一份还没来得及说自己在升级数据（DbUpgrade.cs）

                // 旧实例可能正在退出、端口尚未释放：短暂重试约 2 秒
                if (TryStartListener(8)) return true;

                // 占用者是活着的本程序（正忙：刚启动在载入缓存、或正在处理大请求）：再耐心等一会儿，别急着建议结束它（审查 H2）
                if (PortOwnedByLiveApp())
                {
                    bool healthy = false;
                    for (int i = 0; i < 4 && !healthy; i++) healthy = ProbeHealthyInstance(Port, 4000);
                    if (healthy) { if (_openBrowserOnStart) OpenBrowser(url); return false; }
                    if (TryStartListener(4)) return true;
                }

                // 占用者和本程序无关（别的软件、系统保留端口）：不提议结束它，自动换一个空闲端口（v3.1，审查 B4）
                if (!PortHeldByUsOrInherited())
                {
                    int alt, busy = Port;
                    bool activated;
                    if (TryAlternativePort(out alt, out activated))
                    {
                        if (activated) { if (_openBrowserOnStart) OpenBrowser("http://127.0.0.1:" + alt); return false; }
                        LogWarn("端口 " + busy + " 被别的程序占用，已改用 " + alt);
                        return true;
                    }
                }

                // 真正的异常占用（本程序的旧实例无响应 / 端口句柄被 Tiefsee 等子进程继承）：弹窗提示 PID 并给出清理选项
                if (!PromptPortConflict()) return false;
            }
        }

        /// <summary>占用端口的是本程序、或者已经退出的进程留下的继承句柄（Tiefsee 等）：这些情况才提供「结束进程」。</summary>
        private static bool PortHeldByUsOrInherited()
        {
            int selfPid = Process.GetCurrentProcess().Id;
            foreach (int pid in NativeMethods.GetTcpOwnerPids(Port))
            {
                if (pid == selfPid) continue;
                string name = TryGetProcessName(pid);
                if (name == null) return true;   // 占用者已经退出：句柄被它启动的子进程继承了
                if (name.IndexOf("扣扣米原图检索器", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Tiefsee", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// 换端口：依次看 18743~18799。那里已经有健康的本程序（上次也换过端口）→ activated = true，激活它；能监听 → 用它。
        /// </summary>
        private static bool TryAlternativePort(out int port, out bool activated)
        {
            activated = false;
            int original = Port;
            for (int p = DefaultPort + 1; p < DefaultPort + 58; p++)
            {
                if (ProbeHealthyInstance(p, 600)) { port = p; activated = true; return true; }
                Port = p;
                if (TryStartListener(1)) { port = p; return true; }
            }
            Port = original;
            port = original;
            return false;
        }

        private static bool TryStartListener(int attempts)
        {
            for (int i = 0; i < attempts; i++)
            {
                if (i > 0) Thread.Sleep(250);
                TcpListener l = null;
                try
                {
                    l = new TcpListener(IPAddress.Loopback, Port);
                    l.Start();
                    // 彻底禁止监听套接字被任何子进程继承（防止常驻托盘的 Tiefsee.exe 持有端口句柄形成僵尸 LISTENING）
                    _listenerNoInherit = NativeMethods.DisableHandleInheritance(l.Server);
                    _listener = l;
                    return true;
                }
                catch (SocketException)
                {
                    try { if (l != null) l.Stop(); } catch { }
                }
            }
            return false;
        }

        private static bool ProbeHealthyInstance(int port, int timeoutMs) { return ReadInstanceConfig(port, timeoutMs) != null; }

        /// <summary>这个端口上如果是本程序，返回它的 /api/config；不是、没回应返回 null。</summary>
        private static string ReadInstanceConfig(int port, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/config");
                req.Method = "GET";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.KeepAlive = false;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK) return null;
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) { string s = sr.ReadToEnd(); return s.IndexOf("\"run_id\"", StringComparison.Ordinal) >= 0 ? s : null; }
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// 同一个文件夹里已经开着的那一份在哪个端口；没找到返回 0。默认端口被别的程序占用过时，它会在后面的端口上，占用的程序关掉以后再双击图标，就碰不到它了。
        /// 只问正在监听的端口：没人用的本机端口，试一次也要等半秒多，全试一遍要半分钟。
        /// </summary>
        private static int FindSameFolderInstance()
        {
            try
            {
                foreach (int p in System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).Distinct().OrderBy(x => x))
                {
                    if (p < DefaultPort || p >= DefaultPort + 58 || p == Port) continue;
                    string s = ReadInstanceConfig(p, 600); if (s == null) continue;
                    var cfg = NewJson().DeserializeObject(s) as IDictionary<string, object>;
                    if (cfg != null && string.Equals(NormDir(JStr(cfg, "app_dir")), NormDir(AppDir), StringComparison.OrdinalIgnoreCase)) return p;
                }
            }
            catch (Exception ex) { LogWarn("找已经开着的检索器失败：" + ex.Message); }
            return 0;
        }

        /// <summary>弹窗说明端口被谁占用。返回 true 表示已尝试清理、应重试绑定；false 表示退出。</summary>
        private static bool PromptPortConflict()
        {
            int selfPid = Process.GetCurrentProcess().Id;
            var owners = NativeMethods.GetTcpOwnerPids(Port);
            var killable = new List<int>();
            var sb = new StringBuilder();
            sb.AppendLine("端口 " + Port + " 已被占用，且 1 秒内没有健康响应（浏览器会一直转圈）。");
            sb.AppendLine();

            if (owners.Count == 0) sb.AppendLine("未能查到占用该端口的进程 PID。");
            foreach (int pid in owners)
            {
                if (pid == selfPid) continue;
                string name = TryGetProcessName(pid);
                if (name != null)
                {
                    sb.AppendLine("占用进程：" + name + "  (PID " + pid + ")");
                    killable.Add(pid);
                    continue;
                }
                sb.AppendLine("占用进程 PID " + pid + " 已退出，但端口句柄被它启动的子进程继承了");
                sb.AppendLine("（旧版本用 Tiefsee 打开过图片后常见）：");
                var children = NativeMethods.GetChildProcesses(pid);
                if (children.Count == 0) sb.AppendLine("  · 未找到存活的子进程。可尝试从托盘退出 Tiefsee，或注销 / 重启电脑。");
                foreach (var kv in children)
                {
                    sb.AppendLine("  · " + kv.Value + "  (PID " + kv.Key + ")");
                    killable.Add(kv.Key);
                }
            }
            sb.AppendLine();

            string title = "扣扣米原图检索器 - 端口 " + Port + " 被占用";
            var targets = killable.Distinct().ToList();
            if (targets.Count == 0)
            {
                sb.AppendLine("建议：在命令行执行  netstat -ano | findstr :" + Port + "  查看占用 PID，结束对应进程后点【重试】。");
                return ShowTopMostMessage(sb.ToString(), title, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) == DialogResult.Retry;
            }

            sb.AppendLine("点【是】：结束上述进程并重新启动扣扣米原图检索器");
            sb.AppendLine("点【否】：退出，稍后自行处理");
            sb.AppendLine();
            sb.AppendLine("手动清理命令：taskkill /f /pid " + string.Join(" /pid ", targets.Select(p => p.ToString()).ToArray()));
            if (ShowTopMostMessage(sb.ToString(), title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;

            var failed = new List<string>();
            foreach (int pid in targets)
            {
                try { using (var p = Process.GetProcessById(pid)) { p.Kill(); p.WaitForExit(3000); } }
                catch (ArgumentException) { } // 已经退出
                catch (Exception ex) { failed.Add("PID " + pid + "：" + ex.Message); }
            }
            if (failed.Count > 0)
                ShowTopMostMessage("以下进程无法结束（可能需要管理员权限）：\n" + string.Join("\n", failed.ToArray()), title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Thread.Sleep(500);
            return true;
        }

        private static bool PortOwnedByLiveApp()
        {
            int selfPid = Process.GetCurrentProcess().Id;
            foreach (int pid in NativeMethods.GetTcpOwnerPids(Port))
            {
                if (pid == selfPid) continue;
                string name = TryGetProcessName(pid);
                if (name == null) continue;
                if (name.IndexOf("扣扣米原图检索器", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Tiefsee筛选器", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static string TryGetProcessName(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.ProcessName + ".exe"; }
            catch (ArgumentException) { return null; }     // 进程不存在
            catch { return "PID " + pid; }                  // 存在但无权限读取
        }

        private static DialogResult ShowTopMostMessage(string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            using (var owner = new Form())
            {
                owner.TopMost = true;
                owner.ShowInTaskbar = false;
                owner.StartPosition = FormStartPosition.Manual;
                owner.Location = new Point(-32000, -32000);
                owner.Size = new Size(1, 1);
                owner.Show();
                owner.Activate();
                return MessageBox.Show(owner, text, title, buttons, icon);
            }
        }
    }
}
