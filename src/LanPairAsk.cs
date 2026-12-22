using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Automation;

namespace TiefseeFilterApp
{
    // 手机 App「连接电脑」时点了这台电脑：把检索器的网页切到前台，在网页里弹出 6 位配对码（不用自己去「手机」→「手机访问…」里找）。
    // · 开着的检索器网页都在等 /api/lan/ask_wait（本机端口，长轮询），收到后弹出配对码，并把标签页标题改成「📱 手机请求配对 · …」；
    //   电脑在浏览器的标签里找这个标题，选中它、把浏览器窗口切到前台（找标签的办法和「导入到 Takoma」同一套，TakomaImport.cs）。
    // · 一个检索器网页都没开（或者找不到那个标签）：用默认浏览器打开 /?lan=ask，网页一打开就显示配对码。
    // · 配对码只显示在电脑屏幕上，回答手机的内容里没有配对码；不是自己的手机发来的请求，关掉就行（不输配对码谁也连不上）。
    internal static partial class Program
    {
        private const string PairAskTitlePrefix = "📱 手机请求配对";
        private static readonly object _lanAskSignal = new object();
        private static int _lanAskSeq, _lanAskWaiters;
        private static string _lanAskName = "";
        private static long _lanAskAtMs;
        private static readonly Dictionary<string, DateTime> _lanAskAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private static DateTime _lanAskLast = DateTime.MinValue, _lanAskNewCode = DateTime.MinValue;

        /// <summary>POST /api/lan/pair_ask（局域网端口，不用配对就能问）。没有有效的配对码时新建一个（作废后 1 分钟内不再新建）。回答里没有配对码。</summary>
        private static Dictionary<string, object> LanPairAsk(string ua, string ip)
        {
            string name = DeviceNameFromUa(ua);
            DateTime now = DateTime.UtcNow;
            int left;
            lock (_lanLock)
            {
                if (_lanListener == null) return new Dictionary<string, object> { { "error", "电脑上的「手机访问」没有打开" } };
                if (LanIpLockedLocked(ip ?? "")) return new Dictionary<string, object> { { "error", "配对码输错太多次，1 分钟后再试" } };
                // 同一台手机 3 秒内、所有手机 1 秒内只处理一次（局域网里有人一直发，也只是同一个配对码窗口）
                DateTime t;
                bool recent = (_lanAskAt.TryGetValue(ip ?? "", out t) && (now - t).TotalSeconds < 3) || (now - _lanAskLast).TotalSeconds < 1;
                bool active = _lanCode.Length > 0 && now < _lanCodeUntil;
                if (!active)
                {
                    if (_lanAskNewCode > DateTime.MinValue && (now - _lanAskNewCode).TotalSeconds < 60)
                        return new Dictionary<string, object> { { "error", "刚才的配对码已经作废（输错太多次），1 分钟后再试" } };
                    NewLanPairingLocked(now.AddMinutes(LanCodeMinutes));
                    _lanAskNewCode = now;
                }
                left = (int)Math.Ceiling((_lanCodeUntil - now).TotalSeconds);
                if (recent) return new Dictionary<string, object> { { "ok", true }, { "code_left", left } };
                if (_lanAskAt.Count > 200) _lanAskAt.Clear();
                _lanAskAt[ip ?? ""] = now; _lanAskLast = now;
            }
            int seq; bool pagesOpen;
            lock (_lanAskSignal)
            {
                _lanAskSeq++; _lanAskName = name; _lanAskAtMs = NowUnixMs();
                seq = _lanAskSeq; pagesOpen = _lanAskWaiters > 0;
                Monitor.PulseAll(_lanAskSignal);
            }
            LogInfo("手机访问：" + name + " 请求配对，在电脑网页里显示配对码");
            var th = new Thread(delegate () { BringPairPageToFront(pagesOpen); }) { IsBackground = true, Name = "pair-ask" };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "code_left", left } };
        }

        /// <summary>GET /api/lan/ask_wait?seq=N（本机端口）：网页长轮询，有新的配对请求（编号不是 N）就马上回答，否则最多等 25 秒。</summary>
        private static Dictionary<string, object> LanAskWait(int seq)
        {
            lock (_lanAskSignal)
            {
                // 浏览器对同一个地址最多开 6 条连接：每个标签页都挂一条的话，开几个标签就占满了，点什么都要排队等到 25 秒（v1.50 的问题）。
                // 新网页只让一个标签页等（Web Locks）；还开着的旧网页靠这里挡住——带 error 的回答它会隔 5 秒再来
                if (_lanAskWaiters >= 2) return new Dictionary<string, object> { { "error", "别的网页已经在等了" } };
                _lanAskWaiters++;
                try
                {
                    DateTime until = DateTime.UtcNow.AddSeconds(25);
                    while (_lanAskSeq == seq)
                    {
                        int ms = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                        if (ms <= 0) break;
                        Monitor.Wait(_lanAskSignal, ms);
                    }
                }
                finally { _lanAskWaiters--; }
                return LanAskInfoLocked();
            }
        }

        private static Dictionary<string, object> LanAskInfoLocked()
        {
            return new Dictionary<string, object> { { "ask_seq", _lanAskSeq }, { "ask_name", _lanAskName }, { "ask_at", _lanAskAtMs } };
        }

        private static Dictionary<string, object> LanAskInfo() { lock (_lanAskSignal) return LanAskInfoLocked(); }

        /// <summary>把显示配对码的检索器网页切到前台；没开着网页（或找不到那个标签）就用默认浏览器打开 /?lan=ask。</summary>
        private static void BringPairPageToFront(bool pagesOpen)
        {
            string url = "http://127.0.0.1:" + Port + "/?lan=ask";
            try
            {
                if (pagesOpen)
                {
                    // 网页收到通知后会把标题改成「📱 手机请求配对 · …」，等它改好（最多约 3 秒）
                    for (int i = 0; i < 12; i++)
                    {
                        Thread.Sleep(250);
                        TakomaTab tab = PickTakomaTab(FindBrowserTabs(PairAskTitleMatch));
                        if (tab == null) continue;
                        if (tab.Tab != null)
                        {
                            object p;
                            if (tab.Tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) ((SelectionItemPattern)p).Select();
                            else if (tab.Tab.TryGetCurrentPattern(InvokePattern.Pattern, out p)) ((InvokePattern)p).Invoke();
                        }
                        TkBringToFront(tab.Hwnd);
                        Thread.Sleep(250);
                        if (TkNative.GetForegroundWindow() != tab.Hwnd) { Thread.Sleep(300); TkBringToFront(tab.Hwnd); }
                        LogInfo("手机访问：已把 " + TkBrowserLabel(tab.Process) + " 里的检索器网页切到前台");
                        return;
                    }
                    LogInfo("手机访问：没找到显示配对码的网页标签，新开一个");
                }
                OpenBrowser(url);
            }
            catch (Exception ex)
            {
                LogWarn("手机访问：把网页切到前台失败：" + ex.Message);
                OpenBrowser(url);
            }
        }

        private static bool PairAskTitleMatch(string t) { return !string.IsNullOrEmpty(t) && t.StartsWith(PairAskTitlePrefix, StringComparison.Ordinal); }
    }
}
