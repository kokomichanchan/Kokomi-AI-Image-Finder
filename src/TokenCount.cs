using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 提示词 token 数（公开 v1.0 之后，2026-12-03）===
    // 右侧提示词区每一段（正向 / 负向 / 每个 NAI 角色的正向和负向）旁边显示「N tok」。
    // · NovelAI V4 / V4.5 / V5、FLUX：T5 v1.1 分词（SentencePiece Unigram，32100 个词片）。上限见 NaiTokenLimit（V4/V4.5 512 合计，V5 Full 1471 / Curated 703）。
    // · 其它（NovelAI V3、SD / SDXL / Illustrious / Pony / NoobAI 等）：CLIP BPE 分词，每 75 个一段。
    // · 先去掉权重写法再数：NAI 的 {} [] 1.2:: ::，A1111 / ComfyUI 的 (词:1.2) ( ) [ ] <lora:…> BREAK。
    // 分词表来自 ComfyUI 自带的 sd1_tokenizer / t5_tokenizer（CLIP 为 MIT、T5 为 Apache-2.0，见 assets\tokenizer\来源与许可.txt），压缩后嵌进 exe。
    // 只计数，不含开头 / 结尾的特殊 token。T5 的规范化用 NFKC 近似 SentencePiece 的 nmt_nfkc，普通英文标签和中文结果一致。
    internal static partial class Program
    {
        private static readonly object _tokLock = new object();
        private static Dictionary<string, int> _clipRanks;          // "a b" → 合并顺序
        private static char[] _clipByteChars;                         // bytes_to_unicode
        private static readonly Dictionary<string, int> _clipCache = new Dictionary<string, int>(StringComparer.Ordinal);
        private static Dictionary<string, float> _t5Vocab;
        private static int _t5MaxLen;
        private static float _t5UnkScore;
        private static readonly Dictionary<string, int> _t5Cache = new Dictionary<string, int>(StringComparer.Ordinal);

        private static readonly Regex ClipWordRe = new Regex(@"<\|startoftext\|>|<\|endoftext\|>|'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+", RegexOptions.Compiled);
        private static readonly Regex NaiWeightRe = new Regex(@"-?\d+(?:\.\d+)?::", RegexOptions.Compiled);
        private static readonly Regex SdExtraNetRe = new Regex(@"<(?:lora|lyco|hypernet|lycoris)\s*:[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SdWeightRe = new Regex(@":\s*-?\d+(?:\.\d+)?\s*(?=\))", RegexOptions.Compiled);
        private static readonly Regex SdBreakRe = new Regex(@"\bBREAK\b", RegexOptions.Compiled);
        private static readonly Regex MultiSpaceRe = new Regex(@"\s+", RegexOptions.Compiled);

        private static StreamReader OpenGzResource(string name)
        {
            var s = typeof(Program).Assembly.GetManifestResourceStream(name);
            if (s == null) throw new FileNotFoundException("缺少内嵌资源 " + name);
            return new StreamReader(new GZipStream(s, CompressionMode.Decompress), Encoding.UTF8);
        }

        private static void EnsureClipLoadedLocked()
        {
            if (_clipRanks != null) return;
            var ranks = new Dictionary<string, int>(50000, StringComparer.Ordinal);
            using (var r = OpenGzResource("TiefseeFilterApp.tok.clip_merges.gz"))
            {
                string line; int i = 0;
                while ((line = r.ReadLine()) != null) { if (line.Length == 0) continue; if (!ranks.ContainsKey(line)) ranks[line] = i; i++; }
            }
            // bytes_to_unicode（同 OpenAI CLIP / GPT-2）：可打印字节映射到自身，其余映射到 256 以后的字符
            var map = new char[256];
            var used = new bool[256];
            for (int b = '!'; b <= '~'; b++) { map[b] = (char)b; used[b] = true; }
            for (int b = 0xA1; b <= 0xAC; b++) { map[b] = (char)b; used[b] = true; }
            for (int b = 0xAE; b <= 0xFF; b++) { map[b] = (char)b; used[b] = true; }
            int n = 0;
            for (int b = 0; b < 256; b++) if (!used[b]) { map[b] = (char)(256 + n); n++; }
            _clipByteChars = map; _clipRanks = ranks;
        }

        private static void EnsureT5LoadedLocked()
        {
            if (_t5Vocab != null) return;
            var voc = new Dictionary<string, float>(33000, StringComparer.Ordinal);
            float min = 0; int maxLen = 1;
            using (var r = OpenGzResource("TiefseeFilterApp.tok.t5_vocab.gz"))
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    float score;
                    if (!float.TryParse(line.Substring(0, tab), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out score)) continue;
                    string piece = line.Substring(tab + 1);
                    if (piece.Length == 0 || piece == "<pad>" || piece == "</s>" || piece == "<unk>" || piece.StartsWith("<extra_id_")) continue;
                    if (!voc.ContainsKey(piece)) voc[piece] = score;
                    if (score < min) min = score;
                    if (piece.Length > maxLen) maxLen = piece.Length;
                }
            }
            _t5UnkScore = min - 10f; _t5MaxLen = maxLen; _t5Vocab = voc;
        }

        // ---------- CLIP ----------
        private static int ClipTokenCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            text = MultiSpaceRe.Replace(System.Net.WebUtility.HtmlDecode(text), " ").Trim().ToLowerInvariant();
            int total = 0;
            lock (_tokLock)
            {
                EnsureClipLoadedLocked();
                foreach (Match m in ClipWordRe.Matches(text))
                {
                    int c;
                    if (_clipCache.TryGetValue(m.Value, out c)) { total += c; continue; }
                    byte[] bytes = Encoding.UTF8.GetBytes(m.Value);
                    var sb = new StringBuilder(bytes.Length);
                    foreach (byte b in bytes) sb.Append(_clipByteChars[b]);
                    // 几万个字母连在一起（误贴进去的 base64）全数一遍要几分钟，别的图的右栏也跟着等：只数开头，按长度折算
                    const int most = 1998; // 3 的倍数：一个汉字 3 个字节，不从中间切开
                    c = sb.Length <= most ? ClipBpeCount(sb.ToString()) : (int)((long)ClipBpeCount(sb.ToString(0, most)) * sb.Length / most);
                    if (_clipCache.Count > 20000) _clipCache.Clear();
                    _clipCache[m.Value] = c;
                    total += c;
                }
            }
            return total;
        }

        private static int ClipBpeCount(string token)
        {
            var word = new List<string>(token.Length);
            for (int i = 0; i < token.Length - 1; i++) word.Add(token[i].ToString());
            word.Add(token[token.Length - 1] + "</w>");
            while (word.Count > 1)
            {
                int bestRank = int.MaxValue; string bestA = null, bestB = null;
                for (int i = 0; i < word.Count - 1; i++)
                {
                    int rk;
                    if (_clipRanks.TryGetValue(word[i] + " " + word[i + 1], out rk) && rk < bestRank) { bestRank = rk; bestA = word[i]; bestB = word[i + 1]; }
                }
                if (bestA == null) break;
                var merged = new List<string>(word.Count);
                for (int i = 0; i < word.Count; i++)
                {
                    if (i < word.Count - 1 && word[i] == bestA && word[i + 1] == bestB) { merged.Add(bestA + bestB); i++; }
                    else merged.Add(word[i]);
                }
                word = merged;
            }
            return word.Count;
        }

        // ---------- T5（SentencePiece Unigram：在所有切法里取分数和最大的一种）----------
        private static int T5TokenCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            try { text = text.Normalize(NormalizationForm.FormKC); } catch { }
            // 顺序同 HF 的 T5 规范化：换行 / 制表符先变空格 → 去掉结尾空白 → 连续空格并成一个 ▁ → 其余空格变 ▁
            text = text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').TrimEnd();
            text = Regex.Replace(text, " {2,}", "▁");
            text = text.Replace(' ', '▁');
            if (text.Length == 0) return 0;
            if (text[0] != '▁') text = "▁" + text;
            int total = 0;
            lock (_tokLock)
            {
                EnsureT5LoadedLocked();
                // 按 ▁ 切成词（▁ 留在词首），逐个求最优切分
                int start = 0;
                for (int i = 1; i <= text.Length; i++)
                {
                    if (i == text.Length || text[i] == '▁')
                    {
                        string w = text.Substring(start, i - start);
                        int c;
                        if (!_t5Cache.TryGetValue(w, out c))
                        {
                            c = T5ViterbiCount(w);
                            if (_t5Cache.Count > 20000) _t5Cache.Clear();
                            _t5Cache[w] = c;
                        }
                        total += c;
                        start = i;
                    }
                }
            }
            return total;
        }

        private static int T5ViterbiCount(string w)
        {
            int n = w.Length;
            var best = new double[n + 1];
            var back = new int[n + 1];
            var unk = new bool[n + 1];
            for (int i = 1; i <= n; i++) best[i] = double.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                if (double.IsNegativeInfinity(best[i])) continue;
                bool single = false;
                int maxL = Math.Min(_t5MaxLen, n - i);
                for (int len = 1; len <= maxL; len++)
                {
                    float sc;
                    if (!_t5Vocab.TryGetValue(w.Substring(i, len), out sc)) continue;
                    if (len == 1) single = true;
                    double v = best[i] + sc;
                    if (v > best[i + len]) { best[i + len] = v; back[i + len] = i; unk[i + len] = false; }
                }
                if (!single)
                {
                    double v = best[i] + _t5UnkScore;
                    if (v > best[i + 1]) { best[i + 1] = v; back[i + 1] = i; unk[i + 1] = true; }
                }
            }
            int count = 0; bool prevUnk = false;
            for (int pos = n; pos > 0; pos = back[pos])
            {
                if (unk[pos]) { if (!prevUnk) count++; prevUnk = true; } // 连续的未知字符算一个（同 HF 的 fuse_unk）
                else { count++; prevUnk = false; }
            }
            return count;
        }

        // ---------- 去掉权重写法 ----------
        private static string StripNaiWeightSyntax(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = NaiWeightRe.Replace(s, " ").Replace("::", " ");
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) if (ch != '{' && ch != '}' && ch != '[' && ch != ']') sb.Append(ch);
            return sb.ToString();
        }

        private static string StripSdWeightSyntax(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = SdExtraNetRe.Replace(s, " ");
            s = SdBreakRe.Replace(s, " ");
            // 转义的括号是字面字符，先换成占位符
            s = s.Replace(@"\(", "").Replace(@"\)", "").Replace(@"\[", "").Replace(@"\]", "");
            s = SdWeightRe.Replace(s, "");
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) if (ch != '(' && ch != ')' && ch != '[' && ch != ']') sb.Append(ch);
            return sb.ToString().Replace('', '(').Replace('', ')').Replace('', '[').Replace('', ']');
        }

        /// <summary>这张图的提示词用哪种分词：NovelAI V4 以后、FLUX 用 T5，其余用 CLIP。</summary>
        private static bool UseT5Tokenizer(ImageRecord rec)
        {
            string fam = ModelFamilyOf(rec) ?? "";
            if (rec.source == "novelai") return !(fam.StartsWith("NAI V3", StringComparison.OrdinalIgnoreCase) || (rec.model ?? "").IndexOf("Stable Diffusion XL", StringComparison.OrdinalIgnoreCase) >= 0);
            return fam.IndexOf("FLUX", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int CountPromptTokens(string text, bool t5, bool nai)
        {
            string s = nai ? StripNaiWeightSyntax(text) : StripSdWeightSyntax(text);
            return t5 ? T5TokenCount(s) : ClipTokenCount(s);
        }

        /// <summary>
        /// NovelAI 官方文档（docs.novelai.net/en/image/models，2026-12 查）写的上限：
        /// V4 / V4.5 约 512 个 T5 token（正向 + 所有角色提示词合计）；V5 Full 约 1471、V5 Curated 约 703 个「有效 token」（只算正向）。
        /// V5 用什么分词器文档没写，这里仍按 T5 数，所以 V5 的数字是估算。返回 (上限, 是否合计角色, 是否估算)；0 = 没有可比的上限。
        /// </summary>
        private static int NaiTokenLimit(ImageRecord rec, out bool combined, out bool estimated)
        {
            combined = false; estimated = false;
            if (rec.source != "novelai") return 0;
            string fam = ModelFamilyOf(rec) ?? "";
            if (fam.StartsWith("NAI V5", StringComparison.OrdinalIgnoreCase)) { estimated = true; return fam.IndexOf("Curated", StringComparison.OrdinalIgnoreCase) >= 0 ? 703 : 1471; }
            if (fam.StartsWith("NAI V4", StringComparison.OrdinalIgnoreCase)) { combined = true; return 512; } // V4 和 V4.5
            return 0;
        }

        /// <summary>/api/prompt_detail 附带的 token 数：{ tokenizer, limit, combined, estimated, positive, negative, chars: [{prompt, negative}], total }。</summary>
        private static Dictionary<string, object> BuildTokenCounts(ImageRecord rec, Dictionary<string, object> detail)
        {
            bool t5 = UseT5Tokenizer(rec), nai = rec.source == "novelai";
            bool combined, estimated;
            int naiLimit = NaiTokenLimit(rec, out combined, out estimated);
            int pos = CountPromptTokens(detail.ContainsKey("positive") ? Convert.ToString(detail["positive"]) : "", t5, nai);
            var res = new Dictionary<string, object>
            {
                { "tokenizer", t5 ? "T5" : "CLIP" },
                { "limit", t5 ? naiLimit : 75 },     // CLIP 的 75 是「每段」，不是上限
                { "combined", combined },            // true：上限按正向 + 所有角色提示词合计（V4 / V4.5）
                { "estimated", estimated },          // true：V5，分词器官方没公开，按 T5 估算
                { "family", ModelFamilyOf(rec) ?? "" },
                { "positive", pos },
                { "negative", CountPromptTokens(detail.ContainsKey("negative") ? Convert.ToString(detail["negative"]) : "", t5, nai) }
            };
            var chars = new List<object>();
            int total = pos;
            var list = detail.ContainsKey("characters") ? detail["characters"] as System.Collections.IEnumerable : null;
            if (list != null)
                foreach (object o in list)
                {
                    var c = o as IDictionary<string, object>;
                    if (c == null) { chars.Add(null); continue; }
                    object p, n;
                    c.TryGetValue("prompt", out p); c.TryGetValue("negative", out n);
                    int cp = CountPromptTokens(Convert.ToString(p), t5, nai);
                    total += cp;
                    chars.Add(new Dictionary<string, object> { { "prompt", cp }, { "negative", CountPromptTokens(Convert.ToString(n), t5, nai) } });
                }
            res["chars"] = chars;
            res["total"] = total; // 正向 + 所有角色正向
            return res;
        }
    }
}
