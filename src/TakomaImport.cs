using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace TiefseeFilterApp
{
    // === 导入到 Takoma（v1.45）：右栏「导入到 Takoma」按钮 ===
    // Takoma（https://staging.takoma.app/image/，NAI 生图网站）支持把图片粘贴进去导入（带生成参数时会问要不要导入参数）。
    // 网页不能操作别的网站的页面，所以由后台程序代劳：
    //  1. 把图片放进剪贴板（同「复制图片」：原文件 + 位图；混淆图放还原后的图）；
    //  2. 用 Windows 界面自动化在 Chrome / Edge 等 Chromium 内核浏览器的标签栏里找标题以「Image Generation - Takoma」开头的标签，
    //     切过去并把窗口提到前台；Firefox 读不到标签栏，只看窗口标题（= 当前显示的标签）；
    //     都没有就用上次找到 Takoma 的浏览器（没记录就用默认浏览器）新开，等页面加载好；
    //  3. 确认前台确实是 Takoma 页面、键盘焦点在网页里，才替用户按 Ctrl+V；确认不了就只复制，网页提示用户自己按。
    // 2026-12-08 实测（原型脚本）：Chrome / Edge 能找到并切换标签，粘贴进去的是原文件（Takoma 认出生成参数）；
    // Firefox 粘贴也是原文件，但读不到标签栏，它自己的提示框（如「设为默认浏览器」）还可能抢走焦点。
    internal static partial class Program
    {
        private const string TakomaUrl = "https://staging.takoma.app/image/";
        private const string TakomaTitlePrefix = "Image Generation - Takoma";   // 生图页的标题；没登录时会跳到首页（标题不同），不会误粘贴
        private static readonly object _takomaLock = new object();
        private static bool _takomaBusy;
        // 只在这些浏览器的窗口里找标签（Chrome_WidgetWin_1 也是 QQ / VS Code 等 Electron 程序的窗口类名，不能全找）
        private static readonly string[] TakomaChromiumBrowsers = { "chrome", "msedge", "brave", "vivaldi", "opera", "chromium", "thorium", "centbrowser", "yandex",
            "360se", "360chrome", "360chromex", "qqbrowser", "sogouexplorer", "2345explorer", "liebao", "doubao", "quark" };
        private static readonly string[] TakomaFirefoxBrowsers = { "firefox", "waterfox", "librewolf", "floorp" };

        private static class TkNative
        {
            [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
            [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
            [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
            [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
            [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
            [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
            [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
            [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
            [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
            [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        }

        private sealed class TakomaTab
        {
            public AutomationElement Tab;      // Firefox 为 null（没有标签信息，只有窗口）
            public AutomationElement Window;
            public IntPtr Hwnd;
            public int Pid;
            public string Process = "";
            public bool Selected;
            public bool Firefox;
        }

        private static string TkWindowTitle(IntPtr h)
        {
            var sb = new StringBuilder(512);
            TkNative.GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        private static bool TkIsTakomaTitle(string t) { return !string.IsNullOrEmpty(t) && t.StartsWith(TakomaTitlePrefix, StringComparison.OrdinalIgnoreCase); }

        private static string TkProcessPath(int pid)
        {
            IntPtr h = TkNative.OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return "";
            try { var sb = new StringBuilder(1024); int n = sb.Capacity; return TkNative.QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString(0, n) : ""; }
            finally { TkNative.CloseHandle(h); }
        }

        private static string TkBrowserLabel(string proc)
        {
            switch (proc)
            {
                case "chrome": return "Chrome";
                case "msedge": return "Edge";
                case "firefox": return "Firefox";
                default: return proc;
            }
        }

        /// <summary>所有浏览器窗口里标题以 Takoma 生图页开头的标签（Firefox 只能看当前标签）。</summary>
        private static List<TakomaTab> FindTakomaTabs() { return FindBrowserTabs(TkIsTakomaTitle); }

        /// <summary>所有浏览器窗口里标题符合 match 的标签（Firefox 只能看当前标签）。手机请求配对时找检索器自己的网页也用它（LanPairAsk.cs）。</summary>
        private static List<TakomaTab> FindBrowserTabs(Func<string, bool> match)
        {
            var res = new List<TakomaTab>();
            var winCond = new OrCondition(new PropertyCondition(AutomationElement.ClassNameProperty, "Chrome_WidgetWin_1"),
                                          new PropertyCondition(AutomationElement.ClassNameProperty, "MozillaWindowClass"));
            var tabCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children, winCond))
            {
                try
                {
                    int pid = w.Current.ProcessId;
                    var hwnd = new IntPtr(w.Current.NativeWindowHandle);
                    string proc;
                    try { proc = System.Diagnostics.Process.GetProcessById(pid).ProcessName.ToLowerInvariant(); } catch { continue; }
                    if (w.Current.ClassName == "MozillaWindowClass")
                    {
                        if (Array.IndexOf(TakomaFirefoxBrowsers, proc) >= 0 && match(TkWindowTitle(hwnd)))
                            res.Add(new TakomaTab { Window = w, Hwnd = hwnd, Pid = pid, Process = proc, Selected = true, Firefox = true });
                        continue;
                    }
                    if (Array.IndexOf(TakomaChromiumBrowsers, proc) < 0) continue;
                    foreach (AutomationElement t in w.FindAll(TreeScope.Descendants, tabCond))
                    {
                        if (!match(t.Current.Name)) continue;
                        bool sel = false; object p;
                        if (t.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) { try { sel = ((SelectionItemPattern)p).Current.IsSelected; } catch { } }
                        res.Add(new TakomaTab { Tab = t, Window = w, Hwnd = hwnd, Pid = pid, Process = proc, Selected = sel });
                    }
                }
                catch (ElementNotAvailableException) { }   // 窗口刚好关了
                catch (Exception ex) { LogWarn("读取浏览器标签出错：" + ex.Message); }
            }
            return res;
        }

        /// <summary>好几个 Takoma 标签时：前台窗口里的优先，其次是各窗口当前显示的那个，最后按找到的顺序。</summary>
        private static TakomaTab PickTakomaTab(List<TakomaTab> tabs)
        {
            if (tabs.Count == 0) return null;
            IntPtr fg = TkNative.GetForegroundWindow();
            TakomaTab best = null; int bestScore = -1;
            foreach (var t in tabs)
            {
                int s = (t.Hwnd == fg ? 4 : 0) + (t.Selected ? 2 : 0) + (t.Firefox ? 0 : 1);
                if (s > bestScore) { best = t; bestScore = s; }
            }
            return best;
        }

        private static void TkBringToFront(IntPtr h)
        {
            if (TkNative.IsIconic(h)) TkNative.ShowWindow(h, 9); // SW_RESTORE
            IntPtr fg = TkNative.GetForegroundWindow();
            if (fg == h) return;
            // 后台程序不能随便抢前台：临时把输入状态挂到当前前台窗口的线程上再切（用户刚在浏览器里点了按钮，前台就是浏览器）
            uint dummy, me = TkNative.GetCurrentThreadId();
            uint fgThread = fg == IntPtr.Zero ? 0 : TkNative.GetWindowThreadProcessId(fg, out dummy);
            bool attached = fgThread != 0 && fgThread != me && TkNative.AttachThreadInput(me, fgThread, true);
            try { TkNative.BringWindowToTop(h); TkNative.SetForegroundWindow(h); }
            finally { if (attached) TkNative.AttachThreadInput(me, fgThread, false); }
        }

        /// <summary>键盘焦点不在网页里（比如在地址栏）时，把焦点放到网页上。Firefox 没有这些信息，跳过。</summary>
        private static void TkEnsurePageFocus(TakomaTab t)
        {
            if (t.Firefox) return;
            try
            {
                var e = AutomationElement.FocusedElement;
                var walker = TreeWalker.ControlViewWalker;
                for (int i = 0; i < 60 && e != null; i++)
                {
                    if (e.Current.ControlType == ControlType.Document) return; // 焦点已经在网页里
                    if (e.Current.NativeWindowHandle == t.Hwnd.ToInt32()) break;
                    e = walker.GetParent(e);
                }
                var doc = t.Window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                if (doc != null) { doc.SetFocus(); Thread.Sleep(150); }
            }
            catch (Exception) { } // 拿不到焦点信息：照常粘贴，前面已经核对过前台窗口
        }

        /// <summary>前台是不是这个浏览器窗口、而且当前显示的是 Takoma 生图页（Chromium 的窗口标题 = 当前标签标题 + 浏览器名）。</summary>
        private static bool TkVerify(TakomaTab t)
        {
            return TkNative.GetForegroundWindow() == t.Hwnd && TkIsTakomaTitle(TkWindowTitle(t.Hwnd));
        }

        private static void TkSendCtrlV()
        {
            const uint KEYUP = 2;
            TkNative.keybd_event(0x11, 0, 0, UIntPtr.Zero);      // Ctrl
            TkNative.keybd_event(0x56, 0, 0, UIntPtr.Zero);      // V
            TkNative.keybd_event(0x56, 0, KEYUP, UIntPtr.Zero);
            TkNative.keybd_event(0x11, 0, KEYUP, UIntPtr.Zero);
        }

        /// <summary>新开的 Takoma 页面加载好了没有：页面里出现「生成 N 张图」/ Generate 按钮。Firefox 读不到页面内容，返回 null。</summary>
        private static bool? TkPageReady(TakomaTab t)
        {
            if (t.Firefox) return null;
            try
            {
                var doc = t.Window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                if (doc == null) return false;
                foreach (AutomationElement b in doc.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
                {
                    string n = b.Current.Name ?? "";
                    if ((n.Contains("生成") && n.Contains("张图")) || n.StartsWith("Generate", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        private static void TkOpenTakoma(out string how)
        {
            string exe = _config.takoma_browser ?? "";
            if (exe.Length > 0 && File.Exists(exe))
            {
                how = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
                System.Diagnostics.Process.Start(new ProcessStartInfo(exe, TakomaUrl) { UseShellExecute = true });
                return;
            }
            how = "默认浏览器";
            System.Diagnostics.Process.Start(new ProcessStartInfo(TakomaUrl) { UseShellExecute = true });
        }

        /// <summary>把图片放进剪贴板（同「复制图片」接口：混淆图放还原后的图）。</summary>
        private static Dictionary<string, object> TkCopyImage(ImageRecord rec)
        {
            if (rec != null && IsTomatoRecord(rec))
            {
                string rf = WriteTomatoRestoredFile(rec);
                if (rf != null) return CopyImageToClipboard(new ImageRecord { id = rec.id, path = rf, name = Path.GetFileName(rf) });
            }
            return CopyImageToClipboard(rec);
        }

        private static void TkRememberBrowser(TakomaTab t)
        {
            string exe = TkProcessPath(t.Pid);
            if (exe.Length == 0 || string.Equals(exe, _config.takoma_browser, StringComparison.OrdinalIgnoreCase)) return;
            _config.takoma_browser = exe;
            SaveConfig();
        }

        /// <summary>
        /// /api/takoma_import：返回 ok + pasted（true = 已经替用户按了 Ctrl+V）/ opened（新开了 Takoma）/ browser；
        /// pasted = false 时图片已在剪贴板里，reason 说明为什么没替用户粘贴。
        /// </summary>
        private static Dictionary<string, object> ImportToTakoma(ImageRecord rec)
        {
            if (rec == null) return new Dictionary<string, object> { { "error", "记录不存在，请刷新后重试" } };
            lock (_takomaLock)
            {
                if (_takomaBusy) return new Dictionary<string, object> { { "error", "上一张还在导入，请稍等" } };
                _takomaBusy = true;
            }
            var sw = Stopwatch.StartNew();
            try
            {
                var copy = TkCopyImage(rec);
                if (copy.ContainsKey("error")) return copy;
                Func<string, Dictionary<string, object>> copiedOnly = reason =>
                {
                    LogInfo("导入到 Takoma：只复制了图片（" + reason + "），" + rec.name);
                    return new Dictionary<string, object> { { "ok", true }, { "pasted", false }, { "reason", reason } };
                };

                TakomaTab tab = PickTakomaTab(FindTakomaTabs());
                bool opened = false;
                if (tab == null)
                {
                    string how;
                    try { TkOpenTakoma(out how); }
                    catch (Exception ex) { return copiedOnly("打不开 Takoma 网页：" + ex.Message); }
                    opened = true;
                    // 等新标签出现（最多 20 秒），再等页面加载好（最多 15 秒；Firefox 看不到页面内容，标题出现后等 4 秒）
                    var waitTab = Stopwatch.StartNew();
                    while (tab == null && waitTab.ElapsedMilliseconds < 20000) { Thread.Sleep(400); tab = PickTakomaTab(FindTakomaTabs()); }
                    if (tab == null) return copiedOnly("已用" + (how == "默认浏览器" ? how : " " + how + " ") + "打开 Takoma，但没等到生图页面（可能还在加载，或者没登录）");
                    var waitReady = Stopwatch.StartNew();
                    while (true)
                    {
                        bool? ready = TkPageReady(tab);
                        if (ready == true) break;
                        if (ready == null && waitReady.ElapsedMilliseconds >= 4000) break;
                        if (ready == false && waitReady.ElapsedMilliseconds >= 15000) break; // 认不出按钮（Takoma 改了界面）：标题对就照常粘贴，后面还会核对
                        if (!TkIsTakomaTitle(TkWindowTitle(tab.Hwnd)) && !TkIsTakomaTitle(tab.Tab != null ? SafeName(tab.Tab) : ""))
                            return copiedOnly("Takoma 打开了，但没进到生图页面（可能没登录）");
                        Thread.Sleep(300);
                    }
                }

                if (tab.Tab != null)
                {
                    object p;
                    if (tab.Tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) ((SelectionItemPattern)p).Select();
                    else if (tab.Tab.TryGetCurrentPattern(InvokePattern.Pattern, out p)) ((InvokePattern)p).Invoke();
                }
                TkBringToFront(tab.Hwnd);
                Thread.Sleep(350);
                if (!TkVerify(tab)) { Thread.Sleep(400); TkBringToFront(tab.Hwnd); Thread.Sleep(300); }
                if (!TkVerify(tab)) return copiedOnly("没能把 Takoma 切到前台");
                TkEnsurePageFocus(tab);
                if (!TkVerify(tab)) return copiedOnly("Takoma 不在前台了");   // 按键前最后核对一次，绝不粘到别的窗口
                TkSendCtrlV();
                TkRememberBrowser(tab);
                LogInfo("导入到 Takoma：" + (opened ? "新开" : "切到") + " " + TkBrowserLabel(tab.Process) + " 的 Takoma 并粘贴，" + rec.name + "（" + sw.ElapsedMilliseconds + "ms）");
                return new Dictionary<string, object> { { "ok", true }, { "pasted", true }, { "opened", opened }, { "browser", TkBrowserLabel(tab.Process) }, { "firefox", tab.Firefox } };
            }
            catch (Exception ex)
            {
                LogError("导入到 Takoma 失败", ex);
                return new Dictionary<string, object> { { "ok", true }, { "pasted", false }, { "reason", "切换浏览器时出错：" + ex.Message } };
            }
            finally { lock (_takomaLock) _takomaBusy = false; }
        }

        /// <summary>
        /// /api/takoma_focus（v1.46，左上角 Takoma 图标）：浏览器里已经开着 Takoma 生图页就切过去、把窗口提到前台；
        /// 没开就用上次找到 Takoma 的浏览器（没记录用默认浏览器）新开。和「导入到 Takoma」找标签的办法一样，只是不复制、不粘贴。
        /// </summary>
        private static Dictionary<string, object> FocusTakoma()
        {
            lock (_takomaLock)
            {
                if (_takomaBusy) return new Dictionary<string, object> { { "error", "正在切换到 Takoma，请稍等" } };
                _takomaBusy = true;
            }
            try
            {
                TakomaTab tab = PickTakomaTab(FindTakomaTabs());
                if (tab == null)
                {
                    string how;
                    TkOpenTakoma(out how);
                    LogInfo("打开 Takoma：没找到已经开着的生图页，用" + how + "新开");
                    return new Dictionary<string, object> { { "ok", true }, { "opened", true } };
                }
                if (tab.Tab != null)
                {
                    object p;
                    if (tab.Tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) ((SelectionItemPattern)p).Select();
                    else if (tab.Tab.TryGetCurrentPattern(InvokePattern.Pattern, out p)) ((InvokePattern)p).Invoke();
                }
                TkBringToFront(tab.Hwnd);
                Thread.Sleep(250);
                if (TkNative.GetForegroundWindow() != tab.Hwnd) { Thread.Sleep(300); TkBringToFront(tab.Hwnd); }
                TkRememberBrowser(tab);
                LogInfo("打开 Takoma：切到 " + TkBrowserLabel(tab.Process) + " 里已经开着的生图页");
                return new Dictionary<string, object> { { "ok", true }, { "focused", true }, { "browser", TkBrowserLabel(tab.Process) } };
            }
            catch (Exception ex)
            {
                LogError("切换到 Takoma 失败", ex);
                return new Dictionary<string, object> { { "error", "切换到 Takoma 时出错：" + ex.Message } };
            }
            finally { lock (_takomaLock) _takomaBusy = false; }
        }

        private static string SafeName(AutomationElement e)
        {
            try { return e.Current.Name ?? ""; } catch { return ""; }
        }
    }
}
