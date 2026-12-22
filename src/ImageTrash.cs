using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 删除图片与临时回收站（v1.47，用户要求：能手选删除、按钮上再点一次确认、删除后过一天才真正删掉）===
    // · 「删除」只是把图片从所有列表里藏起来，记在 image_trash.json，文件原地不动；来源下拉「回收站」里能看到，随时可以还原。
    //   记录丢了 / 程序卸了，最坏也只是图片重新出现，不会丢文件。
    // · 放满 1 天后由后台彻底删除文件（不进系统回收站）；也可以在回收站里手动「彻底删除」。
    //   删之前核对：普通文件的修改时间和大小必须和放进来时一样，变过就不删、让它重新出现；所在的盘没接上时先不动。
    // · 「无损去重」开着时，一张卡片背后是 QQ 同一张图的几份文件（同一月份的 Ori / Thumb，文件名里的 MD5 一样），一起藏、一起删；
    //   放进回收站以后 QQ 又在同一个月份里补了一份缩略图，也算同一张（按 月份文件夹 + MD5 认）。别处名字相同的文件不碰。
    // · 只按图片编号操作，没有「删掉全部筛选结果」；网页带上 run_id，后台重启过就拒绝，免得旧编号对到别的图上。
    internal static partial class Program
    {
        private sealed class TrashFile { public string p = ""; public long t; public long s; } // 路径、修改时间、大小
        private sealed class TrashItem
        {
            public string path = "";        // 列表里显示的那一份
            public long at;                 // 放进回收站的时间（Unix 毫秒）
            public bool group;              // true = 按「月份文件夹 + MD5」算同一张图
            public string md5 = "";
            public List<TrashFile> files = new List<TrashFile>();
            internal ImageRecord rec;       // 不写进文件：显示用的记录（重启后第一次看回收站时按缓存重建）
        }
        private sealed class TrashStore { public int version = 1; public List<TrashItem> items = new List<TrashItem>(); }

        /// <summary>判断「这个文件在不在回收站里」用的只读索引，改动后整个换新（扫描时多个线程同时查）。</summary>
        private sealed class TrashIndex
        {
            public readonly HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Md5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 月份文件夹|md5
        }

        private static readonly object _trashLock = new object();   // 可以在 _stateLock 里面拿它，反过来不行
        private static List<TrashItem> _trash = new List<TrashItem>();
        private static readonly Dictionary<int, TrashItem> _trashByRecId = new Dictionary<int, TrashItem>();
        private static volatile TrashIndex _trashIndex;             // null = 回收站是空的
        private static volatile int _trashCount, _trashVersion;
        private static volatile bool _trashBlocked;                 // 记录文件被占用读不了：这次运行不改它，也不删任何文件
        private static int _trashSecondsOverride = 0;               // 测试用：--trash-seconds=N（把 1 天改成 N 秒）
        private static string TrashPath { get { return Path.Combine(AppDir, "image_trash.json"); } }
        private static long TrashKeepMs { get { return _trashSecondsOverride > 0 ? _trashSecondsOverride * 1000L : 24L * 3600 * 1000; } }
        private static long NowUnixMs() { return (DateTime.UtcNow.Ticks - 621355968000000000L) / 10000; }

        private static void LoadTrash()
        {
            var items = new List<TrashItem>();
            int rc = LoadDataFile(TrashPath, "回收站记录", delegate(string text)
            {
                var st = NewJson().Deserialize<TrashStore>(text);
                if (st == null || st.items == null) return false;
                items = st.items.Where(x => x != null && !string.IsNullOrEmpty(x.path) && x.files != null && x.files.Count > 0).ToList();
                return true;
            });
            if (rc == LoadIoError)
            {
                _trashBlocked = true;
                AddDataWarning("trash", "回收站记录暂时读不了（可能被其它程序占用）：回收站里的图会重新出现在列表里，这次运行不能删除图片，也不会彻底删除任何文件。请重新启动检索器。");
                return;
            }
            long now = NowUnixMs();
            foreach (var it in items) if (it.at > now + 300000) it.at = now; // 系统时间往回调过：从现在重新算一天
            lock (_trashLock) { _trash = items; RebuildTrashIndexLocked(); }
            if (items.Count > 0) LogInfo("回收站里有 " + items.Count + " 张图");
            var th = new Thread(TrashPurgeLoop) { IsBackground = true, Name = "Trash", Priority = ThreadPriority.BelowNormal };
            th.Start();
        }

        private static void SaveTrashLocked() { WriteTextAtomic(TrashPath, NewJson().Serialize(new TrashStore { items = _trash }), true); }

        private static void RebuildTrashIndexLocked()
        {
            TrashIndex idx = null;
            if (_trash.Count > 0)
            {
                idx = new TrashIndex();
                foreach (var it in _trash)
                {
                    foreach (var f in it.files) idx.Paths.Add(f.p);
                    if (!it.group) continue;
                    idx.Md5s.Add(it.md5);
                    foreach (string m in TrashMonths(it)) idx.Groups.Add(m + "|" + it.md5);
                }
            }
            _trashIndex = idx; _trashCount = _trash.Count; _trashVersion++;
            _trashByRecId.Clear();
            foreach (var it in _trash) if (it.rec != null) _trashByRecId[it.rec.id] = it;
        }

        private static string MonthDirOf(string path) { return Path.GetDirectoryName(Path.GetDirectoryName(path) ?? "") ?? ""; }
        private static List<string> TrashMonths(TrashItem it) { return it.files.Where(f => InOriOrThumb(f.p)).Select(f => MonthDirOf(f.p)).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }

        private static bool InOriOrThumb(string path)
        {
            string leaf = Path.GetFileName(Path.GetDirectoryName(path) ?? "") ?? "";
            return leaf.Equals("Ori", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Thumb", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>这个文件在不在回收站里（扫描、新图监控、全部图库列表都跳过它）。回收站是空的时候不花时间。</summary>
        private static bool IsTrashed(string path)
        {
            var idx = _trashIndex;
            if (idx == null || string.IsNullOrEmpty(path)) return false;
            if (idx.Paths.Contains(path)) return true;
            if (idx.Md5s.Count == 0) return false;
            string m = ExtractNtqqMd5Key(path);
            return m.Length > 0 && idx.Md5s.Contains(m) && InOriOrThumb(path) && idx.Groups.Contains(MonthDirOf(path) + "|" + m);
        }

        private static ImageRecord GetTrashRecord(int id) { lock (_trashLock) { TrashItem it; return _trashByRecId.TryGetValue(id, out it) ? it.rec : null; } }

        /// <summary>列表项里带的回收站信息：放进来的时间、还剩多少分钟。不在回收站里返回 null。</summary>
        private static Dictionary<string, object> TrashInfoOf(int recId)
        {
            if (_trashCount == 0) return null;
            lock (_trashLock)
            {
                TrashItem it;
                if (!_trashByRecId.TryGetValue(recId, out it)) return null;
                long left = Math.Max(0, it.at + TrashKeepMs - NowUnixMs());
                return new Dictionary<string, object> { { "left_min", (left + 59999) / 60000 }, { "at", FromUnixMs(it.at) }, { "until", FromUnixMs(it.at + TrashKeepMs) } };
            }
        }
        private static string FromUnixMs(long ms) { return new DateTime(621355968000000000L + ms * 10000, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm"); }

        private static Dictionary<int, long> TrashTimes() { lock (_trashLock) { var d = new Dictionary<int, long>(); foreach (var it in _trash) if (it.rec != null) d[it.rec.id] = it.at; return d; } }

        // ---------- 回收站列表 ----------
        private static readonly object _trashRecLock = new object();

        /// <summary>回收站里的图片记录（所有图库删的都在这里，不只当前图库）。重启后第一次用到时按缓存重建。</summary>
        private static List<ImageRecord> TrashRecords()
        {
            lock (_trashRecLock)
            {
                List<TrashItem> items; lock (_trashLock) { items = new List<TrashItem>(_trash); }
                var fresh = new List<KeyValuePair<TrashItem, ImageRecord>>();
                foreach (var it in items)
                {
                    if (it.rec != null) continue;
                    try
                    {
                        var fi = new FileInfo(it.path);
                        if (!fi.Exists) continue;
                        CacheEntry ce;
                        lock (_cacheFileLock) { EnsureCacheLoadedLocked().TryGetValue(it.path, out ce); }
                        ImageRecord r = ce != null && ce.t == fi.LastWriteTimeUtc.Ticks && ce.s == fi.Length
                            ? NewRecordFromCache(fi, ce, ce.qq ?? "")
                            : NewRecordFromMeta(fi, ClassifyMetadata(it.path, true, true), "");
                        r.id = Interlocked.Increment(ref _nextRecordId);
                        fresh.Add(new KeyValuePair<TrashItem, ImageRecord>(it, r));
                    }
                    catch (Exception ex) { LogWarn("回收站里的图读不了 " + it.path + "：" + ex.Message); }
                }
                if (fresh.Count > 0)
                {
                    try { ApplySourceArchive(fresh.Select(x => x.Value).ToList()); } catch (Exception ex) { LogError("回收站：套用来源档案", ex); }
                    lock (_trashLock) foreach (var kv in fresh) { kv.Key.rec = kv.Value; if (_trash.Contains(kv.Key)) _trashByRecId[kv.Value.id] = kv.Key; }
                }
                return items.Where(x => x.rec != null && File.Exists(x.path)).Select(x => x.rec).ToList();
            }
        }

        private static Dictionary<string, object> TrashError(string msg) { return new Dictionary<string, object> { { "error", msg } }; }

        /// <summary>改动前的共同检查：后台重启过 / 正在扫描 / 回收站记录读不了。没问题返回 null。</summary>
        private static string TrashPrecheck(Dictionary<string, object> body)
        {
            if (GetBodyStr(body, "run_id", "") != RunId) return "后台程序重新启动过，这个网页里的图片编号已经失效。请刷新网页后重新选择。";
            if (_trashBlocked) return "回收站记录暂时读不了，这次运行不能删除图片。请重新启动检索器。";
            lock (_stateLock) { if (_scanning) return "正在扫描图库，等扫描完再试。"; }
            return null;
        }

        // ---------- 放进回收站 ----------
        private static List<TrashItem> BuildTrashItems(List<int> ids)
        {
            long now = NowUnixMs();
            var items = new List<TrashItem>();
            var byMd5 = new Dictionary<string, List<TrashItem>>(StringComparer.OrdinalIgnoreCase);
            string folder; bool dedupe;
            lock (_stateLock) { folder = (_currentFolder ?? "").TrimEnd('\\') + "\\"; dedupe = _currentDedupe; }
            foreach (int id in ids.Distinct())
            {
                var r = GetRecordById(id);
                if (r == null || r.origin_tag == "drop" || string.IsNullOrEmpty(r.path) || IsTrashed(r.path) || !File.Exists(r.path)) continue;
                var it = new TrashItem { path = r.path, at = now, rec = r };
                it.group = dedupe && !string.IsNullOrEmpty(r.md5) && InOriOrThumb(r.path);
                it.md5 = it.group ? r.md5 : "";
                it.files.Add(new TrashFile { p = r.path });
                if (it.group)
                {
                    AddTrashSiblings(it, MonthDirOf(r.path));
                    // 在当前图库里：别的月份里被去重合并掉的那几份也要一起，不然它们会顶上来
                    if (folder.Length > 1 && r.path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                    {
                        List<TrashItem> l; if (!byMd5.TryGetValue(it.md5, out l)) byMd5[it.md5] = l = new List<TrashItem>();
                        l.Add(it);
                    }
                }
                items.Add(it);
            }
            if (byMd5.Count > 0)
            {
                List<string> known; lock (_stateLock) { known = _knownPaths.ToList(); }
                foreach (string p in known)
                {
                    string m = ExtractNtqqMd5Key(p);
                    List<TrashItem> l;
                    if (m.Length > 0 && byMd5.TryGetValue(m, out l) && InOriOrThumb(p)) foreach (var it in l) AddTrashFile(it, p);
                }
            }
            foreach (var it in items)
                foreach (var f in it.files) { try { var fi = new FileInfo(f.p); if (fi.Exists) { f.t = fi.LastWriteTimeUtc.Ticks; f.s = fi.Length; } } catch { } }
            return items;
        }

        private static void AddTrashFile(TrashItem it, string p) { if (!it.files.Any(f => string.Equals(f.p, p, StringComparison.OrdinalIgnoreCase))) it.files.Add(new TrashFile { p = p }); }

        /// <summary>把某个月份的 Ori / Thumb 里同一 MD5 的图片文件都加进来。</summary>
        private static void AddTrashSiblings(TrashItem it, string month)
        {
            if (string.IsNullOrEmpty(month) || it.md5 == null || it.md5.Length != 32) return;
            foreach (string sub in new[] { "Ori", "Thumb" })
            {
                string sd = Path.Combine(month, sub);
                try
                {
                    if (!Directory.Exists(sd)) continue;
                    foreach (string f in Directory.GetFiles(sd, it.md5 + "*"))
                        if (ImageExts.Contains(Path.GetExtension(f) ?? "") && string.Equals(ExtractNtqqMd5Key(f), it.md5, StringComparison.OrdinalIgnoreCase)) AddTrashFile(it, f);
                }
                catch (Exception) { } // 列不了就只处理已知的
            }
        }

        /// <summary>/api/delete_images {ids, run_id}：放进回收站（从各个列表里藏起来，文件不动）。</summary>
        private static Dictionary<string, object> MoveToTrash(Dictionary<string, object> body)
        {
            string err = TrashPrecheck(body);
            if (err != null) return TrashError(err);
            lock (_moveLock)
            {
                var items = BuildTrashItems(GetBodyIntList(body, "ids"));
                if (items.Count == 0) return TrashError("选中的图片已经不在了，请重新选择。");
                lock (_trashLock)
                {
                    var before = _trash;
                    _trash = new List<TrashItem>(before); _trash.AddRange(items);
                    try { SaveTrashLocked(); }
                    catch (Exception ex) { _trash = before; LogError("保存回收站记录", ex); return TrashError("没能写入回收站记录，图片没有动：" + ex.Message); }
                    RebuildTrashIndexLocked();
                }
                RemoveTrashedFromLists(items);
                LogInfo("放进回收站 " + items.Count + " 张（" + items.Sum(x => x.files.Count) + " 个文件），1 天后彻底删除");
                return new Dictionary<string, object> { { "ok", true }, { "ok_count", items.Count }, { "deleted_ids", items.Select(x => x.rec.id).ToList() }, { "files", items.Sum(x => x.files.Count) } };
            }
        }

        private static void RemoveTrashedFromLists(List<TrashItem> items)
        {
            var again = new List<string>();
            lock (_stateLock)
            {
                foreach (var it in items)
                {
                    int known = 0;
                    foreach (var f in it.files) if (_knownPaths.Remove(f.p)) known++;
                    if (known > 1) _dedupedCount = Math.Max(0, _dedupedCount - (known - 1));
                    ImageRecord cur;
                    if (!_recByPath.TryGetValue(it.path, out cur)) continue;
                    RemoveRecordLocked(cur);
                    if (!it.group && _currentDedupe && !string.IsNullOrEmpty(cur.md5)) again.Add(cur.md5);
                }
                // 不是 Ori / Thumb 里的图但名字也是 MD5：被它合并掉的同名文件没有一起删，重新显示出来
                if (again.Count > 0)
                {
                    var want = new HashSet<string>(again, StringComparer.OrdinalIgnoreCase); DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                    foreach (string p in _knownPaths) { string m = ExtractNtqqMd5Key(p); if (m.Length > 0 && want.Contains(m)) _pendingImages[p] = ready; }
                }
                SyncRecordsListLocked();
                _dataVersion++; _watchVersion++;
            }
            _simGlobalDirty = _simGlobalMust = true; // 全部图库列表（看全部图库的星标、找相似图）重建
            ScheduleSameView(300);  // 相同的图的分组也去掉它们
            if (again.Count > 0) { try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("放进回收站后更新列表", ex); } }
        }

        // ---------- 还原 ----------
        private static List<TrashItem> PickTrashItems(Dictionary<string, object> body)
        {
            lock (_trashLock)
            {
                if (GetBodyBool(body, "all", false)) return new List<TrashItem>(_trash);
                var res = new List<TrashItem>();
                foreach (int id in GetBodyIntList(body, "ids").Distinct()) { TrashItem it; if (_trashByRecId.TryGetValue(id, out it)) res.Add(it); }
                return res;
            }
        }

        /// <summary>/api/trash/restore {ids | all, run_id}：从回收站拿出来，重新出现在原来的图库里。</summary>
        private static Dictionary<string, object> RestoreTrash(Dictionary<string, object> body)
        {
            string err = TrashPrecheck(body);
            if (err != null) return TrashError(err);
            lock (_moveLock)
            {
                var items = PickTrashItems(body);
                if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");
                string saveErr = RemoveTrashItems(items);
                if (saveErr != null) return TrashError("没能更新回收站记录：" + saveErr);
                ReappearFiles(items);
                int gone = items.Count(x => !File.Exists(x.path));
                LogInfo("从回收站还原 " + (items.Count - gone) + " 张" + (gone > 0 ? "，另有 " + gone + " 张文件已经不在了" : ""));
                return new Dictionary<string, object> { { "ok", true }, { "restored", items.Count - gone }, { "gone", gone } };
            }
        }

        private static string RemoveTrashItems(List<TrashItem> items)
        {
            lock (_trashLock)
            {
                var before = _trash; var drop = new HashSet<TrashItem>(items);
                _trash = before.Where(x => !drop.Contains(x)).ToList();
                try { SaveTrashLocked(); } catch (Exception ex) { _trash = before; LogError("保存回收站记录", ex); return ex.Message; }
                RebuildTrashIndexLocked();
                return null;
            }
        }

        /// <summary>不在回收站里了的文件重新收进当前图库（走新图收录那套流程，缓存里有结果，秒过；图片编号沿用原来的）。</summary>
        private static void ReappearFiles(List<TrashItem> items)
        {
            foreach (var it in items) if (it.group) foreach (string m in TrashMonths(it)) AddTrashSiblings(it, m); // 在回收站期间 QQ 又补的同一张图的缩略图也一起收回来
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            lock (_stateLock)
            {
                string folder = (_currentFolder ?? "").TrimEnd('\\') + "\\";
                foreach (var it in items)
                {
                    int known = 0;
                    foreach (var f in it.files)
                    {
                        if (folder.Length <= 1 || !f.p.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || (!_currentRecursive && f.p.IndexOf('\\', folder.Length) >= 0) || !File.Exists(f.p)) continue;
                        _knownPaths.Add(f.p); _pendingImages[f.p] = ready; known++;
                    }
                    if (known > 1 && it.group) _dedupedCount += known - 1;
                    if (known > 0 && it.rec != null) { _reuseIdByPath[it.path] = it.rec.id; if (it.group) _reuseIdByMd5[it.md5] = it.rec.id; }
                }
            }
            _simGlobalDirty = _simGlobalMust = true;
            try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("从回收站还原后更新列表", ex); }
        }

        // ---------- 彻底删除 ----------
        /// <summary>/api/trash/purge {ids | all, run_id}：马上彻底删除，不能恢复。</summary>
        private static Dictionary<string, object> PurgeTrashNow(Dictionary<string, object> body)
        {
            string err = TrashPrecheck(body);
            if (err != null) return TrashError(err);
            lock (_moveLock)
            {
                var items = PickTrashItems(body);
                if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");
                int ok, kept, changed, files;
                PurgeItems(items, "手动彻底删除", out ok, out kept, out changed, out files);
                return new Dictionary<string, object> { { "ok", true }, { "ok_count", ok }, { "kept", kept }, { "changed", changed }, { "files", files } };
            }
        }

        /// <summary>后台：启动 1 分钟后开始，每分钟看一次有没有放满 1 天的。</summary>
        private static void TrashPurgeLoop()
        {
            int wait = _trashSecondsOverride > 0 ? 2 : 60;
            DateTime retryAfter = DateTime.MinValue;
            while (_running)
            {
                for (int i = 0; i < wait && _running; i++) Thread.Sleep(1000);
                if (!_running) return;
                try
                {
                    long limit = NowUnixMs() - TrashKeepMs;
                    bool any; lock (_trashLock) { any = _trash.Any(x => x.at <= limit); }
                    bool scanning; lock (_stateLock) { scanning = _scanning; }
                    if (!any || scanning || DateTime.UtcNow < retryAfter) continue;
                    lock (_moveLock)
                    {
                        List<TrashItem> due; lock (_trashLock) { due = _trash.Where(x => x.at <= limit).ToList(); }
                        if (due.Count == 0) continue;
                        int ok, kept, changed, files;
                        PurgeItems(due, "放满 1 天，彻底删除", out ok, out kept, out changed, out files);
                        if (kept > 0) retryAfter = DateTime.UtcNow.AddMinutes(30); // 文件正被占用 / 盘没接上：过半小时再试
                    }
                }
                catch (Exception ex) { LogError("清理回收站", ex); retryAfter = DateTime.UtcNow.AddMinutes(30); }
            }
        }

        private static void PurgeItems(List<TrashItem> items, string why, out int ok, out int kept, out int changed, out int files)
        {
            ok = 0; kept = 0; changed = 0; files = 0;
            var done = new List<TrashItem>(); var reappear = new List<TrashItem>(); var names = new List<string>();
            foreach (var it in items)
            {
                string root = ""; try { root = Path.GetPathRoot(it.path) ?? ""; } catch { }
                if (root.Length == 0 || !Directory.Exists(root)) { kept++; continue; } // 移动硬盘 / 网络盘没接上：先留着
                if (it.group) foreach (string m in TrashMonths(it)) AddTrashSiblings(it, m); // 放进来以后 QQ 又补的同一张图的缩略图
                bool busy = false, diff = false;
                foreach (var f in it.files)
                {
                    try
                    {
                        var fi = new FileInfo(f.p);
                        if (!fi.Exists || !ImageExts.Contains(fi.Extension)) continue;
                        // 普通文件：放进来以后内容变过（被别的程序改了 / 换成了另一张同名的图）就不删
                        if (!it.group && (fi.LastWriteTimeUtc.Ticks != f.t || fi.Length != f.s)) { diff = true; continue; }
                        if (fi.IsReadOnly) fi.IsReadOnly = false;
                        fi.Delete(); files++;
                    }
                    catch (Exception ex) { busy = true; LogWarn("彻底删除失败，留在回收站里稍后再试 " + f.p + "：" + ex.Message); }
                }
                if (busy) { kept++; continue; }
                done.Add(it);
                if (diff) { changed++; reappear.Add(it); LogWarn("放进回收站以后文件被改过，没有删，重新显示：" + it.path); }
                else { ok++; if (names.Count < 30) names.Add(Path.GetFileName(it.path)); }
            }
            if (done.Count > 0)
            {
                RemoveTrashItems(done); // 记录写不进去也没关系：文件已经不在了，下次再清
                _simGlobalDirty = _simGlobalMust = true;
                if (reappear.Count > 0) ReappearFiles(reappear);
            }
            LogInfo("回收站：" + why + " " + ok + " 张（" + files + " 个文件）" + (kept > 0 ? "，暂时删不了 " + kept + " 张" : "") + (changed > 0 ? "，内容变过没有删 " + changed + " 张" : "") + (names.Count > 0 ? "：" + string.Join("、", names.ToArray()) + (ok > names.Count ? " 等" : "") : ""));
        }
    }
}
