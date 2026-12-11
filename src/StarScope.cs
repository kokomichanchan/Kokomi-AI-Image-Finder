using System;
using System.Collections.Generic;
using System.IO;

namespace TiefseeFilterApp
{
    // === 只看星标的范围（v1.46）：默认看「已有图库」里全部图库的星标图，也能只看当前图库或某一个图库 ===
    // · 内存里只有当前图库的记录；别的图库的图从元数据缓存里找（和「找相似图」共用 SimGlobal.cs 的全部图库列表），
    //   做成临时记录（不进图库，id 照常递增，看大图 / 看提示词 / 打星都能用），卡片上注明在哪个图库。
    // · 当前图库里有的（同一 MD5 / 同一路径）一律用当前图库的记录。文件已经不在的不列出来。
    internal static partial class Program
    {
        private static string StarScopeRoot(string path) { return (path ?? "").Trim().TrimEnd('\\', '/') + "\\"; }

        /// <summary>范围就是当前图库（"current"，或者选的图库正好是现在打开的这个）：直接用当前图库的记录。</summary>
        private static bool IsCurrentStarScope(string scope)
        {
            if (string.IsNullOrEmpty(scope) || scope == "all") return false;
            if (scope == "current") return true;
            string cur; lock (_stateLock) { cur = _currentFolder ?? ""; }
            return cur.Length > 0 && string.Equals(StarScopeRoot(scope), StarScopeRoot(cur), StringComparison.OrdinalIgnoreCase);
        }

        private static string StarKeyOfSimEntry(SimEntry e)
        {
            return e.Key.StartsWith("m:", StringComparison.Ordinal) ? e.Key.Substring(2) : "path:" + e.Path.ToLowerInvariant();
        }

        /// <summary>
        /// 范围是「全部图库」或某个别的图库时，「只看星标」的候选：打了星标（含这次运行里刚取消、还要留在原位的）的图。
        /// 之后照常走其它筛选条件和「是不是星标」的判断。
        /// </summary>
        private static List<ImageRecord> StarredAcrossLibraries(string scope, List<ImageRecord> current)
        {
            var starKeys = GetStarTimesSnapshot(true);
            var res = new List<ImageRecord>();
            var seen = new HashSet<ImageRecord>();
            string root = scope == "all" ? null : StarScopeRoot(scope);
            foreach (var r in current)
                if (starKeys.ContainsKey(StarKeyOf(r)) && (root == null || r.path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) && seen.Add(r)) res.Add(r);
            Dictionary<string, ImageRecord> byPath, byMd5;
            lock (_stateLock) { byPath = _recByPath; byMd5 = _recByMd5; }
            foreach (var e in GetSimGlobal(false))
            {
                if (e.Removed || !starKeys.ContainsKey(StarKeyOfSimEntry(e))) continue;
                if (root != null && !e.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !e.HashPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                ImageRecord rec = null;
                lock (_stateLock)
                {
                    if (e.Key.StartsWith("m:", StringComparison.Ordinal) && byMd5 != null) byMd5.TryGetValue(e.Key.Substring(2), out rec);
                    if (rec == null && byPath != null) byPath.TryGetValue(e.Path, out rec);
                }
                if (rec == null)
                {
                    if (!File.Exists(e.Path))
                    {
                        if (e.HashPath != e.Path && File.Exists(e.HashPath)) e.Path = e.HashPath;
                        else continue; // 文件已经不在了
                    }
                    rec = GetOrCreateForeignRecord(e);
                }
                if (rec != null && seen.Add(rec)) res.Add(rec);
            }
            return res;
        }

        /// <summary>/api/star_scopes：星标按钮旁的下拉用——全部图库 / 当前图库 / 每个图库各有多少张星标图（文件不在的不算）。</summary>
        private static Dictionary<string, object> GetStarScopes()
        {
            var starKeys = GetStarKeysSnapshot();
            var favs = FolderFavsSnapshot();
            string cur; List<ImageRecord> recs;
            lock (_stateLock) { cur = _currentFolder ?? ""; recs = _records; }
            var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int curCount = 0;
            if (recs != null)
                foreach (var r in recs) { string k = StarKeyOf(r); if (starKeys.Contains(k)) { curCount++; allKeys.Add(k); } }
            var roots = new List<string>();
            foreach (var f in favs) roots.Add(f == null || string.IsNullOrEmpty(f.path) ? null : StarScopeRoot(f.path));
            var perLib = new int[roots.Count];
            if (starKeys.Count > 0)
                foreach (var e in GetSimGlobal(false))
                {
                    if (e.Removed) continue;
                    string sk = StarKeyOfSimEntry(e);
                    if (!starKeys.Contains(sk)) continue;
                    if (!File.Exists(e.Path) && !(e.HashPath != e.Path && File.Exists(e.HashPath))) continue;
                    allKeys.Add(sk);
                    for (int i = 0; i < roots.Count; i++)
                        if (roots[i] != null && (e.Path.StartsWith(roots[i], StringComparison.OrdinalIgnoreCase) || e.HashPath.StartsWith(roots[i], StringComparison.OrdinalIgnoreCase))) perLib[i]++;
                }
            string curRoot = cur.Length > 0 ? StarScopeRoot(cur) : "";
            var libs = new List<object>();
            for (int i = 0; i < favs.Count; i++)
            {
                var f = favs[i];
                if (f == null || string.IsNullOrEmpty(f.path)) continue;
                bool isCur = curRoot.Length > 0 && string.Equals(roots[i], curRoot, StringComparison.OrdinalIgnoreCase);
                libs.Add(new Dictionary<string, object> { { "path", f.path }, { "name", string.IsNullOrEmpty(f.name) ? f.path : f.name }, { "kind", f.kind ?? "" }, { "count", isCur ? curCount : perLib[i] }, { "current", isCur } });
            }
            return new Dictionary<string, object> { { "ok", true }, { "all", allKeys.Count }, { "current", curCount }, { "current_path", cur }, { "libs", libs } };
        }
    }
}
