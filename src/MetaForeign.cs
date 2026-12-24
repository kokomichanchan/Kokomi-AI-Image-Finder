using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 其它生图工具和少见写法的元数据（v1.47，对照群友发来的 image-meta.js 补的；代码是自己写的，没有用它的）===
    // · SwarmUI、Fooocus（含 SimpleSDXL / SimpAI 这些改版）、InvokeAI（新旧两种）、Draw Things、Easy Diffusion、Midjourney：
    //   各家都是自己的一套 JSON / 文字块，这里统一整理成 WebUI（A1111）的写法「正向 + Negative prompt: + Steps: …」，
    //   后面的搜索（分正向 / 负向）、右栏参数表、过滤规则、导出带参数 PNG 就都能直接用，不用每处各认一遍。
    // · 文字被整段转义过（中文写成 最、换行写成 \n）的解回来；JSON 里反斜杠不合规的改好再读。
    // · PNG 里的 EXIF / XMP、ImageMagick 转存的「Raw profile type」、AVIF 的 EXIF / XMP、拆成几段的 JPEG 扩展 XMP、无损 WebP 的像素隐写。
    internal static partial class Program
    {
        // ---------- 入口 ----------
        /// <summary>认得出是上面哪家工具写的，就返回整理成 WebUI 写法的文字（model = 模型名，可能为空）；认不出返回 null。</summary>
        private static string ForeignToA1111(Dictionary<string, string> chunks, out string model)
        {
            model = "";
            if (chunks == null || chunks.Count == 0) return null;
            foreach (string key in new[] { "parameters", "sui_image_params", "invokeai_metadata", "sd-metadata", "Comment", "UserComment" })
            {
                string v = GetDict(chunks, key).Trim();
                if (v.Length < 10 || v[0] != '{') continue;
                var obj = DeserializeLooseJson(v) as IDictionary<string, object>;
                if (obj == null) continue;
                string r = key == "sui_image_params" ? FlatParamsToA1111(obj, "SwarmUI", out model) : ForeignJsonToA1111(obj, out model); // 从像素隐写里读出来时已经拆掉了外面那层
                if (r != null) return r;
            }
            // Easy Diffusion：一个参数一个文字块。有「负面提示词」这个键才算（ComfyUI 也有 prompt）
            string prompt = GetDict(chunks, "prompt");
            if (prompt.Trim().Length > 0 && prompt.TrimStart()[0] != '{' && (chunks.ContainsKey("negative_prompt") || chunks.ContainsKey("Negative Prompt")))
                return FlatParamsToA1111(chunks.ToDictionary(kv => kv.Key, kv => (object)kv.Value), chunks.ContainsKey("use_stable_diffusion_model") || chunks.ContainsKey("Stable Diffusion model") ? "Easy Diffusion" : "", out model);
            // InvokeAI 2.x 的一行命令："提示词 [负面]" -s 步数 -S 种子 -W 宽 -H 高 -C CFG -A 采样器
            string dream = GetDict(chunks, "Dream");
            if (dream.Length > 0)
            {
                try
                {
                    Match m = DreamRe.Match(dream);
                    if (m.Success)
                    {
                        var f = new Dictionary<string, object>();
                        var names = new Dictionary<string, string>(StringComparer.Ordinal) { { "s", "steps" }, { "S", "seed" }, { "W", "width" }, { "H", "height" }, { "C", "cfg_scale" }, { "A", "sampler" }, { "f", "strength" } };
                        foreach (Match a in DreamArgRe.Matches(m.Groups[2].Value)) { string n; if (names.TryGetValue(a.Groups[1].Value, out n)) f[n] = a.Groups[2].Value; }
                        string neg; f["prompt"] = SplitBracketNegative(m.Groups[1].Value, out neg); f["negative_prompt"] = neg;
                        return FlatParamsToA1111(f, "InvokeAI", out model);
                    }
                }
                catch (RegexMatchTimeoutException) { }
            }
            // Midjourney：Description =「提示词 --ar 3:4 --v 6.1 Job ID: …」
            string desc = GetDict(chunks, "Description");
            int job = desc.IndexOf("Job ID:", StringComparison.OrdinalIgnoreCase);
            if (job > 0)
            {
                string text = desc.Substring(0, job).Trim();
                if (text.Length == 0) return null;
                Match v = Regex.Match(text, @"--(v|version|niji)\s+([\d.]+)", RegexOptions.IgnoreCase);
                model = v.Success ? (v.Groups[1].Value.ToLowerInvariant() == "niji" ? "Midjourney niji " : "Midjourney v") + v.Groups[2].Value : "Midjourney";
                return text;
            }
            return null;
        }

        private static readonly Regex DreamRe = new Regex(@"^\s*""([\s\S]*)""\s*((?:\s*-{1,2}\w+(?:\s+[^\s""-][^\s""]*)?)*)\s*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(300));
        private static readonly Regex DreamArgRe = new Regex(@"(?:^|\s)-(\w)\s*([^\s""-][^\s""]*)", RegexOptions.Compiled, TimeSpan.FromMilliseconds(300));
        private static readonly Regex BracketRe = new Regex(@"\[([^\[\]]*)\]", RegexOptions.Compiled, TimeSpan.FromMilliseconds(300));

        /// <summary>InvokeAI 2.x 的方括号里是负面提示词。</summary>
        private static string SplitBracketNegative(string prompt, out string negative)
        {
            var neg = new List<string>();
            foreach (Match m in BracketRe.Matches(prompt ?? "")) if (m.Groups[1].Value.Trim().Length > 0) neg.Add(m.Groups[1].Value.Trim());
            negative = string.Join(", ", neg.ToArray());
            return neg.Count == 0 ? (prompt ?? "").Trim() : Regex.Replace(BracketRe.Replace(prompt, " "), @"\s*,(\s*,)+", ",").Trim(' ', ',', '\n', '\r', '\t');
        }

        /// <summary>一份 JSON 是不是上面哪家工具的参数；是就整理成 WebUI 写法。ComfyUI 的节点图、NovelAI 的 Comment 不归这里管，返回 null。</summary>
        private static string ForeignJsonToA1111(IDictionary<string, object> obj, out string model)
        {
            model = "";
            if (obj == null || obj.Count == 0 || obj.ContainsKey("nodes") || obj.ContainsKey("v4_prompt")) return null;
            // SwarmUI：{"sui_image_params": {…}, "sui_extra_data": {…}}
            var sui = JGet(obj, "sui_image_params") as IDictionary<string, object>;
            if (sui != null) return FlatParamsToA1111(sui, "SwarmUI", out model);
            var k = NormKeys(obj);
            // InvokeAI 新版：positive_prompt / negative_prompt / model {name}
            if (k.ContainsKey("positiveprompt") && k["positiveprompt"] is string)
            {
                var f = new Dictionary<string, object>(obj); f["prompt"] = k["positiveprompt"];
                return FlatParamsToA1111(f, "InvokeAI", out model);
            }
            // InvokeAI 2.x：{"model_weights": …, "image": {"prompt": …或 [{"prompt","weight"}], "steps"…}}
            var image = JGet(obj, "image") as IDictionary<string, object>;
            if (image != null && image.ContainsKey("prompt") && (k.ContainsKey("modelweights") || k.ContainsKey("appid")))
            {
                var f = new Dictionary<string, object>(image);
                var parts = image["prompt"] as IList;
                string p = image["prompt"] as string;
                if (p == null && parts != null && parts.Count > 0) { var first = parts[0] as IDictionary<string, object>; p = first != null ? JStr(first, "prompt") : ""; }
                string neg; f["prompt"] = SplitBracketNegative(p ?? "", out neg); f["negative_prompt"] = neg; f["model"] = JStr(obj, "model_weights");
                if (JStr(image, "type") != "img2img") f.Remove("strength");
                return FlatParamsToA1111(f, "InvokeAI", out model);
            }
            // Draw Things：键很短，c = 提示词、uc = 负面
            if (obj.ContainsKey("c") && obj["c"] is string && !obj.ContainsKey("prompt") && (obj.ContainsKey("model") || obj.ContainsKey("sampler")) && (obj.ContainsKey("steps") || obj.ContainsKey("seed")))
            {
                var f = new Dictionary<string, object>(obj); f["prompt"] = obj["c"]; f["negative_prompt"] = JStr(obj, "uc"); f.Remove("uc"); f.Remove("c");
                return FlatParamsToA1111(f, "Draw Things", out model);
            }
            if (obj.ContainsKey("uc")) return null; // NovelAI 的 Comment
            // 节点图：{编号: {class_type…}}
            foreach (var v in obj.Values) { var d = v as IDictionary<string, object>; if (d != null && d.ContainsKey("class_type")) return null; }
            object po; if (!k.TryGetValue("prompt", out po) || !(po is string)) return null;
            // Fooocus 和它的改版：base_model / Base Model
            if (k.ContainsKey("basemodel"))
            {
                string ver = KStr(k, "version");
                return FlatParamsToA1111(obj, ver.IndexOf("SimpAI", StringComparison.OrdinalIgnoreCase) >= 0 || k.ContainsKey("backendengine") ? "SimpAI（Fooocus）" : "Fooocus", out model);
            }
            if (k.ContainsKey("usestablediffusionmodel")) return FlatParamsToA1111(obj, "Easy Diffusion", out model);
            // 不知道是谁写的，但有提示词、又有好几个生图参数：一样整理
            int known = 0;
            foreach (string n in new[] { "negativeprompt", "steps", "numinferencesteps", "sampler", "samplername", "scheduler", "cfgscale", "cfg", "guidancescale", "seed", "width", "height" }) if (k.ContainsKey(n)) known++;
            return known >= 3 ? FlatParamsToA1111(obj, "", out model) : null;
        }

        // ---------- 整理 ----------
        private static Dictionary<string, object> NormKeys(IDictionary<string, object> obj)
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var kv in obj)
            {
                var sb = new StringBuilder();
                foreach (char c in kv.Key) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
                if (sb.Length > 0 && !d.ContainsKey(sb.ToString())) d[sb.ToString()] = kv.Value;
            }
            return d;
        }

        private static string KStr(Dictionary<string, object> k, params string[] names)
        {
            foreach (string n in names)
            {
                object v;
                if (!k.TryGetValue(n, out v) || v == null || v is IDictionary || v is IDictionary<string, object>) continue;
                if (!(v is string) && v is IEnumerable) continue;
                string s = ToInvariantString(v);
                if (s.Length > 0 && s != "None") return s;
            }
            return "";
        }

        /// <summary>模型可能是名字，也可能是 {name / model_name / key}。</summary>
        private static string NameOf(object v)
        {
            var d = v as IDictionary<string, object>;
            if (d == null) return v is string ? ((string)v).Trim() : "";
            foreach (string n in new[] { "model_name", "name", "key", "file", "path" }) { string s = JStr(d, n); if (s.Length > 0) return s; }
            foreach (string n in new[] { "model", "lora" }) { object o = JGet(d, n); if (o != null) { string s = NameOf(o); if (s.Length > 0) return s; } }
            return "";
        }

        /// <summary>一层的「键: 值」→ WebUI 写法。键名不分大小写、空格和下划线。</summary>
        private static string FlatParamsToA1111(IDictionary<string, object> obj, string software, out string model)
        {
            model = "";
            var k = NormKeys(obj);
            string prompt = KStr(k, "prompt", "positiveprompt"), negative = KStr(k, "negativeprompt");
            if (prompt.Length == 0 && negative.Length == 0) return null;
            foreach (string n in new[] { "basemodel", "model", "modelname", "sdmodel", "usestablediffusionmodel", "stablediffusionmodel", "modelweights" })
            {
                object mo;
                if (!k.TryGetValue(n, out mo)) continue;
                model = NameOf(mo);
                if (model.Length > 0) break;
            }
            string size = "";
            string w = KStr(k, "width"), h = KStr(k, "height");
            if (w.Length > 0 && h.Length > 0) size = w + "x" + h;
            else { Match m = SizePairRe.Match(KStr(k, "resolution", "size")); if (m.Success) size = m.Groups[1].Value + "x" + m.Groups[2].Value; }

            string steps = KStr(k, "steps", "numinferencesteps", "samplingsteps");
            var line = new List<string> { "Steps: " + (steps.Length > 0 ? A1111Value(steps) : "?") }; // 右栏靠行首的「Steps: 」认出参数行；没写步数时用 ? 占位（右栏不显示）
            Action<string, string> add = (label, v) => { if (!string.IsNullOrEmpty(v)) line.Add(label + ": " + A1111Value(v)); };
            add("Sampler", KStr(k, "sampler", "samplername"));
            add("Schedule type", KStr(k, "scheduler", "schedule", "scheduletype"));
            add("CFG scale", KStr(k, "cfgscale", "cfg", "guidancescale", "scale"));
            add("Seed", KStr(k, "seed"));
            add("Size", size);
            if (model.Length > 0) add("Model", CleanMainModelName(model));
            string strength = KStr(k, "denoisingstrength", "strength", "promptstrength"); double sd;
            if (strength.Length > 0 && double.TryParse(strength, NumberStyles.Float, CultureInfo.InvariantCulture, out sd) && sd > 0 && sd < 1) add("Denoising strength", strength);
            add("Clip skip", KStr(k, "clipskip"));
            string vae = KStr(k, "vae", "vaename", "usevaemodel", "vaemodel"); if (vae.Length > 0 && vae.IndexOf("Default", StringComparison.OrdinalIgnoreCase) < 0) add("VAE", CleanMainModelName(vae));
            add("LoRA", LorasText(k));
            string styles = KStr(k, "styles");
            if (styles.Length == 0) { object so; if (k.TryGetValue("styles", out so) && so is IList) styles = string.Join(", ", ((IList)so).Cast<object>().Where(x => x is string).Cast<string>().ToArray()); }
            if (styles.Trim('[', ']', ' ').Length > 0) add("Styles", styles.Trim('[', ']', ' ').Replace("'", "").Replace("\"", ""));
            add("Performance", KStr(k, "performance"));
            add("Software", software);
            add("Version", KStr(k, "version", "swarmversion", "appversion"));

            var sb = new StringBuilder(prompt.Trim());
            if (negative.Trim().Length > 0) sb.Append("\nNegative prompt: ").Append(negative.Trim());
            sb.Append('\n').Append(string.Join(", ", line.ToArray()));
            return sb.ToString().TrimStart('\n');
        }

        private static readonly Regex LoraWeightRe = new Regex(@"^(.+?):(-?[\d.]+)(?::-?[\d.]+)*$", RegexOptions.Compiled);
        private static readonly Regex SizePairRe = new Regex(@"(\d{2,5})\D{1,4}(\d{2,5})", RegexOptions.Compiled);

        private static string A1111Value(string v)
        {
            v = v.Replace("\r", " ").Replace("\n", " ").Trim();
            if (v.Length > 400) v = v.Substring(0, 400) + "…";
            return v.IndexOfAny(new[] { ',', '"', ':' }) >= 0 ? "\"" + v.Replace('\\', '/').Replace('"', '\'') + "\"" : v;
        }

        /// <summary>LoRA 的几种写法：[[名字, 权重]]、[{name, weight}]、名字列表 + 权重列表（SwarmUI）、一段文字。</summary>
        private static string LorasText(Dictionary<string, object> k)
        {
            object o; var res = new List<string>();
            if (!k.TryGetValue("loras", out o) && !k.TryGetValue("lora", out o) && !k.TryGetValue("uselora", out o) && !k.TryGetValue("useloramodel", out o)) return "";
            var weights = new List<string>(); object wo;
            if (k.TryGetValue("loraweights", out wo) || k.TryGetValue("loraalpha", out wo))
            {
                if (wo is IList) foreach (object x in (IList)wo) weights.Add(ToInvariantString(x));
                else weights.AddRange(ToInvariantString(wo).Split(',').Select(x => x.Trim()));
            }
            IList list = o as IList;
            if (list == null) { string s = o as string ?? ""; if (s.Trim('[', ']', ' ').Length == 0) return ""; list = s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray(); }
            for (int i = 0; i < list.Count && i < 30; i++)
            {
                string name = "", w = i < weights.Count ? weights[i] : "";
                var pair = list[i] as IList; var d = list[i] as IDictionary<string, object>;
                if (pair != null) { if (pair.Count > 0) name = NameOf(pair[0]); if (pair.Count > 1) w = ToInvariantString(pair[1]); }
                else if (d != null) { name = NameOf(d); string x = JStr(d, "weight"); if (x.Length > 0) w = x; }
                else name = NameOf(list[i]);
                if (name.Length == 0 || name == "None") continue;
                Match lw = LoraWeightRe.Match(name); // SwarmUI 有时写成「名字.safetensors:0.70:0.70」
                if (lw.Success) { name = lw.Groups[1].Value; if (w.Length == 0) w = lw.Groups[2].Value; }
                res.Add(CleanMainModelName(name) + (w.Length > 0 ? " " + w : ""));
            }
            return string.Join(", ", res.ToArray());
        }

        // ---------- 整段被转义过的文字 / 不合规的 JSON ----------
        private static readonly Regex NonAsciiEscapeRe = new Regex(@"\\u(?:[1-9a-fA-F][0-9a-fA-F]{3}|0[1-9a-fA-F][0-9a-fA-F]{2}|00[89a-fA-F][0-9a-fA-F])", RegexOptions.Compiled);
        private static readonly Regex EscapeRe = new Regex(@"\\(u[0-9a-fA-F]{4}|.)", RegexOptions.Compiled | RegexOptions.Singleline);

        private static void UnescapeChunkTexts(Dictionary<string, string> chunks)
        {
            foreach (string key in new[] { "Description", "parameters", "Comment" })
            {
                string v;
                if (!chunks.TryGetValue(key, out v) || v == null || v.IndexOf('\\') < 0) continue;
                string t = UnescapeWhole(v);
                if (!ReferenceEquals(t, v)) chunks[key] = t;
            }
        }

        /// <summary>
        /// 整段文字被转义过时解回来（JSON 自己会解，不在这里动）：
        /// · 中文 / 日文写成 最高，而整段里一个真正的非英文字都没有；
        /// · WebUI 参数里的换行写成了 \n（能看到「\nNegative prompt:」或「\nSteps: 」、又没有一个真正的换行）。
        /// \( \) 这种提示词里正常的反斜杠原样留着。
        /// </summary>
        private static string UnescapeWhole(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\\') < 0) return text;
            string t = text.TrimStart();
            if (t.Length > 0 && (t[0] == '{' || t[0] == '[') && DeserializeLooseJson(t) != null) return text;
            bool hasRealNonAscii = text.Any(c => c > 0x7F), hasRealNewline = text.IndexOf('\n') >= 0;
            bool unicode = !hasRealNonAscii && NonAsciiEscapeRe.IsMatch(text);
            bool newlines = !hasRealNewline && (text.IndexOf("\\nNegative prompt:", StringComparison.Ordinal) >= 0 || text.IndexOf("\\nSteps: ", StringComparison.Ordinal) >= 0);
            if (!unicode && !newlines) return text;
            return EscapeRe.Replace(text, m =>
            {
                string c = m.Groups[1].Value;
                if (c.Length == 5) return ((char)Convert.ToInt32(c.Substring(1), 16)).ToString();
                if (!hasRealNewline) { if (c == "n") return "\n"; if (c == "r") return ""; if (c == "t") return "\t"; if (c == "\"") return "\""; }
                return m.Value;
            });
        }

        /// <summary>JSON 字符串里 JSON 不认的反斜杠（Danbooru 的 \( \{ 等）再转义一次、直接写着的换行等控制字符改成转义；别的不动。</summary>
        private static string FixJsonEscapes(string s)
        {
            StringBuilder sb = null; bool quoted = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i]; string put = null; int skip = 0;
                if (!quoted) { if (c == '"') quoted = true; }
                else if (c == '"') quoted = false;
                else if (c == '\\')
                {
                    char n = i + 1 < s.Length ? s[i + 1] : '\0';
                    if ("\"\\/bfnrt".IndexOf(n) >= 0) skip = 1;
                    else if (n == 'u' && i + 5 < s.Length && Uri.IsHexDigit(s[i + 2]) && Uri.IsHexDigit(s[i + 3]) && Uri.IsHexDigit(s[i + 4]) && Uri.IsHexDigit(s[i + 5])) skip = 5;
                    else put = "\\\\";
                }
                else if (c < 0x20) put = c == '\n' ? "\\n" : c == '\r' ? "\\r" : c == '\t' ? "\\t" : "\\u" + ((int)c).ToString("x4");
                if (put != null && sb == null) { sb = new StringBuilder(s.Length + 64); sb.Append(s, 0, i); }
                if (sb != null) { if (put != null) sb.Append(put); else sb.Append(s, i, skip + 1); }
                i += skip;
            }
            return sb == null ? s : sb.ToString();
        }

        // ---------- PNG 里的 EXIF / XMP ----------
        /// <summary>PNG 的 eXIf 块、「XML:com.adobe.xmp」、ImageMagick 转存的「Raw profile type exif / xmp」：和 JPEG 一样整理，只补 PNG 文字块里没有的键。</summary>
        private static void MergePngExifXmp(List<byte[]> exifBlocks, Dictionary<string, string> chunks)
        {
            var texts = new List<string>(); string v;
            if (chunks.TryGetValue("XML:com.adobe.xmp", out v)) texts.AddRange(ExtractXmpTexts(v));
            foreach (string key in new[] { "Raw profile type exif", "Raw profile type APP1", "Raw profile type xmp" })
            {
                if (!chunks.TryGetValue(key, out v)) continue;
                byte[] b = DecodeRawProfile(v);
                if (b == null) continue;
                if (StartsWithAscii(b, "Exif") || StartsWithAscii(b, "II") || StartsWithAscii(b, "MM")) exifBlocks.Add(b);
                else texts.AddRange(ExtractXmpTexts(DecodeText(b, 0, b.Length)));
            }
            if (exifBlocks.Count == 0 && texts.Count == 0) return;
            foreach (var kv in BuildChunksFromImageMeta(exifBlocks, texts)) if (!chunks.ContainsKey(kv.Key)) chunks[kv.Key] = kv.Value;
        }

        /// <summary>「\nexif\n    1234\n45786966…」：第三行起是十六进制。</summary>
        private static byte[] DecodeRawProfile(string s)
        {
            var lines = s.Trim('\n', '\r', ' ').Split(new[] { '\n' }, 3);
            int n;
            if (lines.Length < 3 || !int.TryParse(lines[1].Trim(), out n) || n <= 0 || n > MaxMetaSegmentBytes) return null;
            var res = new byte[n]; int at = 0, hi = -1;
            foreach (char c in lines[2])
            {
                int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
                if (d < 0) continue;
                if (hi < 0) { hi = d; continue; }
                if (at >= n) break;
                res[at++] = (byte)(hi * 16 + d); hi = -1;
            }
            return at == n ? res : null;
        }

        /// <summary>JPEG 扩展 XMP 的一段：35 字节标记、32 字节编号、4 字节总长、4 字节这一段的位置，然后是正文。</summary>
        private static void AddExtendedXmp(byte[] data, Dictionary<string, byte[]> parts)
        {
            string guid = Encoding.ASCII.GetString(data, 35, 32);
            long total = ExifU32(data, 67, false), offset = ExifU32(data, 71, false); int n = data.Length - 75;
            if (total <= 0 || total > MaxMetaSegmentBytes || offset < 0 || offset + n > total) return;
            byte[] whole; if (!parts.TryGetValue(guid, out whole)) { if (parts.Count > 4) return; parts[guid] = whole = new byte[total]; }
            if (whole.Length == total) Buffer.BlockCopy(data, 75, whole, (int)offset, n);
        }

        // ---------- AVIF ----------
        private static bool IsAvifHead(byte[] b, int n)
        {
            return b != null && n >= 12 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p' && b[8] == 'a' && b[9] == 'v' && b[10] == 'i' && (b[11] == 'f' || b[11] == 's');
        }

        private static uint Be32(byte[] d, int o) { return ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3]; }

        /// <summary>一个个「盒子」（4 字节长度 + 4 字节类型）：type → [内容起点, 终点)。</summary>
        private static List<KeyValuePair<string, int[]>> Boxes(byte[] d, int from, int to)
        {
            var res = new List<KeyValuePair<string, int[]>>();
            while (from + 8 <= to && res.Count < 4096)
            {
                long size = Be32(d, from);
                if (size == 0) size = to - from;
                if (size < 8 || from + size > to) break;
                res.Add(new KeyValuePair<string, int[]>(Encoding.ASCII.GetString(d, from + 4, 4), new[] { from + 8, (int)(from + size) }));
                from += (int)size;
            }
            return res;
        }

        /// <summary>AVIF 的 EXIF / XMP：meta 盒子里 iinf 列出条目，iloc 说每个条目在文件的哪里。w / h 取 ispe 里最大的（小的是缩略图）。</summary>
        private static Dictionary<string, string> ReadAvifMetadataChunks(FileStream fs, out int w, out int h)
        {
            w = 0; h = 0;
            var exif = new List<byte[]>(); var texts = new List<string>();
            try
            {
                // 找最外层的 meta 盒子，只把它读进内存
                byte[] hd = new byte[8], meta = null; long at = 0;
                while (at + 8 <= fs.Length)
                {
                    fs.Seek(at, SeekOrigin.Begin);
                    if (ReadExact(fs, hd, 0, 8) != 8) break;
                    long size = Be32(hd, 0); string type = Encoding.ASCII.GetString(hd, 4, 4);
                    if (size == 1) { byte[] big = new byte[8]; if (ReadExact(fs, big, 0, 8) != 8) break; size = ((long)Be32(big, 0) << 32) | Be32(big, 4); }
                    else if (size == 0) size = fs.Length - at;
                    if (size < 8) break;
                    if (type == "meta" && size < 8 * 1024 * 1024) { fs.Seek(at + 8, SeekOrigin.Begin); meta = new byte[size - 8]; if (ReadExact(fs, meta, 0, meta.Length) != meta.Length) return BuildChunksFromImageMeta(exif, texts); break; }
                    at += size;
                }
                if (meta == null || meta.Length < 12) return BuildChunksFromImageMeta(exif, texts);
                var parts = Boxes(meta, 4, meta.Length);
                int[] iinf = null, iloc = null, idat = null;
                foreach (var b in parts)
                {
                    if (b.Key == "iinf") iinf = b.Value; else if (b.Key == "iloc") iloc = b.Value; else if (b.Key == "idat") idat = b.Value;
                    else if (b.Key == "iprp") foreach (var c in Boxes(meta, b.Value[0], b.Value[1])) if (c.Key == "ipco") foreach (var p in Boxes(meta, c.Value[0], c.Value[1]))
                        if (p.Key == "ispe" && p.Value[1] - p.Value[0] >= 12) { long pw = Be32(meta, p.Value[0] + 4), ph = Be32(meta, p.Value[0] + 8); if (pw * ph > (long)w * h && pw < 100000 && ph < 100000) { w = (int)pw; h = (int)ph; } }
                }
                if (iinf == null || iloc == null) return BuildChunksFromImageMeta(exif, texts);
                var items = new Dictionary<long, string>();
                foreach (var b in Boxes(meta, iinf[0] + (meta[iinf[0]] == 0 ? 6 : 8), iinf[1]))
                {
                    int p = b.Value[0], ver = meta[p]; if (b.Key != "infe" || ver < 2) continue;
                    long id = ver >= 3 ? (long)Be32(meta, p + 4) : (meta[p + 4] << 8) | meta[p + 5]; p += (ver >= 3 ? 8 : 6) + 2;
                    string type = Encoding.ASCII.GetString(meta, p, 4);
                    if (type == "Exif" || (type == "mime" && Encoding.ASCII.GetString(meta, p, b.Value[1] - p).IndexOf("xml", StringComparison.OrdinalIgnoreCase) >= 0)) items[id] = type;
                }
                int q = iloc[0], v = meta[q]; q += 4;
                Func<int, long> take = n => { long x = 0; for (int i = 0; i < n; i++) x = (x << 8) | meta[q++]; return x; };
                int offSize = meta[q] >> 4, lenSize = meta[q] & 15, baseSize = meta[q + 1] >> 4, idxSize = v == 1 || v == 2 ? meta[q + 1] & 15 : 0; q += 2;
                long count = take(v < 2 ? 2 : 4);
                for (long i = 0; i < count && q < iloc[1]; i++)
                {
                    long id = take(v < 2 ? 2 : 4); int method = v == 1 || v == 2 ? (int)(take(2) & 15) : 0; take(2);
                    long bas = take(baseSize), ext = take(2); string type;
                    bool want = items.TryGetValue(id, out type); var ms = new MemoryStream();
                    for (long e = 0; e < ext; e++)
                    {
                        if (idxSize > 0) take(idxSize);
                        long off = bas + take(offSize), len = take(lenSize);
                        if (!want || len <= 0 || len > MaxMetaSegmentBytes) continue;
                        if (method == 0) { if (off + len > fs.Length) continue; fs.Seek(off, SeekOrigin.Begin); byte[] b = new byte[len]; if (ReadExact(fs, b, 0, (int)len) == len) ms.Write(b, 0, b.Length); }
                        else if (method == 1 && idat != null && idat[0] + off + len <= idat[1]) ms.Write(meta, (int)(idat[0] + off), (int)len);
                    }
                    if (!want || ms.Length < 8) continue;
                    byte[] body = ms.ToArray();
                    if (type != "Exif") { texts.AddRange(ExtractXmpTexts(DecodeText(body, 0, body.Length))); continue; }
                    // 前 4 字节 = 到 TIFF 头还要跳几个字节（有的还带着「Exif\0\0」）：直接在开头找 TIFF 头
                    for (int s = 0; s + 4 <= Math.Min(body.Length, 64); s++)
                        if ((body[s] == 'I' && body[s + 1] == 'I' && body[s + 2] == 42 && body[s + 3] == 0) || (body[s] == 'M' && body[s + 1] == 'M' && body[s + 2] == 0 && body[s + 3] == 42)) { exif.Add(body.Skip(s).ToArray()); break; }
                }
            }
            catch (IndexOutOfRangeException) { }
            return BuildChunksFromImageMeta(exif, texts);
        }

