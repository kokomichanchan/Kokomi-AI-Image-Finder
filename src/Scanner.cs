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
        // === 扫描、无损去重与筛选 ===
        // onlyToken 不为 0 = 只在这期间没换过图库时才扫（后台自己重新扫描用）
        private static void StartScan(string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, int onlyToken = 0)
        {
            int token;
            WarmLibrary restore = null, stashed = null;
            CancelSimIndex(); CancelAnimIndex(); CancelMetaRecheck(); CancelPrmIndex(); // 先让后台的相似图索引 / 动图识别 / 读参数停下，扫完再接着做
            RetrySoftDiskBad();
            _animCount = 0; _animDone = 0; _animTotal = 0; Interlocked.Increment(ref _animVersion); // 换图库：动图张数等识别完再显示
            lock (_stateLock)
            {
                if (onlyToken != 0 && onlyToken != _scanToken) return;
                _scanToken++; token = _scanToken;
                _libOffline = false; _scanCutShort = false; _scanUnread = null; _unreadDirs = null; _unreadNoted = false;
                // v3.4：切换图库时把刚才那个图库整理好的结果留在内存里 10 分钟；切回来直接显示，再在后台和文件夹对账
                bool sameAsCurrent = SameLibrarySettings(_currentFolder, _currentRecursive, _currentStealth, _currentFastAlpha, _currentDedupe, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb);
                var w = _warm;
                if (!sameAsCurrent && w != null && SameLibrarySettings(w.Folder, w.Recursive, w.Stealth, w.FastAlpha, w.Dedupe, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb)) restore = w;
                if (!sameAsCurrent)
                {
                    if (!_scanning && !string.IsNullOrEmpty(_currentFolder) && _records.Count > 0)
                    {
                        stashed = new WarmLibrary
                        {
                            Folder = _currentFolder, Recursive = _currentRecursive, Stealth = _currentStealth, FastAlpha = _currentFastAlpha, Dedupe = _currentDedupe,
                            Records = _records, ById = _recordsById, Known = _knownPaths, ByPath = _recByPath, ByMd5 = _recByMd5, Deduped = _dedupedCount, ScanGen = _scanGen, SavedAt = DateTime.UtcNow
                        };
                        _warm = stashed;
                    }
                    else if (restore != null) _warm = null;
                }
                _currentFolder = folder; _currentRecursive = recursive;
                _currentStealth = enableStealth; _currentFastAlpha = fastAlphaOnly; _currentDedupe = dedupeOriThumb;
                _total = 0; _done = 0; _scanError = "";
                ResetRecordIndexLocked();
                if (restore != null)
                {
                    _records = restore.Records; _recordsById = restore.ById; _dedupedCount = restore.Deduped; _scanGen = restore.ScanGen;
                    _knownPaths = restore.Known; _recByPath = restore.ByPath; _recByMd5 = restore.ByMd5;
                    _total = _done = _knownPaths.Count; // 和正常扫描一样：文件数
                    RecountStatsLocked();
                    _scanning = false; _dataVersion++;
                }
                else
                {
                    _scanning = true; _dedupedCount = 0;
                    _records = new List<ImageRecord>();
                    _recordsById = new Dictionary<int, ImageRecord>();
                    _qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                }
            }
            DateTime dummy;
            foreach (var k in _pendingImages.Keys.ToList()) _pendingImages.TryRemove(k, out dummy); // 切目录时丢弃旧目录的待收录新图（审查 S6）
            foreach (var k in _pendingDeletes.Keys.ToList()) _pendingDeletes.TryRemove(k, out dummy);
            _newDirs.Clear(); _goneDirs.Clear();
            UpdateImageWatcher(folder, recursive, _config.auto_watch_images);
            if (stashed != null) ScheduleWarmRelease(stashed);
            if (restore != null)
            {
                LogInfo("切回 10 分钟内看过的图库，直接显示 " + restore.Records.Count + " 张，后台核对文件夹：" + folder);
                ScheduleTomatoMeta(12000);
                ScheduleSimIndex(15000);
                ScheduleAnimIndex(3000); ScheduleMetaRecheck(8000);
                SchedulePrmIndex(6000);
                ThreadPool.QueueUserWorkItem(delegate { VerifyRestoredLibrary(token, folder, recursive); });
            }
            else ThreadPool.QueueUserWorkItem(delegate { RunScan(token, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb); });
        }

        // ---------- 记住上一个图库（v3.4）----------
        private sealed class WarmLibrary
        {
            public string Folder; public bool Recursive, Stealth, FastAlpha, Dedupe;
            public List<ImageRecord> Records; public Dictionary<int, ImageRecord> ById; public PathSet Known;
            public Dictionary<string, ImageRecord> ByPath, ByMd5; public int Deduped, ScanGen; public DateTime SavedAt;
        }
        private static WarmLibrary _warm;              // 在 _stateLock 内访问
        private static System.Threading.Timer _warmTimer;
        private const int WarmKeepMinutes = 10;
        private static int _warmKeepSecondsOverride = 0; // 测试用：--warm-seconds=N

        private static bool SameLibrarySettings(string f1, bool r1, bool s1, bool a1, bool d1, string f2, bool r2, bool s2, bool a2, bool d2)
        {
            if (string.IsNullOrEmpty(f1) || string.IsNullOrEmpty(f2)) return false;
            return string.Equals(f1.Trim().TrimEnd('\\', '/'), f2.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) && r1 == r2 && s1 == s2 && a1 == a2 && d1 == d2;
        }

        /// <summary>10 分钟后还没切回来：放掉记住的图库，内存还给系统。</summary>
        private static void ScheduleWarmRelease(WarmLibrary w)
        {
            var old = _warmTimer;
            _warmTimer = new System.Threading.Timer(delegate
            {
                bool released = false;
                lock (_stateLock) { if (ReferenceEquals(_warm, w)) { _warm = null; released = true; } }
                if (released) { LogInfo("记住的图库 " + (_warmKeepSecondsOverride > 0 ? _warmKeepSecondsOverride + " 秒" : WarmKeepMinutes + " 分钟") + "没切回来，已释放：" + w.Folder); ScheduleCompactingGc(w.Records.Count * 2); }
            }, null, _warmKeepSecondsOverride > 0 ? _warmKeepSecondsOverride * 1000 : WarmKeepMinutes * 60 * 1000, System.Threading.Timeout.Infinite);
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        /// <summary>删除图库时：记住的正好是它（或它的上下级）就一起放掉。</summary>
        private static void DropWarmLibraryUnder(string folder)
        {
            lock (_stateLock)
            {
                var w = _warm;
                if (w == null) return;
                string a = w.Folder.Trim().TrimEnd('\\', '/') + "\\", b = (folder ?? "").Trim().TrimEnd('\\', '/') + "\\";
                if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)) _warm = null;
            }
        }

        /// <summary>
        /// 切回记住的图库后：在后台和文件夹对账——新增的图补收、修改过的重新读、已经删掉的移除（交给新图监控的同一套处理，记录 id 不变）；
        /// 顺便按最新的来源档案刷新发送者（不在这个图库时可能导入过新的聊天记录）。
        /// </summary>
        private static void VerifyRestoredLibrary(int token, string folder, bool recursive)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                List<ImageRecord> snapshot;
                lock (_stateLock) { if (token != _scanToken) return; snapshot = new List<ImageRecord>(_records); }
                ApplySourceArchive(snapshot);
                lock (_stateLock) { if (token != _scanToken) return; RecountStatsLocked(); _dataVersion++; }

                var unread = new UnreadDirs(); var links = new DirLinks { Token = token };
                var files = EnumerateImagesSafe(folder, recursive, unread, links);
                if (unread.Root) { SetLibraryOffline(token, folder); return; } // 盘又不见了：先照原来的显示
                PathSet known;
                var recInfo = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase); // 记录自己的修改时间和大小（别的图库这期间可能重读过同一个文件，比缓存更准）
                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    known = new PathSet(_knownPaths);
                    foreach (var r in _records) recInfo[r.path] = new long[] { r.mtime, r.size };
                }
                var onDisk = new PathSet();
                DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                int added = 0, changed = 0, removed = 0;
                var mine = new List<string>(); var mineDel = new List<string>();
                {
                    var table = LoadFileTable(false);
                    foreach (var fi in files)
                    {
                        onDisk.Add(fi.FullName);
                        if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); added++; continue; }
                        long[] ri;
                        if (recInfo.TryGetValue(fi.FullName, out ri))
                        {
                            if (ri[0] != TicksOf(fi) || ri[1] != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                            continue;
                        }
                        FileRow row; // 去重时被合并掉的副本没有记录：和索引比
                        if (!table.TryGet(PathKey(fi.FullName), out row) || row.T != TicksOf(fi) || row.S != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                    }
                }
                int kept;
                foreach (string p in MissingPaths(known, onDisk, unread, out kept)) { _pendingDeletes[p] = ready; mineDel.Add(p); removed++; }
                bool switched;
                lock (_stateLock) { switched = token != _scanToken; }
                if (switched)
                {
                    // 这期间又切走了：只撤掉自己加的，不动新图库的监控事件
                    DateTime d;
                    foreach (string k in mine) _pendingImages.TryRemove(k, out d);
                    foreach (string k in mineDel) _pendingDeletes.TryRemove(k, out d);
                    return;
                }
                RememberUnread(unread); MergeSkippedDirs(folder, links);
                NoteUnreadKept(kept, unread);
                if (added + changed + removed > 0) FlushPendingImagesNow();
                LogInfo("切回的图库后台核对完成：补收 " + added + "、重新读 " + changed + "、移除 " + removed + (kept > 0 ? "、暂时读不到先留着 " + kept : "") + "，耗时 " + sw.ElapsedMilliseconds + " ms");
            }
            catch (Exception ex) { LogError("切回图库后台核对", ex); }
        }

        private static string _scanError = ""; // 最近一次扫描失败的原因（/api/scan_status 返回，审查 S8）

        /// <summary>列不出来的文件夹（盘没接上、网络断了、没有权限）：里面的图只是暂时看不到，不能当成已经删掉。</summary>
        private sealed class UnreadDirs
        {
            internal bool Root;   // 整个图库都读不到
            internal readonly List<string> Dirs = new List<string>();
            internal int Skipped; // 读不了、没有列出来的单张图（路径太长）
            internal int BadNames; // 名字以点或空格结尾的文件夹
            private int _logged;
            internal void Skip(string path, string why) { if (Interlocked.Increment(ref Skipped) <= 20) LogWarn("这张图没有列出来（" + why + "）：" + path); }
            internal bool Covers(string path)
            {
                if (Root) return true;
                foreach (string d in Dirs) if (path.Length > d.Length && path[d.Length] == '\\' && path.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            internal void Note(string root, string dir, Exception ex)
            {
                lock (Dirs)
                {
                    if (Root || Dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) return;
                    if (dir.Length > root.Length && ex is DirectoryNotFoundException && Directory.Exists(root) && !Directory.Exists(dir)) return; // 图库还在、它不在了：正好这时被删掉了
                    if (++_logged <= 20) LogWarn("枚举目录失败 " + dir + "：" + ex.Message);
                    if (dir.Length <= root.Length) { Root = true; return; }
                    if (ex is PathTooLongException) return;   // 路径太长，从来就没列出来过
                    Dirs.Add(dir);
                }
            }
        }

        /// <summary>
        /// 用 DirectoryInfo.EnumerateFiles 枚举：大小与修改时间直接来自目录列表，不再对每个文件单独查询属性
        /// （实测 14.5 万个文件：4.5 秒 → 0.16 秒）。返回大小 > 0 的图片文件。列不出来的文件夹记在 unread 里，遇到的文件夹链接记在 links 里。
        /// 扫描途中用户换了图库就停下来，返回的不完整：调用方要先核对 _scanToken 再用。
        /// </summary>
        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive, UnreadDirs unread, DirLinks links)
        {
            // 先找出所有子文件夹（数量少），再多个文件夹同时列文件（v3.4：固态硬盘上快很多，QQ 图库按月份 / Ori / Thumb 正好分成几十个文件夹）
            var dirs = new List<DirectoryInfo>();
            var stack = new Stack<DirectoryInfo>();
            var rootDir = new DirectoryInfo(folder);
            stack.Push(rootDir);
            // 文件夹链接（mklink /J、/D）放到最后看：真正的文件夹都走完了，才知道它指到的地方是不是已经列过。没有链接的图库不多花时间
            var linked = new Queue<KeyValuePair<DirectoryInfo, string>>();                  // 链接 → 它自己所在的真正位置
            string text = rootDir.FullName.TrimEnd('\\'), real = null, rootReal = null;     // 正在走的这一块（图库本身，或者一个链接）：图库里的写法 → 真正的位置
            Dictionary<string, string> seen = null; int followed = 0;                       // 走过的：真正的位置 → 图库里的写法
            while (true)
            {
                while (stack.Count > 0)
                {
                    if (links.Cancelled) return new List<FileInfo>();
                    var dir = stack.Pop();
                    if (seen != null)
                    {
                        string t = dir.FullName.TrimEnd('\\'), r = real + t.Substring(text.Length), shown;
                        if (seen.TryGetValue(r, out shown)) { links.Skipped.Add(new KeyValuePair<string, string>(t, shown)); continue; }
                        seen[r] = t;
                    }
                    dirs.Add(dir);
                    if (!recursive) continue;
                    try
                    {
                        foreach (var sub in dir.EnumerateDirectories())
                        {
                            if (sub.Name.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) || sub.Name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)) continue; // 图库是整个盘时不收回收站里的图
                            if (HasBadDirName(sub.ToString() + "\\")) { if (Interlocked.Increment(ref unread.BadNames) <= 20) LogWarn("文件夹的名字以点或空格结尾，里面的图读不了：" + dir.FullName.TrimEnd('\\') + "\\" + sub); continue; }
                            if (IsOwnThumbDir(sub.FullName)) { links.OwnThumbs = sub.FullName; continue; }
                            if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) { stack.Push(sub); continue; }
                            if (real == null) { var rl = RealOf(rootDir.FullName); real = rootReal = rl != null && rl.Path.Length > 0 ? rl.Path : text; }
                            linked.Enqueue(new KeyValuePair<DirectoryInfo, string>(sub, real + sub.FullName.TrimEnd('\\').Substring(text.Length)));
                        }
                    }
                    catch (Exception ex) { unread.Note(rootDir.FullName, dir.FullName, ex); }
                }
                if (linked.Count == 0) break;
                links.Any = true;
                if (seen == null)
                {
                    seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in dirs) { string t = d.FullName.TrimEnd('\\'); seen[real + t.Substring(text.Length)] = t; }
                }
                var next = linked.Dequeue(); string link = next.Key.FullName.TrimEnd('\\'), at; var loc = RealOf(link);
                if (loc == null) { NoteUnreadLink(rootDir.FullName, next.Key, unread); continue; } // 指到的盘没接上、没有权限：里面的图先留着
                string to = loc.Path.Length > 0 ? loc.Path : "id:" + loc.Id; // 没有盘符的盘问不出路径，按编号认
                if (!seen.TryGetValue(to, out at) && loc.Path.Length == 0) at = dirs.Where(d => { var x = RealOf(d.FullName); return x != null && x.Id == loc.Id; }).Select(d => d.FullName.TrimEnd('\\')).FirstOrDefault();
                if (at != null) { links.Skipped.Add(new KeyValuePair<string, string>(link, at)); continue; }
                if (!to.Equals(next.Value, StringComparison.OrdinalIgnoreCase)) // 相等 = 不是链接，是云盘之类带同样标记的普通文件夹
                {
                    if (PathUnder(next.Value + "\\", to + "\\") || PathUnder(rootReal + "\\", to + "\\")) { LogInfo("文件夹链接绕回了上级，不往里走：" + link); continue; }
                    if (++followed > 2000) { LogWarn("图库里的文件夹链接太多，后面的不再看"); break; }
                    links.In.Add(new KeyValuePair<string, string>(link, to));
                }
                text = link; real = to; stack.Push(next.Key);
            }
            if (links.Token != 0) RememberLinks(links); // 先开始监控链接里的变化，再列文件：中间来的新图不会漏
            var parts = new List<FileInfo>[dirs.Count];
            var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
            Parallel.For(0, dirs.Count, po, i =>
            {
                var local = new List<FileInfo>();
                parts[i] = local;
                if (links.Cancelled) return;
                try
                {
                    foreach (var fi in dirs[i].EnumerateFiles())
                    {
                        string ext = fi.Extension;
                        if (string.IsNullOrEmpty(ext) || !ImageExts.Contains(ext) || fi.Length <= 0 || IsTrashed(fi.FullName)) continue; // 在回收站里的不收
                        // 有问题的单张在这里就跳过，不能连累整个图库
                        if (fi.FullName.Length >= 260) { unread.Skip(fi.FullName, "完整路径到了 260 个字，读不了"); continue; }
                        local.Add(fi);
                    }
                }
                catch (Exception ex) { unread.Note(rootDir.FullName, dirs[i].FullName, ex); }
            });
            if (unread.Dirs.Count > 0 && !Directory.Exists(folder)) unread.Root = true; // 列到一半盘不见了
            int total = 0;
            foreach (var p in parts) total += p.Count;
            var list = new List<FileInfo>(total);
            foreach (var p in parts) list.AddRange(p);
            return list;
        }

        /// <summary>
        /// 路径里有名字以点或空格结尾的文件夹（别的系统打的压缩包里会有，如「画集.」）。系统会把结尾的点和空格去掉再找，
        /// 读到、删到的是旁边那个「画集」里的同名图，所以这种文件夹整个不收。
        /// </summary>
        private static bool HasBadDirName(string path)
        {
            return path.IndexOf(".\\", StringComparison.Ordinal) >= 0 || path.IndexOf(" \\", StringComparison.Ordinal) >= 0;
        }

        private static void NoteUnreadLink(string root, DirectoryInfo link, UnreadDirs unread)
        {
            Exception why = new IOException("查不到这个文件夹链接指到哪里");
            try { using (var en = link.EnumerateFileSystemInfos().GetEnumerator()) en.MoveNext(); } catch (Exception ex) { why = ex; }
            unread.Note(root, link.FullName, why);
        }

        /// <summary>文件的修改时间。写坏了的（公元 9999 年以后，解压或拷贝出错会这样）系统函数会报错：当成 1601 年，图照样能看，不连累整个图库。</summary>
        private static long TicksOf(FileInfo fi)
        {
            try { return fi.LastWriteTimeUtc.Ticks; }
            catch (ArgumentOutOfRangeException) { return DateTime.FromFileTimeUtc(0).Ticks; }
        }

        // ---------- 记录构建 ----------
        /// <summary>填好记录的提示词 / 模型及其搜索用小写文本。小写文本与原文相同（全是小写）时共用同一个字符串，省内存（审查 P1）。</summary>
        private static void SetRecordText(ImageRecord r, string source, string model, string prompt)
        {
            r.source = string.Intern(string.IsNullOrEmpty(source) ? "none" : source);
            model = model ?? "";
            r.model = model.Length == 0 ? "" : string.Intern(model);
            r.model_lower = model.Length == 0 ? "" : string.Intern(LowerShared(model));
            r.prompt = prompt ?? "";
            int negStart;
            r.prompt_lower = BuildSearchLower(r.prompt, out negStart);
            r.neg_start = negStart;
        }

        private static string LowerShared(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            for (int i = 0; i < s.Length; i++) { char c = s[i]; if (char.ToLowerInvariant(c) != c) return s.ToLowerInvariant(); }
            return s;
        }

        /// <summary>
        /// 搜索用文本：正向在前；能识别出负向时以 \u0001 分隔接在后面，negStart 为负向起点（审查 S5）。
        /// NAI：第一行以「[UC] 」开头的行之后都是负向（含 [角色N 负向]）；A1111：「Negative prompt:」到「Steps:」之间是负向（参数行算正向）。
        /// ComfyUI：识别脚本按主采样器写出同样的「[UC] 」行；没有时整段都算正向。
        /// </summary>
        private static string BuildSearchLower(string prompt, out int negStart)
        {
            negStart = -1;
            if (string.IsNullOrEmpty(prompt)) return "";
            string pos = prompt, neg = "";
            int uc = FindLineStart(prompt, "[UC] ", 0);
            if (uc >= 0) { pos = prompt.Substring(0, uc); neg = prompt.Substring(uc + 5); }
            else
            {
                const string negMark = "Negative prompt:";
                int ni = FindLineStart(prompt, negMark, 0);
                if (ni >= 0)
                {
                    pos = prompt.Substring(0, ni);
                    string rest = prompt.Substring(ni + negMark.Length);
                    int st = FindLineStart(rest, "Steps: ", 0);
                    if (st >= 0) { neg = rest.Substring(0, st); pos = pos + "\n" + rest.Substring(st); }
                    else neg = rest;
                }
            }
            if (neg.Trim().Length == 0) return LowerShared(pos.Length == prompt.Length ? prompt : pos);
            string combined = LowerShared(pos + "\u0001" + neg);
            negStart = pos.Length + 1;
            return combined;
        }

        private static int FindLineStart(string text, string marker, int from)
        {
            int idx = from;
            while ((idx = text.IndexOf(marker, idx, StringComparison.Ordinal)) >= 0)
            {
                if (idx == 0 || text[idx - 1] == '\n') return idx;
                idx++;
            }
            return -1;
        }

        private static ImageRecord NewRecordFromCache(FileInfo fi, CacheEntry ce, string qq)
        {
            ce = TomatoCe(fi.FullName, ce); // 混淆图：原文件里读不出参数、还原后读得出的，按还原后的算
            var r = NewRecordBase(fi, qq);
            r.tomatoMeta = ce.tomato;
            SetRecordText(r, ce.src, ce.mdl, ce.pr ?? "");
            if (!ce.tomato && ce.promptKey != 0) r.KeepPromptInDb(PathKey(r.path)); // 就是从库里读出来的
            return r;
        }

        private static ImageRecord NewRecordBase(FileInfo fi, string qq)
        {
            var r = new ImageRecord
            {
                path = fi.FullName, name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = TicksOf(fi), size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            return r;
        }

        /// <summary>扫描时命中索引的图：提示词先不读，wantPrompt = true 的回头由 FillPrompts 一起补。</summary>
        private static ImageRecord NewRecordFromRow(FileInfo fi, FileRow row, string qq, out bool wantPrompt)
        {
            wantPrompt = false;
            var tm = row.Src == 0 ? TomatoMetaFor(fi.FullName, row.T, row.S) : null;
            if (tm != null) return NewRecordFromCache(fi, tm, qq);
            var r = NewRecordBase(fi, qq);
            r.source = SrcOf(row.Src); r.model = StrOf(row.Mdl); // 都是共用的字符串
            if (r.model.Length > 0) r.model_lower = string.Intern(LowerShared(r.model));
            wantPrompt = row.Pk != 0;
            return r;
        }

        private static ImageRecord NewRecordFromMeta(FileInfo fi, MetaResult meta, string qq)
        {
            var r = new ImageRecord
            {
                path = fi.FullName, name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = TicksOf(fi), size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            SetRecordText(r, meta.Source, meta.Model, meta.Prompt);
            if (r.source == "none")
            {
                var t = TomatoMetaFor(r.path, r.mtime, r.size);
                if (t != null) { SetRecordText(r, t.src, t.mdl, t.pr); r.tomatoMeta = true; }
            }
            return r;
        }

        /// <summary>索引里的结果是否可直接使用（文件未变且解析版本够新）。</summary>
        private static bool IsCacheHit(CacheEntry ce, long ticks, long size, int targetCacheVer)
        {
            return ce != null && ce.t == ticks && ce.s == size && IsParsedEnough(ce.src, ce.v, ce.mv, targetCacheVer);
        }
        private static bool IsParsedEnough(string src, int v, int mv, int targetCacheVer)
        {
            if (src == "none") return NoneMode(v) >= targetCacheVer; // 用旧识别方法判的「无数据」照用，图库能用了以后在后台重查（MetaRecheck.cs）
            // 解析版本 5 只改了 NovelAI、6 只改了「其它AI」的写法：没改到的来源旧记录照用，不必重新读
            return mv >= (src == "comfyui" ? 3 : src == "novelai" ? 5 : CurrentModelVer);
        }

        private static void RunScan(int token, string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb)
        {
            var scanWatch = Stopwatch.StartNew();
            try
            {
                // 映射表、缓存、来源档案与目录枚举互不依赖：并行做（重启后可用时间主要花在这几步，审查 P2）
                var qqMapTask = Task.Factory.StartNew(() => LoadQqMap(folder));
                var cacheTask = Task.Factory.StartNew(() => LoadFileTable(false));
                var srcTask = Task.Factory.StartNew(() => { lock (_srcLock) { EnsureSourcesLoadedLocked(); } });
                var unread = new UnreadDirs(); var links = new DirLinks { Token = token };
                var fileInfos = EnumerateImagesSafe(folder, recursive, unread, links);
                if (token != _scanToken) return; // 列到一半用户换了图库
                if (unread.Root)
                {
                    // 刚要扫描图库就读不到了（盘掉线、文件夹打不开）：说明原因，恢复后自动重新扫描
                    lock (_stateLock) { if (token != _scanToken) return; _scanning = false; _scanCutShort = true; _scanError = "图库文件夹现在读不到，恢复后再点「扫描 / 刷新」"; _dataVersion++; }
                    SetLibraryOffline(token, folder);
                    return;
                }
                RememberUnread(unread);
                long enumMs = scanWatch.ElapsedMilliseconds;
                var lap = new StringBuilder();   // 各步骤耗时，写进「扫描完成」日志，方便找慢在哪
                long lapAt = enumMs;
                Action<string> mark = name => { long now = scanWatch.ElapsedMilliseconds; lap.Append(' ').Append(name).Append(' ').Append(now - lapAt); lapAt = now; };
                {
                    // 按修改时间新→旧：先把时间取成数组再排序（以前在比较函数里反复读 FileInfo.LastWriteTimeUtc，65 万个文件要 2 秒）
                    var arr = fileInfos.ToArray();
                    var keys = new long[arr.Length];
                    for (int i = 0; i < arr.Length; i++) keys[i] = -TicksOf(arr[i]);   // 取负数 = 升序排出来就是新→旧
                    Array.Sort(keys, arr);
                    fileInfos = new List<FileInfo>(arr);
                }
                mark("排序");

                int totalFiles = fileInfos.Count;
                lock (_stateLock) { if (token != _scanToken) return; _total = totalFiles; }

                var qqMap = qqMapTask.Result;
                var cache = cacheTask.Result;
                mark("等映射表和缓存");
                int targetCacheVer = GetTargetCacheVer(enableStealth, fastAlphaOnly);
                var results = new ImageRecord[fileInfos.Count];
                var needParse = new bool[fileInfos.Count];
                var keyOf = new long[fileInfos.Count]; // 每个文件路径的 64 位指纹
                var want = new Dictionary<long, ImageRecord>(); // 有提示词的
                var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // 缓存命中的记录构建是纯 CPU 计算、彼此独立：分块并行（65 万个文件单线程要 9 秒多）
                if (fileInfos.Count > 0) // 空文件夹：Partitioner 不接受 0 个，会报错中断，张数停在上一个图库
                Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, fileInfos.Count, 4096), delegate(Tuple<int, int> range)
                {
                    int hits = 0; var wantHere = new List<KeyValuePair<long, ImageRecord>>();
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        var fi = fileInfos[i];
                        long k = keyOf[i] = PathKey(fi.FullName); FileRow row;
                        if (cache.TryGet(k, out row) && row.T == TicksOf(fi) && row.S == fi.Length && IsParsedEnough(SrcOf(row.Src), row.V, row.Mv, targetCacheVer))
                        {
                            string qq = StrOf(row.Qq); bool wantPrompt;
                            if (qqMap.Count > 0) { string mapped = ResolveSenderQq(fi.FullName, emptyChunks, qqMap); if (!string.IsNullOrEmpty(mapped)) qq = mapped; }
                            results[i] = NewRecordFromRow(fi, row, qq, out wantPrompt);
                            if (wantPrompt) wantHere.Add(new KeyValuePair<long, ImageRecord>(k, results[i]));
                            hits++;
                        }
                        else needParse[i] = true;
                    }
                    if (wantHere.Count > 0) lock (want) foreach (var kv in wantHere) want[kv.Key] = kv.Value;
                    Interlocked.Add(ref _done, hits);
                });
                var toParse = new List<int>();
                for (int i = 0; i < needParse.Length; i++) if (needParse[i]) toParse.Add(i);
                mark("建记录");
                FillPrompts(want, cache.WithPrompt); want = null;
                mark("读提示词");
                srcTask.Wait();
                mark("等来源档案");

                var pendingCheckpoint = new List<CacheEntry>();
                object ckLock = new object();
                int readFailed = 0, notSaved = 0, broken = 0;
                var failed = new List<string>(); // 这次没读出来的

                if (toParse.Count > 0)
                {
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                    Action<int> parse = delegate(int idx)
                    {
                        var fi = fileInfos[idx];
                        var meta = ClassifyMetadata(fi.FullName, enableStealth, fastAlphaOnly);

                        FileRow oldRow; CacheEntry oldCe = null;
                        bool hasOld = (meta.ReadFailed || meta.Source == "none") && cache.TryGet(keyOf[idx], out oldRow) && oldRow.T == TicksOf(fi) && oldRow.S == fi.Length;
                        if (hasOld) hasOld = (oldCe = CacheGet(fi.FullName)) != null;
                        if (meta.ReadFailed)
                        {
                            // 读不了（被占用等）：有旧缓存就先用旧结果显示，都不写缓存，下次扫描 / 监控再读（审查 D9）
                            Interlocked.Increment(ref readFailed);
                            lock (failed) failed.Add(fi.FullName);
                            if (hasOld) { results[idx] = NewRecordFromCache(fi, oldCe, oldCe.qq); }
                            else results[idx] = NewRecordFromMeta(fi, meta, ResolveSenderQq(fi.FullName, meta.Chunks, qqMap));
                            Interlocked.Increment(ref _done);
                            return;
                        }
                        if (meta.Source == "none" && hasOld && oldCe.src != "none")
                        {
                            meta.Source = oldCe.src;
                            meta.Prompt = oldCe.pr ?? "";
                            if (string.IsNullOrEmpty(meta.Model)) meta.Model = !string.IsNullOrEmpty(oldCe.mdl) ? oldCe.mdl : ExtractOtherAiModel(meta.Prompt);
                        }

                        string qq = ResolveSenderQq(fi.FullName, meta.Chunks, qqMap);
                        results[idx] = NewRecordFromMeta(fi, meta, qq);
                        var ce = new CacheEntry
                        {
                            p = fi.FullName, t = TicksOf(fi), s = fi.Length,
                            v = targetCacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq
                        };

                        List<CacheEntry> toFlush = null;
                        lock (ckLock)
                        {
                            pendingCheckpoint.Add(ce);
                            if (pendingCheckpoint.Count >= CheckpointInterval) { toFlush = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); }
                        }
                        if (toFlush != null && !AppendCacheEntries(toFlush)) Interlocked.Exchange(ref notSaved, 1);
                        Interlocked.Increment(ref _done);
                    };
                    Parallel.ForEach(toParse, po, delegate(int idx)
                    {
                        if (token != _scanToken) return;
                        try { parse(idx); }
                        catch (Exception ex) // 一张出错只跳过这一张
                        {
                            results[idx] = null; Interlocked.Increment(ref _done);
                            if (Interlocked.Increment(ref broken) <= 5) LogError("处理这张图时出错，先跳过 " + fileInfos[idx].FullName, ex);
                        }
                    });
                }

                List<CacheEntry> leftover = null;
                lock (ckLock) { if (pendingCheckpoint.Count > 0) { leftover = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); } }
                if (leftover != null && !AppendCacheEntries(leftover)) notSaved = 1;
                if (token != _scanToken) return;

                // 新读出来的已经记进库里：提示词原文不再留在内存（没写成功的话照旧留着）
                if (notSaved == 0) foreach (int i in toParse) if (results[i] != null && !results[i].tomatoMeta) results[i].KeepPromptInDb(keyOf[i]);
                mark("解析新图");

                var known = new PathSet(keyOf.Where((k, i) => results[i] != null));

                int deduped = 0;
                List<ImageRecord> finalList;
                if (dedupeOriThumb) finalList = DeduplicateImageRecords(results, out deduped);
                else
                {
                    finalList = new List<ImageRecord>(results.Length);
                    for (int i = 0; i < results.Length; i++) if (results[i] != null) finalList.Add(results[i]);
                }

                mark("去重");
                ApplySourceArchive(finalList); // 首发者 / 昵称 / 群（档案优先于旧映射）
                mark("来源档案");
                MergeSkippedDirs(folder, links);
                PhPrewarm(finalList); // 过滤规则先判完再给网页用，免得第一次翻页时等
                mark("过滤规则");
                var byId = new Dictionary<int, ImageRecord>(finalList.Count);
                foreach (var r in finalList) { r.id = Interlocked.Increment(ref _nextRecordId); byId[r.id] = r; }

                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    _records = finalList; _recordsById = byId; _dedupedCount = deduped; _scanGen = ++_scanGenSeq;
                    _knownPaths = known;
                    RebuildRecordIndexLocked();
                    RecountStatsLocked();
                    _scanning = false; _dataVersion++;
                }
                mark("建索引");
                if (unread.Dirs.Take(200).Any(d => AnyFilesUnder(d + "\\"))) // 以前在里面读到过图的才说（系统自己的文件夹一直打不开，不用说）
                {
                    _unreadNoted = true;
                    _lastSyncNotice = "有 " + unread.Dirs.Count + " 个文件夹暂时打不开，里面的图没列出来，能打开后" + (_config.auto_watch_images ? "会自动补上" : "再点一次「扫描 / 刷新」");
                }
                else if (unread.Skipped + broken > 0) _lastSyncNotice = "有 " + (unread.Skipped + broken) + " 张图读不了，没有列出来（多半是文件夹套得太深、完整路径太长）";
                else if (unread.BadNames > 0) _lastSyncNotice = "有 " + unread.BadNames + " 个文件夹的名字以点或空格结尾，Windows 打不开，里面的图没有列出来";
                if (failed.Count > 0 && _config.auto_watch_images && (Volatile.Read(ref _watchLost) == 1 || !Directory.Exists(folder)))
                {
                    // 扫描到一半盘掉线了：回来后把没读出来的再读一遍
                    lock (_stateLock) { if (token == _scanToken) _scanUnread = failed; }
                    if (Volatile.Read(ref _watchLost) == 0 && token == _scanToken) WatchLost(0);
                }
                if (readFailed > 0) LogWarn("扫描时有 " + readFailed + " 个文件暂时读不了（可能正被 QQ 写入，或者在硬盘坏点上），未写入缓存，下次再读");
                double secs = scanWatch.Elapsed.TotalSeconds;
                // 扫描时的 65 万个 FileInfo 等临时对象此刻全部成了垃圾：回收一次并压缩大对象堆，把内存还给系统（审查 P1）
                fileInfos = null; results = null; cache = null; cacheTask = null; known = null; keyOf = null;
                long liveMb = GC.GetTotalMemory(false) >> 20;
                ScheduleCompactingGc(totalFiles);
                mark("回收内存");
                LogInfo(string.Format("扫描完成 {0}：文件 {1}，缓存命中 {2}，新解析 {3}，去重合并 {4}，结果 {5} 张，耗时 {6:F1} 秒（其中枚举 {7} ms），回收后托管内存 {8} MB；分步 ms：{9}",
                    folder, totalFiles, totalFiles - toParse.Count, toParse.Count, deduped, finalList.Count, secs, enumMs, liveMb, lap.ToString().Trim()));
                ScheduleSameView(0); // 以前比出来的「同一张图」马上用上（新的等指纹算完再比）
                ScheduleAnimIndex(5000); ScheduleMetaRecheck(8000);
                SchedulePrmIndex(8000); // 过滤图要用的参数（尺寸 / 步数 / 种子 / 软件……）
                ScheduleTomatoMeta(12000); // 以前认出来的混淆图：还原后再读一次参数
                ScheduleSimIndex(15000); // 动图识别只读文件头，5 秒后就开始；相似图指纹和「同一张图」15 秒后再在后台静默算，不跟刚打开的页面抢资源（v1.43~v1.50 这一行丢了：图库没有新图进来就一直不算）
            }
            catch (Exception ex)
            {
                LogError("扫描失败 " + folder, ex);
                var inner = ex is AggregateException ? ((AggregateException)ex).Flatten().InnerExceptions.FirstOrDefault() ?? ex : ex; // 几个线程一起做的，外层只有一句「发生一个或多个错误」
                lock (_stateLock) { if (token == _scanToken) { _scanning = false; _scanError = "扫描失败：" + inner.GetBaseException().Message; _dataVersion++; } }
            }
        }

        // ---------- 扫描后的内存回收（v3.3）----------
        // 大图库扫描完会留下几百 MB 的临时对象。以前每次扫描完立刻做一次「压缩大对象堆」的完整回收，程序会整个停住 1.5~2 秒，
        // 正好卡在切换图库后网页第一次显示的时候。现在：只有文件数多（≥ 5 万）的扫描才做，延后 20 秒、并且 10 分钟内最多一次。
        private static int _gcScheduled;
        private static volatile int _lastQueryTick; // 上一次查询列表的时间（Environment.TickCount）
        private static DateTime _lastCompactingGc = DateTime.MinValue;

        private static void ScheduleCompactingGc(int fileCount)
        {
            if (fileCount < 50000) return;
            if ((DateTime.UtcNow - _lastCompactingGc).TotalMinutes < 10 && _lastCompactingGc != DateTime.MinValue) return;
            if (Interlocked.Exchange(ref _gcScheduled, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(20000);
                    // 正在翻页 / 点来点去时先不做（会停住 1~2 秒）：等 6 秒没有新的查询，最多等 3 分钟
                    for (int k = 0; k < 90 && _running && unchecked(Environment.TickCount - _lastQueryTick) < 6000; k++) Thread.Sleep(2000);
                    bool busy;
                    lock (_stateLock) { busy = _scanning; }
                    if (busy) return;   // 又开始扫描了：等那次扫描结束再安排
                    var sw = Stopwatch.StartNew();
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    _lastCompactingGc = DateTime.UtcNow;
                    LogInfo("扫描后回收内存：" + sw.ElapsedMilliseconds + " ms，托管内存 " + (GC.GetTotalMemory(false) >> 20) + " MB");
                }
                catch (Exception ex) { LogError("扫描后回收内存", ex); }
                finally { Interlocked.Exchange(ref _gcScheduled, 0); }
            });
        }

        // ---------- 当前列表的索引（新图监控增量更新用，审查 P3）----------
        private static PathSet _knownPaths = new PathSet(); // 本目录扫描到的全部文件（含去重时被合并掉的副本）
        private static Dictionary<string, ImageRecord> _recByPath = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, ImageRecord> _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);

        private static void ResetRecordIndexLocked()
        {
            _knownPaths = new PathSet();
            _recByPath = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
            _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
            _reuseIdByMd5.Clear(); _reuseIdByPath.Clear();
        }

        private static void RebuildRecordIndexLocked()
        {
            var byPath = new Dictionary<string, ImageRecord>(_records.Count, StringComparer.OrdinalIgnoreCase);
            var byMd5 = new Dictionary<string, ImageRecord>(_records.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var r in _records)
            {
                byPath[r.path] = r;
                if (!string.IsNullOrEmpty(r.md5) && !byMd5.ContainsKey(r.md5)) byMd5[r.md5] = r;
            }
            _recByPath = byPath; _recByMd5 = byMd5;
        }

        /// <summary>按当前 _records 重算来源统计与 QQ 计数（O(n)，只在扫描结束 / 批量变动后调用）。</summary>
        private static void RecountStatsLocked()
        {
            var stats = NewEmptyStats();
            var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _records)
            {
                stats["all"] = stats["all"] + 1;
                int c;
                stats.TryGetValue(r.source, out c); stats[r.source] = c + 1;
                if (!string.IsNullOrEmpty(r.sender_qq)) { qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
            }
            _stats = stats; _qqCounts = qqCounts;
            _isQqLibrary = CurrentLibraryIsQqLocked();
        }

        /// <summary>
        /// 当前图库要不要显示 QQ 相关功能（2026-12-20 用户定的规则）：「已有图库」里记着的类型说了算——
        /// 引导里选「QQ 聊天图片」= qq，选「图片文件夹」= folder；不在列表里的（手输路径）只看路径是不是 QQ 的缓存目录。不再按文件名猜。
        /// 调用时持有 _stateLock。
        /// </summary>
        private static bool CurrentLibraryIsQqLocked()
        {
            string cur = NormDir(_currentFolder ?? "");
            if (cur.Length == 0) return false;
            if (_config != null && _config.folder_favs != null)
                foreach (var f in _config.folder_favs)
                    if (f != null && string.Equals(NormDir(f.path ?? ""), cur, StringComparison.OrdinalIgnoreCase)) return f.kind == "qq";
            return IsQqLibraryFolder(_currentFolder);
        }

        // 当前图库是不是 QQ 聊天图片（2026-12-20 起按用户在引导里的选择，见 CurrentLibraryIsQqLocked）。
        // 不是时网页隐藏 QQ 专属的功能（去重、发送者、群、Ori/Thumb 目录、QQ 收藏、QCE）。
        private static bool _isQqLibrary = true;

        private static bool IsQqLibraryFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            string f = folder.Replace('/', '\\');
            return f.IndexOf("\\nt_qq\\", StringComparison.OrdinalIgnoreCase) >= 0 || f.IndexOf("Tencent Files", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
