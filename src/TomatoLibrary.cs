using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 图库里的小番茄混淆图：自动认出来、缩略图 / 预览 / 大图显示还原后的样子（公开 v1.0，2026-12-03）===
    // · 只检查 30KB 以上、约 450×450 以上的图（表情包、小截图不可能是混淆图，也省时间）。
    //   v1.45 起带元数据的图也检查：有的混淆工具会把原图的 PNG 文本块（ComfyUI 工作流等）原样留着，以前只查「无数据」的图就漏掉了；
    //   这种图还原后的 PNG 会把原来的文本块放回去（复制 / 拖出 / 保存的图照样带生成参数）。
    // · 不在扫描时全部检查（33 万张要好几个小时），而是网格里显示到哪一页，就把那一页还没检查过的图排进一个低优先级后台线程；
    //   结果记在数据库的 tomato 表（路径|修改时间|大小 → 0/1），所以每张图只检查一次。
    // · 发现混淆图后 _tomatoVersion + 1，网页轮询到变化时刷新这一页的缩略图和标注。
    // · 原文件从不改动：缩略图按还原后的像素生成（另一个缓存键），大图 / 预览由 /api/img 现场还原（最近几张放内存里）。
    internal static partial class Program
    {
        private static readonly object _tomatoLock = new object();
        private static Dictionary<string, bool> _tomatoIndex;                 // 在 _tomatoLock 内访问
        private static readonly LinkedList<ImageRecord> _tomatoQueue = new LinkedList<ImageRecord>();
        private static readonly HashSet<string> _tomatoQueued = new HashSet<string>(StringComparer.Ordinal);
        private static readonly AutoResetEvent _tomatoSignal = new AutoResetEvent(false);
        private static Thread _tomatoThread;
        private static int _tomatoVersion;                                     // 发现新的混淆图 / 改了标记时 + 1（/api/scan_status 返回）
        private static int _tomatoFound;
        private const int TomatoMinPixels = 200000;                           // 约 450×450
        private static readonly LinkedList<KeyValuePair<string, byte[]>> _tomatoPngCache = new LinkedList<KeyValuePair<string, byte[]>>(); // 最近还原的几张大图

        private static string TomatoKey(ImageRecord r) { return r.path.ToLowerInvariant() + "|" + r.mtime + "|" + r.size; }

        // 还原用的来源（v1.4）：QQ 同一张图有好几份（Ori 原图、Thumb 里的 _720 / _0 等）。去重后留下的那份可能被 QQ 缩小过
        // （例如原图 1024×1024 的混淆图，_0 是缩到 648×648 的 PNG）——缩小会把相邻像素混在一起，打乱的顺序就再也还原不回来；
        // 这时用同一张图里尺寸没变的另一份来还原。Dir：1 = 还原方向，2 = 反方向；File 为空 = 用记录自己的文件。
        // tomato 表里这种结果写成「1 \t 方向 \t 来源文件」。
        private sealed class TomatoSrc { public int Dir; public string File = ""; }
        private static Dictionary<string, TomatoSrc> _tomatoSrc;             // 在 _tomatoLock 内访问
        // 旧版（只看去重后那一份）记下的「不是」：QQ 的图再显示到时按新办法（连同其它几份）重查一次。新版的「不是」写成「0 \t 2」。
        private static HashSet<string> _tomatoOldNeg;                         // 在 _tomatoLock 内访问
        private static bool NeedsTomatoRecheckLocked(ImageRecord r, string key) { return _tomatoOldNeg.Contains(key) && !string.IsNullOrEmpty(r.md5); }

        // === 还原后读出来的参数（v2.0）===
        // NAI 会把参数藏在像素里，混淆以后读不出来，还原后又能读到。以前只有拖进网页的图会再读一次，图库里的混淆图一直写「无数据」。
        // 现在认出混淆图后从还原图里再读一次，存 tomato_meta 表（键 → 解析版本 \t 来源 \t 模型 \t 提示词，读不出来的来源写 none）。
        // 图片索引（files 表）不改：建记录、列全部图库时用 TomatoCe 换成一条「替身」，所以来源 / 模型 / 搜索 / 张数 / 详情都按还原后的参数算。
        private static Dictionary<string, CacheEntry> _tomatoMeta;            // 键 → 参数（src = none 表示读过、没有），在 _tomatoLock 内访问
        private static readonly HashSet<string> _tomatoMetaSkip = new HashSet<string>(StringComparer.Ordinal); // 这次运行里还原不出来的，不再反复试
        private static volatile Dictionary<string, CacheEntry> _tomatoLive;   // 路径 → 替身，只有「现在认定是混淆图、还原后有参数」的；有变化时整个换新的
        private static readonly List<ImageRecord> _tomatoSyncPending = new List<ImageRecord>(); // 只在 TomatoLoop 线程用

        private static string TomatoEsc(string s) { return (s ?? "").Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n"); }
        private static string TomatoUnesc(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
                char c = s[++i];
                sb.Append(c == 't' ? '\t' : c == 'r' ? '\r' : c == 'n' ? '\n' : c);
            }
            return sb.ToString();
        }

        private static void EnsureTomatoMetaLoadedLocked()
        {
            if (_tomatoMeta != null) return;
            var d = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            LoadKv("tomato_meta", "val", (key, val) =>
            {
                string[] f = val.Split('\t');
                int ver;
                if (f.Length < 4 || f[1].Length == 0 || !int.TryParse(f[0], out ver) || ver != CurrentModelVer) return; // 识别方法改过：重新读
                d[key] = new CacheEntry { src = f[1], mdl = TomatoUnesc(f[2]), pr = TomatoUnesc(f[3]) };
            });
            _tomatoMeta = d;
        }

        private static Dictionary<string, CacheEntry> TomatoLiveMap()
        {
            var live = _tomatoLive;
            if (live != null) return live;
            lock (_tomatoLock)
            {
                if (_tomatoLive != null) return _tomatoLive;
                EnsureTomatoIndexLoadedLocked(); EnsureTomatoMetaLoadedLocked();
                live = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _tomatoMeta)
                {
                    bool on; long t, s;
                    if (kv.Value.src == "none" || !_tomatoIndex.TryGetValue(kv.Key, out on) || !on) continue;
                    int b2 = kv.Key.LastIndexOf('|'), b1 = b2 > 0 ? kv.Key.LastIndexOf('|', b2 - 1) : -1; // 键 = 小写路径|修改时间|大小
                    if (b1 <= 0 || !long.TryParse(kv.Key.Substring(b1 + 1, b2 - b1 - 1), out t) || !long.TryParse(kv.Key.Substring(b2 + 1), out s)) continue;
                    string p = kv.Key.Substring(0, b1);
                    live[p] = new CacheEntry { p = p, t = t, s = s, mv = CurrentModelVer, src = kv.Value.src, mdl = kv.Value.mdl, pr = kv.Value.pr, tomato = true };
                }
                _tomatoLive = live;
                return live;
            }
        }

        /// <summary>这个文件是混淆图、还原后读得出参数时返回那份参数，否则 null。</summary>
        private static CacheEntry TomatoMetaFor(string path, long mtime, long size)
        {
            var live = TomatoLiveMap(); CacheEntry t;
            return live.Count > 0 && live.TryGetValue(path, out t) && t.t == mtime && t.s == size ? t : null;
        }

        /// <summary>缓存里是「无数据」、但还原后读得出参数的混淆图：换成替身；其它原样返回。</summary>
        private static CacheEntry TomatoCe(string path, CacheEntry ce)
        {
            if (ce == null || ce.src != "none") return ce;
            var t = TomatoMetaFor(path, ce.t, ce.s);
            if (t == null) return ce;
            if (string.IsNullOrEmpty(t.qq) && !string.IsNullOrEmpty(ce.qq)) t.qq = ce.qq;
            return t;
        }

        // 认出来了、还没从还原图里读过参数的
        private static bool NeedsTomatoMetaLocked(ImageRecord r, string key)
        {
            bool on;
            if (r.source != "none" || !_tomatoIndex.TryGetValue(key, out on) || !on) return false;
            EnsureTomatoMetaLoadedLocked();
            return !_tomatoMeta.ContainsKey(key) && !_tomatoMetaSkip.Contains(key);
        }

        /// <summary>从还原后的 PNG 里读参数并记下来。读不了（临时文件写不进去等）时不记，下次再读。</summary>
        private static void ReadTomatoMeta(string key, byte[] png)
        {
            string tmp = Path.Combine(TomatoOutDir, "meta_" + Guid.NewGuid().ToString("N") + ".png");
            MetaResult m;
            try
            {
                Directory.CreateDirectory(TomatoOutDir);
                File.WriteAllBytes(tmp, png);
                m = ClassifyMetadata(tmp, true, false);
            }
            finally { try { File.Delete(tmp); } catch { } }
            if (m == null || m.ReadFailed) return;
            var ce = new CacheEntry { src = string.IsNullOrEmpty(m.Source) ? "none" : m.Source, mdl = m.Model ?? "", pr = m.Prompt ?? "" };
            lock (_tomatoLock)
            {
                EnsureTomatoMetaLoadedLocked();
                PutTomatoMetaLocked(key, ce);
            }
        }
        private static void PutTomatoMetaLocked(string key, CacheEntry ce)
        {
            _tomatoMeta[key] = ce; _tomatoLive = null;
            PutKv("tomato_meta", "val", key, CurrentModelVer + "\t" + ce.src + "\t" + TomatoEsc(ce.mdl) + "\t" + TomatoEsc(ce.pr));
        }

        /// <summary>把读出来的参数用到已经载入的记录上（标成「不是混淆图」时改回无数据），网页随后自己刷新。返回改了几张。</summary>
        private static int SyncTomatoMeta(IEnumerable<ImageRecord> recs, int viewDelayMs)
        {
            int changed = 0; var touched = new List<SimChange>();
            lock (_stateLock)
            {
                Dictionary<string, int> stats = null;
                foreach (var r in recs)
                {
                    var t = TomatoMetaFor(r.path, r.mtime, r.size);
                    ImageRecord cur;
                    if (_recByPath == null || !_recByPath.TryGetValue(r.path, out cur) || cur.mtime != r.mtime || cur.size != r.size) cur = null;
                    foreach (var x in ReferenceEquals(cur, r) || cur == null ? new[] { r } : new[] { r, cur }) // 重新扫描过：现在列表里的是另一条记录
                    {
                        if (t != null ? x.source != "none" && !x.tomatoMeta : !x.tomatoMeta) continue;
                        string was = x.source;
                        x.neg_start = -1; // 先清掉：别的线程正在搜索时，负向的起点不能超出新文字
                        SetRecordText(x, t != null ? t.src : "none", t != null ? t.mdl : "", t != null ? t.pr : "");
                        x.tomatoMeta = t != null; x.prm = null; x.phVer = 0;
                        changed++; touched.Add(new SimChange { K = PathKey(x.path), Had = true, OldT = x.mtime, OldS = x.size });
                        if (!ReferenceEquals(x, cur) || was == x.source || _stats == null) continue;
                        if (stats == null) stats = new Dictionary<string, int>(_stats, _stats.Comparer);
                        int c;
                        if (stats.TryGetValue(was, out c)) stats[was] = Math.Max(0, c - 1);
                        stats.TryGetValue(x.source, out c); stats[x.source] = c + 1;
                    }
                }
                if (stats != null) _stats = stats;
                if (changed > 0) _dataVersion++;
            }
            if (changed == 0) return 0;
            lock (_tomatoLock) _tomatoVersion++;
            SimNoteChanged(touched); ScheduleSameView(viewDelayMs); // 「同提示词的图」要把它们也算进去
            SchedulePrmIndex(4000);
            return changed;
        }

        /// <summary>详情 / 导出用：从还原后的图里读原始参数块。</summary>
        private static Dictionary<string, string> ReadTomatoRawChunks(ImageRecord rec)
        {
            byte[] png = GetTomatoRestoredPng(rec);
            if (png == null) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string tmp = Path.Combine(TomatoOutDir, "meta_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                Directory.CreateDirectory(TomatoOutDir);
                File.WriteAllBytes(tmp, png);
                return ReadRawMetadataChunks(new ImageRecord { path = tmp, source = rec.source, model = rec.model, prompt = rec.prompt });
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        /// <summary>图库载入后：以前认出来、还没读过参数的混淆图排进后台（排在最后，正在看的那一页先查）。</summary>
        private static void ScheduleTomatoMeta(int delayMs)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(delayMs);
                    ImageRecord[] recs;
                    lock (_stateLock) { if (_scanning || _records == null) return; recs = _records.ToArray(); }
                    var paths = TomatoPathSnapshot();
                    if (paths.Count == 0) return;
                    int n = 0;
                    var todo = new List<ImageRecord>();
                    foreach (var r in recs) if (r.source == "none" && paths.Contains(r.path)) todo.Add(r);
                    lock (_tomatoLock)
                    {
                        foreach (var r in todo)
                        {
                            string k = TomatoKey(r);
                            if (_tomatoQueued.Contains(k) || !NeedsTomatoMetaLocked(r, k)) continue;
                            _tomatoQueue.AddLast(r); _tomatoQueued.Add(k); n++;
                        }
                        if (n > 0) StartTomatoThreadLocked();
                    }
                    if (n > 0) { LogInfo("混淆图：在后台从 " + n + " 张还原后的图里读参数"); _tomatoSignal.Set(); }
                }
                catch (Exception ex) { LogError("混淆图读参数", ex); }
            });
        }

        private static void StartTomatoThreadLocked()
        {
            if (_tomatoThread != null) return;
            _tomatoThread = new Thread(TomatoLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "TomatoCheck" };
            _tomatoThread.Start();
        }

        private static void EnsureTomatoIndexLoadedLocked()
        {
            if (_tomatoIndex != null) return;
            var d = new Dictionary<string, bool>(StringComparer.Ordinal);
            var src = new Dictionary<string, TomatoSrc>(StringComparer.Ordinal);
            var oldNeg = new HashSet<string>(StringComparer.Ordinal);
            int found = 0;
            LoadKv("tomato", "val", (key, val) =>
            {
                string[] parts = val.Split('\t'); string flag = parts[0]; int dir;
                if (flag != "0" && flag != "1") return;
                d[key] = flag == "1"; if (flag == "1") found++;
                if (flag == "1" && parts.Length >= 3 && int.TryParse(parts[1], out dir) && (dir == 1 || dir == 2)) src[key] = new TomatoSrc { Dir = dir, File = parts[2].Trim() };
                if (flag == "0" && !(parts.Length >= 2 && parts[1].Trim() == "2")) oldNeg.Add(key);
            });
            _tomatoIndex = d; _tomatoSrc = src; _tomatoOldNeg = oldNeg; _tomatoFound = found;
        }

        /// <summary>1 = 是混淆图，0 = 不是，-1 = 还没检查（拖入查看的临时记录另算，一律 -1）。</summary>
        private static int TomatoState(ImageRecord r)
        {
            if (r == null || r.origin_tag == "drop" || string.IsNullOrEmpty(r.path)) return -1;
            string k = TomatoKey(r);
            lock (_tomatoLock) { EnsureTomatoIndexLoadedLocked(); bool v; return _tomatoIndex.TryGetValue(k, out v) ? (v ? 1 : 0) : -1; }
        }
        private static bool IsTomatoRecord(ImageRecord r) { return TomatoState(r) == 1; }

        private static bool IsTomatoCandidate(ImageRecord r)
        {
            if (r == null || r.size < 30 * 1024 || r.origin_tag == "drop") return false;
            return !r.path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        }

        // 认定是混淆图的文件路径快照（来源「混淆图」筛选、统计张数用）：先按路径粗筛，再用完整的键（含修改时间、大小）核对。
        private static HashSet<string> _tomatoSnapPaths;                      // 在 _tomatoLock 内访问
        private static int _tomatoSnapVer = -1;
        private static HashSet<string> TomatoPathSnapshot()
        {
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked();
                if (_tomatoSnapPaths == null || _tomatoSnapVer != _tomatoVersion)
                {
                    var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in _tomatoIndex)
                    {
                        if (!kv.Value) continue;
                        int b2 = kv.Key.LastIndexOf('|'), b1 = b2 > 0 ? kv.Key.LastIndexOf('|', b2 - 1) : -1; // 键 = 小写路径|修改时间|大小
                        if (b1 > 0) s.Add(kv.Key.Substring(0, b1));
                    }
                    _tomatoSnapPaths = s; _tomatoSnapVer = _tomatoVersion;
                }
                return _tomatoSnapPaths;
            }
        }

        // 当前图库里认出的混淆图张数（来源下拉「混淆图 (N)」）：混淆图标记或图库记录变了才重算
        private static readonly object _tomatoCountLock = new object();
        private static int _tomatoCountVer = -1, _tomatoCountLen = -1, _tomatoCountVal;
        private static string _tomatoCountPh = "";
        private static List<ImageRecord> _tomatoCountList;
        private static int TomatoCountIn(List<ImageRecord> recs)
        {
            if (recs == null) return 0;
            int ver = _tomatoVersion;
            bool phOn = _config.ph_filter; string ph = phOn ? _phVer + "|" + _prmStatVer : ""; // 过滤总开关打开时，命中规则的不算（和列出来的一致）
            lock (_tomatoCountLock)
                if (ver == _tomatoCountVer && ph == _tomatoCountPh && ReferenceEquals(recs, _tomatoCountList) && recs.Count == _tomatoCountLen) return _tomatoCountVal;
            var paths = TomatoPathSnapshot();
            int n = 0;
            if (paths.Count > 0) foreach (var r in recs) if (r != null && paths.Contains(r.path) && IsTomatoRecord(r) && !(phOn && PhRuleOf(r) != null)) n++;
            lock (_tomatoCountLock) { _tomatoCountVer = ver; _tomatoCountPh = ph; _tomatoCountList = recs; _tomatoCountLen = recs.Count; _tomatoCountVal = n; }
            return n;
        }

        /// <summary>
        /// 把源文件（PNG）里的文本块（tEXt / zTXt / iTXt：ComfyUI 工作流、A1111 / NAI 参数等）原样放进还原后的 PNG（插在 IHDR 后面）。
        /// 带元数据的混淆图还原后，复制 / 拖出 / 保存的图照样带着生成参数。源文件不是 PNG、没有文本块或读不了时原样返回。
        /// </summary>
        private static byte[] CopyPngTextChunks(string srcFile, byte[] png)
        {
            try { return CopyPngTextChunks(ReadAllBytesShared(srcFile), png); }
            catch (Exception) { return png; }
        }

        private static byte[] CopyPngTextChunks(byte[] src, byte[] png)
        {
            if (src == null || png == null || src.Length < 33 || png.Length < 33 || !HasPngSig(src) || !HasPngSig(png)) return png;
            if (Encoding.ASCII.GetString(png, 12, 4) != "IHDR") return png;
            using (var text = new MemoryStream())
            {
                long i = 8;
                while (i + 12 <= src.Length)
                {
                    long len = ((long)src[i] << 24) | ((long)src[i + 1] << 16) | ((long)src[i + 2] << 8) | src[i + 3];
                    if (i + 12 + len > src.Length) break;
                    string type = Encoding.ASCII.GetString(src, (int)i + 4, 4);
                    if (type == "tEXt" || type == "zTXt" || type == "iTXt") text.Write(src, (int)i, (int)(12 + len)); // 长度 + 类型 + 内容 + CRC 原样搬
                    if (type == "IEND") break;
                    i += 12 + len;
                }
                if (text.Length == 0) return png;
                int ihdrLen = (png[8] << 24) | (png[9] << 16) | (png[10] << 8) | png[11];
                int at = 8 + 12 + ihdrLen;
                if (ihdrLen < 0 || at > png.Length) return png;
                using (var o = new MemoryStream(png.Length + (int)text.Length))
                {
                    o.Write(png, 0, at); text.WriteTo(o); o.Write(png, at, png.Length - at);
                    return o.ToArray();
                }
            }
        }

        private static bool HasPngSig(byte[] b)
        {
            return b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
        }

        /// <summary>列表接口调用：把这一页里还没检查过的图排进后台检查，排在最前面（最新看的先查）。</summary>
        private static void QueueTomatoChecks(List<ImageRecord> recs)
        {
            if (recs == null || recs.Count == 0) return;
            bool any = false;
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked();
                for (int i = recs.Count - 1; i >= 0; i--)
                {
                    var r = recs[i];
                    if (!IsTomatoCandidate(r)) continue;
                    string k = TomatoKey(r);
                    if ((_tomatoIndex.ContainsKey(k) && !NeedsTomatoRecheckLocked(r, k) && !NeedsTomatoMetaLocked(r, k)) || _tomatoQueued.Contains(k)) continue;
                    _tomatoQueue.AddFirst(r); _tomatoQueued.Add(k); any = true;
                }
                while (_tomatoQueue.Count > 3000) { var last = _tomatoQueue.Last.Value; _tomatoQueue.RemoveLast(); _tomatoQueued.Remove(TomatoKey(last)); }
                if (any) StartTomatoThreadLocked();
            }
            if (any) _tomatoSignal.Set();
        }

        private static void TomatoLoop()
        {
            var lastSync = System.Diagnostics.Stopwatch.StartNew(); int metaRead = 0, metaHit = 0;
            while (_running)
            {
                // 读出参数的攒几秒一起用上，免得网页一张一张地刷新
                if (_tomatoSyncPending.Count > 0) { SyncTomatoMeta(_tomatoSyncPending, 5000); _tomatoSyncPending.Clear(); }
                if (metaRead >= 20) LogInfo("混淆图：后台读完 " + metaRead + " 张还原后的图，其中 " + metaHit + " 张有参数");
                metaRead = metaHit = 0;
                _tomatoSignal.WaitOne(10000);
                while (_running)
                {
                    if (_tomatoSyncPending.Count > 0 && lastSync.ElapsedMilliseconds > 10000) { SyncTomatoMeta(_tomatoSyncPending, 20000); _tomatoSyncPending.Clear(); lastSync.Restart(); }
                    ImageRecord r; string k; bool metaOnly = false; int was;
                    lock (_tomatoLock)
                    {
                        if (_tomatoQueue.Count == 0) break;
                        r = _tomatoQueue.First.Value; _tomatoQueue.RemoveFirst();
                        k = TomatoKey(r); _tomatoQueued.Remove(k); was = TomatoStateLocked(k);
                        if (_tomatoIndex.ContainsKey(k) && !NeedsTomatoRecheckLocked(r, k)) { if (!NeedsTomatoMetaLocked(r, k)) continue; metaOnly = true; }
                    }
                    if (metaOnly)
                    {
                        // 以前就认出来的：只补读参数
                        try
                        {
                            byte[] png = File.Exists(r.path) ? GetTomatoRestoredPng(r) : null;
                            if (png != null) ReadTomatoMeta(k, png);
                        }
                        catch (Exception ex) { LogWarn("读混淆图的参数失败 " + r.name + "：" + ex.Message); }
                        lock (_tomatoLock) if (!_tomatoMeta.ContainsKey(k)) _tomatoMetaSkip.Add(k);
                        metaRead++;
                        if (TomatoMetaFor(r.path, r.mtime, r.size) != null) { metaHit++; if (_tomatoSyncPending.Count == 0) lastSync.Restart(); _tomatoSyncPending.Add(r); }
                        Thread.Sleep(5);
                        continue;
                    }
                    try { CheckLibraryTomato(r, k, was); }
                    catch (Exception ex) { LogError("检查小番茄混淆失败 " + r.path, ex); RecordTomatoResult(k, false, null, was); }
                }
            }
        }

        private sealed class TomatoCand { public string File; public int W, H; public long Size; public bool Own; }

        /// <summary>
        /// 还原时可以用的文件：记录自己的文件 + QQ 里同一张图的其它几份（同一个月份文件夹下 Ori / Thumb 里以同一 MD5 开头的文件），
        /// 按像素数从大到小排（同样大小时自己的排前面）。自己的文件打不开（被 QQ 占用）返回 null = 这次先不查。
        /// manual = true（手动解混淆）时不限制最小尺寸。
        /// </summary>
        private static List<TomatoCand> RankTomatoCandidates(ImageRecord r, bool manual)
        {
            var files = new List<string> { r.path };
            string md5 = !string.IsNullOrEmpty(r.md5) ? r.md5 : ExtractNtqqMd5Key(r.path);
            if (!string.IsNullOrEmpty(md5))
            {
                try
                {
                    string dir = Path.GetDirectoryName(r.path) ?? "";
                    string leaf = Path.GetFileName(dir);
                    if (leaf.Equals("Ori", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Thumb", StringComparison.OrdinalIgnoreCase))
                    {
                        string month = Path.GetDirectoryName(dir) ?? "";
                        foreach (string sub in new[] { "Ori", "Thumb" })
                        {
                            string sd = Path.Combine(month, sub);
                            if (!Directory.Exists(sd)) continue;
                            foreach (string f in Directory.GetFiles(sd, md5 + "*"))
                                if (!files.Exists(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase))) files.Add(f);
                        }
                    }
                }
                catch (Exception) { } // 列不了同一张图的其它几份：只用自己的
            }
            var list = new List<TomatoCand>(); bool ownBad = false;
            foreach (string f in files)
            {
                bool own = string.Equals(f, r.path, StringComparison.OrdinalIgnoreCase);
                if (DiskBadSkip(f)) { if (own) ownBad = true; continue; } // 在硬盘坏点上：看看别的几份
                if (f.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || !manual && TooBigToDecode(f)) continue;
                try
                {
                    using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var img = System.Drawing.Image.FromStream(fs, false, false))
                    {
                        if (img.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Gif.Guid) continue;
                        long pixels = (long)img.Width * img.Height;
                        if (pixels > TomatoMaxPixels || img.Width < 16 || img.Height < 16) continue;
                        if (!manual && pixels < TomatoMinPixels) continue;
                        list.Add(new TomatoCand { File = f, W = img.Width, H = img.Height, Size = fs.Length, Own = own });
                    }
                }
                catch (IOException ex) { NoteDiskBad(f, ex, true); if (own) return null; }   // 自己的文件被占用 / 正在写入：下次再查
                catch (Exception) { }                            // GDI+ 读不了（WebP 等）：跳过这一份
            }
            if (ownBad && list.Count == 0) return null; // 没读过，不能记成「不是混淆图」
            list.Sort((a, b) =>
            {
                long pa = (long)a.W * a.H, pb = (long)b.W * b.H;
                if (pa != pb) return pb.CompareTo(pa);
                if (a.Own != b.Own) return a.Own ? -1 : 1;
                return b.Size.CompareTo(a.Size);
            });
            return list;
        }

        /// <summary>was = 检查之前记着的结果：检查的这会儿用户自己点了「解混淆 / 不是混淆图」的，听用户的，不再写。</summary>
        private static void CheckLibraryTomato(ImageRecord r, string key, int was)
        {
            var cands = RankTomatoCandidates(r, false);
            if (cands == null) return;   // 文件被占用 / 没了：不记结果，下次显示到时再查
            var triedDims = new HashSet<long>(); bool read = false;
            foreach (var c in cands)
            {
                if (!triedDims.Add(((long)c.W << 32) | (uint)c.H)) continue; // 同样尺寸的另一份：结果一样，不重复算
                int w, h; bool alpha; string why;
                int[] px = LoadArgbPixels(c.File, false, out w, out h, out alpha, out why);
                if (px == null) continue;
                read = true;
                string detail; int dir;
                int[] restored = DetectTomatoPixels(px, w, h, out detail, out dir);
                if (restored == null) continue;
                if (!c.Own) detail += "；用同一张图的另一份「" + Path.GetFileName(c.File) + "」还原（显示的这份被 QQ 缩小过）";
                if (!FinishTomato(r, key, restored, w, h, alpha, new TomatoSrc { Dir = dir, File = c.Own ? "" : c.File }, was)) return;
                LogInfo("图库里发现小番茄混淆图：" + r.name + "（" + detail + "）");
                return;
            }
            if (!read && cands.Exists(c => DiskBadSkip(c.File))) return; // 刚发现在硬盘坏点上，一份都没读出来：不记结果
            RecordTomatoResult(key, false, null, was);
        }

        /// <summary>认定是混淆图以后：先把还原后的大图放进内存、缩略图做好（网页刷新时直接就有），再记下结果和来源。</summary>
        private static bool FinishTomato(ImageRecord r, string key, int[] restored, int w, int h, bool alpha, TomatoSrc src, int was = -2)
        {
            try
            {
                byte[] png = EncodeArgbPng(restored, w, h, alpha);
                if (r.source != "none") png = CopyPngTextChunks(r.path, png); // 带元数据的混淆图：还原图也带上原来的生成参数
                RememberTomatoPng(key, png);
                byte[] thumb = null;
                try { thumb = RenderThumbJpegWic(png); } catch { try { thumb = RenderThumbJpeg(png); } catch { } }
                if (thumb != null) SaveThumbAtomic(GetThumbPath(r, "|tomato"), thumb);
            }
            catch (Exception ex) { LogWarn("生成混淆图的还原缩略图失败：" + ex.Message); }
            if (!RecordTomatoResult(key, true, src, was)) return false;
            // 原文件里没有参数的：看看还原后的图里有没有（NAI 藏在像素里的参数会跟着还原回来）
            if (r.source == "none" || r.tomatoMeta)
            {
                try { byte[] png = GetTomatoRestoredPng(r); if (png != null) ReadTomatoMeta(key, png); }
                catch (Exception ex) { LogWarn("读混淆图的参数失败 " + r.name + "：" + ex.Message); }
                SyncTomatoMeta(new[] { r }, 3000);
            }
            return true;
        }

        /// <summary>这张图现在记着的结果：1 = 混淆图，0 = 不是，-1 = 没记过。</summary>
        private static int TomatoStateLocked(string key) { bool v; EnsureTomatoIndexLoadedLocked(); return _tomatoIndex.TryGetValue(key, out v) ? (v ? 1 : 0) : -1; }

        /// <summary>was 不是 -2 时：记着的结果已经不是它了（用户刚点过）就不写，返回 false。</summary>
        private static bool RecordTomatoResult(string key, bool isTomato, TomatoSrc src, int was = -2)
        {
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked();
                if (was != -2 && TomatoStateLocked(key) != was) return false;
                bool old;
                bool had = _tomatoIndex.TryGetValue(key, out old);
                _tomatoIndex[key] = isTomato;
                if (isTomato && src != null) _tomatoSrc[key] = src; else _tomatoSrc.Remove(key);
                _tomatoOldNeg.Remove(key); _tomatoLive = null;
                if (isTomato && !(had && old)) { _tomatoFound++; _tomatoVersion++; }
                else if (!isTomato && had && old) { _tomatoFound--; _tomatoVersion++; }
                else if (isTomato) _tomatoVersion++; // 来源 / 方向变了（手动重新解混淆）：网页也要刷新
                PutKv("tomato", "val", key, (isTomato ? "1" : "0") + (isTomato && src != null ? "\t" + src.Dir + "\t" + (src.File ?? "") : (isTomato ? "" : "\t2")));
                return true;
            }
        }

        /// <summary>批量移动后：认出来的 / 手动标的结果按新位置再记一份（paths = 旧路径 → 新路径，和 moves 一一对应）。旧位置那份留着，撤销移动后还用得上。</summary>
        private static void CopyTomatoMarks(List<KeyValuePair<ImageRecord, string>> moves, List<KeyValuePair<string, string>> paths)
        {
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked(); EnsureTomatoMetaLoadedLocked();
                for (int i = 0; i < moves.Count; i++)
                {
                    string tail = "|" + moves[i].Key.mtime + "|" + moves[i].Key.size, from = paths[i].Key.ToLowerInvariant() + tail, to = paths[i].Value.ToLowerInvariant() + tail;
                    bool is1; if (!_tomatoIndex.TryGetValue(from, out is1)) continue;
                    if (!is1 && _tomatoOldNeg.Contains(from)) continue; // 旧方法判的「不是」：到时候重新查
                    TomatoSrc src; _tomatoSrc.TryGetValue(from, out src);
                    RecordTomatoResult(to, is1, src);
                    CacheEntry ce; if (is1 && _tomatoMeta.TryGetValue(from, out ce)) PutTomatoMetaLocked(to, ce);
                }
            }
        }

        /// <summary>
        /// 手动解混淆（自动没认出来的）：不判断像不像混淆图，在这张图的几份文件里挑还原后最平滑的那份和方向，直接按混淆图显示。
        /// 认错了可以点「不是混淆图」改回来。
        /// </summary>
        private static Dictionary<string, object> ForceLibraryTomato(ImageRecord r)
        {
            if (r == null || r.origin_tag == "drop" || !File.Exists(r.path)) return new Dictionary<string, object> { { "error", "未找到该图片文件，请刷新后重试" } };
            var cands = RankTomatoCandidates(r, true);
            if (cands == null) return new Dictionary<string, object> { { "error", "这张图正在被别的程序占用，稍后再试" } };
            if (cands.Count == 0) return new Dictionary<string, object> { { "error", "这张图没法解混淆（GIF 动图、WebP，或者太大 / 太小）" } };
            int[] best = null; int bw = 0, bh = 0, bdir = 1; bool balpha = false; double bratio = double.MaxValue; string bdetail = ""; TomatoCand bc = null;
            var triedDims = new HashSet<long>();
            foreach (var c in cands)
            {
                if (!triedDims.Add(((long)c.W << 32) | (uint)c.H)) continue;
                if (triedDims.Count > 4) break;
                int w, h; bool alpha; string why;
                int[] px = LoadArgbPixels(c.File, false, out w, out h, out alpha, out why);
                if (px == null) continue;
                int dir; double ratio; string detail;
                int[] outPx = ForceTomatoPixels(px, w, h, out dir, out ratio, out detail);
                if (ratio < bratio - 0.02) { best = outPx; bw = w; bh = h; bdir = dir; balpha = alpha; bratio = ratio; bdetail = detail; bc = c; }
            }
            if (best == null) return new Dictionary<string, object> { { "error", "读不出这张图的像素" } };
            string key = TomatoKey(r);
            FinishTomato(r, key, best, bw, bh, balpha, new TomatoSrc { Dir = bdir, File = bc.Own ? "" : bc.File });
            LogInfo("手动解混淆：" + r.name + "（" + bdetail + (bc.Own ? "" : "；用另一份「" + Path.GetFileName(bc.File) + "」") + "，平滑度 " + bratio.ToString("0.00") + "）");
            var res = new Dictionary<string, object> { { "ok", true }, { "ratio", Math.Round(bratio, 2) }, { "other_copy", !bc.Own }, { "item", TomatoItemJson(r) } };
            if (bratio > 1.1) res["warn"] = "解出来不太像原图：这张图可能不是小番茄混淆图，或者被 QQ 缩小 / 压缩过，没法还原。可以点「不是混淆图」改回来。";
            return res;
        }

        private static void RememberTomatoPng(string key, byte[] png)
        {
            lock (_tomatoPngCache)
            {
                for (var n = _tomatoPngCache.First; n != null; n = n.Next) if (n.Value.Key == key) { _tomatoPngCache.Remove(n); break; }
                _tomatoPngCache.AddFirst(new KeyValuePair<string, byte[]>(key, png));
                while (_tomatoPngCache.Count > 4) _tomatoPngCache.RemoveLast();
            }
        }

        /// <summary>还原后的整张图（PNG）。最近几张从内存取，否则现场还原；原文件变了 / 不再像混淆图时返回 null。</summary>
        private static byte[] GetTomatoRestoredPng(ImageRecord r)
        {
            string key = TomatoKey(r);
            lock (_tomatoPngCache)
                for (var n = _tomatoPngCache.First; n != null; n = n.Next)
                    if (n.Value.Key == key) { _tomatoPngCache.Remove(n); _tomatoPngCache.AddFirst(n); return n.Value.Value; }
            int w = 0, h = 0; bool alpha = false; string why;
            // 记下了来源和方向（v1.4 起的结果、手动解混淆）：直接按它还原
            TomatoSrc ts = null;
            lock (_tomatoLock) { EnsureTomatoIndexLoadedLocked(); _tomatoSrc.TryGetValue(key, out ts); }
            if (ts != null)
            {
                string file = string.IsNullOrEmpty(ts.File) ? r.path : ts.File;
                int[] spx = File.Exists(file) ? LoadArgbPixels(file, false, out w, out h, out alpha, out why) : null;
                if (spx != null)
                {
                    byte[] spng = EncodeArgbPng(ApplyTomatoDir(spx, w, h, ts.Dir), w, h, alpha);
                    if (r.source != "none") spng = CopyPngTextChunks(r.path, spng);
                    RememberTomatoPng(key, spng);
                    return spng;
                }
                // 来源文件没了：退回下面按自己的文件重新判断
            }
            int[] px = LoadArgbPixels(r.path, false, out w, out h, out alpha, out why);
            if (px == null) return null;
            string detail;
            int[] restored = DetectTomatoPixels(px, w, h, out detail);
            if (restored == null) return null;
            byte[] png = EncodeArgbPng(restored, w, h, alpha);
            if (r.source != "none") png = CopyPngTextChunks(r.path, png);
            RememberTomatoPng(key, png);
            return png;
        }

        /// <summary>混淆图的缩略图：按还原后的像素生成（缓存键和普通缩略图不同）；图本身够小时返回还原后的 PNG。</summary>
        private static byte[] GetTomatoThumb(ImageRecord r, out string mime)
        {
            mime = "image/jpeg";
            string tp = GetThumbPath(r, "|tomato");
            try { byte[] hit = File.Exists(tp) ? ReadThumbFile(tp) : null; if (hit != null) return hit; } catch { }
            byte[] png = GetTomatoRestoredPng(r);
            if (png == null) return null;
            byte[] thumb = null;
            try { thumb = RenderThumbJpegWic(png); } catch { try { thumb = RenderThumbJpeg(png); } catch { } }
            if (thumb == null) { mime = "image/png"; return png; }
            SaveThumbAtomic(tp, thumb);
            return thumb;
        }

        /// <summary>用户说「这不是混淆图」：记成不是（以后照原样显示）；isTomato = true 是「手动解混淆」。</summary>
        private static Dictionary<string, object> MarkTomato(ImageRecord r, bool isTomato)
        {
            if (r == null || r.origin_tag == "drop") return new Dictionary<string, object> { { "error", "记录不存在，请刷新后重试" } };
            if (isTomato) return ForceLibraryTomato(r);
            RecordTomatoResult(TomatoKey(r), false, null);
            SyncTomatoMeta(new[] { r }, 3000); // 按还原后的图读出来的参数也不算了
            return new Dictionary<string, object> { { "ok", true }, { "item", TomatoItemJson(r) } };
        }

        // 参数变了以后的列表项（网页拿来更新这一张）
        private static Dictionary<string, object> TomatoItemJson(ImageRecord r)
        {
            HashSet<string> stars = GetStarKeysSnapshot();
            lock (_srcLock) { EnsureSourcesLoadedLocked(); return ItemJsonLocked(r, stars); }
        }

        /// <summary>网页轮询到 tomato_version 变化后问：这些 id 里哪些是混淆图；还原后读出参数的另外带上新的列表项（items）。</summary>
        private static Dictionary<string, object> GetTomatoFlags(List<int> ids)
        {
            var hit = new List<int>(); var items = new List<object>();
            if (ids != null)
                foreach (int id in ids)
                {
                    var r = GetRecordById(id);
                    if (r == null || !IsTomatoRecord(r)) continue;
                    hit.Add(id);
                    if (r.tomatoMeta) items.Add(TomatoItemJson(r));
                }
            return new Dictionary<string, object> { { "ok", true }, { "ids", hit }, { "items", items } };
        }

        /// <summary>混淆图另存成还原后的 PNG 文件（复制图片 / 用看图软件打开时用）；失败返回 null。</summary>
        private static string WriteTomatoRestoredFile(ImageRecord r)
        {
            byte[] png = GetTomatoRestoredPng(r);
            if (png == null) return null;
            Directory.CreateDirectory(TomatoOutDir);
            string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(r.name) ? r.path : r.name);
            foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
            string file = Path.Combine(TomatoOutDir, (stem.Length == 0 ? "image" : stem) + "_已还原.png");
            File.WriteAllBytes(file, png);
            return file;
        }

        private static string TomatoRestoredName(ImageRecord r)
        {
            string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(r.name) ? r.path : r.name);
            return (string.IsNullOrEmpty(stem) ? "image" : stem) + "_已还原.png";
        }
    }
}
