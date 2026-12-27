using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        private const int DefaultPort = 18742;
        internal const string AppTitle = "扣扣米原图检索器";
        private static int Port = DefaultPort;          // 可用命令行 --port=N 覆盖（仅供隔离测试）
        private static bool _portFromArgs;              // 端口是 --port 指定的（默认端口被占、自动换的不算）
        private static bool _openBrowserOnStart = true; // 命令行 --no-browser 时启动不自动打开浏览器
        private static bool _devMode = false;           // 命令行 --dev：网页优先读 exe 同目录 web\index.html（改前端免编译）

        private const int QcePort = 40653;
        private const int CacheVerNoStealth = 10;
        private const int CacheVerAlpha = 11;
        private const int CacheVerFull = 12;
        // 模型/提示词解析版本。2 = NAI 角色提示词写入缓存文本 + 模型名去 .gguf；
        // 3 = ComfyUI 主模型沿主采样器回溯 + API 生图记为「API: xxx」+ ComfyUI 提示词改为「正向 / [UC] 负向」格式 + JPEG/WebP 按 EXIF 字段解析（审查 S1~S4、S7）；
        // 5 = NAI V4+ 的主提示词（v4_prompt.base_caption）和 Description / prompt 不一样时写进缓存文本（v1.47，只有 NovelAI 的图要重新解析，见 IsCacheHit；4 是没发布过的中间版本）；
        // 6 = 其它工具（SwarmUI / Fooocus 等）的参数整理成 WebUI 写法（v1.47，只有「其它AI」的图要重新解析）；
        // 升版后已缓存的 AI 图会重新解析一次（字段格式不变，旧版 exe 仍可读取：命中条件是 mv >= 它自己的版本；src = none 的记录不受影响）
        private const int CurrentModelVer = 6;
        private const int CheckpointInterval = 2000;
        private const string ViewDirName = ".tiefsee_filter_view";

        private static readonly string RunId = Guid.NewGuid().ToString("N").Substring(0, 8);
        private static readonly string AppDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
        private static readonly string ConfigPath = Path.Combine(AppDir, "tiefsee_filter_config.json");
        private static readonly string QceSyncedStatePath = Path.Combine(AppDir, "qce_synced_files.json");
        private static readonly string DefaultQceBaseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".qq-chat-exporter");
        private static readonly string DefaultQceExportsDir = Path.Combine(DefaultQceBaseDir, "exports");

        // v1.3 起加上 .gif：普通文件夹里扩展名就是 .gif 的动图也能收进图库（「动图」筛选才完整）；QQ 改成 .jpg 的动图本来就在
        private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".jfif", ".gif", ".avif" };
        private static readonly HashSet<string> ExportExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".jsonl", ".html", ".htm", ".txt", ".csv" };

        private static readonly Regex QqExplicitRe = new Regex(@"(?:qq[_\-]?|[\[\(])([1-9]\d{4,10})(?:[\]\)_\-\.])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QqPrefixRe = new Regex(@"^([1-9]\d{4,10})[_\-\s]", RegexOptions.Compiled);
        private static readonly Regex PureQqRe = new Regex(@"^[1-9]\d{4,10}$", RegexOptions.Compiled);
        private static readonly Regex Hex32Re = new Regex(@"(?<![0-9a-fA-F])([0-9a-fA-F]{32})(?![0-9a-fA-F])", RegexOptions.Compiled);
        private static readonly Regex LeadingHex32Re = new Regex(@"^([0-9a-fA-F]{32})(?:$|[^0-9a-fA-F])", RegexOptions.Compiled);
        private static readonly Regex ThumbSuffixNumRe = new Regex(@"^[0-9a-fA-F]{32}_(\d+)$", RegexOptions.Compiled);
        private static readonly Regex ImgFileRe = new Regex(@"(?<![A-Za-z0-9_\-\{\}\.\u4e00-\u9fa5])([A-Za-z0-9_\-\{\}\.\u4e00-\u9fa5]+\.(?:png|jpg|jpeg|webp|gif|image))", RegexOptions.Compiled | RegexOptions.IgnoreCase); // 不从词的中间开始找：几千字不带标点时，会从每个字重新试一遍
        private static readonly Regex CqImgRe = new Regex(@"\[CQ:image,[^\]]*?(?:file|url)=([^,\]\s]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HtmlImgSrcRe = new Regex(@"<img[^>]+src=[""']([^""']+)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TxtHeaderQqRe = new Regex(@"\d{4}[-/]\d{1,2}[-/]\d{1,2}\s+\d{1,2}:\d{2}(?::\d{2})?.*?[\(\<（]([1-9]\d{4,10})(?:@qq\.com)?[\)\>）]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex KeyQqRe = new Regex(@"(?:senderUin|sender_uin|sender_qq|user_id|fromUin|data-qq|data-uin|uin|qq)[""'\s:=]+([1-9]\d{4,10})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ParenQqRe = new Regex(@"[\(\<（]([1-9]\d{4,10})(?:@qq\.com)?[\)\>）]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static AppConfig _config = new AppConfig();
        private static readonly object _stateLock = new object();
        private static readonly object _qceSyncLock = new object();
        private static readonly object _watcherLock = new object();

        private static int _nextRecordId = new Random(Guid.NewGuid().GetHashCode()).Next(1, 1000000000);   // 图片编号每次启动从不同的地方开始数：都从 1 开始的话，已发布的 2.0 手机 App 在电脑重启后拿着旧编号，会删到、标到别的图
        private static List<ImageRecord> _records = new List<ImageRecord>();
        private static Dictionary<int, ImageRecord> _recordsById = new Dictionary<int, ImageRecord>();
        private static Dictionary<string, int> _qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static string _currentFolder = "";
        private static bool _currentRecursive = true;
        private static bool _currentStealth = true;
        private static bool _currentFastAlpha = true;
        private static bool _currentDedupe = true;
        private static bool _scanning = false;
        private static int _total = 0;
        private static int _done = 0;
        private static int _dedupedCount = 0;
        private static int _scanGen = 0, _scanGenSeq = 0;    // 现在这份列表是第几次扫描出来的：每次扫描完图片编号全换，手机靠它知道手上的编号作废了（切回记住的图库时编号没变，还是原来那个数）
        private static int _scanToken = 0;
        private static int _dataVersion = (int)(DateTime.UtcNow - new DateTime(2026, 1, 1)).TotalSeconds; // 每次启动从不同的数开始：都从 1 开始的话，重启后碰巧和重启前一样，还开着的网页就以为图库没变、不重新查
        // 右上角提示：每次赋值序号 +1，内容相同的第二条也能显示（审查 F12）。写法与原来的字段相同，各处赋值代码不用改
        private static string _lastSyncNoticeText = "";
        private static int _syncNoticeSeq = 0;
        private static string _lastSyncNotice
        {
            get { return _lastSyncNoticeText; }
            set { _lastSyncNoticeText = value ?? ""; Interlocked.Increment(ref _syncNoticeSeq); }
        }

        private static Dictionary<string, int> _stats = NewEmptyStats();
        private static readonly HashSet<string> _createdViewRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static FileSystemWatcher _imgWatcher;
        private static readonly ConcurrentDictionary<string, DateTime> _pendingImages = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static System.Threading.Timer _bgTimer;
        private static int _qceSyncRunning = 0;
        private static int _imgFlushRunning = 0;

        private static TcpListener _listener;
        private static volatile bool _running = true;
        private static Form _uiForm;
        private static NotifyIcon _trayIcon;

        [STAThread]
        private static void Main(string[] args)
        {
            ParseCommandLine(args);
            // 系统一开始只按核数给线程，不够时半秒才加一个：4 核电脑刚打开、刚换图库时后台任务会把它们占满，网页要等好几秒
            { int w, io; ThreadPool.GetMinThreads(out w, out io); ThreadPool.SetMinThreads(Math.Max(w, 32), Math.Max(io, 16)); }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { LogError("未处理异常（程序将退出）", e.ExceptionObject as Exception); };
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LogError("界面线程异常", e.Exception); };

            string url = "http://127.0.0.1:" + Port;
            if (WakeUpgradingInstance()) return; // 正在升级数据时又双击了一次（DbUpgrade.cs）
            // 绑定失败时：健康的现有实例 → 激活浏览器后退出；无响应 → 弹窗提示占用 PID 并可一键清理（见 PortGuard.cs）
            if (!AcquireListenerOrResolveConflict(url)) return;
            url = "http://127.0.0.1:" + Port;   // 默认端口被别的程序占用时可能换了端口（PortGuard.cs）

            if (!OpenDatabases()) { try { _listener.Stop(); } catch { } OpenAfterExit(); return; } // 从旧版升级时在这里转换数据，坏了在这里修（DbImport.cs）
            LoadConfig();
            LoadTrash(); // 回收站：要在扫描之前载入，扫描时跳过里面的文件
            LogInfo(string.Format("启动 版本={5}（{6} 编译） pid={0} 端口={1} 监听句柄防继承={2} dev={3} 目录={4}", Process.GetCurrentProcess().Id, Port, _listenerNoInherit, _devMode, AppDir, AppVersionText, KokomiBuild.BuildInfo.BuiltAt));
            // 启动即在后台：自动备份 → 清理上次残留的翻看队列 → 载入缓存与来源档案并扫描上次的图库（打开网页时通常已经可用，审查 P2）
            var startupThread = new Thread(StartupBackgroundWork) { IsBackground = true, Name = "Startup", Priority = ThreadPriority.BelowNormal };
            startupThread.Start();
            try { FixAutoStartPath(); } catch { }   // 开机启动指向旧版本文件名时改成现在这个
            if (_startedByAutoStart) LogInfo("这次是开机自动启动的");
            StartUpdateChecker(); // 启动约 30 秒后查一次 GitHub 上有没有新版本（可在网页里关掉）

            _uiForm = new Form();
            _uiForm.ShowInTaskbar = false;
            _uiForm.WindowState = FormWindowState.Minimized;
            _uiForm.Opacity = 0;
            _uiForm.Load += delegate
            {
                _uiForm.Hide();
                InitTray(url);
                ThreadPool.QueueUserWorkItem(delegate { AcceptLoop(); });
                StartLanAccessIfEnabled(); // 手机访问（LanAccess.cs，默认关）
                _bgTimer = new System.Threading.Timer(BackgroundTick, null, 3000, 4000);
                StartThumbCacheStatsScan();
                StartOldFilesTimer(); // 旧版的数据文件：两天没问题就清理（DbUpgrade.cs）
                if (_openBrowserOnStart) OpenBrowser(url);
                if (_mergeFrom != null) _uiForm.BeginInvoke((MethodInvoker)RunMerge);
            };
            Application.Run(_uiForm);
        }

        private static readonly ManualResetEvent _firstLoadStarted = new ManualResetEvent(false); // 启动时已经开始载入上次的图库：在这之前不回答网页和手机，不然它们会先显示「命中 0 张」

        private static System.Threading.Timer _dailyTimer;
        private static DateTime _dailyDone;
        /// <summary>程序连着开几天不关：每小时看一次，新的一天就备份一份。一天只试一次，电脑时间不对的时候不会反复备份。</summary>
        private static void DailyBackupTick(object state)
        {
            try
            {
                if (!_running || _scanning) return; // 正在扫描：下个小时再说
                DateTime today = DateTime.Now.Date;
                if (today == _dailyDone) return;
                _dailyDone = today;
                RunAutoBackup(); BackupArchiveNow();
            }
            catch (Exception ex) { LogError("每天的备份", ex); }
        }

        private static void StartupBackgroundWork()
        {
            try { RunAutoBackup(); } catch (Exception ex) { LogError("自动备份", ex); }
            LoadLeftoverViewRoots();
            CleanupDropDir(); // 上次拖进网页查看的临时图片
            try
            {
                string folder = (_config.last_folder ?? "").Trim();
                bool exists = folder.Length > 0 && Directory.Exists(folder);
                // 先开始载入图库，再做别的（v2.9：以前先同步载入约 46MB 的来源档案再扫描，启动慢 4~5 秒；
                // 而且判断「要不要扫」和真正开始扫之间隔了这几秒，网页这时也会发起扫描，结果扫两遍，审查 B2）
                bool started = false;
                lock (_stateLock)
                {
                    if (exists && string.IsNullOrEmpty(_currentFolder) && !_scanning) started = true;
                }
                if (started)
                {
                    LogInfo("启动时自动载入上次的图库：" + folder);
                    StartScan(folder, _config.last_recursive, _config.last_stealth, _config.fast_alpha_only, _config.dedupe_ori_thumb);
                }
                _firstLoadStarted.Set();
                if (exists) AutoAddLibrary(folder); // 升级前就在用的图库也进「已有图库」（v2.4）；放在开始扫描之后
                if (!started)
                {
                    lock (_srcLock) { EnsureSourcesLoadedLocked(); }
                }
            }
            catch (Exception ex) { LogError("启动预载", ex); }
            finally { _firstLoadStarted.Set(); }
            try { FixInterruptedMove(); } catch (Exception ex) { LogError("核对上次没移完的图", ex); }
            try { RefillFromOldFiles(); } catch (Exception ex) { LogError("补旧版的记录", ex); }
            CleanupLeftoverViewDirsOnStartup(); // 放在载入图库之后：几万个链接要删好一会儿
            try { BackupArchiveDaily(); } catch (Exception ex) { LogError("备份来源档案", ex); }
            _dailyTimer = new System.Threading.Timer(DailyBackupTick, null, 3600000, 3600000);
        }

        /// <summary>对外版本号（项目根目录 version.txt，如 "v1.0"）；内部编号 = BuildInfo.BuiltAt（编译时间）。</summary>
        private static string AppVersionText { get { return "v" + KokomiBuild.BuildInfo.AppVersion; } }

        private static void ParseCommandLine(string[] args)
        {
            if (args == null) return;
            foreach (string raw in args)
            {
                string a = (raw ?? "").Trim();
                int p;
                if (a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.Substring(7), out p) && p > 0 && p < 65536) { Port = p; _portFromArgs = true; }
                else if (a.Equals("--no-browser", StringComparison.OrdinalIgnoreCase)) _openBrowserOnStart = false;
                else if (a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)) { _startedByAutoStart = true; _openBrowserOnStart = false; }   // 开机自动启动（AutoStart.cs）
                else if (a.StartsWith("--import-from=", StringComparison.OrdinalIgnoreCase)) _importFrom = a.Substring(14).Trim('"');   // 第一次打开时从这个文件夹导入（测试用；平时用程序自己文件夹里的旧文件）
                else if (a.Equals("--import-blank", StringComparison.OrdinalIgnoreCase)) _importFrom = "";                                // 第一次打开时从空白开始
                else if (a.StartsWith("--export-to=", StringComparison.OrdinalIgnoreCase)) _exportTo = a.Substring(12).Trim('"');         // 导出成原来的文本文件，导完退出
                else if (a.StartsWith("--merge-from=", StringComparison.OrdinalIgnoreCase)) _mergeFrom = a.Substring(13).Trim('"');       // 打开后马上从这个文件夹合并（DbMerge.cs；加 --quiet 时不问，直接合并）
                else if (a.Equals("--quiet", StringComparison.OrdinalIgnoreCase)) _quietForTest = true;                                  // 测试用：导入窗口、出错提示都不弹，只写日志
                else if (a.Equals("--no-sqlite", StringComparison.OrdinalIgnoreCase)) _noSqliteForTest = true;                           // 测试用：假装系统里没有 SQLite
                else if (a.StartsWith("--free-mb=", StringComparison.OrdinalIgnoreCase)) long.TryParse(a.Substring(10), out _freeMbForTest);     // 测试用：假装硬盘只剩这么多
                else if (a.StartsWith("--old-seconds=", StringComparison.OrdinalIgnoreCase)) int.TryParse(a.Substring(14), out _oldSecondsForTest); // 测试用：旧数据文件留多少秒（平时 48 小时）
                else if (a.Equals("--dev", StringComparison.OrdinalIgnoreCase)) _devMode = true;
                else if (a.Equals("--update-no-github", StringComparison.OrdinalIgnoreCase)) _updNoGithubForTest = true;
                else if (a.StartsWith("--tiefsee-only=", StringComparison.OrdinalIgnoreCase)) _tiefseeOnlyForTest = a.Substring(15).Trim('"');
                else if (a.Equals("--lan-loopback", StringComparison.OrdinalIgnoreCase)) _lanLoopbackForTest = true;   // 测试手机访问：只监听本机（不弹防火墙提示，手机经 adb reverse 连进来）   // 测试检查更新的 Gitee 备用
                else if (a.StartsWith("--trash-seconds=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.Substring(16), out p) && p > 0) _trashSecondsOverride = p;
                else if (a.StartsWith("--warm-seconds=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.Substring(15), out p) && p > 0) _warmKeepSecondsOverride = p;
            }
        }

        private static int GetTargetCacheVer(bool enableStealth, bool fastAlphaOnly)
        {
            if (!enableStealth) return CacheVerNoStealth;
            return fastAlphaOnly ? CacheVerAlpha : CacheVerFull;
        }

        private static int ClampPageSize(int sz) { return sz < 20 ? 20 : (sz > 1000 ? 1000 : sz); }
        private static int ClampGridCols(int cols) { return cols <= 0 ? 0 : (cols > 20 ? 20 : cols); }

        private static void InitTray(string url)
        {
            var menu = new ContextMenu();
            menu.MenuItems.Add("打开" + AppTitle, delegate { OpenBrowser(url); });
            menu.MenuItems.Add("手机配对", delegate { OpenBrowser(url + "/?lan=1"); });   // 打开网页并弹出「手机访问」窗口（二维码 / 配对码）
            menu.MenuItems.Add("打开 QCE 网页", delegate
            {
                // QCE 在运行就直接打开它的网页；没运行 / 没设置时打开检索器网页，由网页说明该怎么做（以前会打开一个打不开的网址，审查 B6）
                try { var r = OpenQceWebOrLauncher(false); if (!r.ContainsKey("ok")) OpenBrowser(url + "/?qce=1"); } catch { OpenBrowser(url + "/?qce=1"); }
            });
            var data = menu.MenuItems.Add("数据");
            data.MenuItems.Add("从另一份检索器合并", delegate { RunMerge(); });      // DbMerge.cs
            data.MenuItems.Add("导出成旧格式", delegate { ExportLegacyFromTray(); }); // DbExport.cs
            menu.MenuItems.Add("-");
            var autoItem = menu.MenuItems.Add("开机自动启动", delegate
            {
                bool want = !IsAutoStartOn();
                string err = SetAutoStart(want);
                if (err != null) { try { _trayIcon.ShowBalloonTip(5000, "扣扣米原图检索器", "设置开机启动失败：" + err, ToolTipIcon.Warning); } catch { } }
            });
            menu.Popup += delegate { autoItem.Checked = IsAutoStartOn(); };   // 网页里改了也会对上
            menu.MenuItems.Add("-");
            var verItem = menu.MenuItems.Add("版本 " + AppVersionText + "（" + KokomiBuild.BuildInfo.BuiltAt + " 编译）");   // 由 build.ps1 生成 obj\BuildInfo.cs
            verItem.Enabled = false;
            menu.MenuItems.Add("退出程序", delegate { ShutdownApp(); });

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = LoadAppIcon();
            _trayIcon.Text = AppTitle + " " + AppVersionText + "（点一下打开）";
            _trayIcon.ContextMenu = menu;
            _trayIcon.Visible = true;
            _trayIcon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenBrowser(url); };   // 双击时系统只算第一下，不会打开两次
        }

        private static void WaitForLock(object lk, int timeoutMs, string what)
        {
            bool got = false;
            try { got = Monitor.TryEnter(lk, timeoutMs); }
            finally { if (got) Monitor.Exit(lk); }
            if (!got) LogWarn("退出时等待" + what + "写入超时（" + timeoutMs + " ms），直接退出");
        }

        /// <summary>清理「Tiefsee 翻看」硬链接队列。budgetMs &gt; 0 时最多花这么久（退出时用），没删完的留给下次启动。</summary>
        private static void CleanupViewDirs(int budgetMs)
        {
            List<string> roots;
            lock (_createdViewRoots) { roots = new List<string>(_createdViewRoots); }
            roots.Add(Path.Combine(Path.GetTempPath(), "TiefseeFilterView"));
            var sw = Stopwatch.StartNew();
            var pending = new List<string>();
            foreach (string root in roots)
            {
                if (budgetMs > 0 && sw.ElapsedMilliseconds > budgetMs) { pending.Add(root); continue; }
                if (!TryDeleteDirectory(root, budgetMs > 0 ? Math.Max(200, budgetMs - (int)sw.ElapsedMilliseconds) : 0)) pending.Add(root);
            }
            RememberPendingViewRoots(pending);
        }

        // 没清理完的翻看队列目录记在这里，下次启动时在后台删除（程序被强制结束时同样靠它补救，审查 D11）
        private static string PendingViewRootsPath { get { return Path.Combine(AppDir, "tiefsee_filter_view_dirs.txt"); } }

        private static readonly List<string> _oldViewRoots = new List<string>(); // 以前留下、还没清的（还没轮到的、图库所在的盘没接上的）；在 _createdViewRoots 的锁里访问
        private static readonly HashSet<string> _myViewDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 这次运行建的队列：启动时的清理不碰；同上

        private static void RememberPendingViewRoots(List<string> roots)
        {
            try
            {
                var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string r in roots) if (Directory.Exists(r)) all.Add(r);
                lock (_createdViewRoots) foreach (string r in _oldViewRoots) all.Add(r); // 原样写回，不去看在不在（断开的网络盘会卡住退出）
                if (all.Count == 0) { if (File.Exists(PendingViewRootsPath)) File.Delete(PendingViewRootsPath); return; }
                File.WriteAllLines(PendingViewRootsPath, all.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        /// <summary>记录本次创建的翻看目录（创建时就写盘：被强制结束后下次启动也能清理）。</summary>
        private static void RegisterViewRoot(string root)
        {
            lock (_createdViewRoots)
            {
                _createdViewRoots.Add(root);
                try
                {
                    var all = new HashSet<string>(_createdViewRoots, StringComparer.OrdinalIgnoreCase);
                    if (File.Exists(PendingViewRootsPath)) foreach (string l in File.ReadAllLines(PendingViewRootsPath, Encoding.UTF8)) if (l.Trim().Length > 0) all.Add(l.Trim());
                    File.WriteAllLines(PendingViewRootsPath, all.ToArray(), Encoding.UTF8);
                }
                catch { }
            }
        }

        private static void LoadLeftoverViewRoots()
        {
            try
            {
                if (!File.Exists(PendingViewRootsPath)) return;
                foreach (string l in File.ReadAllLines(PendingViewRootsPath, Encoding.UTF8))
                {
                    string r = l.Trim();
                    if (r.Length == 0 || r.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                    // 只删我们自己建的目录：名字必须是 .tiefsee_filter_view 或 TiefseeFilterView
                    string name = Path.GetFileName(r.TrimEnd('\\', '/'));
                    if (name.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) || name.Equals("TiefseeFilterView", StringComparison.OrdinalIgnoreCase)) lock (_createdViewRoots) _oldViewRoots.Add(r);
                }
            }
            catch (Exception ex) { LogError("读翻看队列的清单失败", ex); }
        }

        private static void CleanupLeftoverViewDirsOnStartup()
        {
            try
            {
                List<string> roots; lock (_createdViewRoots) roots = new List<string>(_oldViewRoots);
                if (roots.Count == 0) return;
                foreach (string r in roots)
                {
                    if (!_running) return;
                    if (!Directory.Exists(Path.GetDirectoryName(r.TrimEnd('\\', '/')) ?? "")) continue; // 图库现在不在（盘没接上、文件夹改了名）：留在清单里，下次打开再看
                    try
                    {
                        if (Directory.Exists(r) && UnlinkDir(r) == 0)
                        {
                            // 只删以前留下的那几个队列：这会儿用户可能已经点了翻看，刚建好的不能一起删掉
                            foreach (string old in Directory.GetDirectories(r))
                            {
                                if (!_running) return;
                                bool mine; lock (_createdViewRoots) mine = _myViewDirs.Contains(old);
                                if (!mine) TryDeleteDirectory(old, 0);
                            }
                            Directory.Delete(r, false); // 只删空的
                        }
                    }
                    catch (Exception) { } // 删不掉的留到退出时再清
                    lock (_createdViewRoots) { _oldViewRoots.Remove(r); if (Directory.Exists(r)) _createdViewRoots.Add(r); } // 还在的留到退出时再清
                }
                lock (_createdViewRoots) RememberPendingViewRoots(_createdViewRoots.ToList());
            }
            catch (Exception ex) { LogError("启动时清理翻看队列失败", ex); }
        }

        /// <summary>dir 是指向别处的链接文件夹时只去掉链接本身，绝不进去删：1 = 去掉了，-1 = 没去掉，0 = 不是链接（普通文件夹）。</summary>
        private static int UnlinkDir(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0) return 0;
            try { Directory.Delete(dir, false); return 1; }
            catch (IOException ex) { return (ex.HResult & 0xFFFF) == 145 ? 0 : -1; } // 145 = 文件夹不是空的：云盘（OneDrive）里的普通文件夹也带这个标记
            catch (UnauthorizedAccessException) { return -1; }
        }

        /// <summary>
        /// 删除翻看队列目录（里面是指向原图的硬链接）。里面混进了指向别处的链接文件夹时只去掉链接。
        /// 返回目录是否已删干净。budgetMs &gt; 0 时超时提前返回 false。
        /// </summary>
        private static bool TryDeleteDirectory(string dir, int budgetMs) { return TryDeleteDirectory(dir, budgetMs, Stopwatch.StartNew()); }
        private static bool TryDeleteDirectory(string dir, int budgetMs, Stopwatch sw)
        {
            try
            {
                if (!Directory.Exists(dir)) return true;
                int link = UnlinkDir(dir); if (link != 0) return link > 0;
                foreach (string f in Directory.EnumerateFiles(dir))
                {
                    if (budgetMs > 0 && sw.ElapsedMilliseconds > budgetMs) return false;
                    DeleteViewFile(f);
                }
                bool all = true;
                foreach (string d in Directory.GetDirectories(dir)) if (!TryDeleteDirectory(d, budgetMs, sw)) all = false;
                if (!all) return false;
                Directory.Delete(dir, false);
                return true;
            }
            catch { return !Directory.Exists(dir); }
        }

        /// <summary>
        /// 删掉翻看队列里的一个硬链接。它和原图共用文件属性，所以不能一律改成 Normal（会清掉原图的只读 / 隐藏）；
        /// 原图是只读的时用系统的「忽略只读」删法，系统太老不支持时才去掉只读位再删。
        /// </summary>
        private static void DeleteViewFile(string f)
        {
            try { File.Delete(f); }
            catch (UnauthorizedAccessException)
            {
                try
                {
                    var attrs = File.GetAttributes(f);
                    if ((attrs & FileAttributes.ReadOnly) == 0 || DeleteIgnoreReadOnly(f)) return;
                    File.SetAttributes(f, attrs & ~FileAttributes.ReadOnly); File.Delete(f); LogWarn("翻看队列里的只读硬链接已删除（原图的只读属性被一并去掉）：" + f);
                }
                catch { }
            }
            catch { }
        }

        /// <summary>托盘图标：编译时嵌入的 assets\app.ico（按系统小图标尺寸取最合适的一帧），缺失时退回系统默认图标。</summary>
        private static Icon LoadAppIcon()
        {
            try
            {
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("TiefseeFilterApp.app.ico"))
                    if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
            }
            catch (Exception ex) { LogError("加载托盘图标失败", ex); }
            return SystemIcons.Application;
        }

        /// <summary>网页标签页图标 /favicon.ico：直接返回嵌入的 app.ico 原始字节。</summary>
        private static byte[] _appIconBytes;
        private static byte[] GetAppIconBytes()
        {
            if (_appIconBytes != null) return _appIconBytes;
            try
            {
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("TiefseeFilterApp.app.ico"))
                {
                    if (s == null) return null;
                    var ms = new MemoryStream(); s.CopyTo(ms);
                    _appIconBytes = ms.ToArray();
                }
            }
            catch { }
            return _appIconBytes;
        }

        private static int _shutdownStarted = 0;

        private static void ShutdownApp()
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) == 1) return;
            LogInfo("收到退出请求，正在关闭");
            _running = false;
            // 先把托盘图标去掉（v3.3）：后面等数据写完最多要几秒，部署脚本 / 安装包等不及会强制结束进程，
            // 那样托盘里会留下一个已经退出的旧版本图标（要鼠标移上去才消失）
            try
            {
                if (_uiForm != null && !_uiForm.IsDisposed)
                    _uiForm.Invoke((MethodInvoker)delegate { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; } });
            }
            catch { }
            try { if (_bgTimer != null) _bgTimer.Dispose(); } catch { }
            StopImageWatcher();
            try { if (_listener != null) _listener.Stop(); } catch { }
            StopLanListener();
            // 等正在写数据文件的线程写完再退出（审查 D2）；写入本身已是原子替换，这里只是尽量不在写到一半时退出。
            // 每把锁最多等 2 秒（部署脚本 / 安装包会在 6~8 秒后强制结束）。QCE 同步锁可能被长时间解析占用，不等它。
            WaitForLock(_moveLock, 4000, "移动图片"); // 正在批量移动：搬完手上这一张就停，把清单和星标记好（没等到也有一开始写的清单，下次打开能接着处理）
            WaitForLock(_starLock, 1000, "星标");
            WaitForLock(_configLock, 1000, "配置");
            FlushSourceArchiveOnExit(1500);
            CancelSimIndex(); FlushSimIndex(); CancelAnimIndex(); FlushAnimIndex(); CancelPrmIndex(); FlushPrmIndex(); FlushSameIndex(); FlushDiskBad();
            CloseDatabases(2500);
            // 清理「Tiefsee 翻看」的硬链接队列：最多花 1.5 秒，剩下的下次启动时清理
            CleanupViewDirs(1500);
            try
            {
                if (_uiForm != null && !_uiForm.IsDisposed)
                {
                    _uiForm.BeginInvoke((MethodInvoker)delegate
                    {
                        if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
                        Application.Exit();
                    });
                }
            }
            catch { Environment.Exit(0); }
        }

        private static void OpenBrowser(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private static Dictionary<string, int> NewEmptyStats()
        {
            return new Dictionary<string, int> { { "all", 0 }, { "novelai", 0 }, { "comfyui", 0 }, { "none", 0 }, { "other_ai", 0 } };
        }

        private static JavaScriptSerializer NewJson()
        {
            var jss = new JavaScriptSerializer();
            jss.MaxJsonLength = int.MaxValue;
            jss.RecursionLimit = 200;
            return jss;
        }

        // 配置文件读不了（被占用）时本次运行禁止写入，避免用默认值覆盖 QQ 收藏、QCE 设置等（审查 D5）
        private static readonly object _configLock = new object();
        private static bool _configWriteBlocked = false;

        private static void LoadConfig()
        {
            AppConfig loaded = null;
            int rc = LoadDataFile(ConfigPath, "配置文件", delegate(string text)
            {
                var c = NewJson().Deserialize<AppConfig>(text);
                if (c == null) return false;
                loaded = c;
                return true;
            });
            if (rc == LoadIoError)
            {
                _configWriteBlocked = true;
                AddDataWarning("config", "配置文件读不了（可能被其它程序占用），本次使用默认设置，设置改动不会保存。请关闭占用它的程序后重新启动检索器。");
            }
            if (loaded != null) _config = loaded;

            if (_config.fav_qqs == null) _config.fav_qqs = new List<QqFavorite>();
            AddNewDefaultPhRules(); // 自己改过过滤规则的人：补上新版本增加的默认规则（只补一次）
            DedupeFolderFavs();
            string lastClean = CleanFolderPath(_config.last_folder);   // 以前可能存下了「D:/图片」这种写法
            if (lastClean.Length > 0) _config.last_folder = lastClean;
            if (_config.page_size <= 0) _config.page_size = 100;
            _config.page_size = ClampPageSize(_config.page_size);
            _config.grid_cols = ClampGridCols(_config.grid_cols);
            if (_config.thumb_cache_limit_mb < 0) _config.thumb_cache_limit_mb = 0;

            if (string.IsNullOrEmpty(_config.tiefsee_exe))
            {
                string localTiefsee = Path.Combine(AppDir, "Tiefsee.exe");
                if (File.Exists(localTiefsee)) _config.tiefsee_exe = localTiefsee;
            }
            else if (StoreAppIdOf(_config.tiefsee_exe) != null && !File.Exists(_config.tiefsee_exe))
            {
                // 微软商店更新了 Tiefsee：文件夹名里的版本号变了，换成新的位置
                var storeExes = StoreTiefseeExes();
                if (storeExes.Count > 0) _config.tiefsee_exe = storeExes[0];
            }
            // QCE 自动开关是实验功能：之前已经设置过 QCE 目录的老用户保持打开，新用户默认关闭（审查 A1）；放在下面自动推测 QCE 目录之前
            if (_config.qce_auto_control == null) _config.qce_auto_control = !string.IsNullOrEmpty(_config.qce_dir);
            if (string.IsNullOrEmpty(_config.qce_export_dir))
                _config.qce_export_dir = DefaultQceExportsDir;
            if (_config.qce_export_groups == null) _config.qce_export_groups = new List<string>();
            if (_config.qce_new_group_days < 0) _config.qce_new_group_days = 30;
            // 旧配置只有 qce_launcher_path：按它（或正在运行的 QCE 进程）推测 QCE 目录，下次保存配置时写入
            if (string.IsNullOrEmpty(_config.qce_dir))
            {
                try { _config.qce_dir = GuessQceDir(); } catch { }
            }
        }

        private static bool SaveConfig()
        {
            if (_configWriteBlocked) { LogWarn("配置文件启动时读取失败，本次运行不写入（跳过保存）"); return false; }
            lock (_configLock)
            {
                try { WriteTextAtomic(ConfigPath, NewJson().Serialize(_config), true); return true; }
                catch (Exception ex) { LogError("保存配置失败", ex); return false; }
            }
        }

        private static Dictionary<string, int> GetFavCounts()
        {
            var res = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                if (_config.fav_qqs == null) return res;
                foreach (var f in _config.fav_qqs)
                {
                    if (f == null || string.IsNullOrEmpty(f.qq)) continue;
                    int c;
                    _qqCounts.TryGetValue(f.qq, out c);
                    res[f.qq] = c;
                }
            }
            return res;
        }
    }
}
