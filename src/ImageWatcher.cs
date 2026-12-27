using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // === 自动监控新图 ===
        // 2026-12-02（审查 S6 / D9 / P3 / F2）：
        //  · 缓冲区 64KB + 订阅 Error：事件溢出（QQ 一次拉一大批图）时对整个目录做一次增量核对，不再静默丢图；
        //  · 处理删除 / 改名：被清理掉的图从列表移除，若它是去重后的代表，同一张图的其它副本自动顶上；
        //  · 收录时先查缓存；读不了的文件（正在写入）稍后重试，不写进缓存，不把已收录的 AI 记录覆盖成「无数据」；
        //  · 列表索引增量更新（以前每来一张图都在全局锁里把 33 万条索引重建一遍）；图片升级为更优副本时保留原 id，勾选不会失效。
        private static readonly ConcurrentDictionary<string, DateTime> _pendingDeletes = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, int> _watchRetries = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static int _watcherOverflow = 0;
        private static readonly Dictionary<string, int> _reuseIdByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 从回收站还原的图沿用原来的 id；在 _stateLock 内访问
        private static readonly Dictionary<string, int> _reuseIdByMd5 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 在 _stateLock 内访问
        private static int _watchVersion = 0;      // 监控造成的数据变化次数（前端据此显示「有 N 张新图」而不是直接重排）
        private static int _watchAddedTotal = 0;   // 监控累计新增的图片数
        private const int MaxWatchRetries = 6;

        /// <summary>给图库开上监控。onlyToken 不为 0 = 只在图库没换过（_scanToken 还是它）时才开。开成了返回 true。</summary>
        private static bool UpdateImageWatcher(string folder, bool recursive, bool enabled, int onlyToken = 0)
        {
            lock (_watcherLock)
            {
                if (onlyToken != 0 && onlyToken != _scanToken) return false;
                StopImageWatcherInternal();
                Volatile.Write(ref _watchLost, 0);
                if (onlyToken == 0) { _watchFails = 0; _linkFails.Clear(); }
                if (!enabled && _libOffline) lock (_stateLock) { _scanError = "图库文件夹现在读不到，恢复后再点「扫描 / 刷新」"; } // 关掉了自动监控，不会自己更新了；_libOffline 留着，又打开时会核对一遍
                if (!enabled || string.IsNullOrEmpty(folder)) return false;
                try
                {
                    if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("文件夹不在");
                    var w = NewImageWatcher(folder, recursive, OnImageWatcherError);
                    _imgWatcher = w;
                    _watchStartTick = Environment.TickCount;
                    w.EnableRaisingEvents = true;
                    if (recursive)
                    {
                        try { _dirWatcher = NewDirWatcher(folder, OnImageWatcherError); _dirWatcher.EnableRaisingEvents = true; }
                        catch (Exception ex) { LogError("启动文件夹监控失败 " + folder, ex); } // 单个图片的监控照常
                        StartLinkWatchers(folder);
                    }
                    if (_libOffline) WatchLost(0); // 刚才图库不见过：让后台再核对一遍，把状态文字换回来
                    return true;
                }
                catch (Exception ex)
                {
                    _watchFails++; _watchStale = true;
                    if (_watchFails <= 3) LogError("启动新图监控失败，稍后再试 " + folder, ex); // 一直开不成的不刷日志
                    StopImageWatcherInternal();
                    WatchLost(Math.Max(10000, WatchBackoff()));
                    return false;
                }
            }
        }

        // ---------- 图库临时不见（移动硬盘拔了、网络硬盘断了、睡眠醒来盘还没好）----------
        // 监控对象一出错就自己停了，要重新开；图库读不到的时候列表原样留着，不能当成图都被删了。
        // 都在后台线程里做、不拿锁：断线的网络盘上看一眼「在不在」可能要卡十几秒。
        private static int _watchLost = 0;                       // 1 = 监控停了或没开成，等着重新开
        private static int _watchCheckTick = 0, _watchWait = 0;  // 上次去看的时间（Environment.TickCount）、隔多少毫秒再看
        private static int _watchStartTick = 0, _watchFails = 0; // 什么时候开的、连着几次没开成或刚开就停了（有的网络盘不支持监控：越试越慢，最慢 10 分钟一次）
        private static volatile bool _watchStale = false;        // 停着的时候可能漏了新图：重新开以后整个核对一遍
        private static volatile bool _libOffline = false;        // 图库现在读不到（在 _stateLock 内改）
        private static bool _scanCutShort = false;               // 刚要扫描图库就不见了：回来后重新扫描；在 _stateLock 内访问
        private static List<string> _scanUnread = null;          // 扫描到一半图库不见了，没读出来的图：回来后再读；在 _stateLock 内访问
        private static volatile List<string> _unreadDirs = null; // 列不出来的子文件夹（没有权限、链接指向的盘没接上……）：隔一阵再看看能不能打开
        private static int _unreadTick = 0, _unreadWait = 0;

        private static int WatchBackoff() { return _watchFails <= 1 ? 0 : (int)Math.Min(600000L, 10000L << Math.Min(_watchFails - 2, 10)); }
        private static void WatchLost(int waitMs)
        {
            _watchCheckTick = Environment.TickCount; _watchWait = waitMs;
            Volatile.Write(ref _watchLost, 1);
        }

        private static bool CanListDir(string dir)
        {
            try { using (var en = Directory.EnumerateFileSystemEntries(dir).GetEnumerator()) en.MoveNext(); return true; }
            catch (Exception) { return false; }
        }

        /// <summary>图库读不到了：列表先留着，网页的状态文字里说明一句，每 10 秒看一次回来没有。</summary>
        private static void SetLibraryOffline(int token, string folder)
        {
            if (!_config.auto_watch_images) return; // 没开自动监控：没人盯着它回来，照旧什么都不改
            string root = ""; try { root = Path.GetPathRoot(folder) ?? ""; } catch (Exception) { }
            string text = root.Length > 0 && !Directory.Exists(root) ? "图库所在的硬盘没接上" : Directory.Exists(folder) ? "图库文件夹现在打不开" : "图库文件夹不见了";
            lock (_watcherLock)
            {
                if (token != _scanToken) return;
                StopImageWatcherInternal(); // 已经没用了，别占着那个盘
                WatchLost(10000);
            }
            lock (_stateLock)
            {
                if (token != _scanToken || _libOffline && _scanError.EndsWith("自动更新")) return;
                _libOffline = true; _scanError = text + "，恢复后自动更新";
            }
            LogWarn(text + "，列表先留着，等它恢复：" + folder);
        }

        /// <summary>监控断过的话在这里重新开，再把整个文件夹核对一遍。返回 false = 图库还读不到，先别处理新图和删除。</summary>
        private static bool WatchReady()
        {
            if (Volatile.Read(ref _watchLost) == 0) return true;
            if (unchecked(Environment.TickCount - _watchCheckTick) < _watchWait) return !_libOffline;
            string folder; bool recursive, stealth, fast, dedupe; int token;
            lock (_stateLock)
            {
                if (_scanning || string.IsNullOrEmpty(_currentFolder)) return false; // 扫描完再说
                folder = _currentFolder; recursive = _currentRecursive; stealth = _currentStealth; fast = _currentFastAlpha; dedupe = _currentDedupe; token = _scanToken;
            }
            if (!CanListDir(folder)) { SetLibraryOffline(token, folder); return false; }
            bool wasOffline, rescan; List<string> again;
            lock (_stateLock)
            {
                if (token != _scanToken) return false; // 看的时候换了图库
                wasOffline = _libOffline; again = _scanUnread; _scanUnread = null;
                rescan = wasOffline && (_scanCutShort || again != null && again.Count > 2000);
                if (wasOffline) { _libOffline = false; _scanError = ""; _dataVersion++; } // 网页跟着刷新，状态文字换回张数
            }
            LogInfo((wasOffline ? "图库恢复了，" : "") + "重新开始监控新图：" + folder);
            if (rescan) { StartScan(folder, recursive, stealth, fast, dedupe, token); return false; }
            if (wasOffline) { ScheduleAnimIndex(5000); SchedulePrmIndex(8000); ScheduleMetaRecheck(8000); ScheduleSimIndex(15000); } // 断开期间后台没读成的，接着读
            bool started = UpdateImageWatcher(folder, recursive, _config.auto_watch_images, token);
            if (again != null) { DateTime ready = DateTime.UtcNow.AddSeconds(-10); foreach (string p in again) _pendingImages[p] = ready; }
            if (wasOffline || started && _watchStale) { _watchStale = false; Interlocked.Exchange(ref _watcherOverflow, 1); }
            return true;
        }

        /// <summary>记下这次列不出来的子文件夹，隔 30 秒看一次能不能打开（一直是那几个就越看越慢，最慢 10 分钟）。</summary>
        private static void RememberUnread(UnreadDirs unread)
        {
            var old = _unreadDirs; var now = unread.Dirs;
            if (now.Count == 0) { _unreadDirs = null; return; }
            bool same = old != null && old.Count == now.Count && !now.Except(old, StringComparer.OrdinalIgnoreCase).Any();
            bool probe = _unreadProbe; _unreadProbe = false; // 只有专门去试、还是打不开才等得更久；为别的事核对目录的不算
            _unreadWait = !same ? 30000 : probe ? Math.Min(_unreadWait * 2, 600000) : _unreadWait;
            _unreadTick = Environment.TickCount; _unreadDirs = now;
        }
        private static volatile bool _unreadProbe;
        private static bool UnreadDue() { return _unreadDirs != null && unchecked(Environment.TickCount - _unreadTick) >= _unreadWait; }
        private static void CheckUnreadDirs()
        {
            var dirs = _unreadDirs;
            if (dirs == null || !UnreadDue()) return;
            _unreadTick = Environment.TickCount;
            if (dirs.Take(50).Any(d => !Directory.Exists(d) || CanListDir(d))) { _unreadProbe = true; Interlocked.Exchange(ref _watcherOverflow, 1); } // 能打开了（或者真的没了）：核对一遍
            else _unreadWait = Math.Min(_unreadWait * 2, 600000);
        }

        // ---------- 整个文件夹移进来、改名、移走 ----------
        // 这时里面的图一条通知都没有，只有文件夹自己的一条，所以另外只盯文件夹的名字。
        // 不和图片合用一个：那样分不清删掉的是文件夹还是别的什么文件（.txt……），每删一个都要核对整个图库。
        private static FileSystemWatcher _dirWatcher;
        private static readonly ConcurrentDictionary<string, DateTime> _newDirs = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase), _goneDirs = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static FileSystemWatcher NewImageWatcher(string folder, bool recursive, ErrorEventHandler onError)
        {
            var w = new FileSystemWatcher(folder);
            w.IncludeSubdirectories = recursive;
            w.InternalBufferSize = 64 * 1024;
            w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
            w.Created += OnImageFileEvent;
            w.Changed += OnImageFileEvent;
            w.Renamed += OnImageFileRenamed;
            w.Deleted += OnImageFileDeleted;
            w.Error += onError;
            return w;
        }
        private static FileSystemWatcher NewDirWatcher(string folder, ErrorEventHandler onError)
        {
            var w = new FileSystemWatcher(folder);
            w.IncludeSubdirectories = true;
            w.InternalBufferSize = 64 * 1024;
            w.NotifyFilter = NotifyFilters.DirectoryName;
            w.Created += delegate (object s, FileSystemEventArgs e) { NoteDir(_newDirs, e.FullPath); };
            w.Deleted += delegate (object s, FileSystemEventArgs e) { NoteDir(_goneDirs, e.FullPath); };
            w.Renamed += delegate (object s, RenamedEventArgs e) { NoteDir(_goneDirs, e.OldFullPath); NoteDir(_newDirs, e.FullPath); };
            w.Error += onError;
            return w;
        }

        // ---------- 图库里指到别处的文件夹链接 ----------
        // 系统不报告链接里面的变化，每个链接单独开监控；收到的路径就是图库里的写法。链接那头出问题只停它自己的，不连累整个图库的监控。
        private const int MaxLinkWatch = 16;
        private static List<KeyValuePair<string, string>> _linkDirs = new List<KeyValuePair<string, string>>(); // 图库里的写法 → 真正的位置；这三个都在 _watcherLock 里用
        private static readonly Dictionary<string, FileSystemWatcher[]> _linkWatchers = new Dictionary<string, FileSystemWatcher[]>(StringComparer.OrdinalIgnoreCase); // 键 = 两种写法连在一起：链接改指别处时重新开
        private static readonly Dictionary<string, int> _linkFails = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static string LinkKey(KeyValuePair<string, string> l) { return l.Key + "|" + l.Value; }

        /// <summary>列完文件夹以后：记下跳过了哪些，收进来的链接开上监控。</summary>
        private static void RememberLinks(DirLinks links)
        {
            lock (_watcherLock)
            {
                if (links.Token != _scanToken) return;
                _skippedDirs = links.Skipped.Select(x => x.Key + "\\").ToList();
                var now = links.In.Take(MaxLinkWatch).ToList();
                if (links.In.Count > MaxLinkWatch && !now.SequenceEqual(_linkDirs)) LogInfo("图库里有 " + links.In.Count + " 个文件夹链接，只自动监控前 " + MaxLinkWatch + " 个里面的新图");
                _linkDirs = now;
                foreach (string k in _linkWatchers.Keys.Except(_linkDirs.Select(LinkKey), StringComparer.OrdinalIgnoreCase).ToList()) StopLinkWatcher(k);
                string folder; lock (_stateLock) { folder = _currentFolder ?? ""; }
                if (_imgWatcher != null) StartLinkWatchers(folder); // 没开自动监控、监控正停着：开的时候一起开（UpdateImageWatcher）
            }
        }
        private static void StartLinkWatchers(string folder)
        {
            foreach (var l in _linkDirs)
            {
                string k = LinkKey(l), dir = l.Key; int fails; _linkFails.TryGetValue(k, out fails);
                if (_linkWatchers.ContainsKey(k) || fails > 3 || !PathUnder(dir, folder.TrimEnd('\\') + "\\")) continue; // 不属于这个图库的是上一个图库留下的
                var ws = new FileSystemWatcher[2]; int opened = Environment.TickCount;
                try
                {
                    ErrorEventHandler onError = delegate (object s, ErrorEventArgs e) { Exception ex = e.GetException(); ThreadPool.QueueUserWorkItem(delegate { try { OnLinkWatcherError(k, ws, dir, opened, ex); } catch (Exception ex2) { LogError("文件夹链接的监控出错", ex2); } }); };
                    ws[0] = NewImageWatcher(dir, true, onError); ws[1] = NewDirWatcher(dir, onError);
                    _linkWatchers[k] = ws;
                    foreach (var w in ws) w.EnableRaisingEvents = true;
                }
                catch (Exception ex) { StopLinkWatcher(k); _linkFails[k] = fails + 1; if (fails == 0) Interlocked.Exchange(ref _watcherOverflow, 1); LogWarn("没能监控文件夹链接 " + dir + "（里面的新图要重新扫描才出现）：" + ex.Message); }
            }
        }
        private static void StopLinkWatcher(string key)
        {
            FileSystemWatcher[] ws; if (!_linkWatchers.TryGetValue(key, out ws)) return;
            _linkWatchers.Remove(key);
            foreach (var w in ws) if (w != null) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
        }
        // 不能直接在监控的出错通知里做：那时系统拿着这个监控自己的锁，而关掉监控（Dispose）也要这把锁。链接那头一断，两个监控同时来通知，会互相等住，之后换图库、退出都卡死
        private static void OnLinkWatcherError(string key, FileSystemWatcher[] from, string dir, int opened, Exception ex)
        {
            if (!(ex is InternalBufferOverflowException))
            {
                lock (_watcherLock)
                {
                    FileSystemWatcher[] now; if (!_linkWatchers.TryGetValue(key, out now) || now != from) return; // 两个监控会一起停，只算一次；已经重新开过的不管
                    StopLinkWatcher(key); int n; _linkFails.TryGetValue(key, out n); _linkFails[key] = unchecked(Environment.TickCount - opened) > 60000 ? 1 : n + 1; // 好好用了一阵才断的重新数：网络硬盘每次睡眠醒来都断一下，不能断够 4 次就再也不监控了
                }
            }
            LogWarn("文件夹链接的监控" + (ex is InternalBufferOverflowException ? "溢出" : "停了") + "，核对一次目录 " + dir + "：" + (ex != null ? ex.Message : ""));
            Interlocked.Exchange(ref _watcherOverflow, 1); // 核对时链接还在就会重新开上监控
        }

        private static void NoteDir(ConcurrentDictionary<string, DateTime> to, string dir)
        {
            if (string.IsNullOrEmpty(dir) || (dir + "\\").IndexOf("\\" + ViewDirName + "\\", StringComparison.OrdinalIgnoreCase) >= 0 || (dir + "\\").IndexOf("\\$Recycle.Bin\\", StringComparison.OrdinalIgnoreCase) >= 0 || InOwnThumbDir(dir) || HasBadDirName(dir + "\\")) return;
            to[dir] = DateTime.UtcNow;
        }
        private static HashSet<string> TakeSettledDirs(ConcurrentDictionary<string, DateTime> from)
        {
            var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase); DateTime cutoff = DateTime.UtcNow.AddSeconds(-1.8), d;
            foreach (var kv in from) if (kv.Value <= cutoff && from.TryRemove(kv.Key, out d)) res.Add(kv.Key);
            return res;
        }
        /// <summary>新出现的文件夹：只列它自己，把没见过的图交给收录；不见了的文件夹：里面以前有图才核对整个图库。</summary>
        private static void CheckMovedDirs(string folder)
        {
            var gone = TakeSettledDirs(_goneDirs); var added = TakeSettledDirs(_newDirs);
            string prefix = folder.TrimEnd('\\') + "\\";
            if (gone.Count > 0 && _dirById.Values.Any(d => HasSelfOrParentIn(d, gone, prefix.Length))) { Interlocked.Exchange(ref _watcherOverflow, 1); return; } // 新出现的也会一起核对到
            if (added.Count == 0) return;
            var files = new List<FileInfo>(); var links = new DirLinks();
            foreach (string d in added)
                if (d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !HasSelfOrParentIn(DirPart(d), added, prefix.Length) && !InSkippedDir(d) && Directory.Exists(d))
                {
                    if ((new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) != 0) links.Any = true; else files.AddRange(EnumerateImagesSafe(d, true, new UnreadDirs(), links));
                    if (links.Any) { Interlocked.Exchange(ref _watcherOverflow, 1); return; } // 新出现了文件夹链接：指到的地方可能已经在图库里，要整个核对才知道
                }
            if (files.Count == 0) return;
            lock (_stateLock) files.RemoveAll(fi => _knownPaths.Contains(fi.FullName));
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            foreach (var fi in files) _pendingImages.TryAdd(fi.FullName, ready); // 已经在等着的（可能还没写完）不动它
        }
        private static bool HasSelfOrParentIn(string dir, HashSet<string> set, int minLength)
        {
            for (; dir.Length >= minLength; dir = DirPart(dir)) if (set.Contains(dir)) return true;
            return false;
        }

        private static void StopImageWatcher() { lock (_watcherLock) { StopImageWatcherInternal(); } }
        private static void StopImageWatcherInternal()
        {
            if (_imgWatcher != null) { try { _imgWatcher.EnableRaisingEvents = false; _imgWatcher.Dispose(); } catch { } _imgWatcher = null; }
            if (_dirWatcher != null) { try { _dirWatcher.EnableRaisingEvents = false; _dirWatcher.Dispose(); } catch { } _dirWatcher = null; }
            foreach (string k in _linkWatchers.Keys.ToList()) StopLinkWatcher(k);
        }
        private static void OnImageFileEvent(object sender, FileSystemEventArgs e) { EnqueueWatchPath(e.FullPath); }
        private static void OnImageFileRenamed(object sender, RenamedEventArgs e) { EnqueueDeletePath(e.OldFullPath); EnqueueWatchPath(e.FullPath); }
        private static void OnImageFileDeleted(object sender, FileSystemEventArgs e) { EnqueueDeletePath(e.FullPath); }
        private static void OnImageWatcherError(object sender, ErrorEventArgs e)
        {
            Exception ex = e.GetException();
            if (ex is InternalBufferOverflowException)
            {
                LogWarn("新图监控事件溢出，稍后对整个目录做一次核对：" + ex.Message);
                Interlocked.Exchange(ref _watcherOverflow, 1);
                return;
            }
            // 不是事件太多，是监控停了（盘拔掉了、网络断了、文件夹被移走）：重新开，见 WatchReady
            if (Volatile.Read(ref _watchLost) == 1) return; // 图片和文件夹两个监控会一起停，只算一次
            _watchFails = unchecked(Environment.TickCount - _watchStartTick) > 60000 ? 1 : _watchFails + 1;
            if (_watchFails <= 3) { _watchStale = true; LogWarn("新图监控停了，稍后重新开：" + (ex != null ? ex.Message : "")); } // 每次刚开就停的，多半是这个盘不支持监控：不反复核对
            WatchLost(WatchBackoff());
        }

        private static bool IsWatchableImagePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || fullPath.IndexOf(ViewDirName, StringComparison.OrdinalIgnoreCase) >= 0 || fullPath.IndexOf("\\$Recycle.Bin\\", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            string ext = Path.GetExtension(fullPath);
            return !string.IsNullOrEmpty(ext) && ImageExts.Contains(ext) && !InOwnThumbDir(fullPath) && !HasBadDirName(fullPath);
        }

        private static void EnqueueWatchPath(string fullPath)
        {
            if (IsWatchableImagePath(fullPath)) _pendingImages[fullPath] = DateTime.UtcNow;
        }

        private static void EnqueueDeletePath(string fullPath)
        {
            if (IsWatchableImagePath(fullPath)) _pendingDeletes[fullPath] = DateTime.UtcNow;
        }

        private static bool HasPendingWatchWork()
        {
            return !_pendingImages.IsEmpty || !_pendingDeletes.IsEmpty || Volatile.Read(ref _watcherOverflow) == 1 || Volatile.Read(ref _watchLost) == 1 || UnreadDue() || !_newDirs.IsEmpty || !_goneDirs.IsEmpty;
        }

        /// <summary>
        /// 事件溢出、监控断过以后：枚举目录，与本目录已知文件比对，补上漏掉的新图与删除（枚举 14.5 万个文件约 0.2 秒）。
        /// 图库整个读不到时什么都不改，返回 false；只有几个子文件夹列不出来时，那里面的图先留着。
        /// </summary>
        private static bool ReconcileWatchedFolder(int token, string folder, bool recursive)
        {
            var sw = Stopwatch.StartNew();
            var unread = new UnreadDirs(); var links = new DirLinks { Token = token };
            var files = EnumerateImagesSafe(folder, recursive, unread, links);
            if (unread.Root) { SetLibraryOffline(token, folder); return false; }
            PathSet known;
            lock (_stateLock) { if (token != _scanToken) return false; known = new PathSet(_knownPaths); } // 核对的时候换了图库：列出来的不是这个图库的
            RememberUnread(unread); MergeSkippedDirs(folder, links);
            var onDisk = new PathSet();
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            int added = 0, removed = 0;
            foreach (var fi in files)
            {
                onDisk.Add(fi.FullName);
                if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; added++; }
            }
            int kept;
            foreach (string p in MissingPaths(known, onDisk, unread, out kept)) { _pendingDeletes[p] = ready; removed++; }
            NoteUnreadKept(kept, unread);
            LogInfo("新图监控核对目录完成：补收 " + added + " 个、移除 " + removed + " 个" + (kept > 0 ? "、暂时读不到先留着 " + kept + " 个" : "") + "，耗时 " + sw.ElapsedMilliseconds + " ms");
            return true;
        }
        private static bool _unreadNoted = false;
        private static void NoteUnreadKept(int kept, UnreadDirs unread)
        {
            if (kept > 0) _lastSyncNotice = "有 " + unread.Dirs.Count + " 个文件夹暂时打不开，里面的图先留在列表里";
            else if (_unreadNoted) _lastSyncNotice = "刚才打不开的文件夹恢复了";
            _unreadNoted = kept > 0;
        }

        private static readonly object _flushLock = new object();
        private static void FlushPendingImages()
        {
            if (!WatchReady()) return;
            CheckUnreadDirs();
            lock (_flushLock) { FlushPendingImagesCore(); }
        }
        /// <summary>立即处理待收录 / 待移除的文件（撤销移动等操作后调用，不受「自动监控新图」开关影响）。</summary>
        private static void FlushPendingImagesNow() { lock (_flushLock) { FlushPendingImagesCore(); } }

        private static void FlushPendingImagesCore()
        {
            bool isScanningNow, enableStealth, fastAlpha, dedupe, recursive;
            string folder; int token;
            lock (_stateLock) { token = _scanToken; isScanningNow = _scanning; folder = _currentFolder; enableStealth = _currentStealth; fastAlpha = _currentFastAlpha; dedupe = _currentDedupe; recursive = _currentRecursive; }
            if (isScanningNow || string.IsNullOrEmpty(folder)) return;

            if (Volatile.Read(ref _watcherOverflow) == 0 && _pendingImages.IsEmpty && _pendingDeletes.IsEmpty && _newDirs.IsEmpty && _goneDirs.IsEmpty) return;
            // 「文件没了」要先确定图库还读得到：盘掉线时什么都先不动，等它回来（WatchReady）
            if (!CanListDir(folder)) { SetLibraryOffline(token, folder); return; }
            try { CheckMovedDirs(folder); } catch (Exception ex) { LogError("核对移动过的文件夹失败", ex); }
            if (Interlocked.Exchange(ref _watcherOverflow, 0) == 1)
            {
                try { if (!ReconcileWatchedFolder(token, folder, recursive)) return; } catch (Exception ex) { LogError("新图监控核对目录失败", ex); }
            }

            DateTime cutoff = DateTime.UtcNow.AddSeconds(-1.8);
            var ready = new List<string>();
            foreach (var kv in _pendingImages)
            {
                if (kv.Value <= cutoff) { DateTime removed; if (_pendingImages.TryRemove(kv.Key, out removed)) ready.Add(kv.Key); }
            }
            var deletes = new List<string>();
            DateTime delCutoff = DateTime.UtcNow.AddSeconds(-1.0);
            foreach (var kv in _pendingDeletes)
            {
                if (kv.Value <= delCutoff) { DateTime removed; if (_pendingDeletes.TryRemove(kv.Key, out removed)) deletes.Add(kv.Key); }
            }
            if (ready.Count == 0 && deletes.Count == 0) return;

            var readyInfos = new List<FileInfo>();
            foreach (string fp in ready)
            {
                if (!fp.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || InSkippedDir(fp)) continue; // 旧目录残留的事件；重复的文件夹链接里的（旧版删的图还原、到期时）
                if (IsTrashed(fp) && !DropReplacedTrash(fp)) continue; // 在回收站里（ImageTrash.cs）；已经被同名的新图换掉的照收
                try
                {
                    var fi = new FileInfo(fp);
                    if (!fi.Exists) { deletes.Add(fp); continue; }
                    if (fi.Length > 0) readyInfos.Add(fi);
                }
                catch { }
            }

            var qqMap = readyInfos.Count > 0 ? LoadQqMap(folder) : new QqLookup(0);
            int cacheVer = GetTargetCacheVer(enableStealth, fastAlpha);
            var newRecs = new List<ImageRecord>();
            var newCache = new List<CacheEntry>();
            foreach (var fi in readyInfos)
            {
                try
                {
                    long ticks = TicksOf(fi), size = fi.Length;
                    CacheEntry old = CacheGet(fi.FullName);
                    if (IsCacheHit(old, ticks, size, cacheVer))
                    {
                        string q = old.qq ?? "";
                        if (qqMap.Count > 0) { string mapped = ResolveSenderQq(fi.FullName, new Dictionary<string, string>(), qqMap); if (!string.IsNullOrEmpty(mapped)) q = mapped; }
                        newRecs.Add(NewRecordFromCache(fi, old, q));
                        continue;
                    }
                    var meta = ClassifyMetadata(fi.FullName, enableStealth, fastAlpha);
                    if (meta.ReadFailed)
                    {
                        int n = _watchRetries.AddOrUpdate(fi.FullName, 1, delegate(string k, int v) { return v + 1; });
                        if (n <= MaxWatchRetries && !DiskBadSkip(fi.FullName, true)) { _pendingImages[fi.FullName] = DateTime.UtcNow; continue; } // 正在写入：稍后再读
                        // 多次读不了：先按「无数据」显示，但不写缓存，下次扫描再读
                        int dummyRetry; _watchRetries.TryRemove(fi.FullName, out dummyRetry);
                        newRecs.Add(NewRecordFromMeta(fi, meta, ResolveSenderQq(fi.FullName, meta.Chunks, qqMap)));
                        continue;
                    }
                    int dummy; _watchRetries.TryRemove(fi.FullName, out dummy);
                    // 与扫描路径相同的保护：同一文件已解析出 AI 来源而这次读成「无数据」时保留旧结果
                    if (meta.Source == "none" && old != null && old.t == ticks && old.s == size && old.src != "none")
                    {
                        meta.Source = old.src; meta.Prompt = old.pr ?? "";
                        if (string.IsNullOrEmpty(meta.Model)) meta.Model = old.mdl ?? "";
                    }
                    string qq = ResolveSenderQq(fi.FullName, meta.Chunks, qqMap);
                    newRecs.Add(NewRecordFromMeta(fi, meta, qq));
                    newCache.Add(new CacheEntry { p = fi.FullName, t = ticks, s = size, v = cacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq });
                }
                catch (Exception ex) { LogError("收录新图失败 " + fi.FullName, ex); }
            }
            if (newCache.Count > 0 && AppendCacheEntries(newCache))
            {
                var saved = new HashSet<string>(newCache.Select(ce => ce.p), StringComparer.Ordinal);
                foreach (var r in newRecs) if (!r.tomatoMeta && saved.Contains(r.path)) r.KeepPromptInDb(PathKey(r.path)); // 已经在库里了，内存里不再留原文
            }
            if (newRecs.Count > 0) ApplySourceArchive(newRecs);
            var batch = newRecs;
            if (dedupe && newRecs.Count > 1) { int skipDummy; newRecs = DeduplicateImageRecords(newRecs, out skipDummy); }

            var reevaluate = new List<string>();
            lock (_stateLock)
            {
                if (_scanning || !folder.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase)) return;
                int addedCount = 0, upgradedCount = 0, removedCount = 0;

                // 1) 删除 / 改名走的旧路径
                foreach (string p in deletes)
                {
                    if (File.Exists(p) && !IsTrashed(p) && !InSkippedDir(p)) continue; // 删除后又被写回来了，交给新增流程（放进回收站的文件还在磁盘上，照样移出列表）
                    _knownPaths.Remove(p);
                    ImageRecord rec;
                    if (!_recByPath.TryGetValue(p, out rec)) continue;
                    RemoveRecordLocked(rec);
                    removedCount++;
                    if (dedupe && !string.IsNullOrEmpty(rec.md5)) { reevaluate.Add(rec.md5); _reuseIdByMd5[rec.md5] = rec.id; } // 同一张图的其它副本顶上来时沿用这个 id
                }

                // 2) 新增 / 更新
                foreach (var nr in newRecs)
                {
                    bool wasKnown = !_knownPaths.Add(nr.path);
                    ImageRecord old;
                    if (_recByPath.TryGetValue(nr.path, out old))
                    {
                        ReplaceRecordLocked(old, nr);
                        upgradedCount++;
                        continue;
                    }
                    if (dedupe && !string.IsNullOrEmpty(nr.md5) && _recByMd5.TryGetValue(nr.md5, out old))
                    {
                        if (IsBetterImageRecord(nr, old))
                        {
                            if (string.IsNullOrEmpty(nr.sender_qq) && !string.IsNullOrEmpty(old.sender_qq)) { nr.sender_qq = old.sender_qq; nr.sender_name = old.sender_name; nr.group_id = old.group_id; nr.source_kind = old.source_kind; }
                            ReplaceRecordLocked(old, nr);
                            upgradedCount++;
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(old.sender_qq) && !string.IsNullOrEmpty(nr.sender_qq)) { old.sender_qq = nr.sender_qq; AdjustQqCountLocked(nr.sender_qq, 1); }
                            if (!wasKnown) _dedupedCount++;
                        }
                        continue;
                    }
                    int reuse;
                    if (!string.IsNullOrEmpty(nr.md5) && _reuseIdByMd5.TryGetValue(nr.md5, out reuse) && !_recordsById.ContainsKey(reuse)) { nr.id = reuse; _reuseIdByMd5.Remove(nr.md5); }
                    else if (_reuseIdByPath.TryGetValue(nr.path, out reuse) && !_recordsById.ContainsKey(reuse)) { nr.id = reuse; _reuseIdByPath.Remove(nr.path); }
                    else nr.id = Interlocked.Increment(ref _nextRecordId);
                    _recordsById[nr.id] = nr;
                    _recByPath[nr.path] = nr;
                    if (!string.IsNullOrEmpty(nr.md5)) _recByMd5[nr.md5] = nr;
                    AdjustStatsLocked(nr, 1);
                    addedCount++;
                }
                foreach (var r in batch) if (_knownPaths.Add(r.path)) _dedupedCount++; // 同一批里被合并掉的那几份（原图和缩略图一起到）也要记下，显示的那份没了、移走了才顶得上来
                if (addedCount == 0 && upgradedCount == 0 && removedCount == 0) return;

                _watchAddedTotal += addedCount;
                _watchVersion++;
                var parts = new List<string>();
                if (addedCount > 0) parts.Add("自动收录了 " + addedCount + " 张新图");
                if (upgradedCount > 0) parts.Add(upgradedCount + " 张换成了更优版本");
                if (removedCount > 0) parts.Add(removedCount + " 张已从磁盘删除");
                _lastSyncNotice = string.Join("，", parts.ToArray());
                SyncRecordsListLocked();
                _dataVersion++;
                if (removedCount > 0) SameViewChanged(); // 少了图：下次整理「相同的图」不能跳过
                if (addedCount > 0 || upgradedCount > 0) ScheduleSimIndexForNew(8000); // 新收录的图也补上相似图指纹
                if (addedCount > 0 || upgradedCount > 0 || removedCount > 0) { ScheduleAnimIndexForNew(4000); SchedulePrmIndexForNew(6000); } // 新图也识别是不是动图，并重算动图张数
            }

            // 被删除的代表图：同一张图的其它副本（Ori / Thumb）重新参与收录
            if (reevaluate.Count > 0)
            {
                foreach (string p in KnownFilesOfMd5(reevaluate)) _pendingImages[p] = DateTime.UtcNow.AddSeconds(-10);
            }
        }

        // ---------- 增量维护列表（调用方持有 _stateLock） ----------
        // 只改 _recordsById / 路径 / MD5 索引与计数（都是 O(1)），一批改完后用 SyncRecordsListLocked 一次性重建 _records（O(n) 一次）。
        // 以前每张图都在列表里 IndexOf / Remove / Insert(0)，QQ 一次拉一千张原图或清理一万张缓存时会在全局锁里卡很久。
        // _records 的顺序没有含义（查询时都会重新排序），所以直接取 _recordsById.Values。
        private static void SyncRecordsListLocked()
        {
            _records = new List<ImageRecord>(_recordsById.Values);
        }

        private static void RemoveRecordLocked(ImageRecord rec)
        {
            _recordsById.Remove(rec.id);
            _recByPath.Remove(rec.path);
            ImageRecord m;
            if (!string.IsNullOrEmpty(rec.md5) && _recByMd5.TryGetValue(rec.md5, out m) && ReferenceEquals(m, rec)) _recByMd5.Remove(rec.md5);
            AdjustStatsLocked(rec, -1);
        }

        /// <summary>用 nr 顶替 old（同一路径更新，或同一张图换成更优副本）：沿用 old 的 id，前端的勾选 / 选中不会失效。</summary>
        private static void ReplaceRecordLocked(ImageRecord old, ImageRecord nr)
        {
            nr.id = old.id;
            _recordsById[nr.id] = nr;
            if (!string.Equals(old.path, nr.path, StringComparison.OrdinalIgnoreCase)) _recByPath.Remove(old.path);
            _recByPath[nr.path] = nr;
            if (!string.IsNullOrEmpty(old.md5)) { ImageRecord m; if (_recByMd5.TryGetValue(old.md5, out m) && ReferenceEquals(m, old)) _recByMd5.Remove(old.md5); }
            if (!string.IsNullOrEmpty(nr.md5)) _recByMd5[nr.md5] = nr;
            AdjustStatsLocked(old, -1);
            AdjustStatsLocked(nr, 1);
        }

        private static void AdjustStatsLocked(ImageRecord r, int delta)
        {
            var stats = new Dictionary<string, int>(_stats);
            int c;
            stats.TryGetValue("all", out c); stats["all"] = Math.Max(0, c + delta);
            stats.TryGetValue(r.source ?? "none", out c); stats[r.source ?? "none"] = Math.Max(0, c + delta);
            _stats = stats; // 换新对象：/api/scan_status 序列化时拿到的是不会再被修改的字典
            if (!string.IsNullOrEmpty(r.sender_qq)) AdjustQqCountLocked(r.sender_qq, delta);
        }

        private static void AdjustQqCountLocked(string qq, int delta)
        {
            int c;
            _qqCounts.TryGetValue(qq, out c);
            c += delta;
            if (c <= 0) _qqCounts.Remove(qq); else _qqCounts[qq] = c;
        }
    }
}
