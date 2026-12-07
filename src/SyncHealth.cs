using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp
{
    // === 同步状态（2026-12-02，审查功能建议 12）===
    // 本次运行解析过的每个 QCE 导出文件：含图消息数、新增来源记录数、成败；各群档案里最新的图 / 一键更新导出到哪；没写进磁盘的记录数。
    internal static partial class Program
    {
        private sealed class SyncFileStat { public string Path = ""; public DateTime Time; public int Messages; public int NewRows; public string Error = ""; }
        private static readonly object _syncStatLock = new object();
        private static readonly Dictionary<string, SyncFileStat> _syncFileStats = new Dictionary<string, SyncFileStat>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _lastSyncCheck = DateTime.MinValue;

        private static void RecordSyncFile(string path, int messages, int newRows, string error, bool onlyIfMissing)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (_syncStatLock)
            {
                SyncFileStat s;
                if (_syncFileStats.TryGetValue(path, out s) && onlyIfMissing && (DateTime.Now - s.Time).TotalSeconds < 120) return;
                if (s == null) _syncFileStats[path] = s = new SyncFileStat { Path = path };
                s.Time = DateTime.Now; s.Messages = messages; s.NewRows = newRows; s.Error = error ?? "";
                if (_syncFileStats.Count > 400)
                {
                    foreach (var old in _syncFileStats.Values.OrderBy(x => x.Time).Take(100).Select(x => x.Path).ToList()) _syncFileStats.Remove(old);
                }
            }
        }

        private static Dictionary<string, object> GetSyncHealth()
        {
            var res = new Dictionary<string, object> { { "ok", true } };
            // 来源档案总览 + 各群
            var groupRows = new List<object>();
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                var latest = new Dictionary<long, long>();
                var count = new Dictionary<long, int>();
                int sightings = 0;
                foreach (var list in _srcByMd5.Values)
                    foreach (var s in list)
                    {
                        sightings++;
                        long t; latest.TryGetValue(s.Group, out t); if (s.Time > t) latest[s.Group] = s.Time;
                        int c; count.TryGetValue(s.Group, out c); count[s.Group] = c + 1;
                    }
                var state = LoadQceExportState();
                var ids = new HashSet<long>(count.Keys);
                foreach (string code in state.Keys) { long g; if (long.TryParse(code, out g)) ids.Add(g); }
                foreach (long g in ids.OrderByDescending(x => { long t; latest.TryGetValue(x, out t); return t; }))
                {
                    long t; latest.TryGetValue(g, out t);
                    int c; count.TryGetValue(g, out c);
                    string lastExport = "";
                    Dictionary<string, object> st;
                    if (state.TryGetValue(g.ToString(CultureInfo.InvariantCulture), out st))
                    {
                        long le; long.TryParse(ToInvariantString(JGet(st, "last_end")), out le);
                        if (le > 0) lastExport = UnixToLocal(le);
                    }
                    groupRows.Add(new Dictionary<string, object> { { "id", g.ToString(CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(g) }, { "latest", t > 0 ? UnixToLocal(t) : "" }, { "last_export", lastExport }, { "count", c } });
                }
                res["sightings"] = sightings;
                res["images"] = _srcByMd5.Count;
                res["people"] = _people != null ? _people.Count : 0;
                res["groups_known"] = _groups != null ? _groups.Count : 0;
                res["pending_rows"] = _srcPendingRows.Count;
            }
            res["groups"] = groupRows;

            // 导出目录与已同步文件数
            string dir = (_config.qce_export_dir ?? "").Trim();
            if (string.IsNullOrEmpty(dir)) dir = DefaultQceExportsDir;
            res["export_dir"] = dir;
            int files = 0;
            try { if (Directory.Exists(dir)) files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count(f => ExportExts.Contains(Path.GetExtension(f) ?? "")); } catch { }
            res["export_files"] = files;
            var synced = LoadQceSyncedState();
            res["synced_files"] = synced == null ? 0 : synced.Keys.Count(k => !k.StartsWith("__", StringComparison.Ordinal));
            res["last_sync"] = _lastSyncCheck == DateTime.MinValue ? "" : _lastSyncCheck.ToString("yyyy-MM-dd HH:mm:ss");

            // 本次运行解析过的文件
            var fileRows = new List<object>();
            lock (_syncStatLock)
            {
                foreach (var s in _syncFileStats.Values.OrderByDescending(x => x.Time).Take(120))
                    fileRows.Add(new Dictionary<string, object> { { "path", s.Path }, { "name", Path.GetFileName(s.Path) }, { "time", s.Time.ToString("MM-dd HH:mm:ss") }, { "messages", s.Messages }, { "new_rows", s.NewRows }, { "error", s.Error } });
            }
            res["files"] = fileRows;
            var warnings = new List<string>();
            foreach (string w in GetDataWarnings()) warnings.Add(w);
            if (_qqMapWriteFailed) warnings.Add("QQ 映射表上次没有写成功（文件可能被占用），下次同步会重试");
            long jsonlBytes, resBytes;
            bool jsonlWarn, resWarn;
            int resFiles;
            InspectQceStorage(out jsonlBytes, out jsonlWarn, out resFiles, out resBytes, out resWarn);
            res["resources_jsonl_bytes"] = jsonlBytes;
            res["resources_jsonl_warn"] = jsonlWarn;
            res["resources_dir_files"] = resFiles;
            res["resources_dir_bytes"] = resBytes;
            res["resources_dir_warn"] = resWarn;
            if (jsonlWarn)
                warnings.Add(string.Format(CultureInfo.InvariantCulture, "QCE 资源索引日志 resources.jsonl 已达到 {0:F1} MB（超过 50 MB 警戒线），建议在 QCE 设置中清理轮转。", jsonlBytes / (1024.0 * 1024.0)));
            if (resWarn)
                warnings.Add(string.Format(CultureInfo.InvariantCulture, "检测到 QCE resources 目录存在 {0} 个残留媒体文件（{1} 字节），请确认跳过下载资源开关。", resFiles, resBytes));
            res["warnings"] = warnings;
            return res;
        }

        private static string UnixToLocal(long t)
        {
            if (t > 100000000000L) t /= 1000;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
    }
}
