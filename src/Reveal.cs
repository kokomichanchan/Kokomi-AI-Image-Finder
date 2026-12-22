using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 在资源管理器里定位图片、把别的程序的窗口拉到前面（v2.0）===
    // 以前直接运行 explorer.exe /select：后台程序没有「抢前台」的权限，窗口常常开在浏览器后面，看起来像没反应，再点又多开一个。
    // 现在：系统接口 SHOpenFolderAndSelectItems（这个文件夹已经开着就用那个窗口）→ 找到那个窗口 → 再选中一次并滚到看得见的地方 → 拉到最前面。
    internal static partial class Program
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHParseDisplayName(string name, IntPtr ctx, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll")] private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint flags);

        private static object ComGet(object o, string name, params object[] args) { return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, args); }
        private static object ComCall(object o, string name, params object[] args) { return o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args); }

        /// <summary>在资源管理器里打开图片所在的文件夹并选中它。</summary>
        private static Dictionary<string, object> RevealInExplorer(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return new Dictionary<string, object> { { "error", "这张图的文件已经不在了，点一下「刷新」重新同步。" } };
            return RunExplorerOnSta(Path.GetDirectoryName(path), Path.GetFileName(path));
        }

        /// <summary>打开一个文件夹（窗口在最前面）。</summary>
        private static Dictionary<string, object> OpenFolderInExplorer(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new Dictionary<string, object> { { "error", "文件夹不存在：" + dir } };
            return RunExplorerOnSta(dir, null);
        }

        private static Dictionary<string, object> RunExplorerOnSta(string dir, string file)
        {
            bool front = false; string err = null;
            var th = new Thread(() =>
            {
                try { front = ShowInExplorer(dir, file); }
                catch (Exception ex) { err = ex.Message; LogWarn("在资源管理器里打开失败：" + ex.Message); }
            });
            th.IsBackground = true; th.SetApartmentState(ApartmentState.STA); th.Start();
            bool done = th.Join(20000);   // 几万个文件的文件夹要几秒才打开完；超时就让它自己接着弄
            var r = new Dictionary<string, object> { { "ok", true }, { "front", front } };
            if (done && err != null) r["error"] = "打开文件夹失败：" + err;
            return r;
        }

        private static bool ShowInExplorer(string dir, string file)
        {
            var sw = Stopwatch.StartNew();
            var before = new HashSet<int>();
            foreach (var w in ExplorerViews(dir)) before.Add(w.Key);
            if (file == null)
            {
                if (before.Count == 0) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            }
            else
            {
                IntPtr pidl; uint attr; int hr = SHParseDisplayName(Path.Combine(dir, file), IntPtr.Zero, out pidl, 0, out attr);
                if (hr == 0) { try { hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0); } finally { Marshal.FreeCoTaskMem(pidl); } }
                if (hr != 0)
                {
                    LogWarn("定位图片的系统接口返回 0x" + hr.ToString("X8") + "，改用命令行方式");
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + Path.Combine(dir, file) + "\"") { UseShellExecute = true });
                }
            }
            while (sw.ElapsedMilliseconds < 12000)
            {
                KeyValuePair<int, object> hit = new KeyValuePair<int, object>(0, null); int best = -1;
                foreach (var w in ExplorerViews(dir))
                {
                    // 已经选中这张图的窗口优先，其次是刚开的新窗口
                    int s = (file != null && IsSelectedInView(w.Value, file) ? 2 : 0) + (before.Contains(w.Key) ? 0 : 1);
                    if (file != null && s < 2 && sw.ElapsedMilliseconds < 4000) continue;
                    if (s > best) { best = s; hit = w; }
                }
                if (hit.Value != null)
                {
                    TkBringToFront(new IntPtr(hit.Key));
                    if (file != null)
                    {
                        // 1 选中 + 4 取消其它 + 8 滚到看得见 + 16 焦点
                        try { object item = ComCall(ComGet(hit.Value, "Folder"), "ParseName", file); if (item != null) ComCall(hit.Value, "SelectItem", item, 29); } catch { }
                    }
                    Thread.Sleep(120);
                    if (TkNative.GetForegroundWindow() != new IntPtr(hit.Key)) { Thread.Sleep(200); TkBringToFront(new IntPtr(hit.Key)); Thread.Sleep(80); }
                    bool front = TkNative.GetForegroundWindow() == new IntPtr(hit.Key);
                    LogInfo("在资源管理器里定位：" + (before.Contains(hit.Key) ? "用已经开着的窗口" : "新开窗口") + (front ? "" : "，没能放到最前面") + "，" + sw.ElapsedMilliseconds + " 毫秒");
                    return front;
                }
                Thread.Sleep(100);
            }
            LogWarn("在资源管理器里定位：12 秒内没找到打开的窗口");
            return false;
        }

        /// <summary>正在显示这个文件夹的资源管理器窗口：窗口句柄 → 里面的文件视图。</summary>
        private static List<KeyValuePair<int, object>> ExplorerViews(string dir)
        {
            var res = new List<KeyValuePair<int, object>>();
            string want = dir.TrimEnd('\\');
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            foreach (object w in (IEnumerable)ComCall(shell, "Windows"))
            {
                if (w == null) continue;
                try
                {
                    object doc = ComGet(w, "Document");
                    string p = ComGet(ComGet(ComGet(doc, "Folder"), "Self"), "Path") as string;
                    if (p != null && p.TrimEnd('\\').Equals(want, StringComparison.OrdinalIgnoreCase)) res.Add(new KeyValuePair<int, object>(Convert.ToInt32(ComGet(w, "HWND")), doc));
                }
                catch { }   // 正在打开 / 不是文件夹的窗口
            }
            return res;
        }

        private static bool IsSelectedInView(object view, string file)
        {
            try
            {
                foreach (object it in (IEnumerable)ComCall(view, "SelectedItems"))
                    if (Path.GetFileName(ComGet(it, "Path") as string ?? "").Equals(file, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>刚启动了别的程序：等它的窗口出现（按标题认）就拉到最前面，最多等 waitMs。不挡住当前请求。</summary>
        private static void BringToFrontWhenShown(Func<string, bool> titleMatch, int waitMs)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < waitMs)
                    {
                        IntPtr found = IntPtr.Zero;
                        TfNative.EnumWindows((h, l) =>
                        {
                            if (!TfNative.IsWindowVisible(h) || !titleMatch(TkWindowTitle(h))) return true;
                            found = h; return false;   // 从最前面往后找，第一个就是最新的
                        }, IntPtr.Zero);
                        if (found != IntPtr.Zero)
                        {
                            for (int i = 0; i < 3 && TkNative.GetForegroundWindow() != found; i++) { TkBringToFront(found); Thread.Sleep(150); }   // 刚建好的窗口第一次可能切不过去
                            return;
                        }
                        Thread.Sleep(100);
                    }
                }
                catch (Exception ex) { LogWarn("把窗口拉到前面出错：" + ex.Message); }
            });
        }
    }
}
