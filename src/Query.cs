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
            spec.star_scope = GetBodyStr(body, "star_scope", "all").Trim();
            if (spec.star_scope.Length == 0) spec.star_scope = "all";
            spec.similar_to = GetBodyInt(body, "similar_to", -1);
            spec.similar_level = GetBodyStr(body, "similar_level", "normal");
            spec.similar_scope = GetBodyStr(body, "similar_scope", "all").Trim().ToLowerInvariant() == "current" ? "current" : "all";
            spec.similar_threshold = Math.Max(50, Math.Min(100, GetBodyInt(body, "similar_threshold", 90)));
            spec.similar_rot = GetBodyBool(body, "similar_rot", true);
            spec.similar_flip = GetBodyBool(body, "similar_flip", true);
            spec.stack = GetBodyBool(body, "stack", false);
            spec.open_stacks = GetBodyStrList(body, "open_stacks", 500);
            spec.same_prompt_to = GetBodyInt(body, "same_prompt_to", -1);
            spec.same_image_to = GetBodyInt(body, "same_image_to", -1);
            object phr; if (body.TryGetValue("ph_rule", out phr) && phr != null) spec.ph_rule = PhRuleFromBody(phr, out spec.ph_rule_error);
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

        private static List<string> GetBodyStrList(Dictionary<string, object> d, string k, int max)
        {
            var res = new List<string>();
            object v;
            if (!d.TryGetValue(k, out v) || v == null || v is string) return res;
            var arr = v as IEnumerable;
            if (arr == null) return res;
            foreach (object o in arr) { if (o != null && res.Count < max) res.Add(o.ToString()); }
            return res;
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
            if (spec.ph_rule != null || spec.ph_rule_error != null) return PhRuleRecords(spec); // 按过滤规则查图（PlaceholderFilter.cs）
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
            // 只看星标、范围不是当前图库（v1.46，默认「全部图库」）：候选换成全部已有图库（或指定的那个）里打了星标的图
            if (spec.starred_only && !IsCurrentStarScope(spec.star_scope)) snapshot = StarredAcrossLibraries(spec.star_scope, snapshot);
            if (normSrc == "trash") snapshot = TrashRecords(); // 来源「回收站」：所有图库里删的图（ImageTrash.cs）
            foreach (var f in favSnap) if (f != null && !string.IsNullOrEmpty(f.qq)) favSet.Add(f.qq);

            // 名字里本来就有空格 / 逗号：先拿整个去找，找得到就只用它，找不到再照旧拆成几个
            string qqWhole = (spec.qq ?? "").Trim();
            if (qqWhole.IndexOfAny(new char[] { ',', '，', ' ', '\t' }) > 0)
            {
                foreach (var fav in favSnap)
                    if (fav != null && !string.IsNullOrEmpty(fav.qq) && !string.IsNullOrEmpty(fav.note) && fav.note.IndexOf(qqWhole, StringComparison.OrdinalIgnoreCase) >= 0)
                        qqTargets.Add(fav.qq);
                lock (_srcLock) { EnsureSourcesLoadedLocked(); foreach (string q in FindQqByNameLocked(qqWhole)) qqTargets.Add(q); }
            }
            foreach (string rawTok in (qqTargets.Count > 0 ? "" : qqWhole).Split(new char[] { ',', '，', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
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

            // 搜索词的写法见 SearchTerms.cs（和手机共用）：逗号隔开几个标签，空格 = 下划线，-词 = 排除，双引号 = 完整标签
            var terms = ParseSearchTerms(spec.prompt);
            bool hasTextFilter = terms.Count > 0;
            // 中文搜索词只按原文搜（v3.5 去掉了「中文 → 英文标签」词典，用户要求不要关联英文）
            string scope = spec.prompt_scope == "neg" || spec.prompt_scope == "all" ? spec.prompt_scope : "pos";
            bool modelCounts = scope != "neg"; // 只搜负向时不拿模型名匹配
            long fromTicks = LocalDateToUtcTicks(spec.date_from, false), toTicks = LocalDateToUtcTicks(spec.date_to, true);
            var stars = spec.starred_only ? GetStarKeysSnapshot() : null;
            HashSet<int> keepIds = spec.starred_only && spec.keep_ids != null && spec.keep_ids.Count > 0 ? new HashSet<int>(spec.keep_ids) : null;
            HashSet<int> onlyIds = spec.only_ids != null && spec.only_ids.Count > 0 ? new HashSet<int>(spec.only_ids) : null;

            var dupGroups = normSrc == "dup" ? DupGroupsOf(snapshot) : null; // 要在按群过滤之前数：另一份在别的群里也算「相同的图」
            if (hasGroupFilter)
            {
                // 先按群过滤（在该群出现过），再走其余条件
                var inGroup = new List<ImageRecord>();
                lock (_srcLock) { EnsureSourcesLoadedLocked(); foreach (var r in snapshot) if (ImageSeenInGroupLocked(r.md5, groupFilter)) inGroup.Add(r); }
                snapshot = inGroup;
            }
            var matched = new List<ImageRecord>();
            bool phOn = _config.ph_filter && !spec.starred_only; // 只看星标：用户自己加了星标的图不受过滤规则影响，照常显示
            if (phOn || normSrc == "filtered") PhPrewarm(snapshot);
            HashSet<string> tomatoPaths = normSrc == "tomato" ? TomatoPathSnapshot() : null; // 混淆图：先按路径粗筛，再核对修改时间 / 大小
            char genCode = GenCodeOf(normSrc);
            foreach (var r in snapshot)
            {
                if (onlyIds != null && !onlyIds.Contains(r.id)) continue;
                var m = MetaOf(r); // 自己没有参数、但有带参数的同一张图：来源 / 模型 / 提示词按那份算（SameImage.cs）
                // 过滤图（占位元数据）：来源「过滤图」只看命中规则的；总开关打开时命中的图在其它来源里都不出现
                if (normSrc == "filtered") { if (PhRuleOf(r) == null) continue; }
                else if (phOn && normSrc != "trash" && PhRuleOf(r) != null) continue;
                if (normSrc == "filtered" || normSrc == "trash") { }
                else if (normSrc == "anim") { if (!IsAnimRecord(r)) continue; }       // 动图（GIF / WebP，按文件内容识别）
                else if (normSrc == "tomato") { if (!tomatoPaths.Contains(r.path) || !IsTomatoRecord(r)) continue; } // 认出来的小番茄混淆图（有没有元数据都算）
                else if (normSrc == "twin") { if (ReferenceEquals(m, r)) continue; }            // 同图参数：自己没有参数、按带参数的同一张图显示的
                else if (normSrc == "dup") { var g = SameOf(r); if (g == null || !dupGroups.Contains(g)) continue; } // 相同的图：图库里不止一份的
                else if (genCode != '\0') { string gc = NaiGenOf(m); if (gc == null || gc.IndexOf(genCode) < 0) continue; } // NAI 生成方式：nai_i 图生图 / nai_e 放大增强 / nai_m 局部重绘 / nai_r 精准参考 / nai_v Vibe；takoma = Takoma 出的图
                else if (normSrc == "sprompt") { if (SamePromptCount(r) == 0) continue; } // 同提示词：同一份提示词还出过别的图
                else if (normSrc == "meta") { if (m.source == "none") continue; }      // 有元数据 = 除「无数据」以外的全部（v2.1）+ 有带参数版本的「无数据」图（v2.0）
                else if (normSrc != "all" && r.source != normSrc && m.source != normSrc) continue; // 「无数据」里照样留着
                if (origin == "ori" && r.origin_tag != "ori") continue;
                if (origin == "thumb" && r.origin_tag != "thumb") continue;
                if (origin == "other" && !string.IsNullOrEmpty(r.origin_tag)) continue;
                if (subRoot != null && !InSubdir(r.path, subRoot, subdir)) continue;
                if (model.Length > 0)
                {
                    if (model == UnknownModelKey) { if (m.source == "none" || !string.IsNullOrEmpty(m.model)) continue; }
                    else if (!string.Equals(m.model, model, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (family.Length > 0)
                {
                    if (family == UnknownModelKey) { if (m.source == "none" || !string.IsNullOrEmpty(m.model)) continue; }
                    else if (familyPrefix != null) { if (!FamilyInGroup(ModelFamilyOf(m), familyPrefix)) continue; }
                    else if (ModelFamilyOf(m) != family) continue;
                }
                if (fromTicks >= 0 && r.mtime < fromTicks) continue;
                if (toTicks >= 0 && r.mtime >= toTicks) continue;
                if (stars != null && !stars.Contains(StarKeyOf(r)) && (keepIds == null || !keepIds.Contains(r.id))) continue;
                if (spec.fav_only && (string.IsNullOrEmpty(r.sender_qq) || !favSet.Contains(r.sender_qq))) continue;
                if (qqTargets.Count > 0 && (string.IsNullOrEmpty(r.sender_qq) || !qqTargets.Contains(r.sender_qq))) continue;
                if (hasTextFilter)
                {
                    int from, to;
                    bool hasText = PromptRange(m, scope, out from, out to);
                    bool hasModel = modelCounts && !string.IsNullOrEmpty(m.model_lower);
                    if (!hasText && !hasModel) continue; // 与以前一致：有搜索词时不显示没有提示词的图
                    bool ok = true;
                    foreach (var t in terms)
                    {
                        bool hit = (hasText && TermInText(m.prompt_lower, t, from, to)) || (hasModel && TermInModel(m.model_lower, t));
                        if (hit == t.Not) { ok = false; break; }
                    }
                    if (!ok) continue;
                }
                matched.Add(r);
            }
            if (normSrc == "trash" && (string.IsNullOrEmpty(spec.sort) || spec.sort == "new" || spec.sort == "old"))
            {
                // 回收站按放进来的先后排（同一批按图片新旧）
                var at = TrashTimes(); Func<ImageRecord, long> t = r => { long v; return at.TryGetValue(r.id, out v) ? v : 0; };
                return spec.sort == "old" ? matched.OrderBy(t).ThenBy(r => r.mtime).ToList() : matched.OrderByDescending(t).ThenByDescending(r => r.mtime).ToList();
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

        private static List<ImageRecord> SortRecords(List<ImageRecord> list, string sort)
        {
            if (sort == "star_new" || sort == "star_old")
            {
                // 按加星标的时间（v2.7，「只看星标」时默认最近加星标在前）；没打星的排在最后，同一时间按图片新旧
                var times = GetStarTimesSnapshot(true); // 含这次运行里刚取消的星标：只看星标时取消了也留在原来的位置
                Func<ImageRecord, long> st = r => { long v; return times.TryGetValue(StarKeyOf(r), out v) ? v : long.MinValue; };
                return sort == "star_new"
                    ? list.OrderByDescending(st).ThenByDescending(r => r.mtime).ToList()
                    : list.OrderBy(r => st(r) == long.MinValue ? 1 : 0).ThenBy(st).ThenByDescending(r => r.mtime).ToList();
            }
            switch (sort ?? "new")
            {
                case "old": return list.OrderBy(r => r.mtime).ToList();
                case "size_desc": return list.OrderByDescending(r => r.size).ThenByDescending(r => r.mtime).ToList();
                case "size_asc": return list.OrderBy(r => r.size).ThenByDescending(r => r.mtime).ToList();
                default: return list.OrderByDescending(r => r.mtime).ToList(); // 稳定排序，新图在前
            }
        }

        /// <summary>找相似图：忽略其它筛选条件，按相似度排序；默认在「已有图库」的全部图片里找（SimGlobal.cs），目标图排第一并标「本图」。</summary>
        private static List<ImageRecord> SimilarMatched(FilterSpec spec, out Dictionary<ImageRecord, int> dist, out ImageRecord target, out ImageRecord targetHit, out int hashed, out int all, out int removed)
        {
            target = GetRecordById(spec.similar_to); targetHit = null;
            var found = FindSimilarHits(target, spec.similar_threshold, spec.similar_rot, spec.similar_flip, spec.similar_scope != "current", out hashed, out all, out removed);
            var matched = new List<ImageRecord>(found.Count);
            dist = new Dictionary<ImageRecord, int>(found.Count);
            bool phOn = _config.ph_filter; // 过滤总开关打开时，命中过滤规则的图在找相似图结果里也不出现（目标图本身除外，v1.46）
            foreach (var h in found)
            {
                if (dist.ContainsKey(h.Rec)) continue;
                if (phOn && !h.IsTarget && PhRuleOf(h.Rec) != null) continue;
                matched.Add(h.Rec); dist[h.Rec] = h.Dp; if (h.IsTarget) targetHit = h.Rec;
            }
            return matched;
        }

        /// <summary>多选优先：ids 非空时返回选中的记录（按当前筛选排序在前，其余选中项随后）；否则返回筛选结果。</summary>
        private static List<ImageRecord> ResolveTargetRecords(FilterSpec spec, List<int> ids)
        {
            // 单独的列表（找相似图、相同的图、同提示词）里翻看全部 / 批量复制移动：处理的是列表里这批图。
            // 以前用的是进列表之前的筛选条件：列表里 2 张，批量移动却是几万张
            ImageRecord hit; List<ImageRecord> filtered;
            if (spec.similar_to > 0) { Dictionary<ImageRecord, int> d; ImageRecord t; int a, b, c; filtered = SimilarMatched(spec, out d, out t, out hit, out a, out b, out c); }
            else if (spec.same_prompt_to > 0 || spec.same_image_to > 0) filtered = SpecialMatched(spec, out hit);
            else filtered = FilterMatchedRecords(spec);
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
            _lastQueryTick = Environment.TickCount;
            var clock = System.Diagnostics.Stopwatch.StartNew(); long tMatch, tStack; // 太慢时写进日志，好查是哪一步
            int sameVersion = _sameVersion; // 这次查询用的「同一张图」分组是第几版（网页据此知道要不要刷新）
            List<ImageRecord> matched;
            Dictionary<ImageRecord, int> simDist = null; ImageRecord simTarget = null, simTargetHit = null; int simHashed = 0, simAll = 0, simRemoved = 0;
            if (spec.similar_to > 0)
            {
                matched = SimilarMatched(spec, out simDist, out simTarget, out simTargetHit, out simHashed, out simAll, out simRemoved);
            }
            else if (spec.same_prompt_to > 0 || spec.same_image_to > 0) matched = SpecialMatched(spec, out simTargetHit); // 同提示词的图 / 相同的图（SameImage.cs）
            else matched = FilterMatchedRecords(spec);
            int files = matched.Count; // 没叠之前有多少张
            tMatch = clock.ElapsedMilliseconds;
            // 相同的图叠成一张（最新的在最上面）；找相似图、看「相同的图」、回收站里不叠——那里就是要一张张看
            Dictionary<ImageRecord, StackInfo> stacks = null; Dictionary<int, ImageRecord> stackHidden = null;
            bool noStack = spec.similar_to > 0 || spec.same_image_to > 0 || spec.ph_rule != null || string.Equals(spec.source, "trash", StringComparison.OrdinalIgnoreCase);
            if (spec.stack && !noStack) matched = StackRecords(matched, spec.open_stacks, out stacks, out stackHidden);
            tStack = clock.ElapsedMilliseconds;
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
                        if (newFirst ? matched[i].mtime < dayEnd : matched[i].mtime >= dayStart) { jumpedIndex = i; break; }
                    }
                    if (jumpedIndex < 0) jumpedIndex = total - 1;
                }
            }
            // 跳到某张图所在的页（大图里翻到页边界、新图提示条定位等）；它叠在别的图下面时跳到最上面那张
            ImageRecord jumpTop;
            if (jumpId > 0 && stackHidden != null && stackHidden.TryGetValue(jumpId, out jumpTop)) jumpId = jumpTop.id;
            if (jumpId > 0) for (int i = 0; i < total; i++) if (matched[i].id == jumpId) { jumpedIndex = i; break; }
            if (jumpedIndex >= 0) page = jumpedIndex / pageSize + 1;
            page = Math.Max(1, Math.Min(page, pages)); // 数据变少后不会停在空页（审查 F3）
            int start = Math.Max(0, (page - 1) * pageSize);
            int end = Math.Min(total, start + pageSize);
            var items = new List<Dictionary<string, object>>();
            var starSnap = GetStarKeysSnapshot();
            var starTimes = spec.sort == "star_new" || spec.sort == "star_old" ? GetStarTimesSnapshot(true) : null; // 按星标排序时带上加星标的日期（网格按它分组）
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            PrefetchPrompts(matched.Skip(start).Take(end - start)); // 这一页的提示词先读好，不在锁里读库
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
                    }
                    StackInfo si;
                    if (stacks != null && stacks.TryGetValue(r, out si))
                    {
                        var ids = new List<int>(); int starred = 0;
                        foreach (var x in si.Members) { ids.Add(x.id); if (starSnap.Contains(StarKeyOf(x))) starred++; }
                        item["stack"] = new Dictionary<string, object> { { "key", si.Key }, { "n", si.Members.Count }, { "ids", ids }, { "open", si.Open }, { "index", si.Index }, { "starred", starred } };
                        if (!si.Open && starred > 0) item["starred"] = true; // 叠着的里面有打了星标的：最上面这张也显示星标
                    }
                    if (spec.same_prompt_to > 0 || spec.same_image_to > 0)
                    {
                        if (ReferenceEquals(r, simTargetHit)) item["is_target"] = true;
                        var pm = ParamsBrief(r); if (pm != null) item["prm"] = pm; // 种子 / 步数 / 尺寸：同提示词的图靠它区分
                    }
                    string lib = ForeignLibName(r.id);
                    if (lib != null) item["lib"] = lib; // 不在当前图库（找相似图 / 看全部图库的星标时）：在哪个图库里
                    long t;
                    if (starTimes != null && starTimes.TryGetValue(StarKeyOf(r), out t) && t > 0)
                        item["starred_at"] = epoch.AddMilliseconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    items.Add(item);
                }
            }
            if (clock.ElapsedMilliseconds > 1500) LogInfo("查询偏慢：" + clock.ElapsedMilliseconds + " ms（筛选 " + tMatch + "，叠图 " + (tStack - tMatch) + "，列表项 " + (clock.ElapsedMilliseconds - tStack) + "；来源 " + spec.source + "，" + files + " 张）");
            // 这一页里还没检查过的「无数据」图：排进后台看看是不是小番茄混淆图（公开 v1.0）
            QueueTomatoChecks(matched.GetRange(start, end - start));
            // 后台预热下一页缩略图，翻页时秒开
            int nextEnd = Math.Min(total, end + pageSize);
            ScheduleThumbPrewarm(end < nextEnd ? matched.GetRange(end, nextEnd - end) : new List<ImageRecord>());
            var res = new Dictionary<string, object> { { "total", total }, { "page", page }, { "pages", pages }, { "page_size", pageSize }, { "run_id", RunId }, { "items", items } };
            if (jumpedIndex >= 0 && jumpedIndex < total) res["jump_id"] = matched[jumpedIndex].id;
            res["same_version"] = sameVersion;
            res["files"] = files; // 相同的图叠起来之前的张数（批量复制 / 移动处理的是这么多）
            if (spec.same_prompt_to > 0 || spec.same_image_to > 0)
                res["special"] = new Dictionary<string, object> { { "kind", spec.same_prompt_to > 0 ? "prompt" : "same" }, { "target_id", simTargetHit != null ? simTargetHit.id : -1 }, { "target_name", simTargetHit != null ? simTargetHit.name : "" }, { "ok", simTargetHit != null } };
            if (spec.ph_rule != null || spec.ph_rule_error != null)
                res["special"] = new Dictionary<string, object> { { "kind", "rule" }, { "ok", spec.ph_rule != null }, { "error", spec.ph_rule_error ?? "" }, { "needs_params", spec.ph_rule != null && PhRuleNeedsParams(spec.ph_rule) } };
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
            if (IsTomatoRecord(r)) d["tomato"] = true; // 小番茄混淆图（显示还原后的样子；带元数据的混淆图也算）
            if (IsAnimRecord(r)) d["anim"] = r.anim == 'w' ? "webp" : "gif"; // 动图：卡片上标「动图」
            var mt = MetaOf(r);
            if (mt.source == "novelai") { string gc = NaiGenOf(mt); if (gc != null) d["gen"] = gc; } // NAI 生成方式（没有这一项 = 后台还没读到）
            var tr = TrashInfoOf(r.id);
            if (tr != null) d["trash"] = tr; // 在回收站里：还剩多久彻底删除
            string ph = PhRuleOf(r);
            if (ph != null) d["ph"] = ph;                       // 命中的过滤规则（右栏提示「命中过滤规则」）
            else if (r.phExcRule != null) d["ph_exc"] = r.phExcRule; // 本来会命中，用户标了「不是占位图」
            var g = SameOf(r);
            if (g != null) d["same_n"] = g.Members.Length; // 内容相同的图一共几份（全部图库里，含自己）
            int sp = SamePromptCount(r);
            if (sp > 0) d["same_prompt_n"] = sp; // 用同一份提示词出的其它图有几张
            var tw = TwinOf(r);
            if (tw != null) d["twin"] = new Dictionary<string, object> // 自己没有参数，有带参数的同一张图：按那份显示并特别标出来
            {
                { "source", tw.source }, { "model", tw.model }, { "family", ModelFamilyOf(tw) }, { "name", tw.name }, { "path", tw.path }, { "size", tw.size }, { "lib", TwinLibOf(g) }, { "prompt", PromptPreview(tw.prompt) }
            };
            return d;
        }

        private static Dictionary<string, object> ItemJsonCoreLocked(ImageRecord r, HashSet<string> starSnap)
        {
            return new Dictionary<string, object>
            {
                { "id", r.id }, { "name", r.name }, { "path", r.path },
                { "source", r.source }, { "model", r.model }, { "family", ModelFamilyOf(r) }, { "sender_qq", r.sender_qq },
                { "sender_name", r.sender_name ?? "" }, { "source_kind", r.source_kind ?? "" },
                { "group_name", r.group_id >= 0 ? GroupNameLocked(r.group_id) : "" },
                // 列表只带提示词开头一小段（悬停提示 / 有无判断用），完整文本由 /api/prompt_detail 按需取（审查 P6：每页 500 张时以前要传好几 MB）
                { "origin_tag", r.origin_tag }, { "prompt", PromptPreview(r.prompt) }, { "prompt_len", r.promptLen },
                { "mtime", r.mtime.ToString() }, { "size", r.size },
                { "date", new DateTime(r.mtime, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm") },
                { "starred", starSnap != null && starSnap.Contains(StarKeyOf(r)) }
            };
        }

        /// <summary>种子 / 步数 / CFG / 尺寸（还没读到时为 null）。</summary>
        private static Dictionary<string, object> ParamsBrief(ImageRecord r)
        {
            var m = MetaOf(r);
            if (m.source == "none") return null;
            var p = m.prm ?? PrmLookup(AnimKey(m));
            string seed = p != null ? p.Seed ?? "" : "";
            if (seed.Length == 0) { var sm = SameSeedRe.Match(m.prompt ?? ""); if (sm.Success) seed = sm.Groups[1].Value; }
            if (p == null && seed.Length == 0) return null;
            var d = new Dictionary<string, object> { { "seed", seed } };
            if (p != null)
            {
                if (!double.IsNaN(p.Steps)) d["steps"] = p.Steps;
                if (!double.IsNaN(p.Cfg)) d["cfg"] = p.Cfg;
                int w = p.W > 0 ? p.W : p.AW, h = p.H > 0 ? p.H : p.AH;
                if (w > 0 && h > 0) d["size"] = w + "×" + h;
            }
            return d;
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
        private static Dictionary<string, object> GetSubdirFacets(List<ImageRecord> snapshot, List<ImageRecord> whole)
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
            return new Dictionary<string, object> { { "items", list }, { "root", rootCount }, { "total", total }, { "truncated", list.Count < keys.Count },
                { "any", keys.Count > 0 || whole.Any(r => !string.IsNullOrEmpty(RelDirOf(r.path, rootPrefix))) } }; // 图库里有没有子文件夹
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
        /// <summary>模型 / 群 / 文件夹 / 目录下拉的张数。source = 左边选的来源：张数只数这个来源里的图（空 / all = 整个图库），和选了以后列出来的张数一致。</summary>
        private static Dictionary<string, object> GetFacets(string source)
        {
            List<ImageRecord> snapshot;
            lock (_stateLock) { snapshot = new List<ImageRecord>(_records); }
            var starSnap = GetStarKeysSnapshot();
            int starred = starSnap.Count > 0 ? snapshot.Count(r => starSnap.Contains(StarKeyOf(r))) : 0; // 星标数不受过滤影响（「只看星标」里照常显示）
            var whole = snapshot;
            string srcSel = (source ?? "").Trim().ToLowerInvariant();
            if (srcSel.Length > 0 && srcSel != "all") snapshot = FilterMatchedRecords(new FilterSpec { source = srcSel }); // 和列表用同一套规则（过滤图总开关也在里面算）
            else if (_config.ph_filter) snapshot = snapshot.Where(r => PhRuleOf(r) == null).ToList(); // 过滤图总开关打开：命中规则的图不计入模型 / 群 / 文件夹的张数
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var srcCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            int unknown = 0, ori = 0, thumb = 0, other = 0;
            // 按 来源 + 模型系列 计数（模型下拉随来源联动；"__none__" = 该来源下未识别出模型名）
            var famCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in snapshot)
            {
                if (r.origin_tag == "ori") ori++; else if (r.origin_tag == "thumb") thumb++; else other++;
                var m = MetaOf(r); // 有带参数版本的「无数据」图算进那份的模型
                if (m.source == "none") continue;
                string famKey = m.source + "\n" + (string.IsNullOrEmpty(m.model) ? UnknownModelKey : ModelFamilyOf(m));
                int fc;
                famCounts.TryGetValue(famKey, out fc); famCounts[famKey] = fc + 1;
                if (string.IsNullOrEmpty(m.model)) { unknown++; continue; }
                int c;
                if (counts.TryGetValue(m.model, out c)) counts[m.model] = c + 1;
                else { counts[m.model] = 1; display[m.model] = m.model; srcCounts[m.model] = new Dictionary<string, int>(); }
                var sc = srcCounts[m.model];
                sc.TryGetValue(m.source, out c); sc[m.source] = c + 1;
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
                { "source", srcSel.Length > 0 ? srcSel : "all" }, { "models", models }, { "families", families }, { "unknown_model", unknown }, { "starred", starred },
                { "groups", GetGroupFacets(snapshot) },
                { "subdirs", GetSubdirFacets(snapshot, whole) },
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
                    List<Sighting> list;
                    if (string.IsNullOrEmpty(r.md5) || !_srcByMd5.TryGetValue(r.md5, out list) || list.Count == 0) { unknown++; continue; }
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
            foreach (var kv in FileCountByDir())
            {
                string key = kv.Key + "\\";
                if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                int slash = key.IndexOf('\\', prefix.Length);
                if (slash <= prefix.Length) continue;
                string seg = key.Substring(prefix.Length, slash - prefix.Length);
                int c; indexed.TryGetValue(seg, out c); indexed[seg] = c + kv.Value;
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
            return GetTrashRecord(id) ?? GetDropRecord(id) ?? GetForeignRecord(id); // 拖进网页查看的临时图片（DropInspect.cs）/ 找相似图时其它图库里的图（SimGlobal.cs）
        }
    }
}
