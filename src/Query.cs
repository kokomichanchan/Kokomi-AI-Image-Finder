using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 筛选、排序、分页与模型/目录统计 ===
    internal static partial class Program
    {
        private const string UnknownModelKey = "__none__";

        private static FilterSpec ParseFilterSpec(Dictionary<string, object> body)
        {
            var spec = new FilterSpec
            {
                source = GetBodyStr(body, "source", "all"),
                prompt = GetBodyStr(body, "prompt", ""),
                prompt_scope = GetBodyStr(body, "prompt_scope", "pos").Trim().ToLowerInvariant(),
                only_ids = GetBodyIntList(body, "only_ids"),
                keep_ids = GetBodyIntList(body, "keep_ids"),
                qq = GetBodyStr(body, "qq", ""),
                model = GetBodyStr(body, "model", "").Trim(),
                family = GetBodyStr(body, "family", "").Trim(),
                origin = GetBodyStr(body, "origin", "all").Trim().ToLowerInvariant(),
                sort = GetBodyStr(body, "sort", "new").Trim().ToLowerInvariant(),
                fav_only = GetBodyBool(body, "fav_only", false),
                starred_only = GetBodyBool(body, "starred_only", false),
                date_from = GetBodyStr(body, "date_from", "").Trim(),
                date_to = GetBodyStr(body, "date_to", "").Trim(),
                group = GetBodyStr(body, "group", "").Trim(),
                subdir = GetBodyStr(body, "subdir", "").Trim().Trim('\\', '/')
            };
            spec.similar_to = GetBodyInt(body, "similar_to", -1);
            spec.similar_level = GetBodyStr(body, "similar_level", "normal");
            spec.similar_scope = GetBodyStr(body, "similar_scope", "all").Trim().ToLowerInvariant() == "current" ? "current" : "all";
            spec.similar_threshold = Math.Max(50, Math.Min(100, GetBodyInt(body, "similar_threshold", 90)));
            spec.similar_rot = GetBodyBool(body, "similar_rot", true);
            spec.similar_flip = GetBodyBool(body, "similar_flip", true);
            return spec;
        }

        /// <summary>把本地日期 yyyy-MM-dd 转为 UTC ticks；endOfDay 时返回次日 0 点（不含）。解析失败返回 -1。</summary>
        private static long LocalDateToUtcTicks(string s, bool endOfDay)
        {
            DateTime d;
            if (string.IsNullOrEmpty(s) || !DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d)) return -1;
            if (endOfDay) d = d.AddDays(1);
            return DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime().Ticks;
        }

        private static readonly long MinValidChatTimeTicks = new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long MaxValidChatTimeTicks = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long UnixEpochUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static bool IsValidChatTimeTicks(long ticks)
        {
            return ticks >= MinValidChatTimeTicks && ticks <= MaxValidChatTimeTicks;
        }

        private static long ClampUtcTicks(long ticks)
        {
            if (ticks < UnixEpochUtcTicks) return UnixEpochUtcTicks;
            if (ticks > DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay) return DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay;
            return ticks;
        }

        private static bool IsPathSep(char c) { return c == '/' || c == '\\'; }

        private static bool SegmentEqualsIgnoreCase(string s, int start, int len, string target)
        {
            return len == target.Length && string.Compare(s, start, target, 0, len, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static bool TryParseYearMonthSpan(string s, int start, int len, out int year, out int month)
        {
            year = 0; month = 0;
            if (len != 7 || s[start + 4] != '-') return false;
            for (int i = 0; i < 7; i++)
            {
                if (i == 4) continue;
                char ch = s[start + i];
                if (ch < '0' || ch > '9') return false;
            }
            year = (s[start] - '0') * 1000 + (s[start + 1] - '0') * 100 + (s[start + 2] - '0') * 10 + (s[start + 3] - '0');
            month = (s[start + 5] - '0') * 10 + (s[start + 6] - '0');
            return year >= 2015 && year <= 2099 && month >= 1 && month <= 12;
        }

        private static void PrevSegment(string path, int beforeIdx, out int start, out int len)
        {
            int end = beforeIdx;
            while (end > 0 && IsPathSep(path[end - 1])) end--;
            if (end <= 0) { start = -1; len = 0; return; }
            int s = end;
            while (s > 0 && !IsPathSep(path[s - 1])) s--;
            start = s;
            len = end - s;
        }

        /// <summary>识别 QQ 月份目录（.../nt_data/Pic/YYYY-MM/... 或 .../YYYY-MM/(Ori|Thumb|Tmp)/...），从内层目录向外找。</summary>
        private static bool TryParseQqMonthFolder(string filePath, out int year, out int month)
        {
            year = 0; month = 0;
            if (string.IsNullOrEmpty(filePath)) return false;
            int slash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
            if (slash <= 0) return false;
            int nextStart = -1, nextLen = 0;
            int cursor = slash;
            while (cursor > 0)
            {
                int segStart, segLen;
                PrevSegment(filePath, cursor, out segStart, out segLen);
                if (segStart < 0) break;
                int y, m;
                if (TryParseYearMonthSpan(filePath, segStart, segLen, out y, out m))
                {
                    bool hasQqChild = nextStart >= 0 && (
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Ori") ||
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Thumb") ||
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Tmp"));
                    if (hasQqChild) { year = y; month = m; return true; }
                    int p1Start, p1Len, p2Start, p2Len;
                    PrevSegment(filePath, segStart, out p1Start, out p1Len);
                    if (p1Start >= 0 && SegmentEqualsIgnoreCase(filePath, p1Start, p1Len, "Pic"))
                    {
                        PrevSegment(filePath, p1Start, out p2Start, out p2Len);
                        if (p2Start >= 0 && SegmentEqualsIgnoreCase(filePath, p2Start, p2Len, "nt_data"))
                        {
                            year = y; month = m; return true;
                        }
                    }
                }
                nextStart = segStart;
                nextLen = segLen;
                cursor = segStart;
            }
            return false;
        }

        private static bool TryResolveQqMonthDisplayTicks(string path, long fileMtimeUtcTicks, out long resolvedUtcTicks)
        {
            resolvedUtcTicks = 0;
            int targetYear, targetMonth;
            if (!TryParseQqMonthFolder(path, out targetYear, out targetMonth)) return false;
            long safeTicks = ClampUtcTicks(fileMtimeUtcTicks);
            DateTime local = new DateTime(safeTicks, DateTimeKind.Utc).ToLocalTime();
            if (local.Year == targetYear && local.Month == targetMonth) return false;
            int ymLocal = local.Year * 12 + local.Month;
            int ymTarget = targetYear * 12 + targetMonth;
            DateTime resolvedLocal;
            if (ymLocal > ymTarget)
            {
                int maxDay = DateTime.DaysInMonth(targetYear, targetMonth);
                resolvedLocal = new DateTime(targetYear, targetMonth, maxDay, 23, 59, 59, DateTimeKind.Local);
            }
            else
            {
                resolvedLocal = new DateTime(targetYear, targetMonth, 1, 0, 0, 0, DateTimeKind.Local);
            }
            resolvedUtcTicks = resolvedLocal.ToUniversalTime().Ticks;
            return true;
        }

        private static string TimeSourceOf(ImageRecord r)
        {
            if (r != null && IsValidChatTimeTicks(r.chat_time)) return "chat";
            long qqTicks;
            if (r != null && TryResolveQqMonthDisplayTicks(r.path, r.mtime, out qqTicks)) return "qq_month";
            return "mtime";
        }

        private static long ResolveDisplayTime(ImageRecord r)
        {
            if (r == null) return 0;
            if (IsValidChatTimeTicks(r.chat_time)) return r.chat_time;
            long qqTicks;
            if (TryResolveQqMonthDisplayTicks(r.path, r.mtime, out qqTicks)) return qqTicks;
            return r.mtime;
        }

        private static long DisplayTimeOf(ImageRecord r)
        {
            if (r == null) return 0;
            if (IsValidChatTimeTicks(r.chat_time)) return r.chat_time;
            return r.display_time > 0 ? r.display_time : ResolveDisplayTime(r);
        }

        private static List<int> GetBodyIntList(Dictionary<string, object> d, string k)
        {
            var res = new List<int>();
            object v;
            if (!d.TryGetValue(k, out v) || v == null || v is string) return res;
            var arr = v as IEnumerable;
            if (arr == null) return res;
            foreach (object o in arr) { int n; if (o != null && int.TryParse(o.ToString(), out n) && n > 0) res.Add(n); }
            return res;
        }

        private static List<ImageRecord> FilterMatchedRecords(FilterSpec spec)
        {
            string normSrc = (spec.source ?? "all").Trim().ToLowerInvariant();
            string origin = string.IsNullOrEmpty(spec.origin) ? "all" : spec.origin;
            string model = spec.model ?? "";
            string family = spec.family ?? "";
            // 「NAI V5*」= NAI V5 的全部型号（Full / Turbo / Curated / Inpainting / 其它），v2.1 模型下拉里的「NAI V5 全部」
            string familyPrefix = family.Length > 1 && family.EndsWith("*") ? family.Substring(0, family.Length - 1) : null;
            // 子文件夹筛选（v2.2）：相对当前图库目录
            string subdir = (spec.subdir ?? "").Replace('/', '\\'), subRoot = null;
            if (subdir.Length > 0) { string cur; lock (_stateLock) { cur = _currentFolder ?? ""; } if (cur.Length > 0) subRoot = cur.TrimEnd('\\', '/') + "\\"; }
            var qqTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var favSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<QqFavorite> favSnap;
            List<ImageRecord> snapshot;
            lock (_stateLock)
            {
                favSnap = _config.fav_qqs != null ? new List<QqFavorite>(_config.fav_qqs) : new List<QqFavorite>();
                snapshot = new List<ImageRecord>(_records);
            }
            foreach (var f in favSnap) if (f != null && !string.IsNullOrEmpty(f.qq)) favSet.Add(f.qq);

            foreach (string rawTok in (spec.qq ?? "").Split(new char[] { ',', '，', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string tok = rawTok.Trim();
                if (string.IsNullOrEmpty(tok)) continue;
                qqTargets.Add(tok);
                foreach (var fav in favSnap)
                    if (fav != null && !string.IsNullOrEmpty(fav.qq) && !string.IsNullOrEmpty(fav.note) && fav.note.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0)
                        qqTargets.Add(fav.qq);
                // 非纯数字：按 QQ 昵称 / 群名片模糊找人
                if (!PureQqRe.IsMatch(tok)) lock (_srcLock) { EnsureSourcesLoadedLocked(); foreach (string q in FindQqByNameLocked(tok)) qqTargets.Add(q); }
            }
            long groupFilter = 0; bool hasGroupFilter = false;
            if (!string.IsNullOrEmpty(spec.group))
            {
                if (spec.group == "unknown") { groupFilter = -1; hasGroupFilter = true; }
                else if (long.TryParse(spec.group, out groupFilter)) hasGroupFilter = true;
            }

            // 搜索词：空格 = AND，-词 = 排除；加英文/中文双引号 = 精确匹配完整标签（"girl" 不匹配 1girl，可含空格如 "long hair"）
            var includes = new List<string>(); var excludes = new List<string>();
            var exactInc = new List<string>(); var exactExc = new List<string>();
            foreach (Match tm in SearchTokenRe.Matches(spec.prompt ?? ""))
            {
                string tok = tm.Value.Trim();
                bool neg = tok.Length > 1 && tok[0] == '-';
                if (neg) tok = tok.Substring(1);
                bool exact = tok.Length >= 2 && ((tok[0] == '"' && tok[tok.Length - 1] == '"') || (tok[0] == '“' && tok[tok.Length - 1] == '”'));
                if (exact) tok = tok.Substring(1, tok.Length - 2).Trim();
                tok = tok.ToLowerInvariant();
                if (tok.Length == 0 || tok == "-") continue;
                if (exact) (neg ? exactExc : exactInc).Add(tok);
                else (neg ? excludes : includes).Add(tok);
            }
            bool hasTextFilter = includes.Count + excludes.Count + exactInc.Count + exactExc.Count > 0;
            // 中文搜索词只按原文搜（v3.5 去掉了「中文 → 英文标签」词典，用户要求不要关联英文）
            string scope = spec.prompt_scope == "neg" || spec.prompt_scope == "all" ? spec.prompt_scope : "pos";
            bool modelCounts = scope != "neg"; // 只搜负向时不拿模型名匹配
            long fromTicks = LocalDateToUtcTicks(spec.date_from, false), toTicks = LocalDateToUtcTicks(spec.date_to, true);
            var stars = spec.starred_only ? GetStarKeysSnapshot() : null;
            HashSet<int> keepIds = spec.starred_only && spec.keep_ids != null && spec.keep_ids.Count > 0 ? new HashSet<int>(spec.keep_ids) : null;
            HashSet<int> onlyIds = spec.only_ids != null && spec.only_ids.Count > 0 ? new HashSet<int>(spec.only_ids) : null;

            if (hasGroupFilter)
            {
                // 先按群过滤（在该群出现过），再走其余条件
                var inGroup = new List<ImageRecord>();
                lock (_srcLock) { EnsureSourcesLoadedLocked(); foreach (var r in snapshot) if (ImageSeenInGroupForRecordLocked(r.md5, r.content_md5, r.size, r.path, groupFilter)) inGroup.Add(r); }
                snapshot = inGroup;
            }
            var matched = new List<ImageRecord>();
            bool phOn = _config.ph_filter;
            foreach (var r in snapshot)
            {
                if (onlyIds != null && !onlyIds.Contains(r.id)) continue;
                // 过滤图（占位元数据）：来源「过滤图」只看命中规则的；总开关打开时命中的图在其它来源里都不出现
                if (normSrc == "filtered") { if (PhRuleOf(r) == null) continue; }
                else if (phOn && PhRuleOf(r) != null) continue;
                if (normSrc == "filtered") { }
                else if (normSrc == "anim") { if (!IsAnimRecord(r)) continue; }       // 动图（GIF / WebP，按文件内容识别）
                else if (normSrc == "meta") { if (r.source == "none") continue; }      // 有元数据 = 除「无数据」以外的全部（v2.1）
                else if (normSrc != "all" && r.source != normSrc) continue;
                if (origin == "ori" && r.origin_tag != "ori") continue;
                if (origin == "thumb" && r.origin_tag != "thumb") continue;
                if (origin == "other" && !string.IsNullOrEmpty(r.origin_tag)) continue;
                if (subRoot != null && !InSubdir(r.path, subRoot, subdir)) continue;
                if (model.Length > 0)
                {
                    if (model == UnknownModelKey) { if (r.source == "none" || !string.IsNullOrEmpty(r.model)) continue; }
                    else if (!string.Equals(r.model, model, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (family.Length > 0)
                {
                    if (family == UnknownModelKey) { if (r.source == "none" || !string.IsNullOrEmpty(r.model)) continue; }
                    else if (familyPrefix != null) { if (!FamilyInGroup(ModelFamilyOf(r), familyPrefix)) continue; }
                    else if (ModelFamilyOf(r) != family) continue;
                }
                long displayTicks = DisplayTimeOf(r);
                if (fromTicks >= 0 && displayTicks < fromTicks) continue;
                if (toTicks >= 0 && displayTicks >= toTicks) continue;
                if (stars != null && !stars.Contains(StarKeyOf(r)) && (keepIds == null || !keepIds.Contains(r.id))) continue;
                if (spec.fav_only && (string.IsNullOrEmpty(r.sender_qq) || !favSet.Contains(r.sender_qq))) continue;
                if (qqTargets.Count > 0 && (string.IsNullOrEmpty(r.sender_qq) || !qqTargets.Contains(r.sender_qq))) continue;
                if (hasTextFilter)
                {
                    int from, to;
                    bool hasText = PromptRange(r, scope, out from, out to);
                    bool hasModel = modelCounts && !string.IsNullOrEmpty(r.model_lower);
                    if (!hasText && !hasModel) continue; // 与以前一致：有搜索词时不显示没有提示词的图
                    bool ok = true;
                    foreach (string tag in exactInc) if (!MatchesExactTag(r, tag, hasText, from, to, hasModel)) { ok = false; break; }
                    if (!ok) continue;
                    foreach (string tag in exactExc) if (MatchesExactTag(r, tag, hasText, from, to, hasModel)) { ok = false; break; }
                    if (!ok) continue;
                    foreach (string inc in includes)
                    {
                        bool inP = hasText && ContainsIn(r.prompt_lower, inc, from, to);
                        bool inM = hasModel && r.model_lower.IndexOf(inc, StringComparison.Ordinal) >= 0;
                        if (!inP && !inM) { ok = false; break; }
                    }
                    if (!ok) continue;
                    foreach (string exc in excludes)
                    {
                        bool inP = hasText && ContainsIn(r.prompt_lower, exc, from, to);
                        bool inM = hasModel && r.model_lower.IndexOf(exc, StringComparison.Ordinal) >= 0;
                        if (inP || inM) { ok = false; break; }
                    }
                    if (!ok) continue;
                }
                matched.Add(r);
            }
            return SortRecords(matched, spec.sort);
        }

        /// <summary>按搜索范围给出 prompt_lower 里要搜的区间 [from, to)；该范围没有文本时返回 false。</summary>
        private static bool PromptRange(ImageRecord r, string scope, out int from, out int to)
        {
            string t = r.prompt_lower ?? "";
            from = 0; to = t.Length;
            if (t.Length == 0) return false;
            if (scope == "all") return true;
            if (scope == "neg") { if (r.neg_start < 0) return false; from = r.neg_start; return from < to; }
            if (r.neg_start > 0) to = r.neg_start - 1; // 去掉 \u0001 分隔符及之后的负向
            return to > 0;
        }

        private static bool ContainsIn(string text, string tok, int from, int to)
        {
            int count = to - from;
            if (count < tok.Length) return false;
            return text.IndexOf(tok, from, count, StringComparison.Ordinal) >= 0;
        }

        // 英文逗号、顿号也当分隔符：「1girl,solo」等于「1girl solo」（以前英文逗号连着写会当成一个词，审查 S5）
        private static readonly System.Text.RegularExpressions.Regex SearchTokenRe =
            new System.Text.RegularExpressions.Regex(@"-?""[^""]*""|-?“[^”]*”|[^\s，,、]+", System.Text.RegularExpressions.RegexOptions.Compiled);
        private const string TagDelimiters = ",，、\r\n()（）[]{}:：|<>\u0001";

        /// <summary>精确标签匹配：两侧必须是标签分隔符（逗号、换行、括号、冒号等）或区间边界；空格与下划线视为等价；也可精确等于模型名。</summary>
        private static bool MatchesExactTag(ImageRecord r, string tag, bool hasText, int from, int to, bool hasModel)
        {
            if (hasModel && r.model_lower == tag) return true;
            if (!hasText) return false;
            string text = r.prompt_lower;
            if (ContainsDelimitedTag(text, tag, from, to)) return true;
            if (tag.IndexOf(' ') >= 0 && ContainsDelimitedTag(text, tag.Replace(' ', '_'), from, to)) return true;
            if (tag.IndexOf('_') >= 0 && ContainsDelimitedTag(text, tag.Replace('_', ' '), from, to)) return true;
            return false;
        }

        private static bool ContainsDelimitedTag(string text, string tag, int from, int to)
        {
            int idx = from;
            while (idx <= to - tag.Length && (idx = text.IndexOf(tag, idx, to - idx, StringComparison.Ordinal)) >= 0)
            {
                if (IsTagBoundary(text, idx - 1, -1, from, to) && IsTagBoundary(text, idx + tag.Length, 1, from, to)) return true;
                idx++;
            }
            return false;
        }

        private static bool IsTagBoundary(string s, int i, int dir, int from, int to)
        {
            while (i >= from && i < to && (s[i] == ' ' || s[i] == '\t')) i += dir;
            return i < from || i >= to || TagDelimiters.IndexOf(s[i]) >= 0;
        }

        private static List<ImageRecord> SortRecords(List<ImageRecord> list, string sort)
        {
            if (sort == "star_new" || sort == "star_old")
            {
                // 按加星标的时间（v2.7，「只看星标」时默认最近加星标在前）；没打星的排在最后，同一时间按图片新旧
                var times = GetStarTimesSnapshot(true); // 含这次运行里刚取消的星标：只看星标时取消了也留在原来的位置
                Func<ImageRecord, long> st = r => { long v; return times.TryGetValue(StarKeyOf(r), out v) ? v : long.MinValue; };
                return sort == "star_new"
                    ? list.OrderByDescending(st).ThenByDescending(DisplayTimeOf).ToList()
                    : list.OrderBy(r => st(r) == long.MinValue ? 1 : 0).ThenBy(st).ThenByDescending(DisplayTimeOf).ToList();
            }
            switch (sort ?? "new")
            {
                case "old": return list.OrderBy(DisplayTimeOf).ToList();
                case "size_desc": return list.OrderByDescending(r => r.size).ThenByDescending(DisplayTimeOf).ToList();
                case "size_asc": return list.OrderBy(r => r.size).ThenByDescending(DisplayTimeOf).ToList();
                default: return list.OrderByDescending(DisplayTimeOf).ToList(); // 稳定排序，新图在前
            }
        }

        /// <summary>多选优先：ids 非空时返回选中的记录（按当前筛选排序在前，其余选中项随后）；否则返回筛选结果。</summary>
        private static List<ImageRecord> ResolveTargetRecords(FilterSpec spec, List<int> ids)
        {
            var filtered = FilterMatchedRecords(spec);
            if (ids == null || ids.Count == 0) return filtered;
            var want = new HashSet<int>(ids);
            var res = new List<ImageRecord>();
            foreach (var r in filtered) if (want.Remove(r.id)) res.Add(r);
            if (want.Count > 0)
            {
                var extra = new List<ImageRecord>();
                lock (_stateLock) { foreach (int id in want) { ImageRecord rec; if (_recordsById.TryGetValue(id, out rec)) extra.Add(rec); } }
                res.AddRange(SortRecords(extra, spec.sort));
            }
            return res;
        }

        private static Dictionary<string, object> QueryRecords(FilterSpec spec, int page, int pageSize, string jumpDate, int jumpId)
        {
            pageSize = ClampPageSize(pageSize);
            List<ImageRecord> matched;
            Dictionary<ImageRecord, int> simDist = null; ImageRecord simTarget = null, simTargetHit = null; int simHashed = 0, simAll = 0, simRemoved = 0;
            if (spec.similar_to > 0)
            {
                // 找相似图：忽略其它筛选条件，按相似度排序；默认在「已有图库」的全部图片里找（SimGlobal.cs），目标图排第一并标「本图」
                simTarget = GetRecordById(spec.similar_to);
                var found = FindSimilarHits(simTarget, spec.similar_threshold, spec.similar_rot, spec.similar_flip, spec.similar_scope != "current", out simHashed, out simAll, out simRemoved);
                matched = new List<ImageRecord>(found.Count);
                simDist = new Dictionary<ImageRecord, int>(found.Count);
                foreach (var h in found) { if (simDist.ContainsKey(h.Rec)) continue; matched.Add(h.Rec); simDist[h.Rec] = h.Dp; if (h.IsTarget) simTargetHit = h.Rec; }
            }
            else matched = FilterMatchedRecords(spec);
            int total = matched.Count;
            int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
            int jumpedIndex = -1;
            // 跳到某一天（按时间排序时）：新→旧排序找第一张不晚于这天结束的图，旧→新找第一张不早于这天开始的图
            if (!string.IsNullOrEmpty(jumpDate) && (spec.sort == "new" || spec.sort == "old" || string.IsNullOrEmpty(spec.sort)))
            {
                bool newFirst = spec.sort != "old";
                long dayStart = LocalDateToUtcTicks(jumpDate, false), dayEnd = LocalDateToUtcTicks(jumpDate, true);
                if (dayStart >= 0)
                {
                    for (int i = 0; i < total; i++)
                    {
                        long dt = DisplayTimeOf(matched[i]);
                        if (newFirst ? dt < dayEnd : dt >= dayStart) { jumpedIndex = i; break; }
                    }
                    if (jumpedIndex < 0) jumpedIndex = total - 1;
                }
            }
            // 跳到某张图所在的页（大图里翻到页边界、新图提示条定位等）
            if (jumpId > 0) for (int i = 0; i < total; i++) if (matched[i].id == jumpId) { jumpedIndex = i; break; }
            if (jumpedIndex >= 0) page = jumpedIndex / pageSize + 1;
            page = Math.Max(1, Math.Min(page, pages)); // 数据变少后不会停在空页（审查 F3）
            int start = Math.Max(0, (page - 1) * pageSize);
            int end = Math.Min(total, start + pageSize);
            var items = new List<Dictionary<string, object>>();
            var starSnap = GetStarKeysSnapshot();
            var starTimes = spec.sort == "star_new" || spec.sort == "star_old" ? GetStarTimesSnapshot(true) : null; // 按星标排序时带上加星标的日期（网格按它分组）
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                for (int i = start; i < end; i++)
                {
                    var r = matched[i];
                    var item = ItemJsonLocked(r, starSnap);
                    int sd;
                    if (simDist != null && simDist.TryGetValue(r, out sd))
                    {
                        item["sim"] = (int)Math.Round((64 - sd) * 100.0 / 64);
                        if (ReferenceEquals(r, simTargetHit)) item["is_target"] = true;
                        string lib = ForeignLibName(r.id);
                        if (lib != null) item["lib"] = lib; // 不在当前图库：在哪个图库里
                    }
                    long t;
                    if (starTimes != null && starTimes.TryGetValue(StarKeyOf(r), out t) && t > 0)
                        item["starred_at"] = epoch.AddMilliseconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    items.Add(item);
                }
            }
            // 这一页里还没检查过的「无数据」图：排进后台看看是不是小番茄混淆图（公开 v1.0）
            QueueTomatoChecks(matched.GetRange(start, end - start));
            // 后台预热下一页缩略图，翻页时秒开
            int nextEnd = Math.Min(total, end + pageSize);
            ScheduleThumbPrewarm(end < nextEnd ? matched.GetRange(end, nextEnd - end) : new List<ImageRecord>());
            var res = new Dictionary<string, object> { { "total", total }, { "page", page }, { "pages", pages }, { "page_size", pageSize }, { "run_id", RunId }, { "items", items } };
            if (jumpedIndex >= 0 && jumpedIndex < total) res["jump_id"] = matched[jumpedIndex].id;
            if (spec.similar_to > 0)
                res["similar"] = new Dictionary<string, object>
                {
                    { "target_id", spec.similar_to }, { "target_name", simTarget != null ? simTarget.name : "" }, { "scope", spec.similar_scope },
                    { "ok", simTarget != null && simTarget.simHashed }, { "threshold", spec.similar_threshold }, { "rot", spec.similar_rot }, { "flip", spec.similar_flip }, { "removed", simRemoved },
                    { "done", simHashed }, { "total", simAll }, { "running", _simRunning }, { "enabled", _config.sim_index }
                };
            return res;
        }

        /// <summary>列表里一张图的 JSON（调用方需持有 _srcLock 并已 EnsureSourcesLoadedLocked）。拖入查看的临时记录也用它。</summary>
        private static Dictionary<string, object> ItemJsonLocked(ImageRecord r, HashSet<string> starSnap)
        {
            var d = ItemJsonCoreLocked(r, starSnap);
            if (r.source == "none" && IsTomatoRecord(r)) d["tomato"] = true; // 小番茄混淆图（显示还原后的样子）
            if (IsAnimRecord(r)) d["anim"] = r.anim == 'w' ? "webp" : "gif"; // 动图：卡片上标「动图」
            string ph = PhRuleOf(r);
            if (ph != null) d["ph"] = ph;                       // 命中的过滤规则（右栏提示「命中过滤规则」）
            else if (r.phExcRule != null) d["ph_exc"] = r.phExcRule; // 本来会命中，用户标了「不是占位图」
            return d;
        }

        private static Dictionary<string, object> ItemJsonCoreLocked(ImageRecord r, HashSet<string> starSnap)
        {
            long displayTicks = DisplayTimeOf(r);
            long safeDisplayTicks = ClampUtcTicks(displayTicks);
            return new Dictionary<string, object>
            {
                { "id", r.id }, { "name", r.name }, { "path", r.path },
                { "source", r.source }, { "model", r.model }, { "family", ModelFamilyOf(r) }, { "sender_qq", r.sender_qq },
                { "sender_name", r.sender_name ?? "" }, { "source_kind", r.source_kind ?? "" },
                { "group_name", r.group_id >= 0 ? GroupNameLocked(r.group_id) : "" },
                // 列表只带提示词开头一小段（悬停提示 / 有无判断用），完整文本由 /api/prompt_detail 按需取（审查 P6：每页 500 张时以前要传好几 MB）
                { "origin_tag", r.origin_tag }, { "prompt", PromptPreview(r.prompt) }, { "prompt_len", (r.prompt ?? "").Length },
                { "mtime", r.mtime.ToString() }, { "file_mtime", r.mtime.ToString() }, { "display_time", displayTicks.ToString() }, { "size", r.size },
                { "date", new DateTime(safeDisplayTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm") },
                { "time_source", TimeSourceOf(r) },
                { "starred", starSnap != null && starSnap.Contains(StarKeyOf(r)) }
            };
        }

        /// <summary>文件相对图库目录所在的文件夹（"" = 最外层）；不在图库目录里时返回 null。</summary>
        private static string RelDirOf(string path, string rootPrefix)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            int slash = path.LastIndexOf('\\');
            return slash >= rootPrefix.Length ? path.Substring(rootPrefix.Length, slash - rootPrefix.Length) : "";
        }

        /// <summary>是否在某个子文件夹里（含它下面的子文件夹）；subdir = "." 时只看最外层。</summary>
        private static bool InSubdir(string path, string rootPrefix, string subdir)
        {
            string rel = RelDirOf(path, rootPrefix);
            if (rel == null) return false;
            if (subdir == ".") return rel.Length == 0;
            return rel.Equals(subdir, StringComparison.OrdinalIgnoreCase)
                || (rel.Length > subdir.Length && rel[subdir.Length] == '\\' && rel.StartsWith(subdir, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 非 QQ 图库的子文件夹列表（v2.2）：每个有图的文件夹及其上级，张数含下面的子文件夹；按路径排序，最多 400 项（太多时只列前几层）。
        /// </summary>
        private static Dictionary<string, object> GetSubdirFacets(List<ImageRecord> snapshot)
        {
            string cur; bool isQq;
            lock (_stateLock) { cur = _currentFolder ?? ""; isQq = _isQqLibrary; }
            if (isQq || cur.Length == 0) return null;
            string rootPrefix = cur.TrimEnd('\\', '/') + "\\";
            var direct = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int rootCount = 0, total = 0;
            foreach (var r in snapshot)
            {
                string rel = RelDirOf(r.path, rootPrefix);
                if (rel == null) continue;
                total++;
                if (rel.Length == 0) { rootCount++; continue; }
                int c; direct.TryGetValue(rel, out c); direct[rel] = c + 1;
            }
            var all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in direct)
            {
                string d = kv.Key;
                while (d.Length > 0)
                {
                    int c; all.TryGetValue(d, out c); all[d] = c + kv.Value;
                    int s = d.LastIndexOf('\\');
                    d = s > 0 ? d.Substring(0, s) : "";
                }
            }
            var keys = all.Keys.ToList();
            // 按层级逐段比较排序（「a」紧跟在「a」后面，不会被「a b」插到中间）
            keys.Sort((x, y) =>
            {
                string[] xa = x.Split('\\'), ya = y.Split('\\');
                for (int i = 0; i < Math.Min(xa.Length, ya.Length); i++) { int c = string.Compare(xa[i], ya[i], StringComparison.OrdinalIgnoreCase); if (c != 0) return c; }
                return xa.Length.CompareTo(ya.Length);
            });
            int maxDepth = int.MaxValue;
            while (keys.Count(k => k.Count(ch => ch == '\\') < maxDepth) > 400 && maxDepth > 1) maxDepth = maxDepth == int.MaxValue ? 4 : maxDepth - 1;
            var list = new List<object>();
            foreach (string k in keys)
            {
                int depth = k.Count(ch => ch == '\\');
                if (depth >= maxDepth) continue;
                if (list.Count >= 400) break;
                int s = k.LastIndexOf('\\');
                list.Add(new Dictionary<string, object> { { "path", k }, { "name", s >= 0 ? k.Substring(s + 1) : k }, { "depth", depth }, { "count", all[k] } });
            }
            return new Dictionary<string, object> { { "items", list }, { "root", rootCount }, { "total", total }, { "truncated", list.Count < keys.Count } };
        }

        /// <summary>系列是否属于某个大版本：「NAI V4」包含「NAI V4 Full」「NAI V4（其它）」，但不包含「NAI V4.5 …」。</summary>
        private static bool FamilyInGroup(string family, string group)
        {
            if (string.IsNullOrEmpty(family) || !family.StartsWith(group, StringComparison.Ordinal)) return false;
            if (family.Length == group.Length) return true;
            char c = family[group.Length];
            return c == ' ' || c == '（' || c == '(';
        }

        private static string PromptPreview(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            return p.Length <= 240 ? p : p.Substring(0, 240) + "…";
        }

        /// <summary>模型名按张数倒序统计 + Ori/Thumb/其他目录计数（供前端下拉框）。</summary>
        private static Dictionary<string, object> GetFacets()
        {
            List<ImageRecord> snapshot;
            lock (_stateLock) { snapshot = new List<ImageRecord>(_records); }
            if (_config.ph_filter) snapshot = snapshot.Where(r => PhRuleOf(r) == null).ToList(); // 过滤图总开关打开：命中规则的图不计入模型 / 群 / 文件夹 / 星标数
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var srcCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            int unknown = 0, ori = 0, thumb = 0, other = 0, starred = 0;
            var starSnap = GetStarKeysSnapshot();
            // 按 来源 + 模型系列 计数（模型下拉随来源联动；"__none__" = 该来源下未识别出模型名）
            var famCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in snapshot)
            {
                if (starSnap.Count > 0 && starSnap.Contains(StarKeyOf(r))) starred++;
                if (r.origin_tag == "ori") ori++; else if (r.origin_tag == "thumb") thumb++; else other++;
                if (r.source == "none") continue;
                string famKey = r.source + "\n" + (string.IsNullOrEmpty(r.model) ? UnknownModelKey : ModelFamilyOf(r));
                int fc;
                famCounts.TryGetValue(famKey, out fc); famCounts[famKey] = fc + 1;
                if (string.IsNullOrEmpty(r.model)) { unknown++; continue; }
                int c;
                if (counts.TryGetValue(r.model, out c)) counts[r.model] = c + 1;
                else { counts[r.model] = 1; display[r.model] = r.model; srcCounts[r.model] = new Dictionary<string, int>(); }
                var sc = srcCounts[r.model];
                sc.TryGetValue(r.source, out c); sc[r.source] = c + 1;
            }
            // 同名模型可能同时出现在多个来源（如 ComfyUI 与 A1111），按多数来源归组
            var srcOf = srcCounts.ToDictionary(kv => kv.Key, kv => kv.Value.OrderByDescending(x => x.Value).First().Key, StringComparer.OrdinalIgnoreCase);
            var models = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (object)new Dictionary<string, object> { { "model", display[kv.Key] }, { "source", srcOf[kv.Key] }, { "count", kv.Value } })
                .ToList();
            var families = famCounts.Select(kv =>
            {
                int nl = kv.Key.IndexOf('\n');
                string fam = kv.Key.Substring(nl + 1);
                return (object)new Dictionary<string, object>
                {
                    { "source", kv.Key.Substring(0, nl) }, { "family", fam }, { "count", kv.Value },
                    { "rank", fam == UnknownModelKey ? 100000 : FamilyRank(fam) }
                };
            }).ToList();
            return new Dictionary<string, object>
            {
                { "models", models }, { "families", families }, { "unknown_model", unknown }, { "starred", starred },
                { "groups", GetGroupFacets(snapshot) },
                { "subdirs", GetSubdirFacets(snapshot) },
                { "origins", new Dictionary<string, object> { { "ori", ori }, { "thumb", thumb }, { "other", other } } }
            };
        }

        /// <summary>按群统计当前图片（一张图在几个群出现过就各算一次），另附「来源未知」数。</summary>
        private static Dictionary<string, object> GetGroupFacets(List<ImageRecord> snapshot)
        {
            var counts = new Dictionary<long, int>();
            int unknown = 0;
            lock (_srcLock)
            {
                EnsureSourcesLoadedLocked();
                var seen = new HashSet<long>();
                foreach (var r in snapshot)
                {
                    var list = GetMatchingSightingsForRecordLocked(r.md5, r.content_md5, r.size, r.path);
                    if (list == null || list.Count == 0) { unknown++; continue; }
                    seen.Clear();
                    foreach (var s in list) if (seen.Add(s.Group)) { int c; counts.TryGetValue(s.Group, out c); counts[s.Group] = c + 1; }
                }
                var items = counts.OrderByDescending(kv => kv.Value)
                    .Select(kv => (object)new Dictionary<string, object> { { "id", kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(kv.Key) }, { "count", kv.Value } }).ToList();
                return new Dictionary<string, object> { { "items", items }, { "unknown", unknown } };
            }
        }

        private static readonly Regex MonthDirRe = new Regex(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

        /// <summary>
        /// 月份快速切换：当前目录是月份目录（如 2026-11）时列出其父目录下所有月份；当前目录本身包含月份子目录时列出它的子目录。
        /// 每个月份附带缓存中已索引的文件数（0 = 尚未扫描过，首次扫描会较慢）。
        /// </summary>
        private static Dictionary<string, object> GetMonthFolders()
        {
            string cur;
            lock (_stateLock) { cur = _currentFolder; }
            if (string.IsNullOrEmpty(cur)) cur = _config.last_folder ?? "";
            string baseDir = null;
            try
            {
                string trimmed = cur.TrimEnd('\\', '/');
                if (trimmed.Length > 0 && Directory.Exists(trimmed))
                {
                    if (Directory.EnumerateDirectories(trimmed).Any(d => MonthDirRe.IsMatch(Path.GetFileName(d)))) baseDir = trimmed;
                    else if (MonthDirRe.IsMatch(Path.GetFileName(trimmed))) baseDir = Path.GetDirectoryName(trimmed);
                }
            }
            catch { }
            var months = new List<object>();
            if (string.IsNullOrEmpty(baseDir)) return new Dictionary<string, object> { { "base", "" }, { "months", months } };

            var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string prefix = baseDir.TrimEnd('\\') + "\\";
            lock (_cacheFileLock)
            {
                foreach (var key in EnsureCacheLoadedLocked().Keys)
                {
                    if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    int slash = key.IndexOf('\\', prefix.Length);
                    if (slash <= prefix.Length) continue;
                    string seg = key.Substring(prefix.Length, slash - prefix.Length);
                    int c; indexed.TryGetValue(seg, out c); indexed[seg] = c + 1;
                }
            }
            try
            {
                foreach (string d in Directory.GetDirectories(baseDir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(d);
                    if (!MonthDirRe.IsMatch(name)) continue;
                    int c; indexed.TryGetValue(name, out c);
                    months.Add(new Dictionary<string, object> { { "name", name }, { "path", d }, { "indexed", c } });
                }
            }
            catch (Exception ex) { LogError("列出月份目录失败 " + baseDir, ex); }
            return new Dictionary<string, object> { { "base", baseDir }, { "months", months } };
        }

        private static ImageRecord GetRecordById(int id)
        {
            lock (_stateLock) { ImageRecord rec; if (_recordsById.TryGetValue(id, out rec)) return rec; }
            return GetDropRecord(id) ?? GetForeignRecord(id); // 拖进网页查看的临时图片（DropInspect.cs）/ 找相似图时其它图库里的图（SimGlobal.cs）
        }
    }
}