#if !KOKOMI_ANDROID
        /// <summary>无损 WebP 的像素隐写：用系统解码（不做色彩转换、不预乘）取出原始像素，再按 PNG 同样的办法读。系统没有 WebP 解码器时返回空。</summary>
        private static Dictionary<string, string> ReadStealthWebp(string filePath, bool fastAlphaOnly)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile | System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.None);
                    System.Windows.Media.Imaging.BitmapSource src = dec.Frames[0];
                    int w = src.PixelWidth, h = src.PixelHeight;
                    if ((long)w * h > 4096L * 4096L || (long)w * h < 160) return new Dictionary<string, string>();
                    bool alpha = src.Format == System.Windows.Media.PixelFormats.Bgra32;
                    if (fastAlphaOnly && !alpha) return new Dictionary<string, string>();
                    if (!alpha) src = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                    var buf = new byte[w * 4 * h];
                    src.CopyPixels(buf, w * 4, 0);
                    return StealthPayloadToChunks(ReadStealthPixels(buf, w, h, w * 4, alpha, fastAlphaOnly));
                }
            }
            catch (Exception) { return new Dictionary<string, string>(); }
            finally { WpfDone(); }
        }
#else
        private static Dictionary<string, string> ReadStealthWebp(string filePath, bool fastAlphaOnly) { return new Dictionary<string, string>(); }
#endif
    }
}
