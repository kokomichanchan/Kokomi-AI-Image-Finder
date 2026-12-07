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
        // === 后台定时任务与 QCE 联动 ===
        private static void BackgroundTick(object state)
        {
            if (!_running) return;
            // 后台任务必须自己接住异常：线程池线程上的未处理异常会让整个托盘程序直接退出（审查 D7）
            if (_config.auto_sync_qce && Interlocked.CompareExchange(ref _qceSyncRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { SyncQceExportDir(false); }
                    catch (Exception ex) { LogError("后台同步 QCE 导出失败", ex); }
                    finally { Interlocked.Exchange(ref _qceSyncRunning, 0); }
                });
            }
            if (_config.auto_watch_images && HasPendingWatchWork() && Interlocked.CompareExchange(ref _imgFlushRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { FlushPendingImages(); }
                    catch (Exception ex) { LogError("收录新图失败", ex); }
                    finally { Interlocked.Exchange(ref _imgFlushRunning, 0); }
                });
            }
            if (Interlocked.CompareExchange(ref _srcRetryRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { RetryPendingSourceRows(); FlushDirectoriesIfDirty(false); }
                    catch (Exception ex) { LogError("补写来源档案失败", ex); }
                    finally { Interlocked.Exchange(ref _srcRetryRunning, 0); }
                });
            }
        }
        private static int _srcRetryRunning = 0;

        private static bool IsTcpPortOpen(int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs, false) && client.Connected) { client.EndConnect(ar); return true; }
                }
            }
            catch { }
            return false;
        }

        private static string TryReadQceToken()
        {
            var candidates = new List<string> { Path.Combine(DefaultQceBaseDir, "security.json"), Path.Combine(DefaultQceBaseDir, "config.json") };
            if (!string.IsNullOrEmpty(_config.qce_dir) && Directory.Exists(_config.qce_dir)) candidates.Add(Path.Combine(_config.qce_dir, "security.json"));
            if (!string.IsNullOrEmpty(_config.qce_launcher_path) && File.Exists(_config.qce_launcher_path))
            {
                string dir = Path.GetDirectoryName(_config.qce_launcher_path);
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, "security.json"));
            }
            foreach (string p in candidates)
            {
                if (!File.Exists(p)) continue;
                try
                {
                    var d = NewJson().DeserializeObject(File.ReadAllText(p, Encoding.UTF8)) as IDictionary<string, object>;
                    if (d == null) continue;
                    string[] keys = new string[] { "accessToken", "token", "access_token" };
                    foreach (string k in keys)
                        foreach (var kv in d)
                            if (kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                            {
                                string tk = kv.Value.ToString().Trim();
                                if (!string.IsNullOrEmpty(tk)) return tk;
                            }
                }
                catch { }
            }
            return "";
        }

        private static string TryAutoFindQceLauncher()
        {
            var detected = DetectQce(_config.qce_dir);
            if (detected.Edition != "unknown" && File.Exists(detected.Launcher)) return detected.Launcher;
            if (!string.IsNullOrEmpty(_config.qce_launcher_path) && File.Exists(_config.qce_launcher_path)) return _config.qce_launcher_path;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string[] probes = new string[]
            {
                Path.Combine(localApp, "Programs", "QQChatExporter", "QQChatExporter.exe"),
                Path.Combine(localApp, "Programs", "qq-chat-exporter", "QQChatExporter.exe"),
                Path.Combine(progFiles, "QQChatExporter", "QQChatExporter.exe"),
                Path.Combine(AppDir, "napiLoader.bat"),
                Path.Combine(AppDir, "launcher-user.bat"),
                Path.Combine(desktop, "QQChatExporter.lnk")
            };
            foreach (string p in probes) if (File.Exists(p)) return p;
            return "";
        }

        private static Dictionary<string, object> OpenQceWebOrLauncher(bool allowFallbackPrompt)
        {
            string token = TryReadQceToken();
            string url = string.IsNullOrEmpty(token) ? ("http://127.0.0.1:" + QcePort + "/qce") : ("http://127.0.0.1:" + QcePort + "/qce/auth?token=" + Uri.EscapeDataString(token));
            if (IsTcpPortOpen(QcePort, 250))
            {
                OpenBrowser(url);
                return new Dictionary<string, object> { { "ok", true }, { "msg", string.IsNullOrEmpty(token) ? "已打开 QCE 页面" : "已免密打开 QCE 管理页面" } };
            }
            // QCE 没在运行（v3.1 起不再自动去找、自己启动 QCE 的启动程序，审查 A1）：
            var info = DetectQce(_config.qce_dir);
            if (info.Edition == "unknown") return new Dictionary<string, object> { { "need_setup", true }, { "msg", "还没有设置 QCE" } };
            // 打开了实验功能「自动开关 QCE」：交给前端走开关流程（会先处理正在运行的普通 QQ，避免两个电脑端互相挤下线）
            if (QceAutoControlOn) return new Dictionary<string, object> { { "need_start", true }, { "msg", "QCE 没有在运行" } };
            return new Dictionary<string, object> { { "not_running", true }, { "edition", info.Edition }, { "launcher", Path.GetFileName(info.Launcher ?? "") }, { "dir", info.Dir }, { "msg", "QCE 没有在运行" } };
        }

        /// <summary>实验功能「自动开关 QCE / 一键更新」是否打开（v3.1）。</summary>
        private static bool QceAutoControlOn { get { return _config.qce_auto_control == true; } }

        /// <summary>读取已同步文件记录；文件暂时读不了时返回 null（本轮同步跳过，避免把全部导出重新解析一遍）。</summary>
        private static Dictionary<string, string> LoadQceSyncedState()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int rc = LoadDataFile(QceSyncedStatePath, "QCE 同步记录", delegate(string text)
            {
                var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (obj == null) return false;
                dict.Clear();
                foreach (var kv in obj) if (kv.Value != null) dict[kv.Key] = kv.Value.ToString();
                return true;
            });
            return rc == LoadIoError ? null : dict;
        }

        private static void SaveQceSyncedState(Dictionary<string, string> dict)
        {
            try { WriteTextAtomic(QceSyncedStatePath, NewJson().Serialize(dict), false); }
            catch (Exception ex) { LogError("保存 QCE 同步记录失败", ex); }
        }

        private sealed class QceImportTarget
        {
            public string RawPath = "";
            public string CanonicalPath = "";
            public string Signature = "";
            public bool IsBundle;
        }

        private static string ResolveQceCanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static bool IsQceStreamingBundleDir(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return false;
            string manifest = Path.Combine(dirPath, "manifest.json");
            if (!File.Exists(manifest)) return false;
            if (Directory.Exists(Path.Combine(dirPath, "chunks"))) return true;
            try
            {
                string text = File.ReadAllText(manifest, Encoding.UTF8);
                return text.IndexOf("\"chunks\"", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool TryBuildQceTargetSignature(string canonPath, bool isBundle, DateTime safeCutoff, out string sig)
        {
            sig = "";
            if (string.IsNullOrEmpty(canonPath)) return false;
            if (!isBundle)
            {
                var fi = new FileInfo(canonPath);
                if (!fi.Exists || fi.Length <= 0 || fi.LastWriteTimeUtc > safeCutoff) return false;
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                sig = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                return true;
            }
            string manifestPath = Path.Combine(canonPath, "manifest.json");
            var mfi = new FileInfo(manifestPath);
            if (!mfi.Exists || mfi.Length <= 0 || mfi.LastWriteTimeUtc > safeCutoff) return false;
            var sb = new StringBuilder();
            sb.Append("bundle|").Append(mfi.LastWriteTimeUtc.Ticks).Append('|').Append(mfi.Length);
            string chunksDir = Path.Combine(canonPath, "chunks");
            if (Directory.Exists(chunksDir))
            {
                var files = Directory.GetFiles(chunksDir, "*.jsonl");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string cf in files)
                {
                    var cfi = new FileInfo(cf);
                    if (!cfi.Exists || cfi.LastWriteTimeUtc > safeCutoff) return false;
                    sb.Append(';').Append(cfi.Name).Append(':').Append(cfi.LastWriteTimeUtc.Ticks).Append('|').Append(cfi.Length);
                }
            }
            sig = sb.ToString();
            return true;
        }

        private static bool TryGetSyncedSignature(Dictionary<string, string> syncedState, string canonPath, string rawPath, out string oldSig)
        {
            if (syncedState.TryGetValue(canonPath, out oldSig)) return true;
            if (!string.IsNullOrEmpty(rawPath) && !string.Equals(rawPath, canonPath, StringComparison.OrdinalIgnoreCase))
                return syncedState.TryGetValue(rawPath, out oldSig);
            oldSig = null;
            return false;
        }

        private static void ParseAnyQqExportTarget(string targetPath, bool isBundle, Dictionary<string, string> extracted)
        {
            if (isBundle)
            {
                ParseQqBundleExport(targetPath, extracted);
                return;
            }
            ParseAnyQqExportFile(targetPath, extracted);
        }

        private static void ParseAnyQqExportFile(string filePath, Dictionary<string, string> extracted)
        {
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            if (ext == ".json") ParseQqJsonExport(filePath, extracted);
            else if (ext == ".jsonl") ParseQqJsonlExport(filePath, extracted);
            else ParseQqTextOrHtmlExport(filePath, extracted);
        }

        // 写在 qce_synced_files.json 里的解析器版本（旧版 exe 会把它当成一个不存在的文件路径而忽略）。
        // v4：流式 JSON / JSONL 目录包解析，精确区分回复/转发/同消息直发，移除破坏性纯文本降级。
        private const string QceParserVersionKey = "__qq_parser_version";
        private const string QceParserVersion = "4";

        private static Dictionary<string, object> SyncQceExportDir(bool forceReport)
        {
            lock (_qceSyncLock)
            {
                string dir = (_config.qce_export_dir ?? "").Trim();
                if (string.IsNullOrEmpty(dir)) dir = DefaultQceExportsDir;
                if (!Directory.Exists(dir))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未找到 QCE 导出目录：" + dir + "\n请先在 QCE 导出一次记录，或点击「QCE导出目录」手动指定。" } };
                string canonRoot = ResolveQceCanonicalPath(dir);

                _lastSyncCheck = DateTime.Now;
                var syncedState = LoadQceSyncedState();
                if (syncedState == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "QCE 同步记录文件暂时读不了（可能被其它程序占用），稍后自动重试。" } };
                // 解析器升版后对全部导出文件重新解析一次，用正确结果覆盖旧映射里的错误发送者
                string parserVer, archiveVer;
                bool parserOutdated = !syncedState.TryGetValue(QceParserVersionKey, out parserVer) || parserVer != QceParserVersion || _qqMapNeedsRebuild;
                // 来源档案首次建立（或档案文件被删）时，同样需要把全部导出文件过一遍
                bool archiveMissing = !syncedState.TryGetValue(SourceArchiveVersionKey, out archiveVer) || archiveVer != SourceArchiveVersion || !File.Exists(SourcesTsvPath);
                bool reparseAll = parserOutdated || archiveMissing;
                var toImport = new List<QceImportTarget>();
                var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                DateTime safeCutoff = DateTime.UtcNow.AddSeconds(-1.5);
                try
                {
                    if (IsQceStreamingBundleDir(canonRoot))
                    {
                        string sig, oldSig;
                        if (seenTargets.Add(canonRoot) && TryBuildQceTargetSignature(canonRoot, true, safeCutoff, out sig))
                        {
                            if (reparseAll || !TryGetSyncedSignature(syncedState, canonRoot, dir, out oldSig) || oldSig != sig)
                                toImport.Add(new QceImportTarget { RawPath = dir, CanonicalPath = canonRoot, Signature = sig, IsBundle = true });
                        }
                    }
                    else
                    {
                        var stack = new Stack<string>();
                        stack.Push(canonRoot);
                        while (stack.Count > 0)
                        {
                            string cur = stack.Pop();
                            try
                            {
                                if (IsQceStreamingBundleDir(cur))
                                {
                                    string canonBundle = ResolveQceCanonicalPath(cur);
                                    string sig, oldSig;
                                    if (seenTargets.Add(canonBundle) && TryBuildQceTargetSignature(canonBundle, true, safeCutoff, out sig))
                                    {
                                        if (reparseAll || !TryGetSyncedSignature(syncedState, canonBundle, cur, out oldSig) || oldSig != sig)
                                            toImport.Add(new QceImportTarget { RawPath = cur, CanonicalPath = canonBundle, Signature = sig, IsBundle = true });
                                    }
                                    continue;
                                }
                                foreach (string fp in Directory.GetFiles(cur))
                                {
                                    string fileName = Path.GetFileName(fp);
                                    if (string.IsNullOrEmpty(fileName) || fileName.StartsWith(".") || fileName.StartsWith("~") ||
                                        fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                                    string ext = Path.GetExtension(fp);
                                    if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext)) continue;
                                    string canonFile = ResolveQceCanonicalPath(fp);
                                    string sig, oldSig;
                                    if (!seenTargets.Add(canonFile) || !TryBuildQceTargetSignature(canonFile, false, safeCutoff, out sig)) continue;
                                    if (reparseAll || !TryGetSyncedSignature(syncedState, canonFile, fp, out oldSig) || oldSig != sig)
                                        toImport.Add(new QceImportTarget { RawPath = fp, CanonicalPath = canonFile, Signature = sig, IsBundle = false });
                                }
                                foreach (string sub in Directory.GetDirectories(cur))
                                {
                                    string subName = Path.GetFileName(sub);
                                    if (string.IsNullOrEmpty(subName) || subName.StartsWith(".") ||
                                        subName.Equals("resources", StringComparison.OrdinalIgnoreCase) ||
                                        subName.Equals("tmp", StringComparison.OrdinalIgnoreCase) ||
                                        subName.Equals("temp", StringComparison.OrdinalIgnoreCase)) continue;
                                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                                    string canonSub = ResolveQceCanonicalPath(sub);
                                    if (IsQceStreamingBundleDir(canonSub))
                                    {
                                        string sig, oldSig;
                                        if (seenTargets.Add(canonSub) && TryBuildQceTargetSignature(canonSub, true, safeCutoff, out sig))
                                        {
                                            if (reparseAll || !TryGetSyncedSignature(syncedState, canonSub, sub, out oldSig) || oldSig != sig)
                                                toImport.Add(new QceImportTarget { RawPath = sub, CanonicalPath = canonSub, Signature = sig, IsBundle = true });
                                        }
                                    }
                                    else
                                    {
                                        stack.Push(canonSub);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                if (toImport.Count == 0)
                {
                    if (reparseAll) { syncedState[QceParserVersionKey] = QceParserVersion; syncedState[SourceArchiveVersionKey] = SourceArchiveVersion; SaveQceSyncedState(syncedState); }
                    return new Dictionary<string, object> { { "ok", true }, { "files", 0 }, { "failed", 0 }, { "added", 0 }, { "updated_imgs", 0 }, { "msg", "已是最新，无新增 QCE 导出文件" } };
                }

                var parseWatch = Stopwatch.StartNew();
                if (reparseAll) LogInfo((archiveMissing ? "建立图片来源档案" : "QQ 记录解析器已升级到 v" + QceParserVersion) + "：重新解析全部 " + toImport.Count + " 个 QCE 导出文件");
                var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int notMarked = 0, succeeded = 0, failed = 0;
                string firstError = "";
                try
                {
                    foreach (var target in toImport)
                    {
                        try
                        {
                            ParseAnyQqExportTarget(target.CanonicalPath, target.IsBundle, extracted);
                            RecordSyncFile(target.CanonicalPath, 0, 0, null, true); // JSON 导出已在来源档案提交时记下了条数，这里只补 html / txt 等
                            // 来源档案有没写进磁盘的行（文件被占用等）：先不标记为已同步，下次启动还会重新导入这份（审查 D8）
                            if (SourcePendingRowCount() == 0) syncedState[target.CanonicalPath] = target.Signature;
                            else notMarked++;
                            succeeded++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            if (firstError.Length == 0) firstError = ex.Message;
                            LogQceFileError("解析 QCE 导出失败", target.CanonicalPath, ex);
                            RecordSyncFile(target.CanonicalPath, 0, 0, "解析失败：" + ex.Message, false);
                        }
                    }
                }
                finally { ReleaseSourceImportKeys(); }
                if (notMarked > 0) LogWarn("来源档案写入失败，" + notMarked + " 个导出文件暂不标记为已同步，之后会自动补写 / 重新导入");
                syncedState[QceParserVersionKey] = QceParserVersion;
                syncedState[SourceArchiveVersionKey] = SourceArchiveVersion;
                FlushDirectoriesIfDirty(true);

                int added = 0, totalMap = 0, changed = 0;
                string targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(AppDir, "qq_map.json");
                if (extracted.Count > 0 || succeeded > 0)
                {
                    targetMapPath = MergeAndSaveQqMap(extracted, out added, out changed, out totalMap);
                    if (totalMap > 0 || extracted.Count == 0) _qqMapNeedsRebuild = false;
                }
                // 映射表写成功（或无需写）后再保存同步记录：写失败时下次还会重新解析这些文件，映射不会永久缺失（审查 D7）
                if (!_qqMapWriteFailed && (succeeded > 0 || notMarked > 0)) SaveQceSyncedState(syncedState);
                int updatedImgs = extracted.Count > 0 ? ApplyQqMapToLoadedRecords() : 0;
                // 来源档案的结果最后应用、优先于旧映射（首发者 + 昵称 + 群）
                int srcUpdated = succeeded > 0 ? ApplySourceArchiveToLoaded() : 0;
                updatedImgs = Math.Max(updatedImgs, srcUpdated);

                if (extracted.Count > 0 || updatedImgs > 0)
                {
                    lock (_stateLock)
                    {
                        _lastSyncNotice = reparseAll
                            ? string.Format("已重新解析 {0} 个 QCE 文件并更新图片来源档案（映射改正 {1} 条、新增 {2} 条，更新 {3} 张图）", succeeded, changed, added, updatedImgs)
                            : string.Format("自动同步了 {0} 个 QCE 文件（新增 {1} 条映射，改正 {2} 条，更新 {3} 张图）", succeeded, added, changed, updatedImgs);
                        _dataVersion++;
                    }
                    LogInfo("QCE 同步：" + _lastSyncNotice + string.Format("（提取 {0} 条，耗时 {1:F1} 秒）", extracted.Count, parseWatch.Elapsed.TotalSeconds));
                }
                var res = new Dictionary<string, object>
                {
                    { "ok", failed == 0 }, { "files", succeeded }, { "failed", failed }, { "extracted", extracted.Count },
                    { "added", added }, { "changed", changed }, { "total", totalMap }, { "updated_imgs", updatedImgs }, { "path", targetMapPath },
                    { "reparsed_all", reparseAll }
                };
                if (failed > 0 && !string.IsNullOrEmpty(firstError)) res["error"] = "解析失败：" + firstError;
                return res;
            }
        }

        private static Dictionary<string, object> ImportQqExportFiles(string[] files = null)
        {
            if (files == null) files = PickQqExportFilesOnUiThread();
            if (files == null || files.Length == 0) return new Dictionary<string, object> { { "cancelled", true } };
            // 与自动同步共用同一把锁：两边同时写 qq_map.json / 来源档案会互相覆盖（审查 D10）
            lock (_qceSyncLock)
            {
                var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int succeeded = 0, failed = 0;
                bool anyStructured = false;
                string firstError = "";
                try
                {
                    foreach (string fp in files)
                    {
                        bool isBundle = Directory.Exists(fp) && IsQceStreamingBundleDir(fp);
                        if (!isBundle && !File.Exists(fp))
                        {
                            failed++;
                            if (firstError.Length == 0) firstError = "找不到导出文件：" + fp;
                            continue;
                        }
                        string canon = ResolveQceCanonicalPath(fp);
                        if (!seen.Add(canon)) continue;
                        string ext = isBundle ? "" : (Path.GetExtension(canon) ?? "").ToLowerInvariant();
                        if (isBundle || ext == ".json" || ext == ".jsonl") anyStructured = true;
                        try
                        {
                            ParseAnyQqExportTarget(canon, isBundle, extracted);
                            succeeded++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            if (firstError.Length == 0) firstError = ex.Message;
                            LogQceFileError("手动导入解析失败", canon, ex);
                            RecordSyncFile(canon, 0, 0, "解析失败：" + ex.Message, false);
                        }
                    }
                }
                finally { ReleaseSourceImportKeys(); }
                FlushDirectoriesIfDirty(true);
                if (failed > 0)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "解析失败：" + firstError }, { "files", succeeded }, { "failed", failed } };
                if (extracted.Count == 0 && !anyStructured)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未识别到「图片文件名/MD5 + 发送者QQ号」的对应关系。" } };
                int added = 0, total = 0;
                string targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(AppDir, "qq_map.json");
                if (extracted.Count > 0)
                {
                    targetMapPath = MergeAndSaveQqMap(extracted, out added, out total);
                    if (_qqMapWriteFailed) return new Dictionary<string, object> { { "error", "映射表保存失败（文件可能被占用），请稍后再试。" } };
                }
                int updatedImgs = Math.Max(extracted.Count > 0 ? ApplyQqMapToLoadedRecords() : 0, succeeded > 0 ? ApplySourceArchiveToLoaded() : 0);
                if (updatedImgs > 0) lock (_stateLock) { _dataVersion++; }
                return new Dictionary<string, object> { { "ok", true }, { "files", succeeded }, { "failed", 0 }, { "extracted", extracted.Count }, { "added", added }, { "total", total }, { "updated_imgs", updatedImgs }, { "path", targetMapPath } };
            }
        }
    }
}
