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
    //   放进回收站以后 QQ 又在同一个月份里补了一份缩略图，也算同一张（按 月份文件夹 + MD5 认）；后来才有的原图（Ori）不删，到期时重新显示。别处名字相同的文件不碰。
    // · 同一个文件可能有几种路径（文件夹链接、网络写法，见 RealPath.cs），两张卡片背后其实只有一个文件：
    //   别的图库里的那几种写法一起收、一起还原；现在的列表里另有一张卡片、用户没选它（或者那一份打了星、这一份没有），就只藏选中的这张，到期时不删文件。
    // · 批量移动把图移到图库外面时，QQ 文件夹里剩下的那几份也收进来（TrashLeftCopies，2026-12-27 用户要求）：只按路径记，移走的那一份不受影响。撤销移动时一起还原。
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
            public List<string> same;       // 是同一个文件、但用户没选它的另外几张卡片：它们还在显示时，到期不删文件（没有就是 null）
            public string moved;            // 批量移动时剩下的几份：移走的那一份原来的路径（撤销移动时按它一起还原；不是就是 null）
            internal ImageRecord rec;       // 不写进文件：显示用的记录（重启后第一次看回收站时按缓存重建）
            internal List<ImageRecord> more; // 不写进文件：一起收起来的、同一个文件的另外几张卡片（还原时编号照旧）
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
            // 从备份恢复的是上一次的样子，里面可能有用户后来已经还原的图：从现在重新算一天，留出时间再还原；不然满一天的马上就被删掉
            if (rc == LoadRecovered) foreach (var it in items) it.at = now;
            lock (_trashLock)
            {
                _trash = items; RebuildTrashIndexLocked();
                if (rc == LoadRecovered) try { SaveTrashLocked(); } catch (Exception ex) { LogError("保存回收站记录", ex); }
            }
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
        private static bool AnyTrash() { var idx = _trashIndex; return idx != null && (idx.Paths.Count > 0 || idx.Md5s.Count > 0); }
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
                        CacheEntry ce = CacheGet(it.path);
                        ImageRecord r = ce != null && ce.t == TicksOf(fi) && ce.s == fi.Length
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

        private const string MoveBusyText = "电脑正在移动或删除图片，等它做完再试。"; // 搬一大批图可能要几分钟，不让网页和手机一直干等
        private static Dictionary<string, object> TrashError(string msg) { return new Dictionary<string, object> { { "error", msg } }; }

        /// <summary>改动前的共同检查：后台重启过 / 正在扫描 / 回收站记录读不了。没问题返回 null。</summary>
        private static string TrashPrecheck(Dictionary<string, object> body)
        {
            if (GetBodyStr(body, "run_id", "") != RunId) return "电脑上的检索器重新启动过，图片编号变了，这次没有改动。请刷新后重新选择。";
            if (_trashBlocked) return "回收站记录暂时读不了，这次运行不能删除图片。请重新启动检索器。";
            lock (_stateLock) { if (_scanning) return "正在扫描图库，等扫描完再试。"; }
            return null;
        }

        // ---------- 回收站里的图被同名的新图换掉了 ----------
        // 删掉一张、又清空输出文件夹重新跑出同名的图：旧图早就没了，按路径藏着的其实是新图。去掉旧记录，新图照常显示（到期时也是这样处理的，这里只是提前）。
        // 只管普通文件；QQ 的图按 MD5 认。不拿 _moveLock：收新图的流程里也会来，会互相等住。
        private static bool TrashFileReplaced(TrashFile f)
        {
            try { var fi = new FileInfo(f.p); return f.t != 0 && fi.Exists && (TicksOf(fi) != f.t || fi.Length != f.s); } catch (Exception) { return false; }
        }
        /// <summary>收新图时碰到回收站里的路径：换成了新图就去掉旧记录，返回 true（照常收）。</summary>
        private static bool DropReplacedTrash(string path)
        {
            TrashItem it; TrashFile f = null;
            lock (_trashLock) { it = _trash.FirstOrDefault(x => !x.group && (f = x.files.FirstOrDefault(y => string.Equals(y.p, path, StringComparison.OrdinalIgnoreCase))) != null); }
            if (it == null || !TrashFileReplaced(f) || RemoveTrashItems(new List<TrashItem> { it }) != null) return false;
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            foreach (var g in it.files) if (!ReferenceEquals(g, f)) _pendingImages[g.p] = ready; // 同一个文件的其它写法
            _simGlobalDirty = _simGlobalMust = true;
            LogInfo("回收站里的图已经被同名的新图换掉，去掉旧的记录：" + path);
            return true;
        }
        /// <summary>
        /// 要往这些位置放图（移动、复制、撤销移动），那里现在没有文件，回收站里却记着这个位置：记着的那张早就被搬走了，记录去掉。
        /// 不去掉的话，放过去的图会跟着藏起来，到期还会被删掉。QQ 图库里按 MD5 认的不管。
        /// </summary>
        private static void DropGoneTrash(IEnumerable<string> paths)
        {
            var gone = new HashSet<string>(paths.Where(p => IsTrashed(p) && !File.Exists(p)), StringComparer.OrdinalIgnoreCase);
            if (gone.Count == 0) return;
            List<TrashItem> items; lock (_trashLock) { items = _trash.Where(x => !x.group && x.files.Any(f => gone.Contains(f.p))).ToList(); }
            if (items.Count > 0 && RemoveTrashItems(items) == null) LogInfo("回收站里有 " + items.Count + " 张已经不在原处了，去掉记录：" + items[0].path);
        }
        /// <summary>扫描完一个图库以后看一遍：扫描时回收站里的路径是跳过的。</summary>
        private static void CheckReplacedTrash(string folder)
        {
            List<TrashItem> items; string prefix = folder.TrimEnd('\\') + "\\";
            lock (_trashLock) { items = _trash.Where(x => !x.group && PathUnder(x.path, prefix)).ToList(); }
            items = items.Where(x => x.files.Any(TrashFileReplaced)).ToList();
            if (items.Count == 0 || RemoveTrashItems(items) != null) return;
            LogInfo("回收站里有 " + items.Count + " 张已经被同名的新图换掉，去掉旧的记录");
            ReappearFiles(items);
        }

        // ---------- 放进回收站 ----------
        /// <summary>卡片上的图和磁盘上的不是同一张了：路径没变，时间或大小变了（清空输出文件夹重新跑出同名的图）。文件名是 MD5 的 QQ 图按名字认，不比。</summary>
        private static bool FileReplaced(ImageRecord r, FileInfo fi)
        {
            return string.IsNullOrEmpty(r.md5) && (TicksOf(fi) != r.mtime || fi.Length != r.size);
        }
        /// <summary>过时的卡片马上重新读（当前图库里的走收新图那套；别的图库的临时记录下次显示时自己重做）。</summary>
        private static void RefreshReplaced(List<ImageRecord> list)
        {
            if (list.Count == 0) return;
            LogWarn("有 " + list.Count + " 张的文件已经换成了同名的另一张，没有动：" + string.Join("、", list.Take(10).Select(r => r.path).ToArray()));
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            foreach (var r in list) _pendingImages[r.path] = ready;
            try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("更新换过的图", ex); }
        }

        /// <summary>现在的列表里，和 files 是同一个文件（文件夹的真正位置一样、文件名一样）、路径不同的卡片。键 = files 里的路径。</summary>
        private static Dictionary<string, List<ImageRecord>> SameFileCards(List<TrashFile> files, Dictionary<string, RealLoc> locs)
        {
            var res = new Dictionary<string, List<ImageRecord>>(StringComparer.OrdinalIgnoreCase);
            if (files.Count == 0) return res;
            var want = files.ToLookup(f => f.t ^ (f.s << 20)); // 先比时间和大小，对得上的才去问文件夹真正的位置
            List<ImageRecord> all; lock (_stateLock) { all = _records; }
            if (all == null) return res;
            foreach (var r in all)
                foreach (var f in want[r.mtime ^ (r.size << 20)])
                {
                    if (f.t != r.mtime || f.s != r.size || string.Equals(f.p, r.path, StringComparison.OrdinalIgnoreCase) || !SameFile(f.p, r.path, locs)) continue;
                    List<ImageRecord> l; if (!res.TryGetValue(f.p, out l)) res[f.p] = l = new List<ImageRecord>();
                    l.Add(r);
                }
            return res;
        }
        private static bool SameStamp(string a, string b)
        {
            try { var x = new FileInfo(a); var y = new FileInfo(b); return x.Exists && y.Exists && x.Length == y.Length && TicksOf(x) == TicksOf(y); } catch (Exception) { return false; }
        }
        private static bool SameFile(string a, string b, Dictionary<string, RealLoc> locs)
        {
            return string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase) && SameDir(Path.GetDirectoryName(a) ?? "", Path.GetDirectoryName(b) ?? "", locs);
        }

        /// <summary>also = 选中了、但和前面某张其实是同一个文件的卡片：不另记一条，跟着那张一起收。replaced = 文件已经换成同名的另一张，没有收。</summary>
        private static List<TrashItem> BuildTrashItems(List<int> ids, List<int> also, List<ImageRecord> replaced)
        {
            long now = NowUnixMs();
            var items = new List<TrashItem>();
            var byMd5 = new Dictionary<string, List<TrashItem>>(StringComparer.OrdinalIgnoreCase);
            string folder; bool dedupe;
            lock (_stateLock) { folder = (_currentFolder ?? "").TrimEnd('\\') + "\\"; dedupe = _currentDedupe; }
            var recs = new List<ImageRecord>();
            foreach (int id in ids.Distinct())
            {
                var r = GetRecordById(id);
                if (r == null || r.origin_tag == "drop" || string.IsNullOrEmpty(r.path) || IsTrashed(r.path)) continue;
                var fi = new FileInfo(r.path);
                if (!fi.Exists) continue;
                if (FileReplaced(r, fi)) replaced.Add(r); else recs.Add(r);
            }
            var picked = new HashSet<string>(recs.Select(r => r.path), StringComparer.OrdinalIgnoreCase); var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var locs = new Dictionary<string, RealLoc>(StringComparer.OrdinalIgnoreCase); var dirs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var cards = SameFileCards(recs.Select(r => new TrashFile { p = r.path, t = r.mtime, s = r.size }).ToList(), locs); var stars = GetStarKeysSnapshot();
            foreach (var r in recs)
            {
                if (taken.Contains(r.path)) { also.Add(r.id); continue; }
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
                // 同一个文件的别的写法：别的图库里的一起收；现在的列表里另有一张、用户没选的（或只有那一份打了星的）不动它，只记下来
                bool star = stars.Contains(StarKeyOf(r)); var others = new List<string>(); List<ImageRecord> twins;
                foreach (var f in it.files) others.AddRange(OtherPathsOf(f.p, dirs).Where(p => SameStamp(f.p, p)));
                if (cards.TryGetValue(r.path, out twins)) others.AddRange(twins.Select(x => x.path));
                foreach (string p in others.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (it.files.Any(f => string.Equals(f.p, p, StringComparison.OrdinalIgnoreCase))) continue;
                    bool shown; lock (_stateLock) { shown = _recByPath.ContainsKey(p); }
                    if (picked.Contains(p) || !shown && (star || !stars.Contains(StarKeyOf(p)))) AddTrashFile(it, p);
                    else { if (it.same == null) it.same = new List<string>(); it.same.Add(p); }
                }
                foreach (var f in it.files) taken.Add(f.p);
                items.Add(it);
            }
            if (byMd5.Count > 0)
            {
                foreach (string p in KnownFilesOfMd5(byMd5.Keys))
                {
                    string m = ExtractNtqqMd5Key(p);
                    List<TrashItem> l;
                    if (m.Length > 0 && byMd5.TryGetValue(m, out l) && InOriOrThumb(p)) foreach (var it in l) AddTrashFile(it, p);
                }
            }
            foreach (var it in items)
                foreach (var f in it.files) { try { var fi = new FileInfo(f.p); if (fi.Exists) { f.t = TicksOf(fi); f.s = fi.Length; } } catch { } }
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
            if (!Monitor.TryEnter(_moveLock, 3000)) return TrashError(MoveBusyText);
            try
            {
                var also = new List<int>(); var replaced = new List<ImageRecord>();
                var items = BuildTrashItems(GetBodyIntList(body, "ids"), also, replaced);
                RefreshReplaced(replaced);
                if (items.Count == 0 && replaced.Count > 0) return new Dictionary<string, object> { { "error", (replaced.Count == 1 ? "这张图的文件" : "这 " + replaced.Count + " 张图的文件") + "已经换成了同名的另一张，没有删。列表更新后请看清楚再删。" }, { "replaced", replaced.Count } };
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
                return new Dictionary<string, object> { { "ok", true }, { "ok_count", items.Count + also.Count }, { "deleted_ids", items.Select(x => x.rec.id).Concat(also).ToList() }, { "files", items.Sum(x => x.files.Count) }, { "replaced", replaced.Count } };
            }
            finally { Monitor.Exit(_moveLock); }
        }

        private static void RemoveTrashedFromLists(List<TrashItem> items)
        {
            var again = new List<string>();
            lock (_stateLock)
            {
                foreach (var it in items)
                {
                    int hidden = 0; ImageRecord cur;
                    foreach (var f in it.files)
                    {
                        bool known = _knownPaths.Remove(f.p);
                        if (string.Equals(f.p, it.path, StringComparison.OrdinalIgnoreCase)) continue;
                        if (_recByPath.TryGetValue(f.p, out cur)) { RemoveRecordLocked(cur); if (it.more == null) it.more = new List<ImageRecord>(); it.more.Add(cur); } // 同一个文件的另一张卡片
                        else if (known) hidden++; // 被它合并掉的一份
                    }
                    _dedupedCount = Math.Max(0, _dedupedCount - hidden);
                    if (!_recByPath.TryGetValue(it.path, out cur)) continue;
                    RemoveRecordLocked(cur);
                    if (!it.group && _currentDedupe && !string.IsNullOrEmpty(cur.md5)) again.Add(cur.md5);
                }
                SyncRecordsListLocked();
                _dataVersion++; _watchVersion++;
            }
            // 不是 Ori / Thumb 里的图但名字也是 MD5：被它合并掉的同名文件没有一起删，重新显示出来
            foreach (string p in KnownFilesOfMd5(again)) _pendingImages[p] = DateTime.UtcNow.AddSeconds(-10);
            _simGlobalDirty = _simGlobalMust = true; // 全部图库列表（看全部图库的星标、找相似图）重建
            ScheduleSameView(300);  // 相同的图的分组也去掉它们
            if (again.Count > 0) { try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("放进回收站后更新列表", ex); } }
        }

        /// <summary>
        /// 批量移动只搬显示的那一份（带参数的优先），同一张 QQ 图片剩下的几份（Ori / Thumb）重新扫描时会顶上来：移到图库外面时把它们一起放进回收站。
        /// 剩下的比移走的更清楚（像素更多）、读不出尺寸、移走的没有参数而它有、不在 Ori / Thumb 里的，都不动。移到图库里面的不用管：去重时还是显示移走的那份。
        /// 返回收了几张图的；left = 还有几张图留着别的份，下次扫描会再出现。调用方拿着 _moveLock。
        /// </summary>
        private static int TrashLeftCopies(List<MoveUndoEntry> moved, Dictionary<string, bool> hasMeta, out int left)
        {
            left = 0;
            string folder; bool dedupe;
            lock (_stateLock) { folder = (_currentFolder ?? "").TrimEnd('\\') + "\\"; dedupe = _currentDedupe; }
            if (!dedupe || folder.Length <= 1) return 0;
            var byMd5 = new Dictionary<string, TrashItem>(StringComparer.OrdinalIgnoreCase); var to = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            long now = NowUnixMs();
            foreach (var mv in moved)
            {
                string m = ExtractNtqqMd5Key(mv.src);
                if (m.Length != 32 || byMd5.ContainsKey(m) || !mv.src.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || mv.dst.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
                var it = new TrashItem { at = now, md5 = m, moved = mv.src };
                if (InOriOrThumb(mv.src)) AddTrashSiblings(it, MonthDirOf(mv.src)); // 刚收进来的新图，剩下的几份不一定记过，直接看文件夹
                byMd5[m] = it; to[mv.dst] = m;
            }
            if (byMd5.Count == 0) return 0;
            foreach (string p in KnownFilesOfMd5(byMd5.Keys)) { TrashItem it; if (byMd5.TryGetValue(ExtractNtqqMd5Key(p), out it)) AddTrashFile(it, p); }
            var items = new List<TrashItem>(); var keptMd5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in to)
            {
                var it = byMd5[kv.Value]; int w = -1, h = 0; bool meta;
                hasMeta.TryGetValue(it.moved, out meta);
                var take = new List<TrashFile>();
                foreach (var f in it.files)
                {
                    try
                    {
                        var fi = new FileInfo(f.p);
                        if (!fi.Exists || to.ContainsKey(f.p) || IsTrashed(f.p)) continue;
                        bool shown; lock (_stateLock) { shown = _recByPath.ContainsKey(f.p); }
                        int fw, fh; CacheEntry ce;
                        if (w < 0 && !TryReadImageDims(kv.Key, out w, out h)) w = h = 0;
                        if (shown || !InOriOrThumb(f.p) || !TryReadImageDims(f.p, out fw, out fh) || (long)fw * fh > (long)w * h * 1.02
                            || !meta && (ce = CacheGet(f.p)) != null && !string.IsNullOrEmpty(ce.src) && ce.src != "none") { keptMd5.Add(kv.Value); continue; }
                        f.t = TicksOf(fi); f.s = fi.Length; take.Add(f);
                    }
                    catch (Exception ex) { keptMd5.Add(kv.Value); LogWarn("移动后核对剩下的那份 " + f.p + "：" + ex.Message); }
                }
                if (take.Count == 0) continue;
                it.files = take; it.path = take.OrderByDescending(f => f.s).First().p; it.md5 = "";
                foreach (var f in take.ToList()) // 别的图库里同一个文件的其它写法
                    foreach (string p in OtherPathsOf(f.p, dirs))
                    {
                        bool shown; lock (_stateLock) { shown = _recByPath.ContainsKey(p); }
                        if (!shown && !to.ContainsKey(p) && SameStamp(f.p, p) && !take.Any(x => string.Equals(x.p, p, StringComparison.OrdinalIgnoreCase))) take.Add(new TrashFile { p = p, t = f.t, s = f.s });
                    }
                items.Add(it);
            }
            left = keptMd5.Count;
            if (items.Count == 0) return 0;
            lock (_trashLock)
            {
                var before = _trash; string err = _trashBlocked ? "回收站记录读不了" : null;
                if (err == null)
                {
                    _trash = new List<TrashItem>(before); _trash.AddRange(items);
                    try { SaveTrashLocked(); RebuildTrashIndexLocked(); } catch (Exception ex) { _trash = before; err = ex.Message; }
                }
                if (err != null) { LogWarn("移动后剩下的那几份没能放进回收站：" + err); left = keptMd5.Count + items.Count(x => !keptMd5.Contains(ExtractNtqqMd5Key(x.path))); return 0; }
            }
            lock (_stateLock)
            {
                foreach (var it in items) foreach (var f in it.files) if (_knownPaths.Remove(f.p)) _dedupedCount = Math.Max(0, _dedupedCount - 1);
                _dataVersion++;
            }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(300);
            LogInfo("移走的图里有 " + items.Count + " 张在 QQ 文件夹里还有别的几份，一起放进回收站（" + items.Sum(x => x.files.Count) + " 个文件），1 天后彻底删除" + (left > 0 ? "；另有 " + left + " 张留着没动" : ""));
            return items.Count;
        }

        // ---------- 还原 ----------
        /// <summary>撤销移动：移走时一起放进回收站的那几份也还原（已经放满 1 天删掉了的就算了）。srcs = 移回来了的图原来的路径。</summary>
        private static void RestoreLeftCopies(HashSet<string> srcs)
        {
            if (_trashCount == 0 || srcs.Count == 0) return;
            List<TrashItem> items; lock (_trashLock) { items = _trash.Where(x => x.moved != null && srcs.Contains(x.moved)).ToList(); }
            if (items.Count == 0) return;
            string err = RemoveTrashItems(items);
            if (err != null) { LogWarn("撤销移动：剩下的那几份还留在回收站里：" + err); return; }
            ReappearFiles(items);
            LogInfo("撤销移动：一起放进回收站的 " + items.Count + " 张的另外几份也还原了");
        }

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
            if (!Monitor.TryEnter(_moveLock, 3000)) return TrashError(MoveBusyText);
            try
            {
                var items = PickTrashItems(body);
                if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");
                AddSameFileItems(items);
                string saveErr = RemoveTrashItems(items);
                if (saveErr != null) return TrashError("没能更新回收站记录：" + saveErr);
                ReappearFiles(items);
                int gone = items.Count(x => !File.Exists(x.path));
                LogInfo("从回收站还原 " + (items.Count - gone) + " 张" + (gone > 0 ? "，另有 " + gone + " 张文件已经不在了" : ""));
                return new Dictionary<string, object> { { "ok", true }, { "restored", items.Count - gone }, { "gone", gone } };
            }
            finally { Monitor.Exit(_moveLock); }
        }

        /// <summary>旧版会把同一个文件的两张卡片各记一条：还原其中一条时另一条也一起还原，不然另一条到期会把文件删掉。</summary>
        private static void AddSameFileItems(List<TrashItem> items)
        {
            List<TrashItem> rest; lock (_trashLock) { rest = _trash.Except(items).Where(x => !x.group).ToList(); }
            if (rest.Count == 0) return;
            var mine = items.SelectMany(x => x.files).ToLookup(f => f.t ^ (f.s << 20)); var locs = new Dictionary<string, RealLoc>(StringComparer.OrdinalIgnoreCase);
            items.AddRange(rest.Where(x => x.files.Any(f => mine[f.t ^ (f.s << 20)].Any(g => g.t == f.t && g.s == f.s && SameFile(g.p, f.p, locs)))).ToList());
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
            object lib; var mine = new List<TrashFile>(); // 收进当前图库的
            lock (_stateLock)
            {
                lib = _knownPaths;
                string folder = (_currentFolder ?? "").TrimEnd('\\') + "\\";
                foreach (var it in items)
                {
                    int known = 0;
                    foreach (var f in it.files)
                    {
                        if (folder.Length <= 1 || !f.p.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || (!_currentRecursive && f.p.IndexOf('\\', folder.Length) >= 0) || !File.Exists(f.p)) continue;
                        _pendingImages[f.p] = ready; mine.Add(f); known++;
                    }
                    if (known > 0 && it.rec != null) { _reuseIdByPath[it.path] = it.rec.id; if (it.group) _reuseIdByMd5[it.md5] = it.rec.id; if (it.more != null) foreach (var r in it.more) _reuseIdByPath[r.path] = r.id; }
                }
            }
            _simGlobalDirty = _simGlobalMust = true;
            try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("从回收站还原后更新列表", ex); }
            // 同一张图被合并掉的那几份，收录时不会记下路径：在这里补记。要等收完再记，而且图库没换过才记——
            // 以前是先记好再收，还原的同时换了图库就收不进来，切回来核对时又因为「记过」不补，图要重新扫描才出现
            lock (_stateLock)
            {
                if (_currentDedupe && ReferenceEquals(lib, _knownPaths))
                    foreach (var f in mine)
                    {
                        string m = ExtractNtqqMd5Key(f.p);
                        if (m.Length > 0 && !_recByPath.ContainsKey(f.p) && _recByMd5.ContainsKey(m) && _knownPaths.Add(f.p)) _dedupedCount++;
                    }
            }
            ScheduleSameView(300); // 相同的图的角标、借来的参数也马上回来
        }

        // ---------- 彻底删除 ----------
        /// <summary>/api/trash/purge {ids | all, run_id}：马上彻底删除，不能恢复。</summary>
        private static Dictionary<string, object> PurgeTrashNow(Dictionary<string, object> body)
        {
            string err = TrashPrecheck(body);
            if (err != null) return TrashError(err);
            if (!Monitor.TryEnter(_moveLock, 3000)) return TrashError(MoveBusyText);
            try
            {
                var items = PickTrashItems(body);
                if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");
                int ok, kept, changed, shared, files;
                PurgeItems(items, "手动彻底删除", out ok, out kept, out changed, out shared, out files);
                return new Dictionary<string, object> { { "ok", true }, { "ok_count", ok }, { "kept", kept }, { "changed", changed }, { "shared", shared }, { "files", files } };
            }
            finally { Monitor.Exit(_moveLock); }
        }

        /// <summary>后台：启动 1 分钟后开始，每分钟看一次有没有放满 1 天的。</summary>
        private static void TrashPurgeLoop()
        {
            int wait = _trashSecondsOverride > 0 ? 2 : 60;
            DateTime retryAfter = DateTime.MinValue; int seen = 0;
            long lastWall = NowUnixMs(); int lastTick = Environment.TickCount;
            while (_running)
            {
                for (int i = 0; i < wait && _running; i++)
                {
                    Thread.Sleep(1000);
                    string folder; int token; lock (_stateLock) { folder = _scanning ? "" : _currentFolder ?? ""; token = _scanToken; }
                    if (token == seen || folder.Length == 0) continue;
                    seen = token; // 刚扫描完 / 切换了图库
                    try { CheckReplacedTrash(folder); } catch (Exception ex) { LogError("核对回收站", ex); }
                }
                if (!_running) return;
                try
                {
                    // 电脑的时间被改过（手动改、自动对时）：和开机以来走过的时间对不上。往前跳：倒计时跟着挪，不然刚删的图会马上被当成放满一天。
                    // 往回跳：不挪，那样只会晚一点删；跟着挪的话，跳完才删的、时间不对之前就删了的图会提前删掉。放进来的时间到了「将来」的，从现在重新算一天（同 LoadTrash）
                    long wall = NowUnixMs(); int tick = Environment.TickCount;
                    long jump = wall - lastWall - unchecked(tick - lastTick); lastWall = wall; lastTick = tick;
                    if (Math.Abs(jump) > 300000)
                        lock (_trashLock)
                        {
                            LogWarn("电脑的时间突然变了 " + jump / 60000 + " 分钟，回收站的倒计时跟着调整");
                            foreach (var it in _trash) it.at = Math.Min(wall, jump > 0 ? it.at + jump : it.at);
                            if (_trash.Count > 0) SaveTrashLocked();
                        }
                    long limit = wall - TrashKeepMs;
                    bool any; lock (_trashLock) { any = _trash.Any(x => x.at <= limit); }
                    bool scanning; lock (_stateLock) { scanning = _scanning; }
                    if (!any || scanning || DateTime.UtcNow < retryAfter) continue;
                    LibraryRoots(10000); // 硬盘可能刚醒：先等各个图库的位置都问到，才看得出要删的文件是不是还在别处显示着
                    lock (_moveLock)
                    {
                        List<TrashItem> due; lock (_trashLock) { due = _trash.Where(x => x.at <= limit).ToList(); }
                        if (due.Count == 0) continue;
                        int ok, kept, changed, shared, files;
                        PurgeItems(due, "放满 1 天，彻底删除", out ok, out kept, out changed, out shared, out files);
                        if (kept > 0) retryAfter = DateTime.UtcNow.AddMinutes(30); // 文件正被占用 / 盘没接上：过半小时再试
                    }
                }
                catch (Exception ex) { LogError("清理回收站", ex); retryAfter = DateTime.UtcNow.AddMinutes(30); }
            }
        }

        /// <summary>文件看不到，是因为它所在的文件夹（或再往上还在的那一层）现在打不开，不是真的没了。</summary>
        private static bool UnderUnreadableDir(string file)
        {
            string d = Path.GetDirectoryName(file);
            while (!string.IsNullOrEmpty(d) && !Directory.Exists(d)) d = Path.GetDirectoryName(d);
            return !string.IsNullOrEmpty(d) && !CanListDir(d);
        }

        private static void PurgeItems(List<TrashItem> items, string why, out int ok, out int kept, out int changed, out int shared, out int files)
        {
            ok = 0; kept = 0; changed = 0; shared = 0; files = 0;
            var done = new List<TrashItem>(); var reappear = new List<TrashItem>(); var names = new List<string>();
            var locs = new Dictionary<string, RealLoc>(StringComparer.OrdinalIgnoreCase); var dirs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var cards = SameFileCards(items.SelectMany(x => x.files).ToList(), locs);
            foreach (var it in items)
            {
                if (!_running) break; // 正在退出：剩下的下次再删
                string root = ""; try { root = Path.GetPathRoot(it.path) ?? ""; } catch { }
                if (root.Length == 0 || !Directory.Exists(root)) { kept++; continue; } // 移动硬盘 / 网络盘没接上：先留着
                if (it.group) foreach (string m in TrashMonths(it)) AddTrashSiblings(it, m); // 放进来以后 QQ 又补的同一张图的缩略图
                bool busy = false, diff = false; string other = null;
                foreach (var f in it.files)
                {
                    try
                    {
                        var fi = new FileInfo(f.p);
                        if (!ImageExts.Contains(fi.Extension)) continue;
                        if (!fi.Exists) { if (UnderUnreadableDir(f.p)) busy = true; continue; } // 文件夹现在打不开（链接那头断开了）：不能当成已经没了，不然接回来又冒出来
                        // 普通文件：放进来以后内容变过（被别的程序改了 / 换成了另一张同名的图）就不删
                        if (!it.group && (TicksOf(fi) != f.t || fi.Length != f.s)) { diff = true; continue; }
                        // QQ 的图：放进来的时候还没有的原图（t = 0：移走后又放回来的、删了缩略图以后才点开下载的），用户没删过它，不删；后来补的缩略图照删
                        if (it.group && f.t == 0 && string.Equals(Path.GetFileName(Path.GetDirectoryName(f.p) ?? ""), "Ori", StringComparison.OrdinalIgnoreCase)) { diff = true; continue; }
                        // 最后一道：同一个文件换个路径还在别处显示着（没一起收的、放进来以后才加的图库、旧版放进来的），删了那边也没了
                        List<ImageRecord> twins; cards.TryGetValue(f.p, out twins);
                        string keep = OtherPathsOf(f.p, dirs).Concat((it.same ?? new List<string>()).Where(p => SameFile(f.p, p, locs))).Concat(twins == null ? new string[0] : twins.Select(x => x.path)).FirstOrDefault(p => !IsTrashed(p) && File.Exists(p));
                        if (keep != null) { other = keep; continue; }
                        var links = ViewLinksOf(f.p);
                        if (fi.IsReadOnly) fi.IsReadOnly = false;
                        fi.Delete(); files++;
                        foreach (string l in links) DeleteViewFile(l);
                    }
                    catch (Exception ex) { busy = true; LogWarn("彻底删除失败，留在回收站里稍后再试 " + f.p + "：" + ex.Message); }
                }
                if (busy) { kept++; continue; }
                done.Add(it);
                if (other != null) { shared++; reappear.Add(it); LogWarn("没有删 " + it.path + "：和还在图库里显示着的 " + other + " 是同一个文件"); }
                else if (diff) { changed++; reappear.Add(it); LogWarn("放进回收站以后文件被改过，没有删，重新显示：" + it.path); }
                else { ok++; if (names.Count < 30) names.Add(Path.GetFileName(it.path)); }
            }
            if (done.Count > 0)
            {
                RemoveTrashItems(done); // 记录写不进去也没关系：文件已经不在了，下次再清
                _simGlobalDirty = _simGlobalMust = true;
                if (reappear.Count > 0) ReappearFiles(reappear);
            }
            LogInfo("回收站：" + why + " " + ok + " 张（" + files + " 个文件）" + (kept > 0 ? "，暂时删不了 " + kept + " 张" : "") + (changed > 0 ? "，内容变过没有删 " + changed + " 张" : "") + (shared > 0 ? "，还在别处显示着没有删 " + shared + " 张" : "") + (names.Count > 0 ? "：" + string.Join("、", names.ToArray()) + (ok > names.Count ? " 等" : "") : ""));
        }
    }
}
