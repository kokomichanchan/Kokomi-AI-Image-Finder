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
        // 硬链接建不了（exFAT / 网络盘 / 退到系统盘临时目录）时最多复制这么多张，避免一下复制几万张原图（审查 D12）
        private const int MaxViewerCopyFallback = 300;

        // === 连续翻页与批量导出 ===
        // 几万张的队列要建十几秒：同一时间只建一个，不然后点的那次会把正在建的当成旧队列删掉
        private static readonly object _viewerLock = new object();
        private static Dictionary<string, object> OpenFilteredInViewer(List<ImageRecord> matched, int selectedId, string selectedPath, int fallbackId, bool useTiefsee)
        {
            if (!Monitor.TryEnter(_viewerLock)) return new Dictionary<string, object> { { "error", "上一次翻看还在准备，请等它打开。" } };
            try { return BuildViewQueue(matched, selectedId, selectedPath, fallbackId, useTiefsee); }
            finally { Monitor.Exit(_viewerLock); }
        }
        private static Dictionary<string, object> BuildViewQueue(List<ImageRecord> matched, int selectedId, string selectedPath, int fallbackId, bool useTiefsee)
        {
            if (matched.Count == 0) return new Dictionary<string, object> { { "error", "当前筛选结果为空，没有可打开的图片。" } };

            string folderBase;
            lock (_stateLock) { folderBase = _currentFolder; }
            string viewRoot = !string.IsNullOrEmpty(folderBase) && Directory.Exists(folderBase) ? Path.Combine(folderBase, ViewDirName) : Path.Combine(Path.GetTempPath(), "TiefseeFilterView");
            // 在别的盘的图建不了硬链接，只能复制：先数一遍，太多就不做（「只看星标」默认看全部图库，图库可能分在几个盘上）
            int far = matched.Count(r => !SameVolume(r.path, viewRoot));
            if (far > MaxViewerCopyFallback) return new Dictionary<string, object> { { "error", "这 " + matched.Count + " 张里有 " + far + " 张和当前图库不在同一个盘，翻看要先复制一份，超过上限 " + MaxViewerCopyFallback + " 张。\n请先缩小筛选范围，或者打开那个盘上的图库再翻看。" } };
            string sessionDir; string[] olds;
            try { sessionDir = NewViewDir(viewRoot, out olds); }
            catch
            {
                viewRoot = Path.Combine(Path.GetTempPath(), "TiefseeFilterView");
                sessionDir = NewViewDir(viewRoot, out olds);
            }
            RegisterViewRoot(viewRoot);
            // 上一次的队列在后台删除（几万个硬链接要删好几秒，不再卡住这次请求，审查 P7）
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { foreach (string oldSub in olds) TryDeleteDirectory(oldSub, 0); }
                catch (Exception ex) { LogWarn("清理旧翻看队列失败：" + ex.Message); }
            });
            int maxName = Math.Min(255, 259 - sessionDir.Length - 1); // 队列的路径比原图长：名字太长的截短，不然建不了

            string firstValid = "", firstValidName = "", fallbackTarget = "", fallbackName = "", exactTarget = "", exactName = "";
            int linked = 0, copied = 0, failed = 0;
            bool linkUnsupported = false;
            for (int i = 0; i < matched.Count; i++)
            {
                var rec = matched[i];
                if (!File.Exists(rec.path)) { failed++; continue; }
                string linkPath = Path.Combine(sessionDir, ShortName(string.Format("{0:D6}_{1}", i + 1, SanitizeFileName(rec.name)), maxName));
                bool ok = false;
                if (!linkUnsupported && NativeMethods.CreateHardLink(linkPath, rec.path, IntPtr.Zero)) { linked++; ok = true; }
                else
                {
                    int err = linkUnsupported ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    // 只是这一张不行（在别的盘 17、不在了 2 / 3、正被占用 32、链接数满了 1142），不能当成整个磁盘都不支持
                    bool onlyThis = !SameVolume(rec.path, viewRoot) || err == 17 || err == 2 || err == 3 || err == 32 || err == 1142;
                    if (!linkUnsupported && linked == 0 && !onlyThis)
                    {
                        linkUnsupported = true;
                        if (matched.Count > MaxViewerCopyFallback)
                        {
                            TryDeleteDirectory(sessionDir, 0);
                            return new Dictionary<string, object> { { "error", "图库所在的磁盘不支持硬链接（例如 exFAT 移动盘或网络盘），翻看需要把图片复制一份。当前有 " + matched.Count + " 张，超过上限 " + MaxViewerCopyFallback + " 张。\n请先缩小筛选范围，或勾选少量图片后用「翻看勾选」。" } };
                        }
                    }
                    if (copied >= MaxViewerCopyFallback)
                    {
                        TryDeleteDirectory(sessionDir, 0);
                        return new Dictionary<string, object> { { "error", "这 " + matched.Count + " 张里有超过 " + MaxViewerCopyFallback + " 张不能直接链接（多半在别的盘），翻看要先复制一份，太多了。\n请先缩小筛选范围，或勾选少量图片后用「翻看勾选」。" } };
                    }
                    try { File.Copy(rec.path, linkPath, true); copied++; ok = true; }
                    catch { failed++; }
                }

                if (ok)
                {
                    if (string.IsNullOrEmpty(firstValid)) { firstValid = linkPath; firstValidName = rec.name; }
                    if (fallbackId > 0 && rec.id == fallbackId) { fallbackTarget = linkPath; fallbackName = rec.name; }
                    if ((selectedId > 0 && rec.id == selectedId) || (!string.IsNullOrEmpty(selectedPath) && rec.path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        exactTarget = linkPath; exactName = rec.name;
                    }
                }
            }

            string targetToOpen = !string.IsNullOrEmpty(exactTarget) ? exactTarget : (!string.IsNullOrEmpty(fallbackTarget) ? fallbackTarget : firstValid);
            string openedName = !string.IsNullOrEmpty(exactTarget) ? exactName : (!string.IsNullOrEmpty(fallbackTarget) ? fallbackName : firstValidName);
            if (string.IsNullOrEmpty(targetToOpen)) return new Dictionary<string, object> { { "error", "创建筛选视图失败，原文件可能已被移动或删除。" } };

            try
            {
                string exe = useTiefsee ? EnsureTiefseeExe() : null;
                if (!string.IsNullOrEmpty(exe))
                {
                    // 用 Tiefsee：打开的是全部图的列表，不是某一张（v2.0）
                    StartTiefsee(exe, sessionDir);
                    bool isList = SwitchTiefseeToList(exe, sessionDir, linked + copied);
                    return new Dictionary<string, object> { { "ok", true }, { "total", matched.Count }, { "linked", linked }, { "copied", copied }, { "failed", failed }, { "used_tiefsee", true },
                        { "tiefsee_list", isList }, { "tiefsee_sort", TiefseeSetting(exe, "sort.fileSort") as string ?? "" }, { "tiefsee_exe", _config.tiefsee_exe ?? "" } };
                }
                bool usedTiefsee = LaunchViewer(targetToOpen, false);
                return new Dictionary<string, object> { { "ok", true }, { "total", matched.Count }, { "linked", linked }, { "copied", copied }, { "failed", failed }, { "opened_name", openedName }, { "used_tiefsee", usedTiefsee }, { "tiefsee_exe", _config.tiefsee_exe ?? "" } };
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "启动看图工具失败: " + ex.Message } }; }
        }

        private static bool SameVolume(string a, string b)
        {
            return string.Equals((Path.GetPathRoot(a) ?? "").TrimEnd('\\'), (Path.GetPathRoot(b) ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>建一个新的翻看队列文件夹；olds = 建之前就在里面的旧队列。</summary>
        private static string NewViewDir(string viewRoot, out string[] olds)
        {
            olds = Directory.Exists(viewRoot) ? Directory.GetDirectories(viewRoot, "v_*") : new string[0];
            string dir = Path.Combine(viewRoot, "v_" + DateTime.Now.ToString("HHmmssfff"));
            lock (_createdViewRoots) _myViewDirs.Add(dir); // 先记下再建：启动时的清理不碰这次运行建的
            Directory.CreateDirectory(dir);
            try { File.SetAttributes(viewRoot, File.GetAttributes(viewRoot) | FileAttributes.Hidden); } catch { }
            olds = olds.Where(p => !p.Equals(dir, StringComparison.OrdinalIgnoreCase)).ToArray();
            return dir;
        }

        /// <summary>文件名太长时从后面截短，保留开头的序号和扩展名。</summary>
        private static string ShortName(string name, int max)
        {
            if (name.Length <= max) return name;
            string ext = Path.GetExtension(name), stem = name.Substring(0, Math.Min(name.Length, Math.Max(6, max - ext.Length)));
            if (char.IsHighSurrogate(stem[stem.Length - 1])) stem = stem.Substring(0, stem.Length - 1); // 别把一个表情切成两半
            return stem.TrimEnd(' ', '.') + ext;
        }

        private static bool LaunchViewer(string filePath, bool useTiefsee)
        {
            string exe = useTiefsee ? (EnsureTiefseeExe() ?? "") : ""; // 还没绑定时先自动找一次（v2.3）
            if (useTiefsee && !string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                StartTiefsee(exe, filePath);
                BringViewerToFront(filePath);
                return true;
            }
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            BringViewerToFront(filePath);
            return false;
        }

        /// <summary>看图软件的标题里有文件名：窗口出现后拉到最前面（后台程序启动的窗口常常会开在浏览器后面）。</summary>
        private static void BringViewerToFront(string filePath)
        {
            string name = Path.GetFileName(filePath), stem = Path.GetFileNameWithoutExtension(filePath);
            BringToFrontWhenShown(t => t.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 || (stem.Length >= 8 && t.IndexOf(stem, StringComparison.OrdinalIgnoreCase) >= 0), 6000);
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        // ---------- 批量复制 / 移动（2026-12-02：先选目标再确认、张数核对、移动可撤销，审查 F1 / D13 / 功能 6） ----------
        private sealed class MoveUndoEntry { public string src = ""; public string dst = ""; }
        // done = false：正在移，或者移到一半程序没了（旧版写的没有这一项，都是移完的）；undoing = true：正在往回搬
        private sealed class MoveUndoLog { public string target_dir = ""; public string time = ""; public bool done = true; public bool undoing = false; public List<MoveUndoEntry> items = new List<MoveUndoEntry>(); }
        private static readonly object _moveLock = new object();
        private static volatile bool _batchMoving = false; // 正在批量移动 / 撤销
        private static string MoveUndoPath { get { return Path.Combine(AppDir, "last_move_undo.json"); } }
        private static MoveUndoLog ReadMoveUndo() { return File.Exists(MoveUndoPath) ? NewJson().Deserialize<MoveUndoLog>(File.ReadAllText(MoveUndoPath, Encoding.UTF8)) : null; }
        private static void SaveMoveUndo(MoveUndoLog log) { WriteTextAtomic(MoveUndoPath, NewJson().Serialize(log), false); }

        private static Dictionary<string, object> BatchExportMatched(string mode, List<ImageRecord> matched, bool isSelection, string targetDir, int expectedCount, string expectedSig)
        {
            bool isMove = string.Equals(mode, "move", StringComparison.OrdinalIgnoreCase);
            if (matched.Count == 0) return new Dictionary<string, object> { { "error", isSelection ? "选中的图片已不存在，请重新勾选。" : "当前筛选结果为空，没有可处理的图片。" } };
            if (isMove && matched.Any(r => IsTrashed(r.path))) return new Dictionary<string, object> { { "error", "回收站里的图要先还原，才能移动。" } };
            // 确认框里写的张数和此刻实际要处理的张数不一致（期间筛选条件或图片变了）：不执行，让用户重新确认
            // 张数一样但换了几张（正好一进一出）也算；没带校验值的只比张数
            if (expectedCount >= 0 && expectedCount != matched.Count || expectedSig.Length > 0 && expectedSig != RecordsSig(matched))
                return new Dictionary<string, object> { { "count_changed", true }, { "count", matched.Count }, { "expected", expectedCount } };
            if (string.IsNullOrEmpty(targetDir))
            {
                targetDir = PickPathOnUiThread("export_folder", "", string.Format("选择目标文件夹（将{0}{1}的 {2} 张图片）", isMove ? "移动" : "复制", isSelection ? "勾选" : "当前命中", matched.Count));
                if (string.IsNullOrEmpty(targetDir)) return new Dictionary<string, object> { { "cancelled", true } };
            }
            try { Directory.CreateDirectory(targetDir); }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "无法创建目标文件夹：" + ex.Message } }; }

            lock (_moveLock)
            {
                string normTarget = Path.GetFullPath(targetDir).TrimEnd('\\', '/'), way = LibraryWayOf(normTarget);
                if (way != normTarget) targetDir = normTarget = way;
                var realDirs = new Dictionary<string, RealLoc>(StringComparer.OrdinalIgnoreCase);
                int okCount = 0, skipCount = 0, failCount = 0, leftCopies = 0;
                var replaced = new List<ImageRecord>();
                var todo = new List<KeyValuePair<ImageRecord, string>>(); // 移动：图 → 新位置；复制的新位置到复制时再定
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rec in matched)
                {
                    var fi = new FileInfo(rec.path);
                    if (!fi.Exists) { failCount++; continue; }
                    string srcDir = Path.GetFullPath(Path.GetDirectoryName(rec.path) ?? "").TrimEnd('\\', '/');
                    if (SameDir(srcDir, normTarget, realDirs)) { skipCount++; continue; } // 目标是原文件夹的另一种写法（文件夹链接、网络路径）也算
                    if (FileReplaced(rec, fi)) { replaced.Add(rec); continue; } // 已经换成同名的另一张了，用户没见过这张
                    string dst = "";
                    if (isMove) { dst = GetUniqueDestPath(targetDir, rec.name, used); used.Add(dst); }
                    todo.Add(new KeyValuePair<ImageRecord, string>(rec, dst));
                }
                if (isMove) DropGoneTrash(used);
                // 先把整份「原位置 → 新位置」写好再动文件：移到一半程序被关掉、断电，也知道哪些图是从哪里移走的（撤销靠它）
                MoveUndoLog log = null; string before = null;
                if (isMove && todo.Count > 0)
                {
                    log = new MoveUndoLog { target_dir = targetDir, time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), done = false };
                    foreach (var mv in todo) log.items.Add(new MoveUndoEntry { src = mv.Key.path, dst = mv.Value });
                    try { if (File.Exists(MoveUndoPath)) before = File.ReadAllText(MoveUndoPath, Encoding.UTF8); } catch (Exception) { }
                }
                var moves = new List<KeyValuePair<ImageRecord, string>>();
                bool canUndo = false, stopped = false;
                _batchMoving = isMove;
                try
                {
                    if (log != null)
                    {
                        try { SaveMoveUndo(log); }
                        catch (Exception ex) { LogError("写撤销记录失败，没有移动", ex); return new Dictionary<string, object> { { "error", "没能写入撤销记录，图片没有动：" + ex.Message } }; }
                    }
                    foreach (var kv in todo)
                    {
                        if (!_running) { stopped = true; break; } // 正在退出：到这里为止，下面照常收尾
                        try
                        {
                            if (isMove) { MoveFileWhole(kv.Key.path, kv.Value); moves.Add(kv); } // 移动保留原名（撤销移动按原路径搬回）
                            else { string to = GetUniqueDestPath(targetDir, RealFileName(kv.Key), null); DropGoneTrash(new[] { to }); File.Copy(kv.Key.path, to, false); } // 复制出去时按真实格式改正扩展名（QQ 把 GIF 动图存成 .jpg）
                            okCount++;
                        }
                        catch { failCount++; }
                    }
                    if (moves.Count > 0)
                    {
                        // 先按实际移走的记下原路径（ApplyMovedRecords 会把留在图库里的记录改成新路径），星标都搬好了再写成「移完了」
                        log.items = moves.Select(mv => new MoveUndoEntry { src = mv.Key.path, dst = mv.Value }).ToList(); log.done = !stopped;
                        ApplyMovedRecords(moves);
                        try { SaveMoveUndo(log); } catch (Exception ex) { LogError("更新撤销记录", ex); } // 一开始写的那份还在，照样能撤销
                        canUndo = true;
                        LogInfo("批量移动 " + moves.Count + " 张到 " + targetDir);
                        try { leftCopies = CountLeftCopies(log.items); } catch (Exception ex) { LogError("数留在原处的另一份", ex); }
                    }
                    else if (log != null) // 一张都没移成：上一次移动的撤销记录还回去
                    {
                        try { if (before != null) WriteTextAtomic(MoveUndoPath, before, false); else File.Delete(MoveUndoPath); } catch (Exception ex) { LogError("还原撤销记录", ex); }
                    }
                }
                finally { _batchMoving = false; }
                RefreshReplaced(replaced);
                return new Dictionary<string, object> { { "ok", true }, { "mode", isMove ? "move" : "copy" }, { "ok_count", okCount }, { "skip_count", skipCount }, { "fail_count", failCount }, { "target_dir", targetDir }, { "can_undo", canUndo }, { "left_copies", leftCopies }, { "replaced", replaced.Count } };
            }
        }

        /// <summary>
        /// 开着「无损去重」时，同一张 QQ 图片的几份（各月份的 Ori / Thumb）在列表里只显示一张，移动也只移显示的那一份。
        /// 数一数移走的图里有几张在图库里还有另一份：下次扫描它们会再出现，提示里说一声（那几份用户没有选，不替他动）。
        /// </summary>
        private static int CountLeftCopies(List<MoveUndoEntry> moved)
        {
            string folder; bool dedupe;
            lock (_stateLock) { folder = (_currentFolder ?? "").TrimEnd('\\') + "\\"; dedupe = _currentDedupe; }
            if (!dedupe || folder.Length <= 1) return 0;
            var md5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in moved)
            {
                string m = ExtractNtqqMd5Key(it.src);
                if (m.Length == 32 && it.src.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !it.dst.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) md5s.Add(m);
            }
            var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in KnownFilesOfMd5(md5s)) { string m = ExtractNtqqMd5Key(p); if (!left.Contains(m) && File.Exists(p)) left.Add(m); }
            return left.Count;
        }

        /// <summary>这一批图是哪几张的校验值（和顺序无关），/api/count 先给网页，执行时带回来核对。</summary>
        private static string RecordsSig(List<ImageRecord> list)
        {
            ulong s = (ulong)list.Count;
            unchecked { foreach (var r in list) { ulong x = (ulong)(uint)r.id * 0x9E3779B97F4A7C15UL; x ^= x >> 29; x *= 0xBF58476D1CE4E5B9UL; s += x ^ (x >> 32); } }
            return s.ToString("x16");
        }

        /// <summary>
        /// 把一个文件搬到新位置（那里现在没有同名文件）。搬不走就抛错，两边都和原来一样：不丢，也不多出一份。
        /// </summary>
        private static void MoveFileWhole(string src, string dst)
        {
            var links = SameVolume(src, dst) ? new List<string>() : ViewLinksOf(src);
            MoveFileCore(src, dst);
            foreach (string l in links) DeleteViewFile(l); // 搬到别的盘以后，翻看队列里的链接还占着原来那份内容
        }
        private static void MoveFileCore(string src, string dst)
        {
            bool copied = false;
            try { File.Move(src, dst); }
            catch (Exception) { File.Copy(src, dst, false); copied = true; } // 目标已有同名文件时在这里出错，不会走到下面去删它
            // 跨盘是先复制、再删原文件：原文件被别的程序占着删不掉时，系统照样说「成功」，两边就各有一份
            if (!File.Exists(src)) return;
            if (!SameContent(src, dst))
            {
                if (copied) throw new IOException("搬的时候原文件变了");
                return; // 已经搬走了，原位置又冒出另一张同名的图
            }
            try { DeleteEvenReadOnly(src); }
            catch (Exception) { DeleteEvenReadOnly(dst); throw; } // 原文件还在，去掉刚复制的那份
        }

        /// <summary>这张图在翻看队列里的硬链接。搬到别的盘、彻底删除之前先问好，做完再删，不然内容还留在磁盘上。</summary>
        private static List<string> ViewLinksOf(string path)
        {
            string root = (Path.GetPathRoot(path) ?? "").TrimEnd('\\');
            return HardLinksOf(path).Where(l => l.IndexOf("\\" + ViewDirName + "\\v_", StringComparison.OrdinalIgnoreCase) >= 0).Select(l => root + l).Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private static void DeleteEvenReadOnly(string path)
        {
            var a = File.GetAttributes(path);
            if ((a & FileAttributes.ReadOnly) == 0) { File.Delete(path); return; }
            File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
            try { File.Delete(path); } catch (Exception) { File.SetAttributes(path, a); throw; }
        }

        private static bool SameContent(string a, string b)
        {
            using (var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan))
            using (var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan))
            {
                if (x.Length != y.Length) return false;
                byte[] p = new byte[262144], q = new byte[262144];
                while (true)
                {
                    int n = ReadExact(x, p, 0, p.Length), m = ReadExact(y, q, 0, q.Length);
                    if (n != m) return false;
                    for (int i = 0; i < n; i++) if (p[i] != q[i]) return false;
                    if (n < p.Length) return true;
                }
            }
        }

        /// <summary>
        /// 移动后更新内存列表：目标在当前图库里 → 原记录改成新路径（id 不变，勾选 / 选中不失效）；目标在图库外 → 从列表移除。
        /// 新路径的缓存直接沿用原结果（不重新解析），非 NTQQ 文件的星标跟着搬（审查 D13）。
        /// </summary>
        private static void ApplyMovedRecords(List<KeyValuePair<ImageRecord, string>> moves)
        {
            var starMoves = new List<KeyValuePair<string, string>>();
            var cacheAdds = new List<CacheEntry>();
            var renamed = new List<KeyValuePair<ImageRecord, string>>(moves);
            int ver = GetTargetCacheVer(_currentStealth, _currentFastAlpha);
            var prompts = moves.Select(mv => mv.Key.prompt).ToList(); // 要去库里读：不在锁里读
            lock (_stateLock)
            {
                string folder = (_currentFolder ?? "").TrimEnd('\\') + "\\";
                for (int mi = 0; mi < moves.Count; mi++)
                {
                    var mv = moves[mi]; var rec = mv.Key; string src = rec.path, dst = mv.Value;
                    starMoves.Add(new KeyValuePair<string, string>(src, dst));
                    _knownPaths.Remove(src);
                    ImageRecord cur;
                    bool listed = _recByPath.TryGetValue(src, out cur); // 按路径找：移动期间重新扫描过的话，列表里已经是另一条记录了
                    bool inFolder = folder.Length > 1 && dst.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (_currentRecursive || string.Equals(Path.GetDirectoryName(dst).TrimEnd('\\') + "\\", folder, StringComparison.OrdinalIgnoreCase));
                    cacheAdds.Add(new CacheEntry { p = dst, t = rec.mtime, s = rec.size, v = ver, mv = CurrentModelVer, src = rec.source, mdl = rec.model, pr = prompts[mi], qq = rec.sender_qq });
                    if (!listed) continue;
                    if (inFolder && !_recByPath.ContainsKey(dst)) // 新位置已经被重新扫描收进来了：只去掉旧的那条
                    {
                        _recByPath.Remove(src);
                        cur.path = dst; cur.name = Path.GetFileName(dst); cur.origin_tag = string.Intern(GetOriginTag(dst));
                        _recByPath[dst] = cur;
                        _knownPaths.Add(dst);
                        if (!ReferenceEquals(cur, rec)) renamed.Add(new KeyValuePair<ImageRecord, string>(cur, dst));
                    }
                    else RemoveRecordLocked(cur);
                }
                SyncRecordsListLocked();
                _dataVersion++;
            }
            if (AppendCacheEntries(cacheAdds)) foreach (var mv in renamed) if (mv.Key.promptDb != 0) mv.Key.promptDb = PathKey(mv.Value);
            _simGlobalDirty = _simGlobalMust = true; // 全部图库列表（看全部图库的星标、找相似图）按新路径重建
            MoveStarsForPaths(starMoves);
            try { CopyTomatoMarks(moves, starMoves); CopyPhExceptions(starMoves); } catch (Exception ex) { LogError("移动后带上手动标的「混淆图 / 不是占位图」", ex); }
        }

        /// <summary>撤销上一次批量移动：把还在目标文件夹里的文件移回原位置（原位置已有同名文件的跳过）。</summary>
        private static Dictionary<string, object> UndoLastMove()
        {
            lock (_moveLock)
            {
                MoveUndoLog log;
                try { log = ReadMoveUndo(); }
                catch (Exception ex) { return new Dictionary<string, object> { { "error", "读取移动记录失败：" + ex.Message } }; }
                if (log == null || log.items == null || log.items.Count == 0) return new Dictionary<string, object> { { "error", "没有可以撤销的移动。" } };
                // 移动硬盘拔了、网络断了：不能当成「图都不在目标里了」，记录原样留着
                if (!string.IsNullOrEmpty(log.target_dir) && !Directory.Exists(log.target_dir)) return new Dictionary<string, object> { { "error", "移动时的目标文件夹现在打不开：" + log.target_dir + "\n图片没有动。把硬盘或网络接好（文件夹改过名的先改回来）再试一次。" }, { "retry", true } };
                int ok = 0, missing = 0, conflict = 0, fail = 0;
                var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var starMoves = new List<KeyValuePair<string, string>>();
                var left = new List<MoveUndoEntry>(); bool stopped = false;
                _batchMoving = true;
                try
                {
                    if (!log.done) FixInterrupted(log);
                    var todo = new List<MoveUndoEntry>();
                    foreach (var it in log.items)
                    {
                        if (string.IsNullOrEmpty(it.src) || string.IsNullOrEmpty(it.dst)) continue;
                        if (File.Exists(it.dst)) todo.Add(it);
                        else if (!File.Exists(it.src)) missing++;
                        else if (log.done) starMoves.Add(new KeyValuePair<string, string>(it.dst, it.src)); // 用户自己放回去的：星标跟着回去
                    }
                    log.items = todo; log.done = false; log.undoing = true;
                    try { SaveMoveUndo(log); } catch (Exception ex) { LogError("更新撤销记录", ex); } // 搬到一半程序没了，下次打开还能接着搬
                    DropGoneTrash(todo.Select(x => x.src));
                    foreach (var it in todo)
                    {
                        if (!_running) stopped = true;
                        if (stopped) { left.Add(it); continue; }
                        if (File.Exists(it.src)) { conflict++; left.Add(it); continue; }
                        try
                        {
                            string dir = Path.GetDirectoryName(it.src);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            MoveFileWhole(it.dst, it.src);
                            ok++; restored.Add(it.src);
                            starMoves.Add(new KeyValuePair<string, string>(it.dst, it.src));
                        }
                        catch { fail++; left.Add(it); }
                    }
                    DropGoneTrash(todo.Select(x => x.dst)); // 移过去以后又删了的：现在搬回来了
                    MoveStarsForPaths(starMoves);
                    // 没搬回来的留在记录里，还能再撤销一次
                    log.items = left; log.done = !stopped; log.undoing = stopped;
                    try { if (left.Count > 0) SaveMoveUndo(log); else File.Delete(MoveUndoPath); } catch (Exception ex) { LogError("更新撤销记录", ex); }
                }
                finally { _batchMoving = false; }
                // 移回来的文件交给新图收录流程（缓存里已有结果，秒过）；目标文件夹里的旧记录一起移除
                DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                foreach (string p in restored) _pendingImages[p] = ready;
                foreach (var mv in starMoves) if (IsWatchableImagePath(mv.Key)) _pendingDeletes[mv.Key] = ready;
                try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("撤销移动后收录失败", ex); }
                LogInfo("撤销批量移动：移回 " + ok + " 张，目标里已不存在 " + missing + "，原位置已有同名 " + conflict + "，失败 " + fail);
                return new Dictionary<string, object> { { "ok", true }, { "restored", ok }, { "missing", missing }, { "conflict", conflict }, { "fail", fail }, { "left", left.Count } };
            }
        }

        /// <summary>
        /// 启动时收尾：上次移动（或撤销）做到一半程序没了。已经搬过去的图，星标也跟过去；跨盘搬到一半的半截文件去掉（原图还在原处）。
        /// 文件不替用户搬：网页打开时会说明，由用户决定要不要移回去。
        /// </summary>
        private static void FixInterruptedMove()
        {
            var log = ReadMoveUndo();
            if (log == null || log.done || log.items == null || !Directory.Exists(log.target_dir)) return; // 目标盘没接上：下次启动再看（不拿着锁等）
            lock (_moveLock)
            {
                log = ReadMoveUndo();
                if (log == null || log.done || log.items == null) return;
                FixInterrupted(log);
            }
        }

        private static void FixInterrupted(MoveUndoLog log)
        {
            var stars = new List<KeyValuePair<string, string>>(); int moved = 0;
            foreach (var it in log.items)
            {
                if (string.IsNullOrEmpty(it.src) || string.IsNullOrEmpty(it.dst)) continue;
                bool there = File.Exists(it.dst), back = File.Exists(it.src);
                if (there && !back) { moved++; stars.Add(new KeyValuePair<string, string>(it.src, it.dst)); }
                else if (!there && back && log.undoing) stars.Add(new KeyValuePair<string, string>(it.dst, it.src));
                else if (there && back) // 正搬着这一张时停的
                {
                    string part = log.undoing ? it.src : it.dst, full = log.undoing ? it.dst : it.src;
                    try { if (IsHalfCopy(part, full)) { DeleteEvenReadOnly(part); LogInfo("上次移动时只复制了一半，去掉：" + part); } }
                    catch (Exception ex) { LogWarn("核对没移完的图 " + part + "：" + ex.Message); }
                }
            }
            MoveStarsForPaths(stars);
            LogInfo("上次" + (log.undoing ? "撤销移动" : "批量移动") + "没有做完，目标文件夹里有 " + moved + " 张");
        }

        /// <summary>part 是不是 full 复制到一半留下的：不比它大、内容不全一样，并且每个字节要么和 full 相同、要么还是空的（0）。</summary>
        private static bool IsHalfCopy(string part, string full)
        {
            using (var x = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan))
            using (var y = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan))
            {
                if (x.Length > y.Length) return false;
                bool less = x.Length < y.Length;
                byte[] p = new byte[262144], q = new byte[262144];
                while (true)
                {
                    int n = ReadExact(x, p, 0, p.Length); ReadExact(y, q, 0, n);
                    for (int i = 0; i < n; i++) if (p[i] != q[i]) { if (p[i] != 0) return false; less = true; }
                    if (n < p.Length) return less;
                }
            }
        }

        private static Dictionary<string, object> GetMoveUndoInfo()
        {
            try
            {
                var log = ReadMoveUndo();
                if (log == null || log.items == null || log.items.Count == 0) return new Dictionary<string, object> { { "available", false } };
                // 没做完的（移到一半程序被关掉、断电）：已经搬到目标文件夹里的有几张；目标盘没接上时算 0
                bool half = !log.done && !_batchMoving;
                int moved = half && Directory.Exists(log.target_dir) ? log.items.Count(x => File.Exists(x.dst) && !File.Exists(x.src)) : 0;
                return new Dictionary<string, object> { { "available", true }, { "count", log.items.Count }, { "target_dir", log.target_dir ?? "" }, { "time", log.time ?? "" }, { "interrupted", half }, { "moved", moved } };
            }
            catch { return new Dictionary<string, object> { { "available", false } }; }
        }

        /// <summary>目标文件夹里不重名的位置。used = 同一批里已经排给别的图的位置（可以是 null）。</summary>
        private static string GetUniqueDestPath(string targetDir, string fileName, HashSet<string> used)
        {
            Func<string, bool> free = p => (used == null || !used.Contains(p)) && !File.Exists(p);
            string candidate = Path.Combine(targetDir, fileName);
            if (free(candidate)) return candidate;
            string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
            for (int n = 1; n < 100000; n++) { candidate = Path.Combine(targetDir, stem + "_" + n + ext); if (free(candidate)) return candidate; }
            return Path.Combine(targetDir, stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
        }
    }
}
