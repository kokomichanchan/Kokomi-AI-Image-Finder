using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 从旧版（数据存在文本文件里）升级上来 ===
    // · 第一次打开时自动转换（DbImport.cs），不用用户选；超过一秒多才弹进度窗口。旧文件只读不改，先留两天；这两天没出过问题就自动放进系统回收站（也可以自己在「选项」里提前清理）。
    // · 转换不成：可以再试一次，也可以先用回旧版（安装包会把上一版留成「原文件名.bak」）。
    // · 转换时又双击了一次程序：不开第二个，把进度窗口叫到前面来。
    // · 用回旧版一阵再升级上来：旧版那几天收的来源记录写在旧文件里，发现旧文件变过就自动补进来。
    internal static partial class Program
    {
        // 旧版的数据文件（星标、设置、名录、回收站两边用的是同一份 json，不在这里）
        private static readonly string[] OldFileNames = { OldCacheName, OldSourcesName, "qq_map.json", "image_hashes.tsv", "image_params.tsv", "image_anim.tsv", "image_same.tsv", "image_ph.tsv", "tomato_checked.tsv", "tomato_meta.tsv" };
        private static readonly Regex AppExeRe = new Regex(@"^扣扣米原图检索器(_v\d+(\.\d+){1,2})?\.exe(\.bak)?$", RegexOptions.IgnoreCase);
        private static string _openAfterExit;       // 退出后打开的程序（用回旧版）
        private static string _upgradeNote = "";    // 这次刚升级完：网页顶部说一声
        private static long _freeMbForTest = -1;    // 命令行 --free-mb=

        private static List<FileInfo> OldFiles(string dir)
        {
            try { return string.IsNullOrEmpty(dir) ? new List<FileInfo>() : OldFileNames.Select(f => new FileInfo(Path.Combine(dir, f))).Where(f => f.Exists).ToList(); }
            catch { return new List<FileInfo>(); }
        }
        private static string MbText(long bytes) { return bytes >= 1L << 30 ? (bytes / 1073741824.0).ToString("F1") + " GB" : Math.Max(1, bytes >> 20) + " MB"; }

        // ---------- 空间 ----------
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceEx(string dir, out ulong free, out ulong total, out ulong totalFree);

        /// <summary>新数据库比旧文件小一些，另外还要备份一份来源档案：按旧文件那么大再加一点算。修复要两份：副本 + 新的。查不到剩余空间就不拦。</summary>
        private static void CheckFreeSpace(string src, bool fixIx, bool fixAr)
        {
            long need = fixIx || fixAr ? 0 : OldFiles(src).Sum(f => f.Length);
            foreach (string f in new[] { fixIx ? IndexDbPath : null, fixAr ? ArchiveDbPath : null }) if (f != null) need += 2 * new FileInfo(f).Length;
            if (need == 0) return; // 新用户
            need += 100L << 20;
            ulong free, a, b;
            if (_freeMbForTest >= 0) free = (ulong)_freeMbForTest << 20;
            else if (!GetDiskFreeSpaceEx(AppDir, out free, out a, out b)) return;
            if (free < (ulong)need) throw new ImportStopped("硬盘空间不够：大约要 " + MbText(need) + "，程序所在的硬盘只剩 " + MbText((long)free) + "。\n\n请清出一些空间，再点「再试一次」。");
        }

        // ---------- 转换不成时 ----------
        /// <summary>上一版程序：同一个文件夹里别的版本，或者安装包留的 .bak。没有返回空。</summary>
        private static string FindOldExe()
        {
            try
            {
                string me = Application.ExecutablePath;
                return Directory.GetFiles(AppDir, "扣扣米原图检索器*.exe*").Where(f => AppExeRe.IsMatch(Path.GetFileName(f)) && !string.Equals(f, me, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => ExeBuild(f)).FirstOrDefault(f => ExeBuild(f) < ExeBuild(me));
            }
            catch { return null; }
        }
        private static Version ExeBuild(string f) { var v = FileVersionInfo.GetVersionInfo(f); return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart); }

        /// <summary>.bak 复制成能打开的名字（.bak 留着）。</summary>
        private static string OldExeToRun(string old)
        {
            if (!old.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) return old;
            string exe = old.Substring(0, old.Length - 4);
            if (File.Exists(exe)) // 文件名固定，名字被现在这个程序占着：带上旧版的版本号
            {
                var m = Regex.Match(FileVersionInfo.GetVersionInfo(old).ProductVersion ?? "", @"\d+(\.\d+){1,2}");
                exe = Path.Combine(AppDir, "扣扣米原图检索器_v" + (m.Success ? m.Value : "0.0") + ".exe");
            }
            File.Copy(old, exe, true);
            return exe;
        }

        /// <summary>打不开时说明原因。返回 true = 再试一次；false = 退出（选了用回旧版的话，退出后打开它）。</summary>
        private static bool AskAfterFailure(string msg, bool upgrading, bool canRetry)
        {
            LogError("启动中止：" + msg.Replace("\r\n", " ").Replace("\n", " "), null);
            if (_quietForTest) return false;
            string old = upgrading ? FindOldExe() : null;
            if (upgrading) msg += "\n\n原来的数据没有改动。" + (old != null ? "可以先用回旧版，图片、星标和设置都和以前一样。" : "");
            using (var f = NewDialog(480))
            {
                var text = new Label { Left = 20, Top = 20, Width = 440, AutoSize = true, MaximumSize = new Size(440, 0), Text = msg }; f.Controls.Add(text);
                int y = text.PreferredSize.Height + 40, x = 20;
                Action<string, int, DialogResult> btn = (t, w, r) => { var b = new Button { Text = t, Left = x, Top = y, Width = w, Height = 32, DialogResult = r }; f.Controls.Add(b); x += w + 10; if (f.AcceptButton == null) f.AcceptButton = b; if (r == DialogResult.Cancel) f.CancelButton = b; };
                if (canRetry) btn("再试一次", 130, DialogResult.Retry);
                if (old != null) btn("先用回旧版", 130, DialogResult.Ignore);
                btn("退出", 100, DialogResult.Cancel);
                f.ClientSize = new Size(480, y + 50); FrontOnShow(f);
                var res = f.ShowDialog();
                if (res == DialogResult.Retry) return true;
                if (res == DialogResult.Ignore)
                    try { _openAfterExit = OldExeToRun(FindOldExe() ?? old); LogInfo("用回旧版：" + Path.GetFileName(_openAfterExit)); }
                    catch (Exception ex) { LogError("用回旧版", ex); ShowTopMostMessage("旧版打不开：" + ex.Message + "\n\n可以到发布页重新下载旧版的安装包。", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                return false;
            }
        }

        private static Form NewDialog(int width)
        {
            var f = new Form { Text = AppTitle, Icon = LoadAppIcon(), ClientSize = new Size(width, 120), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, Font = new Font("Microsoft YaHei UI", 9.5f), AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi };
            var wake = _wake; if (wake == null) return f;
            var tm = new System.Windows.Forms.Timer { Interval = 200 }; // 启动时开的窗口：又双击了一次程序就到前面来
            tm.Tick += delegate { if (wake.WaitOne(0)) { _woken = true; ToFront(f); } };
            f.Shown += delegate { tm.Start(); }; f.FormClosed += delegate { tm.Dispose(); };
            return f;
        }

        private static void OpenAfterExit()
        {
            if (_openAfterExit == null) return;
            try { Process.Start(new ProcessStartInfo(_openAfterExit) { UseShellExecute = true, WorkingDirectory = AppDir }).Dispose(); } catch (Exception ex) { LogError("打开旧版", ex); }
        }

        // ---------- 转换时又双击了一次 ----------
        private static EventWaitHandle _wake; private static bool _woken;
        private static bool OpenDatabases()
        {
            using (_wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName))
                try { return OpenDatabasesCore(); }
                finally { if (_woken || _wake.WaitOne(0)) _openBrowserOnStart = true; _wake = null; } // 开机自动启动时正在转换，用户自己又点了一次：好了以后打开网页
        }
        private static string WakeEventName { get { return "Local\\KokomiUpgrade_" + UpperKey(AppDir, 0, AppDir.Length).ToString("x16"); } }
        /// <summary>这个文件夹里的程序正在转换 / 修复数据（或者正停在出错的窗口上）：把它的窗口叫出来，返回 true（自己直接退出）。</summary>
        private static bool WakeUpgradingInstance()
        {
            try { using (var e = EventWaitHandle.OpenExisting(WakeEventName)) { if (_openBrowserOnStart) e.Set(); LogInfo("数据还在升级，没有再开一个"); return true; } }
            catch { return false; }
        }

        // ---------- 用回旧版一阵再升级上来 ----------
        /// <summary>旧版会往里写、丢了补不回来的两个文件现在的样子（大小 + 时间）；都没有返回空。</summary>
        private static string OldFilesSig()
        {
            return string.Join("|", new[] { OldSourcesName, "qq_map.json" }.Select(f => new FileInfo(Path.Combine(AppDir, f))).Where(f => f.Exists).Select(f => f.Name + ":" + f.Length + ":" + f.LastWriteTimeUtc.Ticks).ToArray());
        }
        private static bool OldFilesChanged(out string sig)
        {
            string s = sig = OldFilesSig();
            return s.Length > 0 && ArRead(s, "读取升级记录", db => GetDbMeta(db, "old_sig")) != s;
        }

        /// <summary>后台：旧文件在转换以后又变过，把里面多出来的来源记录和 QQ 对照表补进来。</summary>
        private static void RefillFromOldFiles()
        {
            string sig;
            if (_arBroken || !OldFilesChanged(out sig)) return;
            var p = new ImportProgress(); var plan = new MergePlan { Src = AppDir };
            PlanArchive(p, plan, _config);
            string msg = plan.Sources.Count + plan.Qq.Count > 0 ? DoMerge(p, plan, true) : "没有新的";
            LogInfo("旧文件在升级以后变过，已核对：" + msg.Replace("\n", "；"));
            ArWrite("记下旧文件的样子", db => { SetDbMeta(db, "old_sig", sig); MarkOldSince(db); }); // 刚用过旧版：两天重新算
        }

        // ---------- 清理旧文件（两天后自动，或者「选项」→「数据」） ----------
        private const int OldFilesKeepSeconds = 48 * 3600;
        private static int _oldSecondsForTest = -1;   // 命令行 --old-seconds=
        private static System.Threading.Timer _oldFilesTimer; private static int _autoCleanFails;

        /// <summary>从现在起重新算两天：刚转换完、修过数据库、又用过旧版的时候。</summary>
        private static void MarkOldSince(SqlDb db) { SetDbMeta(db, "old_since", UnixMs(DateTime.UtcNow).ToString()); }
        /// <summary>放得进系统回收站的才自动清理；网络硬盘、移动硬盘上的留给用户自己清。</summary>
        private static bool CanAutoClean() { try { return !_noWal && new DriveInfo(Path.GetPathRoot(AppDir)).DriveType == DriveType.Fixed; } catch { return false; } }

        /// <summary>打开十分钟后查一次，以后每小时查一次。</summary>
        private static void StartOldFilesTimer()
        {
            if (OldFiles(AppDir).Count > 0 && CanAutoClean()) _oldFilesTimer = new System.Threading.Timer(AutoCleanOldFiles, null, _oldSecondsForTest >= 0 ? 3000 : 600000, _oldSecondsForTest >= 0 ? 2000 : 3600000);
        }

        private static int _autoCleaning;
        private static void AutoCleanOldFiles(object state)
        {
            if (Interlocked.CompareExchange(ref _autoCleaning, 1, 0) != 0) return;
            try
            {
                if (!_running || _scanning || _arBroken || _ixBroken || _dataWarnings.Count > 0) return; // 有任何数据上的问题都先留着
                if (OldFiles(AppDir).Count == 0) { _oldFilesTimer.Dispose(); return; }
                long since, now = UnixMs(DateTime.UtcNow);
                if (!long.TryParse(ArRead("0", "读取升级时间", db => GetDbMeta(db, "old_since") ?? ""), out since)) { ArWrite("记下升级时间", MarkOldSince); return; }
                if (since == 0 || now - since < 1000L * (_oldSecondsForTest >= 0 ? _oldSecondsForTest : OldFilesKeepSeconds)) return;
                LogInfo("升级以后两天没出过问题，自动清理旧数据文件");
                var r = CleanOldFiles();
                if (r.ContainsKey("cleaned")) { _oldFilesTimer.Dispose(); _upgradeNote = ""; _lastSyncNotice = "新版用了两天没有问题，旧数据文件（" + r["cleaned"] + "）已放进系统回收站"; }
                else if (r.ContainsKey("error") && ++_autoCleanFails >= 3) _oldFilesTimer.Dispose(); // 这次运行不再试了，下次打开再说
            }
            catch (Exception ex) { LogError("自动清理旧数据文件", ex); }
            finally { Interlocked.Exchange(ref _autoCleaning, 0); }
        }

        private static Dictionary<string, object> OldFilesInfo()
        {
            var l = OldFiles(AppDir);
            return new Dictionary<string, object> { { "count", l.Count }, { "size", MbText(l.Sum(f => f.Length)) }, { "names", l.Select(f => f.Name).ToArray() } };
        }

        private static Dictionary<string, object> CleanOldFiles()
        {
            Func<string, Dictionary<string, object>> no = m => { LogWarn("没有清理旧数据文件：" + m); return new Dictionary<string, object> { { "error", m } }; };
            if (_arBroken || _ixBroken) return no("数据库有问题，旧文件还用得上，先别清理。请重新打开程序，修好以后再试。");
            if (!Monitor.TryEnter(_qceSyncLock, 2000)) return no("正在同步聊天记录，等它做完再清理。");
            try
            {
                string sig;
                try { RefillFromOldFiles(); } catch (Exception ex) { LogError("补旧版的记录", ex); } // 旧版刚往里写过的，先补进来
                if (OldFilesChanged(out sig)) return no("旧文件里还有没补进来的记录，这次没能补上，先留着。稍后再试一次。");
                try { BackupArchiveNow(); } catch (Exception ex) { LogError("备份来源档案", ex); }
                if (!ArchiveBackedUpToday()) return no("来源档案还没有备份成功，旧文件先留着。稍后再试一次。");
                var l = OldFiles(AppDir); if (l.Count == 0) return OldFilesInfo();
                string size = MbText(l.Sum(f => f.Length));
                int rc = 0; bool stopped = false;
                _uiForm.Invoke((MethodInvoker)delegate { rc = RecycleFiles(l.Select(f => f.FullName), out stopped); });
                var left = OldFiles(AppDir);
                if (left.Count > 0) return no(stopped ? "已取消，还剩 " + left.Count + " 个旧文件。" : "有 " + left.Count + " 个旧文件没清掉，可能正被别的程序占用。（" + rc + "）");
                LogInfo("旧数据文件已放进回收站：" + string.Join("、", l.Select(f => f.Name).ToArray()) + "（" + size + "）");
                var d = OldFilesInfo(); d["cleaned"] = size; return d;
            }
            finally { Monitor.Exit(_qceSyncLock); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShFileOp { public IntPtr hwnd; public uint func; public string from, to; public ushort flags; [MarshalAs(UnmanagedType.Bool)] public bool aborted; public IntPtr names; public string title; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref ShFileOp op);
        /// <summary>放进系统回收站；放不进去（网络硬盘、太大）时由系统问要不要直接删。</summary>
        private static int RecycleFiles(IEnumerable<string> files, out bool stopped)
        {
            var op = new ShFileOp { func = 3 /* 删除 */, from = string.Join("\0", files.ToArray()) + "\0\0", flags = 0x40 | 0x10 | 0x4 | 0x4000 /* 进回收站、不再确认、不显示进度、要直接删时先问 */ };
            int rc = SHFileOperation(ref op); stopped = op.aborted; return rc;
        }
    }
}
