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
            // 正在批量移动时先攒着：搬走的图会被当成「被删了」，网页上「正在移动」会变成吓人的「N 张已从磁盘删除」
            if (_config.auto_watch_images && !_batchMoving && HasPendingWatchWork() && Interlocked.CompareExchange(ref _imgFlushRunning, 1, 0) == 0)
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
                    try { RetryPendingSourceRows(); FlushDirectoriesIfDirty(false); RetryIxWrites(); FlushDiskBad(); }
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

        private static void ParseAnyQqExportFile(string filePath, Dictionary<string, string> extracted)
        {
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            if (ext == ".json") ParseQqJsonExport(filePath, extracted);
            else if (ext == ".jsonl") ParseQqJsonlExport(filePath, extracted);
            else ParseQqTextOrHtmlExport(filePath, extracted);
        }

        // 写在 qce_synced_files.json 里的解析器版本（旧版 exe 会把它当成一个不存在的文件路径而忽略）。
        // v2：大文件逐行 JSON 解析，引用（回复）里的图片归属原发送者。升版后首次同步会重新解析全部导出文件。
        private const string QceParserVersionKey = "__qq_parser_version";
        private const string QceParserVersion = "2";

        private static readonly HashSet<string> _namesUnsaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 读过了、但名字还没存进磁盘的导出（路径|时间|大小），只在 _qceSyncLock 里用
        private static readonly Dictionary<string, int> _syncFailLogged = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 读不了的导出（路径|原因）→ 上次记进日志的时间，只在 _qceSyncLock 里用

        /// <summary>全部导出文件已经过了一遍。记在来源档案的库里：库没了、重建了，标记跟着没了，就会照常重来一遍。</summary>
        private static bool QceFullPassDone() { return ArRead(SourceArchiveVersion, "读取同步进度", db => GetDbMeta(db, "qce_full")) == SourceArchiveVersion; }

        private static Dictionary<string, object> SyncQceExportDir(bool forceReport)
        {
            lock (_qceSyncLock)
            {
                string dir = (_config.qce_export_dir ?? "").Trim();
                if (string.IsNullOrEmpty(dir)) dir = DefaultQceExportsDir;
                if (!Directory.Exists(dir))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未找到 QCE 导出目录：" + dir + "\n请先在 QCE 导出一次记录，或点击「QCE导出目录」手动指定。" } };

                _lastSyncCheck = DateTime.Now;
                var syncedState = LoadQceSyncedState();
                if (syncedState == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "QCE 同步记录文件暂时读不了（可能被其它程序占用），稍后自动重试。" } };
                // 解析器升版后对全部导出文件重新解析一次，用正确结果覆盖旧映射里的错误发送者
                string parserVer, archiveVer;
                bool parserOutdated = !syncedState.TryGetValue(QceParserVersionKey, out parserVer) || parserVer != QceParserVersion || _qqMapNeedsRebuild;
                // 来源档案首次建立（或档案文件被删）时，同样需要把全部导出文件过一遍
                bool archiveMissing = !syncedState.TryGetValue(SourceArchiveVersionKey, out archiveVer) || archiveVer != SourceArchiveVersion || !ArchiveHasSources() && !QceFullPassDone(); // 全部过了一遍、本来就没有来源（只有网页格式、没有图的聊天）：不用再来
                bool reparseAll = parserOutdated || archiveMissing;
                var toImport = new List<FileInfo>();
                DateTime safeCutoff = DateTime.UtcNow.AddSeconds(-1.5);
                try
                {
                    var stack = new Stack<string>();
                    stack.Push(dir);
                    while (stack.Count > 0)
                    {
                        string cur = stack.Pop();
                        try
                        {
                            foreach (string fp in Directory.GetFiles(cur))
                            {
                                string ext = Path.GetExtension(fp), fn = Path.GetFileName(fp);
                                if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext) || fn.StartsWith(".") || fn.StartsWith("~")) continue; // QCE 导出途中的临时文件（.qce_clean_*.jsonl 等）不当成聊天记录
                                var fi = new FileInfo(fp);
                                if (fi.Length <= 0 || fi.LastWriteTimeUtc > safeCutoff && fi.LastWriteTimeUtc < safeCutoff.AddMinutes(1)) continue; // 刚写完的等一下；时间在将来的（电脑时间不准时导出的）照常收
                                string sig = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                                string oldSig;
                                if ((reparseAll || !syncedState.TryGetValue(fi.FullName, out oldSig) || oldSig != sig) && !_namesUnsaved.Contains(fi.FullName + "|" + sig)) toImport.Add(fi);
                            }
                            foreach (string sub in Directory.GetDirectories(cur)) if (!Path.GetFileName(sub).Equals("resources", StringComparison.OrdinalIgnoreCase)) stack.Push(sub); // resources 里全是 QCE 下载的图片 / 视频，没有聊天记录，几万个文件每 4 秒翻一遍太费
                        }
                        catch { }
                    }
                }
                catch { }

                if (toImport.Count == 0)
                {
                    if (parserVer != QceParserVersion || archiveVer != SourceArchiveVersion) { syncedState[QceParserVersionKey] = QceParserVersion; syncedState[SourceArchiveVersionKey] = SourceArchiveVersion; SaveQceSyncedState(syncedState); }
                    return new Dictionary<string, object> { { "ok", true }, { "files", 0 }, { "added", 0 }, { "updated_imgs", 0 }, { "msg", "已是最新，无新增 QCE 导出文件" } };
                }

                toImport = toImport.OrderBy(f => f.LastWriteTimeUtc).ToList(); // 旧的先读：群改过名、名片换过时，留下的是新的
                var parseWatch = Stopwatch.StartNew();
                if (reparseAll) LogInfo((archiveMissing ? "建立图片来源档案" : "QQ 记录解析器已升级到 v" + QceParserVersion) + "：重新解析全部 " + toImport.Count + " 个 QCE 导出文件");
                var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int notMarked = 0;
                foreach (var fi in toImport)
                {
                    try
                    {
                        ParseAnyQqExportFile(fi.FullName, extracted);
                        RecordSyncFile(fi.FullName, 0, 0, null, true); // JSON 导出已在来源档案提交时记下了条数，这里只补 html / txt 等
                        // 来源档案有没写进磁盘的行（文件被占用等）：先不标记为已同步，下次启动还会重新导入这份（审查 D8）
                        if (SourcePendingRowCount() == 0) syncedState[fi.FullName] = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                        else notMarked++;
                    }
                    catch (Exception ex)
                    {
                        // 正在导出、被别的程序占着的，每 4 秒会再试一次：同一个原因十分钟只记一条，不然日志里有用的内容会被冲掉
                        string why = fi.FullName + "|" + ex.Message; int at;
                        if (!_syncFailLogged.TryGetValue(why, out at) || unchecked(Environment.TickCount - at) > 600000) { _syncFailLogged[why] = Environment.TickCount; LogError("解析 QCE 导出失败 " + fi.Name + "，稍后自动再试", ex); }
                        RecordSyncFile(fi.FullName, 0, 0, "解析失败：" + ex.Message, false);
                    }
                }
                if (notMarked > 0) LogWarn("来源档案写入失败，" + notMarked + " 个导出文件暂不标记为已同步，之后会自动补写 / 重新导入");
                syncedState[QceParserVersionKey] = QceParserVersion;
                syncedState[SourceArchiveVersionKey] = SourceArchiveVersion;
                FlushDirectoriesIfDirty(true);
                // 名字 / 群名没存进磁盘（名录被占着，或者这次打开时就读不了）：这批先不记成已同步，下次打开时再读一遍补上；这次运行里不重复读
                if (_directoriesDirty)
                    foreach (var fi in toImport) { string s; if (syncedState.TryGetValue(fi.FullName, out s)) { _namesUnsaved.Add(fi.FullName + "|" + s); syncedState.Remove(fi.FullName); } }

                int added, totalMap;
                int changed;
                string targetMapPath = MergeAndSaveQqMap(extracted, out added, out changed, out totalMap);
                if (_qqMapNeedsRebuild && (totalMap > 0 || extracted.Count == 0)) { _qqMapNeedsRebuild = false; ArWrite("保存进度", db => SetDbMeta(db, "rebuild", "0")); }
                // 映射表写成功（或无需写）后再保存同步记录：写失败时下次还会重新解析这些文件，映射不会永久缺失（审查 D7）
                if (!_qqMapWriteFailed) SaveQceSyncedState(syncedState);
                if (reparseAll && !_qqMapWriteFailed && notMarked == 0) ArWrite("保存同步进度", db => SetDbMeta(db, "qce_full", SourceArchiveVersion));
                int updatedImgs = extracted.Count > 0 ? ApplyQqMapToLoadedRecords() : 0;
                // 来源档案的结果最后应用、优先于旧映射（首发者 + 昵称 + 群）
                int srcUpdated = ApplySourceArchiveToLoaded();
                updatedImgs = Math.Max(updatedImgs, srcUpdated);

                if (extracted.Count > 0 || updatedImgs > 0)
                {
                    lock (_stateLock)
                    {
                        _lastSyncNotice = reparseAll
                            ? string.Format("已重新解析 {0} 个 QCE 文件并更新图片来源档案（映射改正 {1} 条、新增 {2} 条，更新 {3} 张图）", toImport.Count, changed, added, updatedImgs)
                            : string.Format("自动同步了 {0} 个 QCE 文件（新增 {1} 条映射，改正 {2} 条，更新 {3} 张图）", toImport.Count, added, changed, updatedImgs);
                        _dataVersion++;
                    }
                    LogInfo("QCE 同步：" + _lastSyncNotice + string.Format("（提取 {0} 条，耗时 {1:F1} 秒）", extracted.Count, parseWatch.Elapsed.TotalSeconds));
                }
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "files", toImport.Count }, { "extracted", extracted.Count },
                    { "added", added }, { "changed", changed }, { "total", totalMap }, { "updated_imgs", updatedImgs }, { "path", targetMapPath },
                    { "reparsed_all", reparseAll }
                };
            }
        }

        private static Dictionary<string, object> ImportQqExportFiles()
        {
            string[] files = PickQqExportFilesOnUiThread();
            if (files == null || files.Length == 0) return new Dictionary<string, object> { { "cancelled", true } };
            // 与自动同步共用同一把锁：两边同时写对照表 / 来源档案会互相覆盖（审查 D10）
            lock (_qceSyncLock)
            {
                var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string fp in files) if (File.Exists(fp)) try { ParseAnyQqExportFile(fp, extracted); } catch (Exception ex) { LogError("手动导入解析失败 " + fp, ex); }
                FlushDirectoriesIfDirty(true);
                if (extracted.Count == 0) return new Dictionary<string, object> { { "error", "未识别到「图片文件名/MD5 + 发送者QQ号」的对应关系。" } };
                int added, total;
                string targetMapPath = MergeAndSaveQqMap(extracted, out added, out total);
                if (_qqMapWriteFailed) return new Dictionary<string, object> { { "error", "映射表保存失败（文件可能被占用），请稍后再试。" } };
                int updatedImgs = Math.Max(ApplyQqMapToLoadedRecords(), ApplySourceArchiveToLoaded());
                if (updatedImgs > 0) lock (_stateLock) { _dataVersion++; }
                return new Dictionary<string, object> { { "ok", true }, { "files", files.Length }, { "extracted", extracted.Count }, { "added", added }, { "total", total }, { "updated_imgs", updatedImgs }, { "path", targetMapPath } };
            }
        }
    }
}
