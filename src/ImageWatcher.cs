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

        private static void UpdateImageWatcher(string folder, bool recursive, bool enabled)
        {
            lock (_watcherLock)
            {
                StopImageWatcherInternal();
                if (!enabled || string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
                try
                {
                    var w = new FileSystemWatcher(folder);
                    w.IncludeSubdirectories = recursive;
                    w.InternalBufferSize = 64 * 1024;
                    w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
                    w.Created += OnImageFileEvent;
                    w.Changed += OnImageFileEvent;
                    w.Renamed += OnImageFileRenamed;
                    w.Deleted += OnImageFileDeleted;
                    w.Error += OnImageWatcherError;
                    w.EnableRaisingEvents = true;
                    _imgWatcher = w;
                }
                catch (Exception ex) { LogError("启动新图监控失败 " + folder, ex); }
            }
        }

        private static void StopImageWatcher() { lock (_watcherLock) { StopImageWatcherInternal(); } }
        private static void StopImageWatcherInternal()
        {
            if (_imgWatcher != null) { try { _imgWatcher.EnableRaisingEvents = false; _imgWatcher.Dispose(); } catch { } _imgWatcher = null; }
        }
        private static void OnImageFileEvent(object sender, FileSystemEventArgs e) { EnqueueWatchPath(e.FullPath); }
        private static void OnImageFileRenamed(object sender, RenamedEventArgs e) { EnqueueDeletePath(e.OldFullPath); EnqueueWatchPath(e.FullPath); }
        private static void OnImageFileDeleted(object sender, FileSystemEventArgs e) { EnqueueDeletePath(e.FullPath); }
        private static void OnImageWatcherError(object sender, ErrorEventArgs e)
        {
            Exception ex = e.GetException();
            LogWarn("新图监控事件溢出或出错，稍后对整个目录做一次核对：" + (ex != null ? ex.Message : ""));
            Interlocked.Exchange(ref _watcherOverflow, 1);
        }

        private static bool IsWatchableImagePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || fullPath.IndexOf(ViewDirName, StringComparison.OrdinalIgnoreCase) >= 0 || fullPath.IndexOf("\\$Recycle.Bin\\", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            string ext = Path.GetExtension(fullPath);
            return !string.IsNullOrEmpty(ext) && ImageExts.Contains(ext);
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
            return !_pendingImages.IsEmpty || !_pendingDeletes.IsEmpty || Volatile.Read(ref _watcherOverflow) == 1;
        }

        /// <summary>事件溢出后：枚举目录，与本目录已知文件比对，补上漏掉的新图与删除（枚举 14.5 万个文件约 0.2 秒）。</summary>
        private static void ReconcileWatchedFolder(string folder, bool recursive)
        {
            var sw = Stopwatch.StartNew();
            var files = EnumerateImagesSafe(folder, recursive);
            HashSet<string> known;
            lock (_stateLock) { known = new HashSet<string>(_knownPaths, StringComparer.OrdinalIgnoreCase); }
            var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            int added = 0, removed = 0;
            foreach (var fi in files)
            {
                onDisk.Add(fi.FullName);
                if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; added++; }
            }
            foreach (string p in known) if (!onDisk.Contains(p)) { _pendingDeletes[p] = ready; removed++; }
            LogInfo("新图监控核对目录完成：补收 " + added + " 个、移除 " + removed + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
        }

        private static readonly object _flushLock = new object();
        private static void FlushPendingImages() { lock (_flushLock) { FlushPendingImagesCore(); } }
        /// <summary>立即处理待收录 / 待移除的文件（撤销移动等操作后调用，不受「自动监控新图」开关影响）。</summary>
        private static void FlushPendingImagesNow() { FlushPendingImages(); }

        private static void FlushPendingImagesCore()
        {
            bool isScanningNow, enableStealth, fastAlpha, dedupe, recursive;
            string folder;
            lock (_stateLock) { isScanningNow = _scanning; folder = _currentFolder; enableStealth = _currentStealth; fastAlpha = _currentFastAlpha; dedupe = _currentDedupe; recursive = _currentRecursive; }
            if (isScanningNow || string.IsNullOrEmpty(folder)) return;

            if (Interlocked.Exchange(ref _watcherOverflow, 0) == 1)
            {
                try { ReconcileWatchedFolder(folder, recursive); } catch (Exception ex) { LogError("新图监控核对目录失败", ex); }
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
                if (!fp.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) continue; // 旧目录残留的事件
                if (IsTrashed(fp)) continue; // 在回收站里（ImageTrash.cs）
                try
                {
                    var fi = new FileInfo(fp);
                    if (!fi.Exists) { deletes.Add(fp); continue; }
                    if (fi.Length > 0) readyInfos.Add(fi);
                }
                catch { }
            }

            var qqMap = readyInfos.Count > 0 ? LoadQqMap(folder) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int cacheVer = GetTargetCacheVer(enableStealth, fastAlpha);
            var newRecs = new List<ImageRecord>();
            var newCache = new List<CacheEntry>();
            foreach (var fi in readyInfos)
            {
                try
                {
                    long ticks = fi.LastWriteTimeUtc.Ticks, size = fi.Length;
                    CacheEntry old;
                    lock (_cacheFileLock) { EnsureCacheLoadedLocked().TryGetValue(fi.FullName, out old); }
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
                        if (n <= MaxWatchRetries) { _pendingImages[fi.FullName] = DateTime.UtcNow; continue; } // 正在写入：稍后再读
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
            if (newCache.Count > 0) AppendCacheEntries(newCache);
            if (newRecs.Count > 0) ApplySourceArchive(newRecs);
            if (dedupe && newRecs.Count > 1) { int skipDummy; newRecs = DeduplicateImageRecords(newRecs, out skipDummy); }

            var reevaluate = new List<string>();
            lock (_stateLock)
            {
                if (_scanning || !folder.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase)) return;
                int addedCount = 0, upgradedCount = 0, removedCount = 0;

                // 1) 删除 / 改名走的旧路径
                foreach (string p in deletes)
                {
                    if (File.Exists(p) && !IsTrashed(p)) continue; // 删除后又被写回来了，交给新增流程（放进回收站的文件还在磁盘上，照样移出列表）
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
                if (addedCount > 0 || upgradedCount > 0) ScheduleSimIndex(8000); // 新收录的图也补上相似图指纹
                if (addedCount > 0 || upgradedCount > 0 || removedCount > 0) { ScheduleAnimIndex(4000); SchedulePrmIndex(6000); } // 新图也识别是不是动图，并重算动图张数
            }

            // 被删除的代表图：同一张图的其它副本（Ori / Thumb）重新参与收录
            if (reevaluate.Count > 0)
            {
                var want = new HashSet<string>(reevaluate, StringComparer.OrdinalIgnoreCase);
                List<string> known;
                lock (_stateLock) { known = _knownPaths.ToList(); }
                foreach (string p in known) { string m = ExtractNtqqMd5Key(p); if (m.Length > 0 && want.Contains(m)) _pendingImages[p] = DateTime.UtcNow.AddSeconds(-10); }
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
