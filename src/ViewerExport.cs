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
        private static Dictionary<string, object> OpenFilteredInViewer(List<ImageRecord> matched, int selectedId, string selectedPath, int fallbackId, bool useTiefsee)
        {
            if (matched.Count == 0) return new Dictionary<string, object> { { "error", "当前筛选结果为空，没有可打开的图片。" } };

            string folderBase;
            lock (_stateLock) { folderBase = _currentFolder; }
            string viewRoot = !string.IsNullOrEmpty(folderBase) && Directory.Exists(folderBase) ? Path.Combine(folderBase, ViewDirName) : Path.Combine(Path.GetTempPath(), "TiefseeFilterView");
            string sessionDir;
            try
            {
                Directory.CreateDirectory(viewRoot);
                try { File.SetAttributes(viewRoot, File.GetAttributes(viewRoot) | FileAttributes.Hidden); } catch { }
                sessionDir = Path.Combine(viewRoot, "v_" + DateTime.Now.ToString("HHmmssfff"));
                Directory.CreateDirectory(sessionDir);
            }
            catch
            {
                viewRoot = Path.Combine(Path.GetTempPath(), "TiefseeFilterView");
                Directory.CreateDirectory(viewRoot);
                sessionDir = Path.Combine(viewRoot, "v_" + DateTime.Now.ToString("HHmmssfff"));
                Directory.CreateDirectory(sessionDir);
            }
            RegisterViewRoot(viewRoot);
            // 上一次的队列在后台删除（几万个硬链接要删好几秒，不再卡住这次请求，审查 P7）
            string keep = sessionDir;
            string rootForCleanup = viewRoot;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { foreach (string oldSub in Directory.GetDirectories(rootForCleanup)) if (!oldSub.Equals(keep, StringComparison.OrdinalIgnoreCase)) TryDeleteDirectory(oldSub, 0); }
                catch (Exception ex) { LogWarn("清理旧翻看队列失败：" + ex.Message); }
            });

            string firstValid = "", firstValidName = "", fallbackTarget = "", fallbackName = "", exactTarget = "", exactName = "";
            int linked = 0, copied = 0, failed = 0;
            bool linkUnsupported = false;
            for (int i = 0; i < matched.Count; i++)
            {
                var rec = matched[i];
                if (!File.Exists(rec.path)) { failed++; continue; }
                string linkPath = Path.Combine(sessionDir, string.Format("{0:D6}_{1}", i + 1, SanitizeFileName(rec.name)));
                bool ok = false;
                if (!linkUnsupported && NativeMethods.CreateHardLink(linkPath, rec.path, IntPtr.Zero)) { linked++; ok = true; }
                else
                {
                    if (!linkUnsupported && linked == 0)
                    {
                        linkUnsupported = true;
                        if (matched.Count > MaxViewerCopyFallback)
                        {
                            TryDeleteDirectory(sessionDir, 0);
                            return new Dictionary<string, object> { { "error", "图库所在的磁盘不支持硬链接（例如 exFAT 移动盘或网络盘），翻看需要把图片复制一份。当前有 " + matched.Count + " 张，超过上限 " + MaxViewerCopyFallback + " 张。\n请先缩小筛选范围，或勾选少量图片后用「翻看勾选」。" } };
                        }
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
        private sealed class MoveUndoLog { public string target_dir = ""; public string time = ""; public List<MoveUndoEntry> items = new List<MoveUndoEntry>(); }
        private static readonly object _moveLock = new object();
        private static string MoveUndoPath { get { return Path.Combine(AppDir, "last_move_undo.json"); } }

        private static Dictionary<string, object> BatchExportMatched(string mode, List<ImageRecord> matched, bool isSelection, string targetDir, int expectedCount)
        {
            bool isMove = string.Equals(mode, "move", StringComparison.OrdinalIgnoreCase);
            if (matched.Count == 0) return new Dictionary<string, object> { { "error", isSelection ? "选中的图片已不存在，请重新勾选。" : "当前筛选结果为空，没有可处理的图片。" } };
            if (isMove && matched.Any(r => IsTrashed(r.path))) return new Dictionary<string, object> { { "error", "回收站里的图要先还原，才能移动。" } };
            // 确认框里写的张数和此刻实际要处理的张数不一致（期间筛选条件或图片变了）：不执行，让用户重新确认
            if (expectedCount >= 0 && expectedCount != matched.Count)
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
                string normTarget = Path.GetFullPath(targetDir).TrimEnd('\\', '/');
                int okCount = 0, skipCount = 0, failCount = 0;
                var moves = new List<KeyValuePair<ImageRecord, string>>();
                foreach (var rec in matched)
                {
                    if (!File.Exists(rec.path)) { failCount++; continue; }
                    string srcDir = Path.GetFullPath(Path.GetDirectoryName(rec.path) ?? "").TrimEnd('\\', '/');
                    if (srcDir.Equals(normTarget, StringComparison.OrdinalIgnoreCase)) { skipCount++; continue; }
                    // 复制出去时按真实格式改正扩展名（QQ 把 GIF 动图存成 .jpg）；移动保留原名（撤销移动按原路径搬回）
                    string dstPath = GetUniqueDestPath(targetDir, isMove ? rec.name : RealFileName(rec));
                    try
                    {
                        if (isMove)
                        {
                            try { File.Move(rec.path, dstPath); }
                            catch { File.Copy(rec.path, dstPath, false); File.SetLastWriteTimeUtc(dstPath, new DateTime(rec.mtime, DateTimeKind.Utc)); File.Delete(rec.path); }
                            moves.Add(new KeyValuePair<ImageRecord, string>(rec, dstPath));
                        }
                        else File.Copy(rec.path, dstPath, false);
                        okCount++;
                    }
                    catch { failCount++; }
                }
                bool canUndo = false;
                if (isMove && moves.Count > 0)
                {
                    // 先记下原路径（ApplyMovedRecords 会把留在图库里的记录改成新路径）
                    var log = new MoveUndoLog { target_dir = targetDir, time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
                    foreach (var mv in moves) log.items.Add(new MoveUndoEntry { src = mv.Key.path, dst = mv.Value });
                    ApplyMovedRecords(moves);
                    try { WriteTextAtomic(MoveUndoPath, NewJson().Serialize(log), false); canUndo = true; }
                    catch (Exception ex) { LogError("保存移动记录失败（无法撤销这次移动）", ex); }
                    LogInfo("批量移动 " + moves.Count + " 张到 " + targetDir);
                }
                return new Dictionary<string, object> { { "ok", true }, { "mode", isMove ? "move" : "copy" }, { "ok_count", okCount }, { "skip_count", skipCount }, { "fail_count", failCount }, { "target_dir", targetDir }, { "can_undo", canUndo } };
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
            int ver = GetTargetCacheVer(_currentStealth, _currentFastAlpha);
            lock (_stateLock)
            {
                string folder = (_currentFolder ?? "").TrimEnd('\\') + "\\";
                foreach (var mv in moves)
                {
                    var rec = mv.Key; string src = rec.path, dst = mv.Value;
                    starMoves.Add(new KeyValuePair<string, string>(src, dst));
                    _knownPaths.Remove(src);
                    ImageRecord cur;
                    bool listed = _recByPath.TryGetValue(src, out cur) && ReferenceEquals(cur, rec);
                    bool inFolder = folder.Length > 1 && dst.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (_currentRecursive || string.Equals(Path.GetDirectoryName(dst).TrimEnd('\\') + "\\", folder, StringComparison.OrdinalIgnoreCase));
                    cacheAdds.Add(new CacheEntry { p = dst, t = rec.mtime, s = rec.size, v = ver, mv = CurrentModelVer, src = rec.source, mdl = rec.model, pr = rec.prompt, qq = rec.sender_qq });
                    if (!listed) continue;
                    if (inFolder)
                    {
                        _recByPath.Remove(src);
                        rec.path = dst; rec.name = Path.GetFileName(dst); rec.origin_tag = string.Intern(GetOriginTag(dst));
                        _recByPath[dst] = rec;
                        _knownPaths.Add(dst);
                    }
                    else RemoveRecordLocked(rec);
                }
                SyncRecordsListLocked();
                _dataVersion++;
            }
            AppendCacheEntries(cacheAdds);
            _simGlobalDirty = _simGlobalMust = true; // 全部图库列表（看全部图库的星标、找相似图）按新路径重建
            MoveStarsForPaths(starMoves);
        }

        /// <summary>撤销上一次批量移动：把还在目标文件夹里的文件移回原位置（原位置已有同名文件的跳过）。</summary>
        private static Dictionary<string, object> UndoLastMove()
        {
            lock (_moveLock)
            {
                MoveUndoLog log = null;
                try { if (File.Exists(MoveUndoPath)) log = NewJson().Deserialize<MoveUndoLog>(File.ReadAllText(MoveUndoPath, Encoding.UTF8)); }
                catch (Exception ex) { return new Dictionary<string, object> { { "error", "读取移动记录失败：" + ex.Message } }; }
                if (log == null || log.items == null || log.items.Count == 0) return new Dictionary<string, object> { { "error", "没有可以撤销的移动。" } };
                int ok = 0, missing = 0, conflict = 0, fail = 0;
                var restored = new List<string>();
                foreach (var it in log.items)
                {
                    if (string.IsNullOrEmpty(it.src) || string.IsNullOrEmpty(it.dst)) continue;
                    if (!File.Exists(it.dst)) { missing++; continue; }
                    if (File.Exists(it.src)) { conflict++; continue; }
                    try
                    {
                        string dir = Path.GetDirectoryName(it.src);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.Move(it.dst, it.src);
                        ok++; restored.Add(it.src);
                        EnqueueDeletePath(it.dst);
                    }
                    catch { fail++; }
                }
                try { File.Delete(MoveUndoPath); } catch { }
                // 移回来的文件交给新图收录流程（缓存里已有结果，秒过）；目标文件夹里的旧记录随删除事件移除
                DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                foreach (string p in restored) _pendingImages[p] = ready;
                var starMoves = new List<KeyValuePair<string, string>>();
                foreach (var it in log.items) if (restored.Contains(it.src)) starMoves.Add(new KeyValuePair<string, string>(it.dst, it.src));
                MoveStarsForPaths(starMoves);
                try { FlushPendingImagesNow(); } catch (Exception ex) { LogError("撤销移动后收录失败", ex); }
                LogInfo("撤销批量移动：移回 " + ok + " 张，目标里已不存在 " + missing + "，原位置已有同名 " + conflict + "，失败 " + fail);
                return new Dictionary<string, object> { { "ok", true }, { "restored", ok }, { "missing", missing }, { "conflict", conflict }, { "fail", fail } };
            }
        }

        private static Dictionary<string, object> GetMoveUndoInfo()
        {
            try
            {
                if (!File.Exists(MoveUndoPath)) return new Dictionary<string, object> { { "available", false } };
                var log = NewJson().Deserialize<MoveUndoLog>(File.ReadAllText(MoveUndoPath, Encoding.UTF8));
                if (log == null || log.items == null || log.items.Count == 0) return new Dictionary<string, object> { { "available", false } };
                return new Dictionary<string, object> { { "available", true }, { "count", log.items.Count }, { "target_dir", log.target_dir ?? "" }, { "time", log.time ?? "" } };
            }
            catch { return new Dictionary<string, object> { { "available", false } }; }
        }

        private static string GetUniqueDestPath(string targetDir, string fileName)
        {
            string candidate = Path.Combine(targetDir, fileName);
            if (!File.Exists(candidate)) return candidate;
            string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
            for (int n = 1; n < 100000; n++) { candidate = Path.Combine(targetDir, stem + "_" + n + ext); if (!File.Exists(candidate)) return candidate; }
            return Path.Combine(targetDir, stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
        }
    }
}
