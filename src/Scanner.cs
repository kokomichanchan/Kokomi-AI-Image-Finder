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
        private static void StartScan(string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb)
        {
            int token;
            WarmLibrary restore = null, stashed = null;
            CancelSimIndex(); CancelAnimIndex(); CancelPrmIndex(); // 先让后台的相似图索引 / 动图识别 / 读参数停下，扫完再接着做
            _animCount = 0; _animDone = 0; _animTotal = 0; Interlocked.Increment(ref _animVersion); // 换图库：动图张数等识别完再显示
            lock (_stateLock)
            {
                _scanToken++; token = _scanToken;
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
                            Records = _records, ById = _recordsById, Known = _knownPaths, ByPath = _recByPath, ByMd5 = _recByMd5, Deduped = _dedupedCount, SavedAt = DateTime.UtcNow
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
                    _records = restore.Records; _recordsById = restore.ById; _dedupedCount = restore.Deduped;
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
            UpdateImageWatcher(folder, recursive, _config.auto_watch_images);
            if (stashed != null) ScheduleWarmRelease(stashed);
            if (restore != null)
            {
                LogInfo("切回 10 分钟内看过的图库，直接显示 " + restore.Records.Count + " 张，后台核对文件夹：" + folder);
                ScheduleSimIndex(15000);
                ScheduleAnimIndex(3000);
                SchedulePrmIndex(6000);
                ThreadPool.QueueUserWorkItem(delegate { VerifyRestoredLibrary(token, folder, recursive); });
            }
            else ThreadPool.QueueUserWorkItem(delegate { RunScan(token, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb); });
        }

        // ---------- 记住上一个图库（v3.4）----------
        private sealed class WarmLibrary
        {
            public string Folder; public bool Recursive, Stealth, FastAlpha, Dedupe;
            public List<ImageRecord> Records; public Dictionary<int, ImageRecord> ById; public HashSet<string> Known;
            public Dictionary<string, ImageRecord> ByPath, ByMd5; public int Deduped; public DateTime SavedAt;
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

                bool enumPermissionDenied;
                var files = EnumerateImagesSafe(folder, recursive, out enumPermissionDenied);
                if (enumPermissionDenied)
                {
                    HandleWatchPermissionDenied(folder, "目录枚举无权限");
                    return;
                }
                HashSet<string> known;
                var recInfo = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase); // 记录自己的修改时间和大小（别的图库这期间可能重读过同一个文件，比缓存更准）
                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    known = new HashSet<string>(_knownPaths, StringComparer.OrdinalIgnoreCase);
                    foreach (var r in _records) recInfo[r.path] = new long[] { r.mtime, r.size };
                }
                var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                int added = 0, changed = 0, removed = 0;
                var mine = new List<string>(); var mineDel = new List<string>();
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (var fi in files)
                    {
                        onDisk.Add(fi.FullName);
                        if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); added++; continue; }
                        long[] ri;
                        if (recInfo.TryGetValue(fi.FullName, out ri))
                        {
                            if (ri[0] != fi.LastWriteTimeUtc.Ticks || ri[1] != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                            continue;
                        }
                        CacheEntry ce; // 去重时被合并掉的副本没有记录：和缓存比
                        if (!mem.TryGetValue(fi.FullName, out ce) || ce.t != fi.LastWriteTimeUtc.Ticks || ce.s != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                    }
                }
                foreach (string p in known) if (!onDisk.Contains(p)) { _pendingDeletes[p] = ready; mineDel.Add(p); removed++; }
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
                if (added + changed + removed > 0) FlushPendingImagesNow();
                LogInfo("切回的图库后台核对完成：补收 " + added + "、重新读 " + changed + "、移除 " + removed + "，耗时 " + sw.ElapsedMilliseconds + " ms");
            }
            catch (Exception ex) { LogError("切回图库后台核对", ex); }
        }

        private static string _scanError = ""; // 最近一次扫描失败的原因（/api/scan_status 返回，审查 S8）

        /// <summary>
        /// 用 DirectoryInfo.EnumerateFiles 枚举：大小与修改时间直接来自目录列表，不再对每个文件单独查询属性
        /// （实测 14.5 万个文件：4.5 秒 → 0.16 秒）。返回大小 > 0 的图片文件。
        /// </summary>
        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive)
        {
            bool ignored;
            return EnumerateImagesSafe(folder, recursive, out ignored);
        }

        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive, out bool permissionDenied)
        {
            // 先找出所有子文件夹（数量少），再多个文件夹同时列文件（v3.4：固态硬盘上快很多，QQ 图库按月份 / Ori / Thumb 正好分成几十个文件夹）
            int denied = 0;
            var dirs = new List<DirectoryInfo>();
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(folder));
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                if (!IsQqDirectoryWhitelisted(dir.FullName)) continue;
                if (!recursive) { dirs.Add(dir); continue; }
                bool dirDenied = false;
                try
                {
                    foreach (var sub in dir.EnumerateDirectories())
                        if (!sub.Name.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) && IsQqDirectoryWhitelisted(sub.FullName)) stack.Push(sub);
                }
                catch (UnauthorizedAccessException ex) { dirDenied = true; Interlocked.Increment(ref denied); LogWarn("枚举目录无权限 " + dir.FullName + "：" + ex.Message); }
                catch (Exception ex) { LogWarn("枚举目录失败 " + dir.FullName + "：" + ex.Message); }
                if (!dirDenied) dirs.Add(dir);
            }
            var parts = new List<FileInfo>[dirs.Count];
            var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
            Parallel.For(0, dirs.Count, po, i =>
            {
                var local = new List<FileInfo>();
                try
                {
                    foreach (var fi in dirs[i].EnumerateFiles())
                    {
                        string ext = fi.Extension;
                        if (!string.IsNullOrEmpty(ext) && ImageExts.Contains(ext) && fi.Length > 0 && IsQqFilePathWhitelisted(fi.FullName)) local.Add(fi);
                    }
                }
                catch (UnauthorizedAccessException ex) { Interlocked.Increment(ref denied); LogWarn("枚举目录无权限 " + dirs[i].FullName + "：" + ex.Message); }
                catch (Exception ex) { LogWarn("枚举目录失败 " + dirs[i].FullName + "：" + ex.Message); }
                parts[i] = local;
            });
            permissionDenied = denied > 0;
            int total = 0;
            foreach (var p in parts) total += p.Count;
            var list = new List<FileInfo>(total);
            foreach (var p in parts) list.AddRange(p);
            return list;
        }

        // ---------- 元数据缓存 ----------
        // 常驻内存：首次用到时从 jsonl 读入一次，之后追加 / 压缩都同步更新内存，重扫不再重新解析整个文件。
        // 所有读写都在 _cacheFileLock 内进行；扫描线程拿到的是副本，可无锁并发读取。
        // 2026-12-02（审查 D1 / D3 / P2 / P4）：
        //  · 读到一半出错 → 本次运行禁止压缩（只追加），绝不用不完整的内存覆盖整份缓存；
        //  · 压缩改为写临时文件 + 原子替换，且只在重复行明显多时才做（以前只要 1 个新文件就重写 257MB）；
        //  · 手写解析器载入（原 9~10 秒）。
        private static Dictionary<string, CacheEntry> _cacheMem;
        private static bool _cacheLoadIncomplete = false; // 载入不完整：禁止压缩
        private static int _cacheLoadedCount = 0;         // 载入时的条目数（压缩前的安全检查）
        private static long _cacheFileLines = 0;          // 文件里的行数（含被覆盖的旧行），用于判断是否值得压缩

        private static Dictionary<string, CacheEntry> EnsureCacheLoadedLocked()
        {
            if (_cacheMem != null) return _cacheMem;
            var sw = Stopwatch.StartNew();
            var dict = new Dictionary<string, CacheEntry>(400000, StringComparer.OrdinalIgnoreCase);
            int bad = 0, fallback = 0; long lines = 0;
            string loadPath = CachePath;
            // 正式缓存不存在但上次压缩留下了完整的 .tmp（替换前被结束）：用它
            if (!File.Exists(loadPath) && File.Exists(CachePath + ".tmp"))
            {
                try { File.Move(CachePath + ".tmp", CachePath); LogWarn("缓存文件缺失，已用上次压缩留下的临时文件恢复"); } catch (Exception ex) { LogError("用临时文件恢复缓存失败", ex); loadPath = CachePath + ".tmp"; }
            }
            if (File.Exists(loadPath))
            {
                JavaScriptSerializer jss = null;
                var sb = new StringBuilder(256);
                try
                {
                    using (var fs = new FileStream(loadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                    using (var reader = new StreamReader(fs, Encoding.UTF8, true, 1 << 20))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0) continue;
                            lines++;
                            CacheEntry ce = null;
                            try { ce = ParseCacheLineFast(line, sb); } catch { ce = null; }
                            if (ce == null && !string.IsNullOrWhiteSpace(line))
                            {
                                try
                                {
                                    if (jss == null) jss = NewJson();
                                    ce = jss.Deserialize<CacheEntry>(line);
                                    if (ce != null) { fallback++; if (ce.src == null) ce.src = "none"; if (ce.mdl == null) ce.mdl = ""; if (ce.pr == null) ce.pr = ""; if (ce.qq == null) ce.qq = ""; ce.src = string.Intern(ce.src); }
                                }
                                catch { bad++; }
                            }
                            if (ce != null && !string.IsNullOrEmpty(ce.p)) dict[ce.p] = ce;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _cacheLoadIncomplete = true;
                    LogError("读取缓存文件中途出错（已读 " + dict.Count + " 条），本次运行只追加、不压缩，以免覆盖完整缓存", ex);
                    AddDataWarning("cache", "缓存文件没能完整读取（可能被其它程序占用），本次运行部分图片会重新解析；缓存文件本身不会被覆盖。");
                }
            }
            _cacheMem = dict;
            _cacheLoadedCount = dict.Count;
            _cacheFileLines = lines;
            LogInfo("缓存已载入内存：" + dict.Count + " 条（文件 " + lines + " 行" + (fallback > 0 ? "，兜底解析 " + fallback : "") + (bad > 0 ? "，跳过损坏行 " + bad : "") + "），耗时 " + sw.ElapsedMilliseconds + " ms，托管内存 " + (GC.GetTotalMemory(false) >> 20) + " MB");
            return dict;
        }

        /// <summary>返回缓存副本（首次调用时才读文件）。</summary>
        private static Dictionary<string, CacheEntry> LoadCache()
        {
            lock (_cacheFileLock) { return new Dictionary<string, CacheEntry>(EnsureCacheLoadedLocked(), StringComparer.OrdinalIgnoreCase); }
        }

        private static void AppendCacheEntries(IEnumerable<CacheEntry> entries)
        {
            var list = entries.Where(ce => ce != null && !string.IsNullOrEmpty(ce.p)).ToList();
            if (list.Count == 0) return;
            lock (_cacheFileLock)
            {
                var mem = EnsureCacheLoadedLocked();
                var sb = new StringBuilder(512);
                try
                {
                    // 上次被强制结束时最后一行可能没写完（没有换行）：先补一个换行，避免新行接在半截行后面一起损坏
                    bool needNewline = !EndsWithNewline(CachePath);
                    using (var fs = new FileStream(CachePath, FileMode.Append, FileAccess.Write, FileShare.Read, 65536))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        if (needNewline) sw.WriteLine();
                        foreach (var ce in list) sw.WriteLine(SerializeCacheEntry(ce, sb));
                    }
                    _cacheFileLines += list.Count;
                }
                catch (Exception ex) { LogError("追加缓存失败", ex); }
                foreach (var ce in list) mem[ce.p] = ce;
            }
        }

        private static bool EndsWithNewline(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length == 0) return true;
                    fs.Seek(-1, SeekOrigin.End);
                    return fs.ReadByte() == '\n';
                }
            }
            catch { return true; }
        }

        /// <summary>重复行（被新结果覆盖的旧行）超过 30% 或 5 万行时才压缩。</summary>
        private static void MaybeCompactCacheFile()
        {
            long lines; int count;
            lock (_cacheFileLock) { EnsureCacheLoadedLocked(); lines = _cacheFileLines; count = _cacheMem.Count; }
            long waste = lines - count;
            if (waste > 50000 || waste > count * 0.3) CompactCacheFile();
        }

        /// <summary>把内存中的最新缓存整体重写为 jsonl（去掉被覆盖的旧行）：写临时文件、刷盘、原子替换。返回是否写成功。</summary>
        private static bool CompactCacheFile()
        {
            lock (_cacheFileLock)
            {
                var mem = EnsureCacheLoadedLocked();
                if (_cacheLoadIncomplete) { LogWarn("缓存载入不完整，跳过压缩"); return false; }
                if (mem.Count < _cacheLoadedCount) { LogWarn("内存缓存条数（" + mem.Count + "）少于载入时（" + _cacheLoadedCount + "），拒绝压缩"); return false; }
                string tmp = CachePath + ".tmp";
                var sw0 = Stopwatch.StartNew();
                var sb = new StringBuilder(512);
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        using (var sw = new StreamWriter(fs, new UTF8Encoding(false), 1 << 20))
                        {
                            foreach (var ce in mem.Values) sw.WriteLine(SerializeCacheEntry(ce, sb));
                            sw.Flush();
                            fs.Flush(true);
                        }
                    }
                    ReplaceFileAtomic(tmp, CachePath, false);
                    _cacheFileLines = mem.Count;
                    LogInfo("缓存文件已压缩：" + mem.Count + " 条，耗时 " + sw0.ElapsedMilliseconds + " ms");
                    return true;
                }
                catch (Exception ex) { LogError("压缩缓存文件失败（原缓存文件未改动）", ex); return false; }
            }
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
            var r = new ImageRecord
            {
                path = string.Equals(ce.p, fi.FullName, StringComparison.Ordinal) ? ce.p : fi.FullName, // 与缓存共用同一个路径字符串
                name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = fi.LastWriteTimeUtc.Ticks, size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            string pr = ce.pr ?? "";
            if (ce.lower != null && ReferenceEquals(ce.lowerFor, pr))
            {
                // 这条缓存上次已经整理过搜索文本：直接用（v3.4，33 万张图省约 1 秒）
                r.source = string.Intern(string.IsNullOrEmpty(ce.src) ? "none" : ce.src);
                string model = ce.mdl ?? "";
                r.model = model.Length == 0 ? "" : string.Intern(model);
                r.model_lower = model.Length == 0 ? "" : string.Intern(LowerShared(model));
                r.prompt = pr; r.prompt_lower = ce.lower; r.neg_start = ce.negStart;
            }
            else
            {
                SetRecordText(r, ce.src, ce.mdl, pr);
                ce.lower = r.prompt_lower; ce.negStart = r.neg_start; ce.lowerFor = pr;
            }
            r.display_time = ResolveDisplayTime(r);
            return r;
        }

        private static ImageRecord NewRecordFromMeta(FileInfo fi, MetaResult meta, string qq)
        {
            var r = new ImageRecord
            {
                path = fi.FullName, name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = fi.LastWriteTimeUtc.Ticks, size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            SetRecordText(r, meta.Source, meta.Model, meta.Prompt);
            r.display_time = ResolveDisplayTime(r);
            return r;
        }

        /// <summary>缓存是否可直接使用（文件未变且解析版本够新）。</summary>
        private static bool IsCacheHit(CacheEntry ce, long ticks, long size, int targetCacheVer)
        {
            if (ce == null || ce.t != ticks || ce.s != size) return false;
            return ce.src == "none" ? (ce.v >= targetCacheVer) : (ce.mv >= CurrentModelVer);
        }

        private static void RunScan(int token, string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb)
        {
            var scanWatch = Stopwatch.StartNew();
            try
            {
                // 映射表、缓存、来源档案与目录枚举互不依赖：并行做（重启后可用时间主要花在这几步，审查 P2）
                var qqMapTask = Task.Factory.StartNew(() => LoadQqMap(folder));
                var cacheTask = Task.Factory.StartNew(() => LoadCache());
                var srcTask = Task.Factory.StartNew(() => { lock (_srcLock) { EnsureSourcesLoadedLocked(); } });
                bool enumPermissionDenied;
                var fileInfos = EnumerateImagesSafe(folder, recursive, out enumPermissionDenied);
                long enumMs = scanWatch.ElapsedMilliseconds;
                var lap = new StringBuilder();   // 各步骤耗时，写进「扫描完成」日志，方便找慢在哪
                long lapAt = enumMs;
                Action<string> mark = name => { long now = scanWatch.ElapsedMilliseconds; lap.Append(' ').Append(name).Append(' ').Append(now - lapAt); lapAt = now; };
                {
                    // 按修改时间新→旧：先把时间取成数组再排序（以前在比较函数里反复读 FileInfo.LastWriteTimeUtc，65 万个文件要 2 秒）
                    var arr = fileInfos.ToArray();
                    var keys = new long[arr.Length];
                    for (int i = 0; i < arr.Length; i++) keys[i] = -arr[i].LastWriteTimeUtc.Ticks;   // 取负数 = 升序排出来就是新→旧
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
                var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // 缓存命中的记录构建是纯 CPU 计算、彼此独立：分块并行（65 万个文件单线程要 9 秒多）
                if (fileInfos.Count > 0)
                {
                    Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, fileInfos.Count, 4096), delegate(Tuple<int, int> range)
                    {
                        int hits = 0;
                        for (int i = range.Item1; i < range.Item2; i++)
                        {
                            var fi = fileInfos[i];
                            CacheEntry ce;
                            cache.TryGetValue(fi.FullName, out ce);
                            if (IsCacheHit(ce, fi.LastWriteTimeUtc.Ticks, fi.Length, targetCacheVer))
                            {
                                string qq = ce.qq ?? "";
                                if (qqMap.Count > 0) { string mapped = ResolveSenderQq(fi.FullName, emptyChunks, qqMap); if (!string.IsNullOrEmpty(mapped)) qq = mapped; }
                                results[i] = NewRecordFromCache(fi, ce, qq);
                                hits++;
                            }
                            else needParse[i] = true;
                        }
                        Interlocked.Add(ref _done, hits);
                    });
                }
                var toParse = new List<int>();
                for (int i = 0; i < needParse.Length; i++) if (needParse[i]) toParse.Add(i);
                mark("建记录");
                srcTask.Wait();
                mark("等来源档案");

                var allNewEntries = new ConcurrentBag<CacheEntry>();
                var pendingCheckpoint = new List<CacheEntry>();
                object ckLock = new object();
                int readFailed = 0;
                int vanishedCount = 0;

                if (toParse.Count > 0)
                {
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                    Parallel.ForEach(toParse, po, delegate(int idx)
                    {
                        if (token != _scanToken) return;
                        var fi = fileInfos[idx];
                        var meta = ClassifyMetadata(fi.FullName, enableStealth, fastAlphaOnly);

                        CacheEntry oldCe;
                        bool hasOld = cache.TryGetValue(fi.FullName, out oldCe) && oldCe.t == fi.LastWriteTimeUtc.Ticks && oldCe.s == fi.Length;
                        if (meta.ReadFailed)
                        {
                            string parentDir = Path.GetDirectoryName(fi.FullName);
                            bool confirmedVanished = !meta.AccessDenied
                                && !string.IsNullOrEmpty(parentDir)
                                && Directory.Exists(parentDir)
                                && CanReadDirectory(parentDir)
                                && !File.Exists(fi.FullName);
                            if (confirmedVanished)
                            {
                                Interlocked.Increment(ref vanishedCount);
                                Interlocked.Increment(ref _done);
                                return;
                            }
                            // 读不了（被占用等）：有旧缓存就先用旧结果显示，都不写缓存，下次扫描 / 监控再读（审查 D9）
                            Interlocked.Increment(ref readFailed);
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
                            p = fi.FullName, t = fi.LastWriteTimeUtc.Ticks, s = fi.Length,
                            v = targetCacheVer, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq
                        };
                        allNewEntries.Add(ce);

                        List<CacheEntry> toFlush = null;
                        lock (ckLock)
                        {
                            pendingCheckpoint.Add(ce);
                            if (pendingCheckpoint.Count >= CheckpointInterval) { toFlush = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); }
                        }
                        if (toFlush != null) AppendCacheEntries(toFlush);
                        Interlocked.Increment(ref _done);
                    });
                }

                List<CacheEntry> leftover = null;
                lock (ckLock) { if (pendingCheckpoint.Count > 0) { leftover = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); } }
                if (leftover != null) AppendCacheEntries(leftover);
                if (token != _scanToken) return;

                // 新条目已随检查点追加进文件与内存；只有重复行多到一定程度才整体压缩（审查 P4）
                if (allNewEntries.Count > 0) MaybeCompactCacheFile();
                mark("解析新图");

                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < results.Length; i++) if (results[i] != null) known.Add(results[i].path);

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
                var byId = new Dictionary<int, ImageRecord>(finalList.Count);
                foreach (var r in finalList) { r.id = Interlocked.Increment(ref _nextRecordId); byId[r.id] = r; }

                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    _records = finalList; _recordsById = byId; _dedupedCount = deduped;
                    _knownPaths = known;
                    RebuildRecordIndexLocked();
                    RecountStatsLocked();
                    if (totalFiles == 0 && enumPermissionDenied) _scanError = PermissionDeniedGuidance();
                    _scanning = false; _dataVersion++;
                }
                mark("建索引");
                if (vanishedCount > 0) LogInfo("扫描期间有 " + vanishedCount + " 个文件已移除，已跳过");
                if (readFailed > 0) LogWarn("扫描时有 " + readFailed + " 个文件暂时读不了（可能正被 QQ 写入），未写入缓存，下次再读");
                double secs = scanWatch.Elapsed.TotalSeconds;
                // 扫描时的 65 万个 FileInfo 等临时对象此刻全部成了垃圾：回收一次并压缩大对象堆，把内存还给系统（审查 P1）
                fileInfos = null; results = null; cache = null; known = null;
                long liveMb = GC.GetTotalMemory(false) >> 20;
                ScheduleCompactingGc(totalFiles);
                mark("回收内存");
                LogInfo(string.Format("扫描完成 {0}：文件 {1}，缓存命中 {2}，新解析 {3}，去重合并 {4}，结果 {5} 张，耗时 {6:F1} 秒（其中枚举 {7} ms），回收后托管内存 {8} MB；分步 ms：{9}",
                    folder, totalFiles, totalFiles - toParse.Count, toParse.Count, deduped, finalList.Count, secs, enumMs, liveMb, lap.ToString().Trim()));
                ScheduleAnimIndex(5000);
                SchedulePrmIndex(8000); // 过滤图要用的参数（尺寸 / 步数 / 种子 / 软件……） // 动图识别只读文件头，5 秒后就开始：15 秒后再在后台静默算相似图指纹，不跟刚打开的页面抢资源
            }
            catch (Exception ex)
            {
                LogError("扫描失败 " + folder, ex);
                lock (_stateLock) { if (token == _scanToken) { _scanning = false; _scanError = "扫描失败：" + ex.Message; _dataVersion++; } }
            }
        }

        // ---------- 扫描后的内存回收（v3.3）----------
        // 大图库扫描完会留下几百 MB 的临时对象。以前每次扫描完立刻做一次「压缩大对象堆」的完整回收，程序会整个停住 1.5~2 秒，
        // 正好卡在切换图库后网页第一次显示的时候。现在：只有文件数多（≥ 5 万）的扫描才做，延后 20 秒、并且 10 分钟内最多一次。
        private static int _gcScheduled;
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
        private static HashSet<string> _knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 本目录扫描到的全部文件（含去重时被合并掉的副本）
        private static Dictionary<string, ImageRecord> _recByPath = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, ImageRecord> _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);

        private static void ResetRecordIndexLocked()
        {
            _knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _recByPath = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
            _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
            _reuseIdByMd5.Clear();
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
            int ntqq = 0;
            foreach (var r in _records)
            {
                stats["all"] = stats["all"] + 1;
                int c;
                stats.TryGetValue(r.source, out c); stats[r.source] = c + 1;
                if (!string.IsNullOrEmpty(r.sender_qq)) { qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
                if (!string.IsNullOrEmpty(r.origin_tag) || !string.IsNullOrEmpty(r.md5)) ntqq++;
            }
            _stats = stats; _qqCounts = qqCounts;
            _isQqLibrary = IsQqLibraryFolder(_currentFolder) || (_records.Count > 0 && ntqq * 10 >= _records.Count * 3);
        }

        // 当前图库是不是 QQ 缓存图（2026-12-03）：路径在 QQ 的 nt_qq 目录下，或三成以上的图在 Ori / Thumb 目录里、文件名是 QQ 的 32 位编码。
        // 不是时网页隐藏 QQ 专属的功能（去重、发送者、群、Ori/Thumb 目录、QQ 收藏、QCE）。
        private static bool _isQqLibrary = true;

        private static bool IsQqLibraryFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            if (GetQqRootKind(folder) != "folder") return true;
            string f = folder.Replace('/', '\\');
            return f.IndexOf("\\nt_qq\\", StringComparison.OrdinalIgnoreCase) >= 0 || f.IndexOf("Tencent Files", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
