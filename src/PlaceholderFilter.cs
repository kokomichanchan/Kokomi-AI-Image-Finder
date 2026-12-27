using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 过滤图（电脑版部分）：规则在 PlaceholderRules.cs ===
    // · 规则存在配置里（ph_rules，null = 内置默认规则），总开关 ph_filter（默认开），例外 ph_exceptions。
    // · 判断结果按「规则版本」缓存在记录上（ImageRecord.phVer / phRule），改规则、加例外、读到新参数时版本 +1，用到时再重新判断。
    // · 尺寸 / 步数 / CFG / 种子 / 软件 / 采样器要从图片里读：后台一个最低优先级线程慢慢读（只读带元数据的图），
    //   存数据库的 prm 表（「小写路径|修改时间|大小」→「宽 \t 高 \t 实际宽 \t 实际高 \t 步数 \t CFG \t 种子 \t 采样器 \t 软件 \t NAI 生成方式」）。
    // · 总开关打开时：命中的图只在来源「过滤图」里出现，其它来源、全部来源、模型 / 群 / 文件夹计数里都去掉。
    internal static partial class Program
    {
        private static readonly object _phLock = new object();
        private static List<PhCompiledRule> _phCompiled;
        private static HashSet<string> _phExceptions = new HashSet<string>(StringComparer.Ordinal);
        private static int _phVer = 1;

        private static string PhKey(ImageRecord r) { return !string.IsNullOrEmpty(r.md5) ? "m:" + r.md5.ToLowerInvariant() : "p:" + r.path.ToLowerInvariant(); }

        private static List<PhRule> CurrentPhRules() { return _config.ph_rules ?? DefaultPhRules(); }

        // 默认规则的版本：2 = v1.47 加了「NAI 图没有任何提示词」。用户自己改过规则（ph_rules 不是 null）时，升级后把新加的那条补进去一次；
        // 之后用户停用 / 删掉它都照用户的来，不会再补
        private const int PhDefaultsVer = 2;
        private static void AddNewDefaultPhRules()
        {
            if (_config.ph_rules == null || _config.ph_rules_ver >= PhDefaultsVer) return;
            foreach (var d in DefaultPhRules())
            {
                if (d.id != "d-empty") continue;
                if (_config.ph_rules.Any(x => x != null && (x.id == d.id || string.Equals((x.name ?? "").Trim(), d.name, StringComparison.OrdinalIgnoreCase)))) continue;
                _config.ph_rules.Add(d);
                LogInfo("过滤图：补上新版本的默认规则「" + d.name + "」");
            }
            _config.ph_rules_ver = PhDefaultsVer;
        }

        private static void RebuildPhRules()
        {
            lock (_phLock)
            {
                if (_config.ph_rules != null) // 旧写法（不超过 N）换成现在的写法，下次保存配置时写回
                    foreach (var r in _config.ph_rules) if (r != null && r.conditions != null) foreach (var c in r.conditions) NormalizePhCondition(c);
                _phCompiled = CompilePhRules(CurrentPhRules());
                _phExceptions = new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal);
                _phSig = PhRulesSig();
                Interlocked.Increment(ref _phVer);
            }
            if (_sameView != null) ScheduleSameView(200); // 占位元数据不能当「带参数的版本」
        }

        // ---------- 判断结果存下来（ph 表）：每次载入直接用，只有新图、改过规则时才重新判断 ----------
        // 规则的指纹记在 meta 的 ph_sig 里，对不上就整份作废；每条是「图片指纹 → 提示词长度、命中的规则名（- = 没命中）」。「不是占位图」的例外不存在这里，用的时候再看。
        private const int PhJudgeVer = 2; // 判断方法（PlaceholderRules.cs）改了就加 1
        private static string _phSig;     // 现在这套规则的指纹（在 _phLock 里改）
        private static readonly object _phSavedLock = new object();
        private static string _phSavedSig;
        private static Dictionary<ulong, KeyValuePair<int, string>> _phSaved;
        private static readonly List<ulong> _phSavedPending = new List<ulong>();
        private static bool _phSavedRewrite;

        private static string PhRulesSig()
        {
            ulong h = SameHash(PhJudgeVer + "|" + CurrentModelVer, 14695981039346656037UL);
            foreach (var r in CurrentPhRules())
            {
                if (r == null || !r.enabled) continue;
                h = SameHash("\u0001" + r.id + "\u0002" + r.name, h);
                if (r.conditions != null) foreach (var c in r.conditions) if (c != null) h = SameHash("\u0003" + c.field + "\u0004" + c.op + "\u0004" + c.value, h);
            }
            return "#ph " + h.ToString("x16");
        }
        private static ulong PhSavedKey(ImageRecord r) { return SameHash(AnimKey(r), 14695981039346656037UL); }

        private static void EnsurePhSavedLocked(string sig)
        {
            if (_phSaved != null && _phSavedSig == sig) return;
            bool first = _phSaved == null;
            _phSaved = new Dictionary<ulong, KeyValuePair<int, string>>(); _phSavedSig = sig; _phSavedPending.Clear(); _phSavedRewrite = true;
            if (!first) return; // 规则刚改过：以前的结果全部作废
            IxRead(false, "读取过滤规则的判断结果", db =>
            {
                if (GetDbMeta(db, "ph_sig") != sig) return false;
                var names = new Dictionary<string, string>(StringComparer.Ordinal); var q = db.Cached("SELECT k,len,hit FROM ph");
                while (q.Step())
                {
                    string h = q.Text(2), nm = null; if (h != "-" && !names.TryGetValue(h, out nm)) names[h] = nm = h;
                    _phSaved[(ulong)q.Long(0)] = new KeyValuePair<int, string>(q.Int(1), nm);
                }
                _phSavedRewrite = false; return true;
            });
        }

        private static bool PhSavedHit(ImageRecord r, string sig, out string hit)
        {
            ulong k = PhSavedKey(r); hit = null;
            lock (_phSavedLock)
            {
                EnsurePhSavedLocked(sig);
                KeyValuePair<int, string> v;
                if (!_phSaved.TryGetValue(k, out v) || v.Key != r.promptLen) return false;
                hit = v.Value; return true;
            }
        }

        private static void PhSaveHit(ImageRecord r, string sig, string hit)
        {
            ulong k = PhSavedKey(r); int len = r.promptLen;
            lock (_phSavedLock)
            {
                if (_phSavedSig != sig) return; // 判断到一半规则又改了
                _phSaved[k] = new KeyValuePair<int, string>(len, hit);
                _phSavedPending.Add(k);
                if (_phSavedPending.Count >= 5000) FlushPhSavedLocked();
            }
        }
        private static void PutPhIn(SqlDb db, ulong k, int len, string hit)
        {
            var s = db.Cached("INSERT OR REPLACE INTO ph(k,len,hit) VALUES(?,?,?)"); s.Bind(1, (long)k).Bind(2, len).Bind(3, string.IsNullOrEmpty(hit) ? "-" : PrmField(hit)); s.Run();
        }

        private static void FlushPhSavedLocked()
        {
            if (_phSavedPending.Count == 0 || IxWaiting && _running) return;
            bool ok = IxWrite("保存过滤规则的判断结果", db =>
            {
                if (_phSavedRewrite) { db.Exec("DELETE FROM ph"); SetDbMeta(db, "ph_sig", _phSavedSig); }
                foreach (ulong k in _phSavedPending) { var v = _phSaved[k]; PutPhIn(db, k, v.Key, v.Value); }
            });
            if (ok) { _phSavedRewrite = false; _phSavedPending.Clear(); }
        }
        private static void FlushPhSaved() { lock (_phSavedLock) FlushPhSavedLocked(); }

        /// <summary>把还没判断过（规则变了、刚载入图库）的图一次用几个线程判完。3 万多张带参数的图一张张判要 3~5 秒，期间翻页要等；几个请求同时来时只判一遍。</summary>
        private static readonly object _phWarmLock = new object();
        private static void PhPrewarm(List<ImageRecord> records)
        {
            if (PhStaleCount(records) < 1500) return;
            lock (_phWarmLock)
            {
                int v = _phVer;
                var todo = records.Where(r => r.source != "none" && r.phVer != v).ToList();
                if (todo.Count < 1500) return;
                System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, todo.Count, 256),
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) },
                    range => { for (int i = range.Item1; i < range.Item2; i++) PhRuleOf(todo[i]); });
                FlushPhSaved();
            }
        }
        private static int PhStaleCount(List<ImageRecord> records)
        {
            int v = _phVer, n = 0;
            foreach (var r in records) if (r.phVer != v && r.source != "none") n++;
            return n;
        }

        private static PhInput PhInputOf(ImageRecord r)
        {
            if (r.prm == null) r.prm = PrmLookup(AnimKey(r)); // 以前读过参数的马上用上，不用等后台再挂一遍、重新判断
            return PhInputOfCore(r);
        }
        private static PhInput PhInputOfCore(ImageRecord r) { return BuildPhInput(r.source, r.model, r.prompt, r.prm); }

        /// <summary>这张图命中的过滤规则名（标了例外的、没命中的、无数据的图返回 null）。</summary>
        private static string PhRuleOf(ImageRecord r)
        {
            if (r == null || r.source == "none") return null;
            int v = _phVer;
            if (r.phVer == v) return r.phRule;
            List<PhCompiledRule> rules; HashSet<string> exc;
            string sig;
            lock (_phLock) { if (_phCompiled == null) { _phCompiled = CompilePhRules(CurrentPhRules()); _phExceptions = new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal); } if (_phSig == null) _phSig = PhRulesSig(); rules = _phCompiled; exc = _phExceptions; sig = _phSig; }
            string hit = null;
            if (rules.Count > 0 && !PhSavedHit(r, sig, out hit))
            {
                hit = MatchPhRules(rules, PhInputOf(r));
                if (r.prm != null) PhSaveHit(r, sig, hit); // 参数还没读出来的先不存：读出来以后结果可能不一样
            }
            bool isExc = hit != null && exc.Contains(PhKey(r));
            r.phExcRule = isExc ? hit : null;
            r.phRule = isExc ? null : hit;
            r.phVer = v;
            return r.phRule;
        }

        private static bool PhHidden(ImageRecord r) { return _config.ph_filter && PhRuleOf(r) != null; }

        // ---------- 来源计数（总开关打开时把命中的图从各来源挪到「过滤图」） ----------
        private static Dictionary<string, int> _phStatsCache;
        private static string _phStatsKey = "";

        // 数一遍要看全部图（几十万张）：在 _stateLock 外面数，不然数的时候点什么都要等（v2.0）。_records / _stats 都是整个换新对象、不原地改，拿着引用数就行
        private static readonly object _phStatsLock = new object();
        private static int _prmStatVer; // 又读到了一批参数：命中数要重数（规则没变时不用全部重新判断，只有这些图自己重判）

        /// <summary>返回加上「filtered」（过滤图张数）的来源计数；总开关打开时各来源和「全部」扣掉命中的图。不要在 _stateLock 里调用。</summary>
        private static Dictionary<string, int> StatsWithPh(Dictionary<string, int> stats, List<ImageRecord> records, int dataVersion, int watchVersion)
        {
            if (stats == null) return null;
            lock (_phStatsLock) return StatsWithPhCore(stats, records, dataVersion, watchVersion);
        }

        private static Dictionary<string, int> StatsWithPhCore(Dictionary<string, int> stats, List<ImageRecord> records, int dataVersion, int watchVersion)
        {
            string key = SameViewVer() + "|" + _phVer + "|" + _prmStatVer + "|" + dataVersion + "|" + watchVersion + "|" + records.Count + "|" + _config.ph_filter + "|" + RuntimeHelpersHash(stats);
            string genKey = key + "|" + _genVer;
            if (key == _phStatsKey && _phStatsCache != null)
            {
                if (genKey != _genStatsKey) { var c2 = new Dictionary<string, int>(_phStatsCache, StringComparer.OrdinalIgnoreCase); AddGenStats(c2); _phStatsCache = c2; _genStatsKey = genKey; } // 只有生成方式变了：别的不用重数
                return _phStatsCache;
            }
            PhPrewarm(records);
            var bySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            foreach (var r in records)
            {
                if (PhRuleOf(r) == null) continue;
                total++;
                int c; bySrc.TryGetValue(r.source, out c); bySrc[r.source] = c + 1;
            }
            var res = new Dictionary<string, int>(stats, StringComparer.OrdinalIgnoreCase);
            res["filtered"] = total;
            if (_config.ph_filter && total > 0)
            {
                foreach (var kv in bySrc) { int c; if (res.TryGetValue(kv.Key, out c)) res[kv.Key] = Math.Max(0, c - kv.Value); }
                int all; if (res.TryGetValue("all", out all)) res["all"] = Math.Max(0, all - total);
            }
            // 「无数据」但有带参数的同一张图：也算进那份的来源和「有元数据」（SameImage.cs）
            int borrowed = 0;
            foreach (var r in records)
            {
                var tw = TwinOf(r); if (tw == null) continue;
                int c; res.TryGetValue(tw.source, out c); res[tw.source] = c + 1; borrowed++;
            }
            int allN, noneN; res.TryGetValue("all", out allN); res.TryGetValue("none", out noneN);
            res["meta"] = Math.Max(0, allN - noneN) + borrowed; res["borrowed"] = borrowed;
            // 三个分类的张数（来源下拉里的「同图参数」「相同的图」「同提示词」）
            var dg = DupGroupsOf(records); int dup = 0, sprompt = 0; var gens = new List<ImageRecord>();
            foreach (var r in records)
            {
                if (_config.ph_filter && PhRuleOf(r) != null) continue;
                var g = SameOf(r);
                if (g != null && dg.Contains(g)) dup++;
                if (SamePromptCount(r) > 0) sprompt++;
                var m = MetaOf(r); if (m.source == "novelai") gens.Add(m);
            }
            _genBase = gens; AddGenStats(res); _genStatsKey = genKey;
            res["twin"] = borrowed; res["dup"] = dup; res["sprompt"] = sprompt;
            _phStatsCache = res; _phStatsKey = key;
            return res;
        }

        private static int RuntimeHelpersHash(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }

        // ---------- 网页接口 ----------
        private static Dictionary<string, object> PhRuleJson(PhRule r, int count)
        {
            return new Dictionary<string, object>
            {
                { "id", r.id ?? "" }, { "name", r.name ?? "" }, { "enabled", r.enabled }, { "count", count }, { "needs_params", PhRuleNeedsParams(r) }, { "slow", PhRuleTooSlow(r) },
                { "conditions", (r.conditions ?? new List<PhCondition>()).Select(c => (object)new Dictionary<string, object> { { "field", c.field ?? "" }, { "op", c.op ?? "" }, { "value", c.value ?? "" } }).ToList() }
            };
        }

        // 每条规则在当前图库里命中了哪些图（单独算，不管别的规则和总开关；标了「不是占位图」的不算）。
        // 结果记在每张图自己身上（ImageRecord.phMemo，每条规则占一位）：收到新图只判新图，改了一条规则只判这一条。
        // 以前是整个图库记一份，收到一张新图就全部作废，QQ 一直在收图，所以几乎每次打开规则窗口都要等几秒
        private static readonly object _phHitsLock = new object();
        private static readonly List<string> _phSlots = new List<string>(); // 第几位是哪条规则（按条件的内容认，改名不影响）
        private static int _phSlotGen = 1;
        private static string PhRuleSig(PhRule r) { return string.Join("\u0001", (r.conditions ?? new List<PhCondition>()).Select(c => c.field + "\u0002" + c.op + "\u0002" + c.value).ToArray()); }

        /// <summary>这几条规则各占哪一位（没有的新占一位；调用时要拿着 _phHitsLock）。</summary>
        private static int[] PhSlotsOf(List<PhRule> rules)
        {
            var sigs = rules.Select(PhRuleSig).ToList();
            if (_phSlots.Count + sigs.Distinct().Count(x => !_phSlots.Contains(x)) > 64) { _phSlots.Clear(); _phSlotGen++; } // 占满了（试写规则试了很多次）：从头来
            foreach (string x in sigs) if (!_phSlots.Contains(x)) _phSlots.Add(x);
            return sigs.Select(x => _phSlots.IndexOf(x)).ToArray();
        }

        /// <summary>这张图还有哪几位没判过（want 里的）；图的来源 / 提示词 / 参数变了算全部没判过。</summary>
        private static ulong PhTodoBits(ImageRecord r, ulong want)
        {
            if (r.prm == null) r.prm = PrmLookup(AnimKey(r));
            return PhMemoOk(r) ? want & ~r.phMemo.Done : want;
        }
        private static bool PhMemoOk(ImageRecord r)
        {
            var m = r.phMemo;
            return m != null && m.Gen == _phSlotGen && (object)m.Prm == r.prm && (object)m.Prompt == (object)r.prompt_lower && m.Source == r.source && m.Model == r.model;
        }

        /// <summary>每条规则命中的图。最多 64 条一批；maxTodo >= 0 时，要判的图比这多就不判了，返回 null（网页先显示规则、张数随后再要）。</summary>
        private static List<List<ImageRecord>> PhHitsOf(List<PhRule> rules, int maxTodo = -1)
        {
            if (rules.Count > 64) { var all = new List<List<ImageRecord>>(); for (int i = 0; i < rules.Count; i += 64) { var part = PhHitsOf(rules.Skip(i).Take(64).ToList(), maxTodo); if (part == null) return null; all.AddRange(part); } return all; }
            if (maxTodo >= 0) { if (!Monitor.TryEnter(_phHitsLock, 30)) { LogInfo("过滤规则：另一处正在数命中张数，窗口先显示规则"); return null; } } else Monitor.Enter(_phHitsLock);
            try
            {
                List<ImageRecord> have;
                lock (_stateLock) { have = _records.Where(r => r.source != "none").ToList(); }
                HashSet<string> exc; lock (_phLock) { exc = _phExceptions ?? new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal); }
                int[] slots = PhSlotsOf(rules);
                ulong want = 0; var compiled = new PhCompiledRule[64];
                for (int i = 0; i < slots.Length; i++) { want |= 1UL << slots[i]; compiled[slots[i]] = CompilePhRule(rules[i]); }
                var todo = have.Where(r => PhTodoBits(r, want) != 0).ToList();
                if (maxTodo >= 0 && todo.Count > maxTodo) return null;
                var sw = System.Diagnostics.Stopwatch.StartNew(); int had = todo.Count(r => r.phMemo != null);
                if (todo.Count > 0)
                    System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, todo.Count, 256),
                        new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) },
                        range =>
                        {
                            for (int i = range.Item1; i < range.Item2; i++)
                            {
                                var r = todo[i]; ulong bits = PhTodoBits(r, want);
                                var old = PhMemoOk(r) ? r.phMemo : null; // 还有效的话，别的规则判过的结果留着（试写新规则时不要把它们丢了）
                                var m = new PhHitMemo { Gen = _phSlotGen, Source = r.source, Model = r.model, Prompt = r.prompt_lower, Prm = r.prm };
                                if (old != null) { m.Done = old.Done; m.Hit = old.Hit; }
                                var inp = BuildPhInput(m.Source, m.Model, r.prompt, m.Prm); // 要用原文：搜索用的小写文本里负向标记已经去掉、「Steps:」变成了小写，拆不开
                                for (int k = 0; k < 64; k++)
                                    if ((bits & (1UL << k)) != 0) { m.Hit &= ~(1UL << k); if (compiled[k] != null && MatchPhRule(compiled[k], inp)) m.Hit |= 1UL << k; }
                                m.Done |= bits; r.phMemo = m;
                            }
                        });
                if (sw.ElapsedMilliseconds > 2000) LogInfo("过滤规则：判断了 " + todo.Count + " 张图（其中 " + had + " 张以前判过），用时 " + sw.ElapsedMilliseconds + " ms");
                var res = new List<List<ImageRecord>>();
                foreach (int s in slots) { ulong bit = 1UL << s; res.Add(have.Where(r => r.phMemo != null && (r.phMemo.Hit & bit) != 0 && (exc.Count == 0 || !exc.Contains(PhKey(r)))).ToList()); }
                return res;
            }
            finally { Monitor.Exit(_phHitsLock); }
        }

        /// <summary>按过滤规则查图：当前图库里命中 spec.ph_rule 的图（停用的、没保存的规则也能查）。</summary>
        private static List<ImageRecord> PhRuleRecords(FilterSpec spec)
        {
            if (spec.ph_rule == null) return new List<ImageRecord>();
            return SortRecords(new List<ImageRecord>(PhHitsOf(new List<PhRule> { spec.ph_rule })[0]), (spec.sort ?? "").StartsWith("star_", StringComparison.Ordinal) ? "new" : spec.sort);
        }

        /// <summary>规则列表 + 每条规则在当前图库里命中几张（单独算，不管别的规则）+ 参数读取进度。
        /// quick = 打开窗口时先要一次：还有很多图没判过（刚载入图库）就不等，张数写 -1、counting = true，网页先把规则显示出来再要一次。</summary>
        private static Dictionary<string, object> GetPhRulesPayload(bool quick = false)
        {
            var rules = CurrentPhRules();
            var hits = PhHitsOf(rules, quick ? 1500 : -1);
            HashSet<string> exc; lock (_phLock) { exc = _phExceptions ?? new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal); }
            int matched = -1;
            if (hits != null) { var any = new HashSet<ImageRecord>(); for (int i = 0; i < rules.Count; i++) if (rules[i].enabled) any.UnionWith(hits[i]); matched = any.Count; }
            return new Dictionary<string, object>
            {
                { "ok", true }, { "filter_on", _config.ph_filter }, { "matched", matched }, { "exceptions", exc.Count },
                { "using_defaults", _config.ph_rules == null }, { "counting", hits == null },
                { "rules", rules.Select((r, i) => (object)PhRuleJson(r, hits == null ? -1 : hits[i].Count)).ToList() },
                { "params", PhParamsStatus() }
            };
        }

        private static PhRule PhRuleFromBody(object o, out string err)
        {
            err = null;
            var d = o as IDictionary<string, object>;
            if (d == null) { err = "规则格式不对"; return null; }
            var r = new PhRule
            {
                id = Convert.ToString(GetObj(d, "id") ?? "") ?? "",
                name = (Convert.ToString(GetObj(d, "name") ?? "") ?? "").Trim(),
                enabled = !(GetObj(d, "enabled") is bool) || (bool)GetObj(d, "enabled"),
            };
            if (r.id.Length == 0 || r.id.Length > 40) r.id = "u-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            var conds = GetObj(d, "conditions") as IEnumerable;
            if (conds != null && !(conds is string))
                foreach (object co in conds)
                {
                    var cd = co as IDictionary<string, object>;
                    if (cd == null) continue;
                    var pc = new PhCondition
                    {
                        field = Convert.ToString(GetObj(cd, "field") ?? "") ?? "",
                        op = Convert.ToString(GetObj(cd, "op") ?? "") ?? "",
                        value = Convert.ToString(GetObj(cd, "value") ?? "") ?? ""
                    };
                    NormalizePhCondition(pc); // 粘贴进来的旧规则
                    r.conditions.Add(pc);
                }
            err = ValidatePhRule(r);
            if (err == null && r.name == "-") err = "规则名字不能只写一个减号，请换个名字"; // 判断结果存下来时「-」表示没命中，重启后会分不清
            return err == null ? r : null;
        }

        private static object GetObj(IDictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

        /// <summary>保存规则 / 总开关（body：rules = 全部规则、filter_on = 总开关，可只传其中一个）。</summary>
        private static Dictionary<string, object> SavePhRules(Dictionary<string, object> body)
        {
            if (body.ContainsKey("rules"))
            {
                var arr = body["rules"] as IEnumerable;
                if (arr == null || arr is string) return new Dictionary<string, object> { { "error", "规则格式不对" } };
                var list = new List<PhRule>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in arr)
                {
                    string err;
                    var r = PhRuleFromBody(o, out err);
                    if (r == null) return new Dictionary<string, object> { { "error", err } };
                    if (r.enabled && PhRuleTooSlow(r) && !CurrentPhRules().Any(x => x != null && PhRuleSig(x) == PhRuleSig(r))) return new Dictionary<string, object> { { "error", "「" + r.name + "」里的" + PhSlowText } }; // 以前就存着的不拦，不然别的规则也改不了
                    if (!names.Add(r.name)) return new Dictionary<string, object> { { "error", "有两条规则都叫「" + r.name + "」，请改个名字" } };
                    list.Add(r);
                }
                if (list.Count > 100) return new Dictionary<string, object> { { "error", "规则太多（最多 100 条）" } };
                _config.ph_rules = list; _config.ph_rules_ver = PhDefaultsVer;
            }
            if (body.ContainsKey("filter_on")) _config.ph_filter = GetBodyBool(body, "filter_on", false);
            SaveConfig();
            RebuildPhRules();
            LogInfo("过滤图：规则 " + CurrentPhRules().Count + " 条，总开关" + (_config.ph_filter ? "开" : "关"));
            return GetPhRulesPayload();
        }

        private static Dictionary<string, object> ResetPhRules()
        {
            _config.ph_rules = null;
            SaveConfig();
            RebuildPhRules();
            return GetPhRulesPayload();
        }

        private const string PhSlowText = "正则太慢，图多了会卡很久，请改简单一点（比如去掉括号里外都有 + 或 * 的写法）";

        /// <summary>编辑规则时的实时预览：这条规则（不管开没开）在当前图库命中几张，附最新的 12 张。</summary>
        private static Dictionary<string, object> PreviewPhRule(Dictionary<string, object> body)
        {
            string err;
            var rule = PhRuleFromBody(GetObj(body, "rule"), out err);
            if (rule == null) return new Dictionary<string, object> { { "ok", false }, { "error", err } };
            rule.enabled = true;
            var hits = PhHitsOf(new List<PhRule> { rule })[0];
            if (PhRuleTooSlow(rule)) return new Dictionary<string, object> { { "ok", false }, { "error", "这条" + PhSlowText } };
            var samples = new List<object>();
            var starSnap = GetStarKeysSnapshot();
            lock (_stateLock)
                foreach (var r in hits.OrderByDescending(x => x.mtime).Take(12)) samples.Add(ItemJsonLocked(r, starSnap));
            return new Dictionary<string, object>
            {
                { "ok", true }, { "count", hits.Count }, { "samples", samples },
                { "needs_params", PhRuleNeedsParams(rule) }, { "params", PhParamsStatus() }
            };
        }

        /// <summary>「这张不是占位图」/ 撤销（body：id, add）。</summary>
        private static Dictionary<string, object> SetPhException(Dictionary<string, object> body)
        {
            var rec = GetRecordById(GetBodyInt(body, "id", -1));
            if (rec == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            bool add = GetBodyBool(body, "add", true);
            string key = PhKey(rec);
            var list = _config.ph_exceptions ?? new List<string>();
            list.RemoveAll(x => x == key);
            if (add) list.Add(key);
            if (list.Count > 20000) list.RemoveRange(0, list.Count - 20000);
            _config.ph_exceptions = list;
            SaveConfig();
            RebuildPhRules();
            PhRuleOf(rec);
            return new Dictionary<string, object> { { "ok", true }, { "ph", rec.phRule ?? "" }, { "ph_exc", rec.phExcRule ?? "" } };
        }

        /// <summary>批量移动后：按路径记的「不是占位图」给新位置也记一份（按 MD5 记的不用）。旧位置那份留着，撤销移动后还用得上。</summary>
        private static void CopyPhExceptions(List<KeyValuePair<string, string>> paths)
        {
            var old = _config.ph_exceptions;
            if (old == null || old.Count == 0) return;
            var have = new HashSet<string>(old, StringComparer.Ordinal);
            var add = paths.Where(m => have.Contains("p:" + m.Key.ToLowerInvariant())).Select(m => "p:" + m.Value.ToLowerInvariant()).Where(have.Add).ToList();
            if (add.Count == 0) return;
            _config.ph_exceptions = old.Concat(add).ToList();
            SaveConfig();
            RebuildPhRules();
        }

        // ---------- 后台读参数（prm 表） ----------
        private static readonly object _prmLock = new object();
        private static readonly object _prmRunLock = new object();
        private static Dictionary<long, PhParams> _prmIndex;           // 键的指纹 → 参数
        private static readonly List<KeyValuePair<string, string>> _prmPending = new List<KeyValuePair<string, string>>();
        private static int _prmToken;
        private static volatile bool _prmRunning;
        private static int _prmDone, _prmTotal;

        private static Dictionary<string, object> PhParamsStatus()
        {
            return new Dictionary<string, object> { { "done", _prmDone }, { "total", _prmTotal }, { "running", _prmRunning } };
        }

        private static string PrmField(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }
        private static string PrmNum(double d) { return double.IsNaN(d) ? "" : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture); }

        private static void EnsurePrmIndexLoadedLocked()
        {
            if (_prmIndex != null) return;
            var d = new Dictionary<long, PhParams>();
            LoadKv("prm", "val", (key, val) =>
            {
                var f = (key + "\t" + val).Split('\t');
                if (f.Length < 10 || f[0].Length == 0) return;
                var p = new PhParams { Seed = f[7], Sampler = f[8], Software = f[9], Gen = PrmGenFrom(f), GenOld = PrmGenIsOld(f) };
                int n; double x;
                if (int.TryParse(f[1], out n)) p.W = n;
                if (int.TryParse(f[2], out n)) p.H = n;
                if (int.TryParse(f[3], out n)) p.AW = n;
                if (int.TryParse(f[4], out n)) p.AH = n;
                if (double.TryParse(f[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) p.Steps = x;
                if (double.TryParse(f[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) p.Cfg = x;
                d[TextKey(key)] = p;
            });
            _prmIndex = d;
        }

        private static void PrmRemember(string key, PhParams p)
        {
            lock (_prmLock)
            {
                EnsurePrmIndexLoadedLocked();
                _prmIndex[TextKey(key)] = p;
                _prmPending.Add(new KeyValuePair<string, string>(key, string.Join("\t", new[] { p.W >= 0 ? p.W.ToString() : "", p.H >= 0 ? p.H.ToString() : "", p.AW >= 0 ? p.AW.ToString() : "", p.AH >= 0 ? p.AH.ToString() : "",
                    PrmNum(p.Steps), PrmNum(p.Cfg), PrmField(p.Seed), PrmField(p.Sampler), PrmField(p.Software), PrmGenText(p.Gen) })));
                if (_prmPending.Count >= 300) FlushPrmLocked();
            }
        }

        private static void FlushPrmLocked() { FlushBatch(_prmPending, "写入图片参数索引", (db, x) => PutKvIn(db, "prm", "val", TextKey(x.Key), x.Key, x.Value)); }

        private static void FlushPrmIndex() { lock (_prmLock) { FlushPrmLocked(); } FlushPhSaved(); }
        private static void CancelPrmIndex() { Interlocked.Increment(ref _prmToken); }

        /// <summary>扫描完 / 切回图库 / 收录新图后调用：等 delayMs 再在后台读还没读过参数的带元数据的图。</summary>
        private static void SchedulePrmIndex(int delayMs)
        {
            int my = Interlocked.Increment(ref _prmToken);
            var th = new Thread(delegate ()
            {
                try { Thread.Sleep(delayMs); RunPrmIndex(my); }
                catch (Exception ex) { LogError("读取图片参数", ex); _prmRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "PhParams" };
            th.Start();
        }

        private static int _prmNewWaiting; // 1 = 已经有一遍排着队
        /// <summary>收到新图：和动图识别一样，排着队的那一遍不往后推（见 ScheduleAnimIndexForNew）。</summary>
        private static void SchedulePrmIndexForNew(int delayMs)
        {
            if (Interlocked.Exchange(ref _prmNewWaiting, 1) == 1) return;
            var th = new Thread(delegate ()
            {
                try { Thread.Sleep(delayMs); Interlocked.Exchange(ref _prmNewWaiting, 0); RunPrmIndex(Interlocked.Increment(ref _prmToken)); }
                catch (Exception ex) { LogError("读取图片参数", ex); _prmRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "PhParams" };
            th.Start();
        }

        private static void RunPrmIndex(int my)
        {
            lock (_prmRunLock)
            {
                if (my != _prmToken) return;
                List<ImageRecord> recs;
                lock (_stateLock)
                {
                    if (_scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    recs = _records.Where(r => r.source != "none").ToList();
                }
                var todo = new List<ImageRecord>();
                var known = new HashSet<string>(StringComparer.Ordinal);
                bool attached = false;
                lock (_prmLock)
                {
                    EnsurePrmIndexLoadedLocked();
                    foreach (var r in recs)
                    {
                        PhParams p; string key = AnimKey(r);
                        if (r.source == "novelai") known.Add(key);
                        if (_prmIndex.TryGetValue(TextKey(key), out p)) { if (r.prm != p) { r.prm = p; r.phVer = 0; attached = true; } if ((p.Gen == null || p.GenOld) && r.source == "novelai") todo.Add(r); } // 以前读的没有「生成方式」这一栏：再读一次
                        else { if (r.prm != null) { r.prm = null; r.phVer = 0; } todo.Add(r); }
                    }
                    // 自己没有参数、借别的图库里那份参数的图：那一份也要读出生成方式
                    foreach (var r in OutsideTwins(known))
                    {
                        PhParams p;
                        if (!_prmIndex.TryGetValue(TextKey(AnimKey(r)), out p) || p.Gen == null || p.GenOld) { todo.Add(r); recs.Add(r); }
                    }
                }
                _prmTotal = recs.Count; _prmDone = recs.Count - todo.Count;
                if (attached) { Interlocked.Increment(ref _prmStatVer); Interlocked.Increment(ref _genVer); }
                if (todo.Count == 0) return;
                _prmRunning = true;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long lastBump = 0; int readNow = 0, next = -1, newParams = 0;
                try
                {
                    todo.Sort((a, b) => b.mtime.CompareTo(a.mtime)); // 最新的先读
                    bool logIt = todo.Count >= 20;
                    if (logIt) LogInfo("图片参数：开始在后台读取 " + todo.Count + " 张图的参数和生成方式（已读 " + _prmDone + " 张）");
                    ThreadStart work = delegate
                    {
                        while (my == _prmToken && _running)
                        {
                            int i = Interlocked.Increment(ref next);
                            if (i >= todo.Count) break;
                            bool scanning; lock (_stateLock) { scanning = _scanning; }
                            if (scanning) break;
                            var r = todo[i];
                            PhParams p, had = r.prm;
                            if (DiskBadSkip(r.path, true)) continue; // 在硬盘坏点上：不再读
                            try
                            {
                                var det = BuildPromptDetail(r);
                                if (DiskBadSkip(r.path, true)) continue; // 刚才读参数时碰到坏点了：不能把「什么都没有」记下来
                                int aw, ah;
                                if (!TryReadImageDims(r.path, out aw, out ah))
                                {
                                    using (new FileStream(r.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { } // 尺寸读不出来：先看是不是文件根本打不开（硬盘断开了、正被占用），是的话在这里出错跳过。上面读参数时打不开不会报错，会把「什么都没有」记下来，以后都不再读
                                    aw = -1; ah = -1;
                                }
                                p = PhParamsFromDet(det, aw, ah);
                            }
                            catch (Exception) { continue; } // 被占用 / 没了：下次再读
                            r.prm = p; r.phVer = 0; // 只有这一张要重新判断过滤规则
                            PrmRemember(AnimKey(r), p);
                            Interlocked.Increment(ref _prmDone);
                            Interlocked.Increment(ref readNow);
                            if (had == null) Interlocked.Increment(ref newParams);
                            // 隔几秒通知一次：过滤规则重新判断（只有参数是新读出来的才需要）、生成方式的张数重新数
                            long now = sw.ElapsedMilliseconds, last = Interlocked.Read(ref lastBump);
                            if (now - last > 3000 && Interlocked.CompareExchange(ref lastBump, now, last) == last)
                            {
                                if (Interlocked.Exchange(ref newParams, 0) > 0) Interlocked.Increment(ref _prmStatVer);
                                Interlocked.Increment(ref _genVer);
                            }
                            if ((i & 31) == 31) Thread.Sleep(2);
                        }
                    };
                    // 同时读几张（最低优先级，不影响翻页）；新图监控每次只有一两张，用一个线程就够
                    var ths = new List<Thread>();
                    for (int k = todo.Count >= 20 ? Math.Min(3, Math.Max(1, Environment.ProcessorCount / 4)) : 1; k > 1; k--)
                    {
                        var t = new Thread(delegate () { try { work(); } catch (Exception ex) { LogError("读取图片参数", ex); } }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "PhParams" + k };
                        t.Start(); ths.Add(t);
                    }
                    work();
                    foreach (var t in ths) t.Join();
                    if (logIt) LogInfo("图片参数：这次读了 " + readNow + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (readNow < todo.Count ? "（中途停下，之后接着读）" : ""));
                }
                finally
                {
                    FlushPrmIndex();
                    _prmRunning = false;
                    if (newParams > 0) Interlocked.Increment(ref _prmStatVer);
                    if (readNow > 0) SameViewChanged(); // 借哪一份的参数要看它是不是占位元数据
                    Interlocked.Increment(ref _genVer);
                }
            }
        }

        // ---------- NAI 生成方式（图生图 / 放大增强 / 局部重绘 / 精准参考 / Vibe，识别见 PromptDetail.cs FillNaiGens） ----------
        private static int _genVer;

        /// <summary>生成方式的代号；null = 还没读到，空 = 普通文生图 / 不是 NAI。传进来的要是 MetaOf 之后的记录。</summary>
        private static string NaiGenOf(ImageRecord m)
        {
            if (m == null || m.source != "novelai") return "";
            var p = m.prm;
            if (p == null || p.Gen == null) p = PrmLookup(AnimKey(m));
            return p != null ? p.Gen : null;
        }

        /// <summary>借参数时用到的、不在 known 里（别的图库里）的 NAI 图。</summary>
        private static List<ImageRecord> OutsideTwins(HashSet<string> known)
        {
            var res = new List<ImageRecord>(); var v = _sameView;
            if (v == null || v.Groups == 0) return res;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in v.ByMd5.Values.Concat(v.ByPath.Values))
            {
                if (g.Twin == null || g.Twin.source != "novelai") continue;
                string key = AnimKey(g.Twin);
                if (!known.Contains(key) && seen.Add(key)) res.Add(g.Twin);
            }
            return res;
        }

        private static List<ImageRecord> _genBase;      // 要数生成方式的图（换算成带参数的那份），跟着 _phStatsKey 走
        private static string _genStatsKey = "";
        private static void AddGenStats(Dictionary<string, int> res)
        {
            var n = new int[GenCodes.Length];
            foreach (var m in _genBase)
            {
                string g = NaiGenOf(m);
                if (string.IsNullOrEmpty(g)) continue;
                for (int i = 0; i < n.Length; i++) if (g.IndexOf(GenCodes[i]) >= 0) n[i]++;
            }
            for (int i = 0; i < n.Length; i++) res[GenSourceName(GenCodes[i])] = n[i];
        }
    }
}
