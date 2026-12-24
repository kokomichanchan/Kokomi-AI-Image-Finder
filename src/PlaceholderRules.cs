using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 过滤图：识别「占位元数据」（2026-12，用户要求）===
    // 有人用工具把原来的元数据删掉，再写一堆占位内容（👻👻👻、模型名 Cleaned、19irl, 5olo、尺寸 0×0……），看起来带元数据，其实没有。
    // 用户可以自己写规则（黑名单）：一条规则 = 若干条件，全部满足才算命中；多条规则之间任一命中即算。命中的图归到「过滤图」。
    // 这个文件只有规则本身和判断逻辑，不碰文件和界面：电脑版（PlaceholderFilter.cs）和安卓版共用。

    /// <summary>一个条件：字段 + 比较方式 + 值（「任一行」类的比较方式，值里每行一个）。</summary>
    public class PhCondition
    {
        public string field = "";
        public string op = "";
        public string value = "";
    }

    /// <summary>一条规则：名字、开关、条件（全部满足才算命中）。</summary>
    public class PhRule
    {
        public string id = "";
        public string name = "";
        public bool enabled = true;
        public List<PhCondition> conditions = new List<PhCondition>();
    }

    /// <summary>从元数据里读出的参数（读不到的项：数字为 -1 / NaN，文字为 null）。</summary>
    public class PhParams
    {
        public int W = -1, H = -1;           // 元数据里写的尺寸
        public int AW = -1, AH = -1;         // 图片实际像素
        public double Steps = double.NaN, Cfg = double.NaN;
        public string Seed, Sampler, Software;
        public bool GenOld;                  // 以前读的，还不认 Takoma：代号先照用，后台再读一次
        public string Gen;                   // NAI 生成方式的代号（PromptDetail.cs FillNaiGens，k = Takoma 出的图）；null = 还没读过，空 = 普通文生图 / 不是 NAI
    }

    internal static partial class Program
    {
        // 字段 → 允许的比较方式（网页的规则编辑窗口用同一份定义）
        private static readonly Dictionary<string, string[]> PhFieldOps = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "source", new[] { "eq" } },
            { "model", new[] { "eq_any", "contains_any", "empty", "regex" } },
            { "positive", new[] { "eq_any", "contains_any", "symbols_only", "empty", "regex" } },
            { "negative", new[] { "empty", "contains_any" } },
            { "pos_tags", new[] { "lt", "eq" } },
            { "pos_chars", new[] { "lt" } },
            { "all_chars", new[] { "lt" } },
            { "chars", new[] { "eq", "lt" } },
            { "size", new[] { "zero", "min_lt", "mismatch" } },
            { "steps", new[] { "eq", "lt" } },
            { "cfg", new[] { "eq", "lt" } },
            { "seed", new[] { "eq_any" } },
            { "software", new[] { "eq_any", "contains_any", "not_any", "empty" } },
            { "sampler", new[] { "eq_any", "empty" } },
        };
        // 这些字段要先从图片里读出参数（后台慢慢读）才能判断
        private static readonly HashSet<string> PhParamFields = new HashSet<string>(StringComparer.Ordinal) { "size", "steps", "cfg", "seed", "software", "sampler" };
        private static readonly HashSet<string> PhNoValueOps = new HashSet<string>(StringComparer.Ordinal) { "empty", "symbols_only", "zero", "mismatch" };

        /// <summary>内置的默认规则（按用户图库里实际出现的占位方式定的，可改、可删、可一键恢复）。</summary>
        internal static List<PhRule> DefaultPhRules()
        {
            Func<string, string, string, PhCondition> c = (f, o, v) => new PhCondition { field = f, op = o, value = v };
            return new List<PhRule>
            {
                new PhRule { id = "d-cleaned", name = "Cleaned 占位", conditions = { c("model", "eq_any", "Cleaned") } },
                new PhRule { id = "d-emoji", name = "正向只有 emoji / 符号", conditions = { c("positive", "symbols_only", "") } },
                new PhRule { id = "d-phrase", name = "占位短语", conditions = { c("positive", "eq_any", "There's nothing here\nnothing\nnope\n19irl, 5olo\nfuckfuckfuck") } },
                new PhRule { id = "d-noversion", name = "模型只写 NovelAI + 种子 0", conditions = { c("source", "eq", "novelai"), c("model", "eq_any", "NovelAI"), c("seed", "eq_any", "0") } },
                new PhRule { id = "d-zero", name = "参数尺寸为 0", conditions = { c("size", "zero", "") } },
                new PhRule { id = "d-empty", name = "NAI 图没有任何提示词", conditions = { c("source", "eq", "novelai"), c("all_chars", "lt", "1"), c("negative", "empty", "") } },
                new PhRule { id = "d-software", name = "不是生图软件", conditions = { c("software", "eq_any", "图片管理器") } },
            };
        }

        // 个数 / 字数这类整数字段：以前有过「不超过 N」（le），和「少于 N+1」是一回事，已去掉；旧规则里的 le 载入时换成 lt
        private static readonly HashSet<string> PhIntFields = new HashSet<string>(StringComparer.Ordinal) { "pos_tags", "pos_chars", "all_chars", "chars" };

        /// <summary>把旧写法换成现在的写法（目前只有「不超过 N」→「少于 N+1」）。返回是否改动过。</summary>
        internal static bool NormalizePhCondition(PhCondition c)
        {
            if (c == null || c.op != "le" || !PhIntFields.Contains(c.field ?? "")) return false;
            double d;
            if (!double.TryParse((c.value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return false;
            c.op = "lt";
            c.value = ((long)Math.Floor(d) + 1).ToString(CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>规则里有没有要读参数的条件。</summary>
        internal static bool PhRuleNeedsParams(PhRule r)
        {
            return r != null && r.conditions != null && r.conditions.Any(x => x != null && PhParamFields.Contains(x.field ?? ""));
        }

        /// <summary>检查一条规则是否写对了；返回错误说明，没问题返回 null。</summary>
        internal static string ValidatePhRule(PhRule r)
        {
            if (r == null) return "规则是空的";
            if (string.IsNullOrWhiteSpace(r.name)) return "规则没有名字";
            if (r.name.Length > 60) return "规则名字太长（最多 60 个字）";
            if (r.conditions == null || r.conditions.Count == 0) return "「" + r.name + "」还没有条件";
            if (r.conditions.Count > 20) return "「" + r.name + "」条件太多（最多 20 个）";
            foreach (var c in r.conditions)
            {
                string[] ops;
                if (c == null || !PhFieldOps.TryGetValue(c.field ?? "", out ops)) return "「" + r.name + "」里有不认识的条件";
                if (Array.IndexOf(ops, c.op ?? "") < 0) return "「" + r.name + "」里有不认识的比较方式";
                string v = c.value ?? "";
                if (v.Length > 20000) return "「" + r.name + "」里的内容太长";
                if (PhNoValueOps.Contains(c.op)) continue;
                if (v.Trim().Length == 0) return "「" + r.name + "」里有条件没填内容";
                if (c.field == "source")
                {
                    if (v.Trim() != "novelai" && v.Trim() != "comfyui" && v.Trim() != "other_ai") return "「" + r.name + "」里的来源不对";
                    continue;
                }
                if (c.op == "lt" || c.op == "le" || c.op == "eq" || c.op == "min_lt")
                {
                    double d; if (!double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return "「" + r.name + "」里「" + v.Trim() + "」不是数字";
                }
                if (c.op == "regex")
                {
                    try { new Regex(v, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)); }
                    catch (ArgumentException) { return "「" + r.name + "」里的正则写错了"; }
                }
            }
            return null;
        }

        // ---------- 编译后的规则（判断时不再重复解析每行的值） ----------
        internal sealed class PhCompiledCondition
        {
            public string Field, Op;
            public HashSet<string> EqSet;          // eq_any / not_any（已归一化）
            public List<string> ContainsList;      // contains_any（小写）
            public double Num = double.NaN;
            public Regex Re;                       // null = 太慢，已经不试了
            public int Ran, Slow;                  // 正则试了几张图、其中几张超时
            public string Raw;
        }

        internal sealed class PhCompiledRule
        {
            public string Id, Name;
            public List<PhCompiledCondition> Conds = new List<PhCompiledCondition>();
            public bool NeedsParams;
        }

        // 太慢的正则（嵌套重复之类，一张图要试到 0.1 秒超时）：几万张图会卡好几分钟，超时多了就不再试，规则窗口里提示改简单一点。只记在这次运行里
        private static readonly HashSet<string> _phSlowRe = new HashSet<string>(StringComparer.Ordinal);
        private static bool PhSlowRe(string re) { lock (_phSlowRe) return _phSlowRe.Contains(re ?? ""); }
        internal static bool PhRuleTooSlow(PhRule r) { return r != null && r.conditions != null && r.conditions.Any(c => c != null && c.op == "regex" && PhSlowRe(c.value)); }

        internal static PhCompiledRule CompilePhRule(PhRule r)
        {
            if (ValidatePhRule(r) != null) return null;
            var cr = new PhCompiledRule { Id = r.id ?? "", Name = r.name.Trim(), NeedsParams = PhRuleNeedsParams(r) };
            foreach (var c in r.conditions)
            {
                var cc = new PhCompiledCondition { Field = c.field, Op = c.op, Raw = c.value ?? "" };
                string[] lines = (c.value ?? "").Replace("\r", "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (c.op == "eq_any" || c.op == "not_any")
                    cc.EqSet = new HashSet<string>(lines.Select(x => c.field == "seed" ? x : NormPh(x)), StringComparer.Ordinal);
                else if (c.op == "contains_any") cc.ContainsList = lines.Select(x => NormQuotes(x.ToLowerInvariant())).ToList();
                else if (c.op == "regex") cc.Re = PhSlowRe(c.value) ? null : new Regex(c.value ?? "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                else if (!PhNoValueOps.Contains(c.op) && c.field != "source") double.TryParse((c.value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cc.Num);
                cr.Conds.Add(cc);
            }
            return cr;
        }

        internal static List<PhCompiledRule> CompilePhRules(IEnumerable<PhRule> rules)
        {
            var list = new List<PhCompiledRule>();
            if (rules != null) foreach (var r in rules) if (r != null && r.enabled) { var cr = CompilePhRule(r); if (cr != null) list.Add(cr); }
            return list;
        }

        /// <summary>弯引号 / 撇号统一成直的（’ ‘ ′ → '，“ ” ″ → "）：There’s nothing here 和 There's nothing here 算一样（v1.46）。</summary>
        internal static string NormQuotes(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            return s.Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u2032', '\'').Replace('\uFF07', '\'')
                    .Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u2033', '"').Replace('\uFF02', '"');
        }

        /// <summary>「等于」比较用：不分大小写、合并空白、引号统一、去掉首尾空格和末尾的省略号 / 感叹号等标点。</summary>
        internal static string NormPh(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool space = false;
            foreach (char ch in NormQuotes(s).Trim())
            {
                char c = ch == '　' ? ' ' : ch;
                if (char.IsWhiteSpace(c)) { if (!space) sb.Append(' '); space = true; continue; }
                space = false; sb.Append(char.ToLowerInvariant(c));
            }
            string t = sb.ToString().Trim();
            string u = t.TrimEnd(' ', '.', '。', '…', '!', '！', '?', '？', ',', '，', '、', '~', '～', ';', '；').Trim();
            return u.Length > 0 ? u : t; // 整句都是标点（...）：照原样比，不然会和空的对上
        }

        /// <summary>判断要用的一张图的信息（提示词按缓存里的写法拆成正向 / 负向 / 角色词）。</summary>
        internal sealed class PhInput
        {
            public string Source = "none", Model = "", Positive = "", Negative = "";
            public string Extra = ""; // 主提示词以外、图里另外写着的正向文字（Description / prompt 和主提示词不一样时才有），只有「包含」会看它
            public int Characters, Tags, PosChars, AllChars; // AllChars = 正向 + 所有角色正向提示词的字数（不算负向）
            public PhParams Params;
        }

        private static readonly Regex PhCharLineRe = new Regex(@"^\[角色\d+( 负向)?\]", RegexOptions.Compiled);
        private static readonly Regex PhWeightRe = new Regex(@"-?\d+(?:\.\d+)?::|::|[{}\[\]()]|:\s*-?\d+(?:\.\d+)?\s*$", RegexOptions.Compiled);

        /// <summary>
        /// 按缓存提示词的格式拆开：开头可能有「[隐写识别]」；「[UC] 」= 负向；「[角色N] 」= 角色词（「[角色N 负向] 」不算）；其余是正向。
        /// 有「[主提示词] 」时正向就是它（和右栏显示的一致），前面的文字放进 Extra。
        /// 每段可能有好几行，没有标记的行属于上一段（以前多行负向的第二行起会被当成正向，v1.47 改正）。
        /// A1111：「Negative prompt:」起是负向，「Steps: 」起是参数，都不算正向。
        /// </summary>
        internal static PhInput BuildPhInput(string source, string model, string prompt, PhParams prm)
        {
            var inp = new PhInput { Source = source ?? "none", Model = model ?? "", Params = prm };
            string text = prompt ?? "";
            if (text.StartsWith("[隐写识别]", StringComparison.Ordinal)) text = text.Substring("[隐写识别]".Length);
            var pos = new StringBuilder(); var neg = new StringBuilder(); var main = new StringBuilder();
            const int SecPos = 0, SecNeg = 1, SecChar = 2, SecSkip = 3, SecMain = 4;
            int sec = SecPos;
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.TrimEnd('\r');
                if (l.StartsWith("[UC]", StringComparison.Ordinal)) { sec = SecNeg; l = l.Substring(4).Trim(); }
                else if (l.Length > 0 && l[0] == '[' && PhCharLineRe.IsMatch(l))
                {
                    int close = l.IndexOf(']');
                    sec = l.Substring(0, close).IndexOf("负向", StringComparison.Ordinal) < 0 ? SecChar : SecSkip;
                    if (sec == SecChar) inp.Characters++;
                    l = l.Substring(close + 1);
                }
                else if (l.StartsWith("[主提示词]", StringComparison.Ordinal)) { sec = SecMain; l = l.Substring(6).Trim(); }
                else if (l.StartsWith("Negative prompt:", StringComparison.Ordinal)) { sec = SecNeg; l = l.Substring(16).Trim(); }
                else if (l.StartsWith("Steps: ", StringComparison.Ordinal)) sec = SecSkip;
                if (sec == SecNeg) neg.Append(l).Append('\n');
                else if (sec == SecMain) main.Append(l).Append('\n');
                else if (sec == SecChar) inp.AllChars += PhCountChars(l);
                else if (sec == SecPos && l.Trim() != "---") pos.Append(l).Append('\n'); // --- = ComfyUI 没追踪到时的分隔线
            }
            inp.Positive = main.Length > 0 ? main.ToString().Trim() : pos.ToString().Trim();
            if (main.Length > 0) inp.Extra = pos.ToString().Trim();
            inp.Negative = neg.ToString().Trim();
            int tags = 0;
            foreach (string t in inp.Positive.Split(new[] { ',', '，', '\n', '、' }, StringSplitOptions.None))
                if (PhHasWord(t) || PhWeightRe.Replace(t, "").Trim().Length > 0) tags++;
            inp.Tags = tags;
            inp.PosChars = PhCountChars(inp.Positive);
            inp.AllChars += inp.PosChars;
            return inp;
        }

        /// <summary>有字母 / 汉字就肯定算一个标签：权重写法里只有数字、冒号和括号，去不掉它。绝大多数标签在这里就判完了，不用跑正则（几万张图时差好几倍）。</summary>
        private static bool PhHasWord(string t)
        {
            for (int i = 0; i < t.Length; i++) if (char.IsLetter(t[i])) return true;
            return false;
        }

        /// <summary>字数：不算空白，emoji 这类两个编码单元的字算一个。</summary>
        private static int PhCountChars(string s)
        {
            int n = 0;
            if (s == null) return 0;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (char.IsWhiteSpace(ch) || char.IsLowSurrogate(ch)) continue;
                n++;
            }
            return n;
        }

        /// <summary>依次看每条规则，返回第一条命中的规则名；都没命中返回 null。</summary>
        internal static string MatchPhRules(List<PhCompiledRule> rules, PhInput inp)
        {
            if (rules == null || inp == null || inp.Source == "none") return null;
            foreach (var r in rules) if (MatchPhRule(r, inp)) return r.Name;
            return null;
        }

        internal static bool MatchPhRule(PhCompiledRule r, PhInput inp)
        {
            if (r == null || r.Conds.Count == 0 || inp == null || inp.Source == "none") return false;
            foreach (var c in r.Conds) if (!MatchPhCondition(c, inp)) return false;
            return true;
        }

        private static bool PhTextHit(PhCompiledCondition c, string text)
        {
            text = text ?? "";
            switch (c.Op)
            {
                case "eq_any":
                    if (c.EqSet == null) return false;
                    if (c.EqSet.Contains(NormPh(text))) return true;
                    // 同一句占位词在图里的几栏写法略有不同时，缓存里会是好几行：每一行都等于规则里的某一行也算
                    if (text.IndexOf('\n') < 0) return false;
                    bool anyLine = false;
                    foreach (string ln in text.Split('\n')) { if (ln.Trim().Length == 0) continue; if (!c.EqSet.Contains(NormPh(ln))) return false; anyLine = true; }
                    return anyLine;
                case "not_any": return c.EqSet != null && !c.EqSet.Contains(NormPh(text));
                case "contains_any": { string low = NormQuotes(text.ToLowerInvariant()); return c.ContainsList != null && c.ContainsList.Any(x => low.IndexOf(x, StringComparison.Ordinal) >= 0); }
                case "empty": return text.Trim().Length == 0;
                case "regex":
                    var re = c.Re; if (re == null) return false;
                    try { System.Threading.Interlocked.Increment(ref c.Ran); return re.IsMatch(text); }
                    catch (RegexMatchTimeoutException)
                    {
                        // 满 20 次、并且占了试过的五分之一以上才算太慢：几万张图里偶尔几条特别长的提示词超时是正常的
                        if (System.Threading.Interlocked.Increment(ref c.Slow) >= 20 && c.Slow * 5 > c.Ran) { c.Re = null; lock (_phSlowRe) _phSlowRe.Add(c.Raw); }
                        return false;
                    }
            }
            return false;
        }

        private static bool PhNumHit(PhCompiledCondition c, double v)
        {
            if (double.IsNaN(v) || double.IsNaN(c.Num)) return false;
            switch (c.Op)
            {
                case "lt": return v < c.Num;
                case "le": return v <= c.Num;
                case "eq": return Math.Abs(v - c.Num) < 1e-9;
            }
            return false;
        }

        private static bool MatchPhCondition(PhCompiledCondition c, PhInput inp)
        {
            var p = inp.Params;
            switch (c.Field)
            {
                case "source": return string.Equals(inp.Source, (c.Raw ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                case "model": return PhTextHit(c, inp.Model);
                case "positive":
                    if (c.Op == "symbols_only")
                    {
                        string t = inp.Positive;
                        if (t.Length == 0) return false;
                        foreach (char ch in t) if (char.IsLetterOrDigit(ch)) return false;
                        return true;
                    }
                    return PhTextHit(c, inp.Positive) || (c.Op == "contains_any" && inp.Extra.Length > 0 && PhTextHit(c, inp.Extra));
                case "negative": return PhTextHit(c, inp.Negative);
                case "pos_tags": return PhNumHit(c, inp.Tags);
                case "pos_chars": return PhNumHit(c, inp.PosChars);
                case "all_chars": return PhNumHit(c, inp.AllChars);
                case "chars": return PhNumHit(c, inp.Characters);
                case "size":
                    if (p == null) return false;
                    if (c.Op == "zero") return p.W == 0 || p.H == 0;
                    if (c.Op == "min_lt") return p.W >= 0 && p.H >= 0 && !double.IsNaN(c.Num) && Math.Min(p.W, p.H) < c.Num;
                    if (c.Op == "mismatch")
                    {
                        if (p.W <= 0 || p.H <= 0 || p.AW <= 0 || p.AH <= 0) return false;
                        double a = (double)p.W / p.H, b = (double)p.AW / p.AH;
                        return Math.Abs(a - b) / b > 0.02; // 宽高比差 2% 以上（放大 / 缩小过的图比例不变，不算）
                    }
                    return false;
                case "steps": return p != null && PhNumHit(c, p.Steps);
                case "cfg": return p != null && PhNumHit(c, p.Cfg);
                case "seed": return p != null && p.Seed != null && c.EqSet != null && c.EqSet.Contains(p.Seed.Trim());
                case "software": return p != null && p.Software != null && PhTextHit(c, p.Software);
                case "sampler": return p != null && p.Sampler != null && PhTextHit(c, p.Sampler);
            }
            return false;
        }

        private static readonly Regex PhSizeRe = new Regex(@"(\d+)\s*[x×X*]\s*(\d+)", RegexOptions.Compiled);

        /// <summary>从提示词详情的参数表（[名称, 值] 列表，和右栏显示的一样）里取出规则要用的参数。</summary>
        /// <summary>BuildPromptDetail 的结果 → 参数 + NAI 生成方式。</summary>
        internal static PhParams PhParamsFromDet(Dictionary<string, object> det, int actualW, int actualH)
        {
            var p = PhParamsFromDetail(det != null && det.ContainsKey("params") ? det["params"] as IEnumerable<object[]> : null, actualW, actualH);
            p.Gen = det != null && det.ContainsKey("gen") ? det["gen"] as string ?? "" : "";
            return p;
        }
        /// <summary>索引文件里怎么写：没用到任何一种写「-」，好和以前没有这一栏的旧记录区分开。前面的 2 = 会认 Takoma 的版本读的；以后再加新代号就换成 3，旧的会自动重读。</summary>
        internal const string PrmGenVer = "2";
        internal static string PrmGenText(string gen) { return PrmGenVer + (string.IsNullOrEmpty(gen) ? "-" : gen); }
        internal static bool PrmGenIsOld(string[] f) { return f.Length < 11 || !f[10].StartsWith(PrmGenVer, StringComparison.Ordinal); }
        internal static string PrmGenFrom(string[] f)
        {
            if (f.Length < 11) return null;
            string g = f[10].TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            return g == "-" ? "" : g;
        }

        // 来源下拉里的分类和代号：nai_i 图生图 / nai_e 放大增强 / nai_m 局部重绘 / nai_r 精准参考 / nai_v Vibe / takoma（电脑和手机共用）
        internal const string GenCodes = "iemrvk";
        internal static string GenSourceName(char code) { return code == 'k' ? "takoma" : "nai_" + code; }
        /// <summary>来源是上面这几类时返回代号，不是返回 '\0'。</summary>
        internal static char GenCodeOf(string source)
        {
            if (source == "takoma") return 'k';
            return source != null && source.Length == 5 && source[4] != 'k' && source.StartsWith("nai_", StringComparison.Ordinal) && GenCodes.IndexOf(source[4]) >= 0 ? source[4] : '\0';
        }

        internal static PhParams PhParamsFromDetail(IEnumerable<object[]> rows, int actualW, int actualH)
        {
            var p = new PhParams { AW = actualW, AH = actualH, Seed = "", Sampler = "", Software = "" };
            if (rows == null) return p;
            foreach (var row in rows)
            {
                if (row == null || row.Length < 2) continue;
                string k = Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? "", v = (Convert.ToString(row[1], CultureInfo.InvariantCulture) ?? "").Trim();
                double d;
                switch (k)
                {
                    case "尺寸":
                        { var m = PhSizeRe.Match(v); if (m.Success) { int w, h; if (int.TryParse(m.Groups[1].Value, out w)) p.W = w; if (int.TryParse(m.Groups[2].Value, out h)) p.H = h; } }
                        break;
                    case "步数": if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) p.Steps = d; break;
                    case "CFG (scale)":
                    case "CFG": if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) p.Cfg = d; break;
                    case "种子": p.Seed = v; break;
                    case "采样器": p.Sampler = v; break;
                    case "软件": p.Software = v; break;
                }
            }
            return p;
        }
    }
}
