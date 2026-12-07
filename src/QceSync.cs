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

        private static string QceStatePath { get { return Path.Combine(AppDir, "qce_export_state.json"); } }
        private static readonly object _qceStateLock = new object();

        private sealed class QceAccountStateBucket
        {
            public readonly Dictionary<string, Dictionary<string, object>> Groups = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, Dictionary<string, object>> Friends = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class QceExportStateData
        {
            public int Version = 2;
            public string LastSelfUin = "";
            public readonly Dictionary<string, QceAccountStateBucket> Accounts = new Dictionary<string, QceAccountStateBucket>(StringComparer.Ordinal);
            public readonly QceAccountStateBucket Unclaimed = new QceAccountStateBucket();

            public QceAccountStateBucket GetAccountBucket(string selfUin, bool create)
            {
                if (string.IsNullOrEmpty(selfUin)) return Unclaimed;
                QceAccountStateBucket bucket;
                if (!Accounts.TryGetValue(selfUin, out bucket))
                {
                    if (!create) return null;
                    bucket = new QceAccountStateBucket();
                    Accounts[selfUin] = bucket;
                }
                return bucket;
            }

            public Dictionary<string, Dictionary<string, object>> GetGroupsMap(string selfUin, bool create)
            {
                var b = GetAccountBucket(selfUin, create);
                return b != null ? b.Groups : new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            }

            public Dictionary<string, Dictionary<string, object>> GetFriendsMap(string selfUin, bool create)
            {
                var b = GetAccountBucket(selfUin, create);
                return b != null ? b.Friends : new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void NormalizeMigratedCheckpointDict(Dictionary<string, object> d, bool fromV1)
        {
            if (d == null || !fromV1) return;
            bool verified = GetStateBool(d, "history_complete_verified", false);
            if (GetStateBool(d, "history_complete", false) && !verified)
            {
                d["history_complete"] = false;
                d["history_complete_verified"] = false;
            }
            if (GetStateBool(d, "gap_prior_complete", false) && !verified)
                d["gap_prior_complete"] = false;
        }

        private static Dictionary<string, object> MergeFriendCheckpointDicts(Dictionary<string, object> a, Dictionary<string, object> b, string selfUin, string canonicalKey, string uidHint, string uinHint, string nameHint)
        {
            if (a == null && b == null) return null;
            if (a == null) a = b;
            if (b == null || ReferenceEquals(a, b))
            {
                var single = new Dictionary<string, object>(a, StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(selfUin)) single["self_uin"] = selfUin;
                if (!string.IsNullOrEmpty(uidHint)) single["uid"] = uidHint;
                if (!string.IsNullOrEmpty(uinHint)) single["uin"] = uinHint;
                if (!string.IsNullOrEmpty(nameHint)) single["name"] = nameHint;
                return single;
            }
            long aLatest = GetStateLatestDone(a);
            long bLatest = GetStateLatestDone(b);
            var newer = bLatest >= aLatest ? b : a;
            var older = ReferenceEquals(newer, b) ? a : b;
            long nEarliest = GetStateLong(newer, "earliest_done", 0);
            long nLatest = GetStateLatestDone(newer);
            long oEarliest = GetStateLong(older, "earliest_done", 0);
            long oLatest = GetStateLatestDone(older);

            long earliest = nEarliest;
            long latest = nLatest;
            long gapStart = GetStateLong(newer, "pending_gap_start", 0);
            long gapEnd = GetStateLong(newer, "pending_gap_end", 0);
            long tailEnd = GetStateLong(newer, "pending_tail_end", 0);
            bool gapPriorComplete = GetStateBool(newer, "gap_prior_complete", false);
            bool olderVerifiedComplete = GetStateBool(older, "history_complete", false) && GetStateBool(older, "history_complete_verified", false);
            bool newerVerifiedComplete = GetStateBool(newer, "history_complete", false) && GetStateBool(newer, "history_complete_verified", false);
            bool complete = newerVerifiedComplete;
            string lastErr = JStr(newer, "last_error");

            if (oLatest <= 0)
            {
                if (oEarliest > 0 && (earliest == 0 || oEarliest < earliest)) earliest = oEarliest;
            }
            else if (nLatest <= 0)
            {
                earliest = oEarliest;
                latest = oLatest;
                gapStart = GetStateLong(older, "pending_gap_start", 0);
                gapEnd = GetStateLong(older, "pending_gap_end", 0);
                tailEnd = GetStateLong(older, "pending_tail_end", 0);
                gapPriorComplete = GetStateBool(older, "gap_prior_complete", false);
                complete = olderVerifiedComplete;
                lastErr = JStr(older, "last_error");
            }
            else if (oLatest >= nEarliest || nEarliest == 0)
            {
                earliest = (oEarliest > 0 && nEarliest > 0) ? Math.Min(oEarliest, nEarliest) : (oEarliest > 0 ? oEarliest : nEarliest);
                latest = Math.Max(oLatest, nLatest);
                complete = olderVerifiedComplete || newerVerifiedComplete;
                if (gapEnd > gapStart && oEarliest > 0 && oEarliest <= gapStart && oLatest >= gapEnd)
                {
                    gapStart = 0; gapEnd = 0; tailEnd = 0;
                }
                if (gapEnd > gapStart) complete = false;
                if (complete) lastErr = "";
                else if (string.IsNullOrEmpty(lastErr)) lastErr = JStr(older, "last_error");
            }
            else
            {
                earliest = oEarliest;
                latest = oLatest;
                gapStart = oLatest;
                gapEnd = nEarliest;
                tailEnd = Math.Max(nLatest, tailEnd);
                gapPriorComplete = olderVerifiedComplete;
                complete = false;
                if (string.IsNullOrEmpty(lastErr)) lastErr = JStr(older, "last_error");
            }

            bool hasGap = gapEnd > 0 && gapEnd > gapStart;
            if (hasGap) complete = false;
            var merged = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "name", FirstNonEmpty(nameHint, JStr(newer, "name"), JStr(older, "name"), canonicalKey) },
                { "earliest_done", earliest },
                { "latest_done", latest },
                { "last_end", latest },
                { "history_complete", complete },
                { "history_complete_verified", complete },
                { "last_error", lastErr ?? "" },
                { "last_export", Math.Max(GetStateLong(a, "last_export", 0), GetStateLong(b, "last_export", 0)) },
                { "messages", Math.Max(GetStateInt(a, "messages", 0), GetStateInt(b, "messages", 0)) },
                { "file", FirstNonEmpty(JStr(newer, "file"), JStr(older, "file")) }
            };
            string resolvedUid = FirstNonEmpty(uidHint, JStr(newer, "uid"), JStr(older, "uid"));
            string resolvedUin = FirstNonEmpty(uinHint, JStr(newer, "uin"), JStr(older, "uin"), PureQqRe.IsMatch(canonicalKey) ? canonicalKey : "");
            if (!string.IsNullOrEmpty(resolvedUid)) merged["uid"] = resolvedUid;
            if (!string.IsNullOrEmpty(resolvedUin)) merged["uin"] = resolvedUin;
            if (!string.IsNullOrEmpty(selfUin)) merged["self_uin"] = selfUin;
            if (hasGap)
            {
                merged["pending_gap_start"] = gapStart;
                merged["pending_gap_end"] = gapEnd;
                merged["pending_tail_end"] = tailEnd > gapEnd ? tailEnd : gapEnd;
                merged["gap_prior_complete"] = gapPriorComplete;
            }
            return merged;
        }

        private static void ReadBucketDicts(IDictionary<string, object> rawBucket, QceAccountStateBucket targetBucket, string selfUin, bool fromV1)
        {
            if (rawBucket == null || targetBucket == null) return;
            var groups = JGet(rawBucket, "groups") as IDictionary<string, object>;
            if (groups != null)
            {
                foreach (var kv in groups)
                {
                    var d = kv.Value as Dictionary<string, object>;
                    if (d == null) continue;
                    NormalizeMigratedCheckpointDict(d, fromV1);
                    targetBucket.Groups[kv.Key] = d;
                }
            }
            var friends = JGet(rawBucket, "friends") as IDictionary<string, object>;
            if (friends != null)
            {
                foreach (var kv in friends)
                {
                    var d = kv.Value as Dictionary<string, object>;
                    if (d == null) continue;
                    NormalizeMigratedCheckpointDict(d, fromV1);
                    string peerKey = kv.Key;
                    int colon = peerKey.IndexOf(':');
                    if (colon > 0 && PureQqRe.IsMatch(peerKey.Substring(0, colon)))
                        peerKey = peerKey.Substring(colon + 1);
                    string uin = JStr(d, "uin");
                    string canon = PureQqRe.IsMatch(uin) ? uin : peerKey;
                    if (PureQqRe.IsMatch(peerKey) && string.IsNullOrEmpty(uin)) d["uin"] = peerKey;
                    else if (!PureQqRe.IsMatch(peerKey) && string.IsNullOrEmpty(JStr(d, "uid"))) d["uid"] = peerKey;
                    Dictionary<string, object> existing;
                    if (targetBucket.Friends.TryGetValue(canon, out existing))
                        targetBucket.Friends[canon] = MergeFriendCheckpointDicts(existing, d, selfUin, canon, "", "", "");
                    else
                        targetBucket.Friends[canon] = d;
                }
            }
        }

        private static void SaveQceExportStateLocked(QceExportStateData state)
        {
            try
            {
                var acctsObj = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in state.Accounts)
                {
                    acctsObj[kv.Key] = new Dictionary<string, object>
                    {
                        { "groups", kv.Value.Groups },
                        { "friends", kv.Value.Friends }
                    };
                }
                var uncObj = new Dictionary<string, object>
                {
                    { "groups", state.Unclaimed.Groups },
                    { "friends", state.Unclaimed.Friends }
                };
                var payload = new Dictionary<string, object>
                {
                    { "version", 2 },
                    { "last_self_uin", state.LastSelfUin ?? "" },
                    { "accounts", acctsObj },
                    { "unclaimed", uncObj }
                };
                WriteFileAtomic(QceStatePath, NewJson().Serialize(payload));
            }
            catch (Exception ex) { LogError("保存 QCE 导出进度失败", ex); }
        }

        private static QceExportStateData LoadQceExportStateAll()
        {
            lock (_qceStateLock)
            {
                var res = new QceExportStateData();
                bool migratedFromV1 = false;
                int rc = LoadDataFile(QceStatePath, "QCE 导出进度", delegate(string text)
                {
                    string clean = (text ?? "").TrimStart('\uFEFF');
                    var root = NewJson().DeserializeObject(clean) as IDictionary<string, object>;
                    if (root == null) return false;
                    res.LastSelfUin = JStr(root, "last_self_uin");
                    res.Accounts.Clear();
                    res.Unclaimed.Groups.Clear();
                    res.Unclaimed.Friends.Clear();
                    int ver = GetStateInt(root, "version", 1);
                    bool hasV2 = root.ContainsKey("accounts") || ver >= 2;
                    if (hasV2)
                    {
                        var accts = JGet(root, "accounts") as IDictionary<string, object>;
                        if (accts != null)
                        {
                            foreach (var akv in accts)
                            {
                                var ad = akv.Value as IDictionary<string, object>;
                                if (string.IsNullOrEmpty(akv.Key) || ad == null) continue;
                                var bucket = res.GetAccountBucket(akv.Key, true);
                                ReadBucketDicts(ad, bucket, akv.Key, false);
                            }
                        }
                        var unc = JGet(root, "unclaimed") as IDictionary<string, object>;
                        if (unc != null)
                            ReadBucketDicts(unc, res.Unclaimed, "", false);
                    }
                    else
                    {
                        migratedFromV1 = true;
                        var groups = JGet(root, "groups") as IDictionary<string, object>;
                        if (groups != null)
                        {
                            foreach (var kv in groups)
                            {
                                var d = kv.Value as Dictionary<string, object>;
                                if (d == null) continue;
                                NormalizeMigratedCheckpointDict(d, true);
                                string owner = JStr(d, "self_uin");
                                if (!string.IsNullOrEmpty(owner) && PureQqRe.IsMatch(owner))
                                    res.GetGroupsMap(owner, true)[kv.Key] = d;
                                else
                                    res.Unclaimed.Groups[kv.Key] = d;
                            }
                        }
                        var friends = JGet(root, "friends") as IDictionary<string, object>;
                        if (friends != null)
                        {
                            foreach (var kv in friends)
                            {
                                var d = kv.Value as Dictionary<string, object>;
                                if (d == null) continue;
                                NormalizeMigratedCheckpointDict(d, true);
                                string owner = "", peerKey = kv.Key;
                                int colon = kv.Key.IndexOf(':');
                                if (colon > 0)
                                {
                                    string left = kv.Key.Substring(0, colon);
                                    if (PureQqRe.IsMatch(left))
                                    {
                                        owner = left;
                                        peerKey = kv.Key.Substring(colon + 1);
                                    }
                                }
                                if (string.IsNullOrEmpty(owner))
                                {
                                    string sOwner = JStr(d, "self_uin");
                                    if (PureQqRe.IsMatch(sOwner)) owner = sOwner;
                                }
                                string uin = JStr(d, "uin");
                                string canonPeer = PureQqRe.IsMatch(uin) ? uin : peerKey;
                                if (PureQqRe.IsMatch(peerKey) && string.IsNullOrEmpty(uin)) d["uin"] = peerKey;
                                else if (!PureQqRe.IsMatch(peerKey) && string.IsNullOrEmpty(JStr(d, "uid"))) d["uid"] = peerKey;
                                var targetMap = !string.IsNullOrEmpty(owner) ? res.GetFriendsMap(owner, true) : res.Unclaimed.Friends;
                                Dictionary<string, object> existing;
                                if (targetMap.TryGetValue(canonPeer, out existing))
                                    targetMap[canonPeer] = MergeFriendCheckpointDicts(existing, d, owner, canonPeer, "", "", "");
                                else
                                    targetMap[canonPeer] = d;
                            }
                        }
                    }
                    return true;
                });
                if (migratedFromV1 && (rc == LoadOk || rc == LoadRecovered))
                    SaveQceExportStateLocked(res);
                return res;
            }
        }

        private static Dictionary<string, Dictionary<string, object>> LoadQceExportState()
        {
            var s = LoadQceExportStateAll();
            return s.GetGroupsMap(s.LastSelfUin, false);
        }

        private static int _qceBatchDepth = 0;
        private static Dictionary<string, string> _qceBatchQqMap = null;
        private static int _qceBatchFiles = 0;

        private static void BeginQceQqMapBatch()
        {
            lock (_qceSyncLock)
            {
                if (_qceBatchDepth == 0 && _qceBatchQqMap == null)
                    _qceBatchQqMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _qceBatchDepth++;
            }
        }

        private static void EndQceQqMapBatch()
        {
            Dictionary<string, string> pending = null;
            int batchFiles = 0;
            lock (_qceSyncLock)
            {
                if (_qceBatchDepth > 0) _qceBatchDepth--;
                if (_qceBatchDepth > 0) return;
                pending = _qceBatchQqMap;
                _qceBatchQqMap = null;
                batchFiles = _qceBatchFiles;
                _qceBatchFiles = 0;
                if (pending != null && pending.Count > 0)
                {
                    int added, changed, totalMap;
                    MergeAndSaveQqMap(pending, out added, out changed, out totalMap);
                    if (_qqMapWriteFailed) _qqMapNeedsRebuild = true;
                    else if (totalMap > 0 || pending.Count == 0) _qqMapNeedsRebuild = false;
                    int updatedImgs = ApplyQqMapToLoadedRecords();
                    if (updatedImgs > 0) lock (_stateLock) { _dataVersion++; }
                    if (added > 0 || changed > 0)
                        LogInfo(string.Format("QCE 批量汇总写入 qq_map.json（{0} 个分片：新增 {1} 条，改正 {2} 条，总计 {3} 条）", batchFiles, added, changed, totalMap));
                }
            }
        }

        private static bool SyncSingleQceFile(string filePath, bool deferQqMapWrite = false, bool requireValidMessages = false)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            lock (_qceSyncLock)
            {
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length <= 0) return false;
                    string ext = Path.GetExtension(fi.FullName);
                    if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext)) return false;
                    var syncedState = LoadQceSyncedState();
                    if (syncedState == null) return false;
                    string sig = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                    string oldSig;
                    if (syncedState.TryGetValue(fi.FullName, out oldSig) && oldSig == sig) return true;

                    var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    ParseAnyQqExportFile(fi.FullName, extracted);
                    RecordSyncFile(fi.FullName, 0, 0, null, true);
                    bool pendingSaved = SourcePendingRowCount() == 0;
                    if (pendingSaved) syncedState[fi.FullName] = sig;
                    FlushDirectoriesIfDirty(true);

                    bool writeMapNow = !deferQqMapWrite && _qceBatchDepth == 0;
                    if (writeMapNow)
                    {
                        if (extracted.Count > 0)
                        {
                            int added, changed, totalMap;
                            MergeAndSaveQqMap(extracted, out added, out changed, out totalMap);
                            if (totalMap > 0 || extracted.Count == 0) _qqMapNeedsRebuild = false;
                        }
                    }
                    else if (extracted.Count > 0)
                    {
                        if (_qceBatchQqMap == null) _qceBatchQqMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in extracted) _qceBatchQqMap[kv.Key] = kv.Value;
                        _qceBatchFiles++;
                    }
                    if (!writeMapNow || !_qqMapWriteFailed) SaveQceSyncedState(syncedState);

                    int updatedImgs = (writeMapNow && extracted.Count > 0) ? ApplyQqMapToLoadedRecords() : 0;
                    int srcUpdated = ApplySourceArchiveToLoaded();
                    if (updatedImgs > 0 || srcUpdated > 0) lock (_stateLock) { _dataVersion++; }
                    return pendingSaved;
                }
                catch (Exception ex) { LogError("即时同步 QCE 导出失败 " + Path.GetFileName(filePath), ex); return false; }
            }
        }

        private static bool StageSingleQceFileForRecleanse(string filePath, RecleanseStaging staging, bool requireValidMessages = false)
        {
            if (string.IsNullOrEmpty(filePath) || staging == null || !File.Exists(filePath)) return false;
            try
            {
                int beforeMsgs = staging.Messages;
                string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
                if (ext == ".json") ParseQqJsonExport(filePath, null, staging);
                else if (ext == ".jsonl") ParseQqJsonlExport(filePath, null, staging);
                else return false;
                if (requireValidMessages && staging.Messages <= beforeMsgs)
                {
                    LogWarn("重洗暂存解析 QCE 导出无有效消息：" + Path.GetFileName(filePath));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                LogError("重洗暂存解析 QCE 导出失败 " + Path.GetFileName(filePath), ex);
                return false;
            }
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
                bool archiveMissing = !syncedState.TryGetValue(SourceArchiveVersionKey, out archiveVer) || archiveVer != SourceArchiveVersion || !File.Exists(SourcesTsvPath);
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
                                string ext = Path.GetExtension(fp);
                                if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext)) continue;
                                var fi = new FileInfo(fp);
                                if (fi.Length <= 0 || fi.LastWriteTimeUtc > safeCutoff) continue;
                                string sig = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                                string oldSig;
                                if (reparseAll || !syncedState.TryGetValue(fi.FullName, out oldSig) || oldSig != sig) toImport.Add(fi);
                            }
                            foreach (string sub in Directory.GetDirectories(cur)) stack.Push(sub);
                        }
                        catch { }
                    }
                }
                catch { }

                if (toImport.Count == 0)
                {
                    if (reparseAll) { syncedState[QceParserVersionKey] = QceParserVersion; syncedState[SourceArchiveVersionKey] = SourceArchiveVersion; SaveQceSyncedState(syncedState); }
                    return new Dictionary<string, object> { { "ok", true }, { "files", 0 }, { "added", 0 }, { "updated_imgs", 0 }, { "msg", "已是最新，无新增 QCE 导出文件" } };
                }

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
                    catch (Exception ex) { LogError("解析 QCE 导出失败 " + fi.Name, ex); RecordSyncFile(fi.FullName, 0, 0, "解析失败：" + ex.Message, false); }
                }
                if (notMarked > 0) LogWarn("来源档案写入失败，" + notMarked + " 个导出文件暂不标记为已同步，之后会自动补写 / 重新导入");
                syncedState[QceParserVersionKey] = QceParserVersion;
                syncedState[SourceArchiveVersionKey] = SourceArchiveVersion;
                FlushDirectoriesIfDirty(true);

                int added, totalMap;
                int changed;
                string targetMapPath = MergeAndSaveQqMap(extracted, out added, out changed, out totalMap);
                if (totalMap > 0 || extracted.Count == 0) _qqMapNeedsRebuild = false;
                // 映射表写成功（或无需写）后再保存同步记录：写失败时下次还会重新解析这些文件，映射不会永久缺失（审查 D7）
                if (!_qqMapWriteFailed) SaveQceSyncedState(syncedState);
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
            // 与自动同步共用同一把锁：两边同时写 qq_map.json / 来源档案会互相覆盖（审查 D10）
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
