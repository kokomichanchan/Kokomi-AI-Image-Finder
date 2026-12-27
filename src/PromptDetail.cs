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
    // === 右侧提示词结构化拆分（正向 / 负向 / NAI 角色词 / LoRA / 参数）+ ComfyUI 工作流导出 ===
    // 点选图片时按需重新读取该文件元数据（单张，几十毫秒），不改动 jsonl 缓存格式。
    internal static partial class Program
    {
        private static readonly Regex PromptLoraTagRe = new Regex(@"<(?:lora|lyco|lycoris|hypernet):([^:>]+)(?::([\-+]?[\d\.]+))?[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // 懒惰量词 + 重叠的空白，超长参数行可能回溯很久：加匹配超时，超时只丢参数表（审查 S10）
        private static readonly Regex A1111ParamRe = new Regex(@"\s*([A-Za-z][\w \-/\.\(\)]*?)\s*:\s*(""(?:\\.|[^\\""])*""|[^,]*)(?:,|$)", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));
        private const string StealthPrefix = "[隐写识别]";

        private static readonly HashSet<string> ComfyNonTextInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "clip", "model", "vae", "image", "images", "mask", "control_net", "latent", "latent_image", "samples", "pixels",
            "upscale_model", "clip_vision", "clip_vision_output", "style_model", "ipadapter", "noise", "sigmas", "sampler", "guider", "unet"
        };

        private static readonly Dictionary<string, string> A1111KeyLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Steps", "步数" }, { "Sampler", "采样器" }, { "Schedule type", "调度器" }, { "CFG scale", "CFG" }, { "Seed", "种子" },
            { "Size", "尺寸" }, { "Model", "模型" }, { "Model hash", "模型哈希" }, { "Denoising strength", "重绘幅度" },
            { "Clip skip", "Clip Skip" }, { "Hires upscale", "高清放大倍数" }, { "Hires upscaler", "高清放大算法" },
            { "Hires steps", "高清步数" }, { "VAE hash", "VAE 哈希" }, { "Version", "版本" },
            { "Software", "软件" }, { "Styles", "风格" }, { "Performance", "性能" }
        };

        private sealed class PromptDetail
        {
            public string Positive = "";
            public string Negative = "";
            public readonly List<Dictionary<string, object>> Characters = new List<Dictionary<string, object>>();
            public readonly List<Dictionary<string, object>> Loras = new List<Dictionary<string, object>>();
            public readonly List<object[]> Params = new List<object[]>();
            /// <summary>NAI 生成方式的代号（见 FillNaiGens）；空 = 普通文生图 / 不是 NAI。</summary>
            public string Gen = "";
            public readonly List<Dictionary<string, object>> Gens = new List<Dictionary<string, object>>();

            public void AddParam(string label, object value)
            {
                string s = ToInvariantString(value);
                if (s.Length > 0 && !Params.Any(p => (string)p[0] == label)) Params.Add(new object[] { label, s });
            }

            public void AddLora(string name, string weight)
            {
                name = (name ?? "").Trim();
                if (name.Length == 0 || Loras.Any(l => string.Equals((string)l["name"], name, StringComparison.OrdinalIgnoreCase))) return;
                Loras.Add(new Dictionary<string, object> { { "name", name }, { "weight", (weight ?? "").Trim() } });
            }
        }

        private static string ToInvariantString(object v)
        {
            if (v == null || v is IDictionary || (v is IList && !(v is string))) return "";
            string s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
            s = s.Trim();
            return s == "null" ? "" : s;
        }

        private static string StripStealthPrefix(string s)
        {
            s = s ?? "";
            return s.StartsWith(StealthPrefix, StringComparison.Ordinal) ? s.Substring(StealthPrefix.Length).TrimStart('\r', '\n') : s;
        }

        private static Dictionary<string, object> BuildPromptDetail(ImageRecord rec)
        {
            var d = new PromptDetail();
            var chunks = ReadRawMetadataChunks(rec);
            bool hasWorkflow = false;
            try
            {
                if (rec.source == "novelai") FillNovelAiDetail(rec, chunks, d);
                else if (rec.source == "comfyui")
                {
                    FillComfyDetail(rec, chunks, d);
                    hasWorkflow = GetDict(chunks, "workflow").TrimStart().StartsWith("{") || GetDict(chunks, "prompt").IndexOf("class_type", StringComparison.Ordinal) >= 0;
                }
                else if (rec.source == "other_ai") FillA1111Detail(rec, chunks, d);
            }
            catch { }
            if (rec.source != "none" && d.Positive.Length == 0 && d.Negative.Length == 0 && d.Characters.Count == 0
                && !(rec.source == "other_ai" && d.Params.Count > 0)) // 参数都拆出来了，就是没写提示词：不要把参数那一行当成提示词
                SplitUcPrompt(StripStealthPrefix(rec.prompt), d); // 兜底：显示缓存原文（行首「[UC] 」之后为负向）
            foreach (Match m in PromptLoraTagRe.Matches(d.Positive)) d.AddLora(m.Groups[1].Value, m.Groups[2].Value);
            if (!string.IsNullOrEmpty(rec.model) && !d.Params.Any(p => (string)p[0] == "模型")) d.Params.Insert(0, new object[] { "模型", rec.model });

            return new Dictionary<string, object>
            {
                { "ok", true }, { "id", rec.id }, { "source", rec.source },
                { "stealth", (rec.prompt ?? "").StartsWith(StealthPrefix, StringComparison.Ordinal) },
                { "positive", d.Positive }, { "negative", d.Negative }, { "characters", d.Characters },
                { "loras", d.Loras }, { "params", d.Params }, { "has_workflow", hasWorkflow }, { "gen", d.Gen }, { "gens", d.Gens }
            };
        }

        // ---------- 读取单张图片的原始元数据块（按文件头魔数分流，与扫描逻辑一致） ----------
        private static Dictionary<string, string> ReadRawMetadataChunks(ImageRecord rec)
        {
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (rec == null || rec.source == "none" || !File.Exists(rec.path)) return chunks;
#if !KOKOMI_ANDROID
            if (rec.tomatoMeta) return ReadTomatoRawChunks(rec); // 参数藏在还原后的图里（TomatoLibrary.cs）
#endif
            var blob = new StringBuilder();
            bool isPng = false, isLosslessWebp = false;
            try
            {
                using (var fs = new FileStream(rec.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
                {
                    byte[] head = new byte[12];
                    int n = ReadExact(fs, head, 0, 12);
                    if (n >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
                    {
                        isPng = true; int w, h; byte ct;
                        fs.Seek(8, SeekOrigin.Begin);
                        chunks = ReadPngTextChunksFromStream(fs, out w, out h, out ct);
                    }
                    else if (n >= 12 && head[0] == 0x52 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x46 && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50)
                    {
                        bool lossless; fs.Seek(12, SeekOrigin.Begin); chunks = ReadWebpMetadataChunks(fs, blob, out lossless);
                        isLosslessWebp = lossless;
                    }
                    else if (n >= 2 && head[0] == 0xFF && head[1] == 0xD8)
                    {
                        fs.Seek(2, SeekOrigin.Begin); chunks = ReadJpegMetadataChunks(fs, blob);
                    }
                    else if (IsAvifHead(head, n)) { int aw, ah; chunks = ReadAvifMetadataChunks(fs, out aw, out ah); }
                }
            }
            catch (Exception ex) { NoteDiskBad(rec.path, ex, true); }
            if (isPng && (rec.prompt ?? "").StartsWith(StealthPrefix, StringComparison.Ordinal))
            {
                try { foreach (var kv in ReadStealthPng(rec.path, false)) chunks[kv.Key] = kv.Value; } catch { }
            }
            else if (isLosslessWebp && (rec.prompt ?? "").StartsWith(StealthPrefix, StringComparison.Ordinal))
            {
                try { foreach (var kv in ReadStealthWebp(rec.path, false)) chunks[kv.Key] = kv.Value; } catch { }
            }
            // JPEG / WebP：EXIF 里没整理出来时，再从原始文本里捞 JSON（ComfyUI 的 Workflow/Prompt、NAI 的 Comment）
            if (!isPng && blob.Length > 0 && !chunks.ContainsKey("prompt") && !chunks.ContainsKey("workflow") && !chunks.ContainsKey("Comment"))
                MergeBlobJsonIntoChunks(blob.ToString(), chunks);
            return chunks;
        }

        /// <summary>JPEG/WebP 的 EXIF/XMP 文本里可能夹带多个 JSON（ComfyUI 的 Workflow/Prompt、NAI 的 Comment），逐个识别。</summary>
        private static void MergeBlobJsonIntoChunks(string blob, Dictionary<string, string> chunks)
        {
            foreach (string js in ExtractJsonObjects(blob, 8))
            {
                IDictionary<string, object> obj = null;
                try { obj = NewJson().DeserializeObject(js) as IDictionary<string, object>; } catch { }
                if (obj == null) continue;
                if (obj.ContainsKey("nodes") && obj.ContainsKey("links")) { if (!chunks.ContainsKey("workflow")) chunks["workflow"] = js; }
                else if (obj.Values.Any(v => v is IDictionary<string, object> && ((IDictionary<string, object>)v).ContainsKey("class_type"))) { if (!chunks.ContainsKey("prompt")) chunks["prompt"] = js; }
                else if (obj.ContainsKey("uc") || obj.ContainsKey("v4_prompt") || (obj.ContainsKey("prompt") && obj.ContainsKey("steps"))) { if (!chunks.ContainsKey("Comment")) chunks["Comment"] = js; }
            }
        }

        private static List<string> ExtractJsonObjects(string text, int maxCount)
        {
            var res = new List<string>();
            int i = 0;
            while (i < text.Length && res.Count < maxCount)
            {
                int start = text.IndexOf('{', i);
                if (start < 0) break;
                int depth = 0, end = -1;
                bool inStr = false, esc = false;
                for (int j = start; j < text.Length; j++)
                {
                    char c = text[j];
                    if (inStr) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inStr = false; continue; }
                    if (c == '"') inStr = true;
                    else if (c == '{') depth++;
                    else if (c == '}' && --depth == 0) { end = j; break; }
                }
                if (end < 0) break;
                res.Add(text.Substring(start, end - start + 1));
                i = end + 1;
            }
            return res;
        }

        // ---------- NovelAI ----------
        private static void FillNovelAiDetail(ImageRecord rec, Dictionary<string, string> chunks, PromptDetail d)
        {
            IDictionary<string, object> c = null;
            // Takoma 生图站的图：参数和 NovelAI 一样，另外多一栏自己的记录（提示词模板、用了哪些通配符……），有这一栏就是
            bool takoma = GetDict(chunks, "Takoma").Length > 0 || GetDict(chunks, "TakomaParams").Length > 0;
            if (takoma) d.Gen += 'k';
            string comment = GetDict(chunks, "Comment");
            if (comment.Length > 0) { try { c = DeserializeLooseJson(comment) as IDictionary<string, object>; } catch { } }
            if (c == null)
            {
                string text = GetDict(chunks, "Description");
                SplitNaiUc(text.Length > 0 ? text : StripStealthPrefix(rec.prompt), d);
                return;
            }
            d.Positive = FirstNonEmpty(JNestedStr(c, "v4_prompt", "caption", "base_caption"), JStr(c, "prompt"), GetDict(chunks, "Description"));
            d.Negative = FirstNonEmpty(JNestedStr(c, "v4_negative_prompt", "caption", "base_caption"), JStr(c, "uc"));

            var posChars = JNestedList(c, "v4_prompt", "caption", "char_captions");
            // use_coords = false 时官网是「AI 自动决定位置」，坐标只是默认的 0.5 / 0.5，不能显示成 C3（v2.9）
            var v4p = JGet(c, "v4_prompt") as IDictionary<string, object>;
            bool useCoords = v4p != null && JGet(v4p, "use_coords") is bool && (bool)JGet(v4p, "use_coords");
            var negChars = JNestedList(c, "v4_negative_prompt", "caption", "char_captions");
            for (int i = 0; i < posChars.Count; i++)
            {
                var pc = posChars[i] as IDictionary<string, object>;
                if (pc == null) continue;
                var nc = i < negChars.Count ? negChars[i] as IDictionary<string, object> : null;
                d.Characters.Add(new Dictionary<string, object>
                {
                    { "prompt", JStr(pc, "char_caption") }, { "negative", nc != null ? JStr(nc, "char_caption") : "" }, { "position", useCoords ? NaiCenterLabel(pc) : "AI 自动" }
                });
            }

            object w, h;
            if (c.TryGetValue("width", out w) && c.TryGetValue("height", out h)) d.AddParam("尺寸", ToInvariantString(w) + " × " + ToInvariantString(h));
            d.AddParam("步数", JGet(c, "steps"));
            d.AddParam("CFG (scale)", JGet(c, "scale"));
            d.AddParam("CFG Rescale", JGet(c, "cfg_rescale"));
            d.AddParam("采样器", JGet(c, "sampler"));
            d.AddParam("噪声调度", JGet(c, "noise_schedule"));
            d.AddParam("种子", JGet(c, "seed"));
            if (JGet(c, "sm") is bool && (bool)JGet(c, "sm")) d.AddParam("SMEA", (JGet(c, "sm_dyn") is bool && (bool)JGet(c, "sm_dyn")) ? "SMEA + DYN" : "SMEA");
            FillNaiGens(c, d);
            d.AddParam("软件", GetDict(chunks, "Software"));
            if (takoma) d.AddParam("生图网站", "Takoma");
        }

        // ---------- NAI 生成方式：图生图 / 放大增强 / 局部重绘 / 精准参考（PR，旧名角色参考 CR）/ Vibe ----------
        // NAI 只把「用了什么、强度多少」写进图里，不写用的是哪张参考图。字段（用本机真图核对过）：
        //   request_type：PromptGenerateRequest = 文生图，Img2ImgRequest = 图生图，NativeInfillingRequest = 局部重绘；
        //   upscaled_enhance = true（带 upscaled_width / height）= 官网的「放大增强」，也是一种图生图；
        //   director_reference_* = 精准参考 / 角色参考（两个名字、同一组字段），类型在 descriptions[].caption.base_caption；
        //   reference_*_multiple（旧版没有 _multiple）= Vibe Transfer。没用到时这些字段也在，只是空列表 / null / 0。
        // 代号：i 图生图，e 放大增强，m 局部重绘，r 精准参考，v Vibe
        private static void FillNaiGens(IDictionary<string, object> c, PromptDetail d)
        {
            string rt = JStr(c, "request_type");
            if (rt.IndexOf("infill", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var i2 = JGet(c, "img2img") as IDictionary<string, object>;
                AddNaiGen(d, 'm', "局部重绘", JoinDots(NumText("强度", JGet(i2 ?? c, "strength")), NumText("噪声", JGet(i2 ?? c, "noise"))));
            }
            else if (rt.IndexOf("img2img", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string how = JoinDots(NumText("强度", JGet(c, "strength")), NumText("噪声", JGet(c, "noise")));
                if (JGet(c, "upscaled_enhance") is bool && (bool)JGet(c, "upscaled_enhance"))
                {
                    string uw = ToInvariantString(JGet(c, "upscaled_width")), uh = ToInvariantString(JGet(c, "upscaled_height"));
                    AddNaiGen(d, 'e', "放大增强", JoinDots(how, uw.Length > 0 && uh.Length > 0 ? "放大到 " + uw + " × " + uh : ""));
                }
                else AddNaiGen(d, 'i', "图生图", how);
            }

            var rs = JItems(c, "director_reference_strengths"); var rd = JItems(c, "director_reference_descriptions"); var r2 = JItems(c, "director_reference_secondary_strengths");
            int n = Math.Max(rs.Count, rd.Count);
            if (n == 0) n = Math.Max(JItems(c, "director_references").Count, JItems(c, "director_reference_images").Count); // 第三方工具的写法
            if (n > 0)
            {
                var each = new List<string>();
                for (int k = 0; k < n; k++)
                {
                    string type = k < rd.Count ? NaiReferenceType(JNestedStr(rd[k] as IDictionary<string, object>, "caption", "base_caption")) : "";
                    double x; // 还原度 = 1 - 第二强度；官网默认是 1（第二强度 0），不是默认值时才写出来
                    string fid = k < r2.Count && TryNum(r2[k], out x) && x > 0 ? "还原度 " + (1 - x).ToString("0.##", CultureInfo.InvariantCulture) : "";
                    each.Add(JoinDots(type, k < rs.Count ? NumText("强度", rs[k]) : "", fid));
                }
                AddNaiGen(d, 'r', "精准参考（PR / CR）", NumberedList(each));
            }

            var vs = JItems(c, "reference_strength_multiple"); var vi = JItems(c, "reference_information_extracted_multiple");
            n = Math.Max(Math.Max(vs.Count, vi.Count), JItems(c, "reference_image_multiple").Count);
            double one;
            if (n > 0)
            {
                var each = new List<string>();
                for (int k = 0; k < n; k++) each.Add(JoinDots(k < vs.Count ? NumText("强度", vs[k]) : "", k < vi.Count ? NumText("信息提取", vi[k]) : ""));
                AddNaiGen(d, 'v', "Vibe Transfer", NumberedList(each));
            }
            else if (TryNum(JGet(c, "reference_strength"), out one) && one > 0) // 早期只能放一张时的写法
                AddNaiGen(d, 'v', "Vibe Transfer", JoinDots(NumText("强度", one), NumText("信息提取", JGet(c, "reference_information_extracted"))));
        }

        private static void AddNaiGen(PromptDetail d, char code, string name, string info)
        {
            d.Gen += code;
            d.Gens.Add(new Dictionary<string, object> { { "code", code.ToString() }, { "name", name }, { "info", info } });
        }

        private static string NaiReferenceType(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0) return "";
            return string.Join(" + ", s.Split('&').Select(x =>
            {
                string t = x.Trim(), low = t.ToLowerInvariant(), tail = "";
                // V5 的后缀：_mainoutfit = 勾了「保持同一套服装」，_anyoutfit = 服装不限
                if (low.EndsWith("_mainoutfit", StringComparison.Ordinal)) { low = low.Substring(0, low.Length - 11); tail = "（同一套服装）"; }
                else if (low.EndsWith("_anyoutfit", StringComparison.Ordinal)) { low = low.Substring(0, low.Length - 10); tail = "（服装不限）"; }
                switch (low) { case "character": return "角色" + tail; case "style": return "画风" + tail; case "outfit": case "costume": case "clothing": return "服装" + tail; default: return t; }
            }));
        }

        private static List<object> JItems(IDictionary<string, object> c, string key)
        {
            var res = new List<object>(); var l = JGet(c, key) as IList;
            if (l != null) foreach (var x in l) if (x != null) res.Add(x);
            return res;
        }

        private static bool TryNum(object v, out double x) { return double.TryParse(ToInvariantString(v), NumberStyles.Float, CultureInfo.InvariantCulture, out x); }
        private static string NumText(string label, object v) { double x; return TryNum(v, out x) ? label + " " + x.ToString("0.##", CultureInfo.InvariantCulture) : ""; }
        private static string JoinDots(params string[] parts) { return string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p))); }
        private static string NumberedList(List<string> each) { return each.Count == 1 ? each[0] : each.Count + " 张：" + string.Join("；", each.Select((x, i) => (i + 1) + ") " + x)); }

        private static void SplitNaiUc(string text, PromptDetail d) { SplitUcPrompt(text, d); }

        /// <summary>缓存文本的正 / 负向拆分：第一行以「[UC] 」开头的行起为负向（NAI 与 ComfyUI 缓存文本同一格式）。</summary>
        private static void SplitUcPrompt(string text, PromptDetail d)
        {
            text = text ?? "";
            int idx = text.StartsWith("[UC] ", StringComparison.Ordinal) ? 0 : text.IndexOf("\n[UC] ", StringComparison.Ordinal);
            if (idx > 0) idx++;
            if (idx >= 0) { d.Positive = text.Substring(0, idx).Trim(); d.Negative = text.Substring(idx + 5).Trim(); }
            else d.Positive = text.Trim();
        }

        /// <summary>NAI 角色坐标（0.1~0.9）换算为官网 5×5 网格标签，如 C3。</summary>
        private static string NaiCenterLabel(IDictionary<string, object> charCaption)
        {
            var centers = JGet(charCaption, "centers") as IList;
            if (centers == null || centers.Count == 0) return "";
            var c0 = centers[0] as IDictionary<string, object>;
            if (c0 == null) return "";
            double x, y;
            if (!double.TryParse(ToInvariantString(JGet(c0, "x")), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return "";
            if (!double.TryParse(ToInvariantString(JGet(c0, "y")), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return "";
            int col = Math.Max(0, Math.Min(4, (int)Math.Round((x - 0.1) / 0.2)));
            int row = Math.Max(0, Math.Min(4, (int)Math.Round((y - 0.1) / 0.2)));
            string cell = "ABCDE"[col].ToString() + (row + 1);
            // 新版官网可以自由拖放位置（如 x 0.27 / y 0.57），不在 5×5 格点上时写「约 B3」并附上坐标
            bool onGrid = Math.Abs(x - (0.1 + col * 0.2)) < 0.011 && Math.Abs(y - (0.1 + row * 0.2)) < 0.011;
            return onGrid ? cell : "约 " + cell + "（x " + x.ToString("0.00", CultureInfo.InvariantCulture) + " · y " + y.ToString("0.00", CultureInfo.InvariantCulture) + "）";
        }

        // ---------- A1111 / Forge parameters ----------
        private static void FillA1111Detail(ImageRecord rec, Dictionary<string, string> chunks, PromptDetail d)
        {
            string foreignModel, text = ForeignToA1111(chunks, out foreignModel) ?? GetDict(chunks, "parameters"); // SwarmUI / Fooocus 等：整理成 WebUI 的写法再拆
            if (text.Length == 0) text = StripStealthPrefix(rec.prompt);
            text = text.Replace("\r\n", "\n").Trim();
            if (text.StartsWith("{") && text.IndexOf("\nSteps: ", StringComparison.Ordinal) < 0) { d.Positive = text; return; } // 认不出的 JSON 元数据：原样展示（提示词本身写成 JSON 的照常拆）

            int stepsIdx = text.LastIndexOf("\nSteps: ", StringComparison.Ordinal);
            if (stepsIdx < 0 && text.StartsWith("Steps: ", StringComparison.Ordinal)) stepsIdx = 0; // 整段只有参数、没写提示词（提示词自己以「Steps: 」开头的，参数行还在后面，走上一句）
            string head = stepsIdx >= 0 ? text.Substring(0, stepsIdx) : text;
            string paramLine = stepsIdx >= 0 ? text.Substring(stepsIdx).Trim() : "";
            const string negMark = "Negative prompt:";
            int negIdx = head.StartsWith(negMark, StringComparison.Ordinal) ? 0 : head.IndexOf("\n" + negMark, StringComparison.Ordinal);
            if (negIdx >= 0)
            {
                d.Positive = head.Substring(0, negIdx).Trim();
                d.Negative = head.Substring(negIdx).Trim().Substring(negMark.Length).Trim();
            }
            else d.Positive = head.Trim();

            if (paramLine.Length > 20000) paramLine = paramLine.Substring(0, 20000);
            try
            {
                foreach (Match m in A1111ParamRe.Matches(paramLine))
                {
                    string k = m.Groups[1].Value.Trim(), v = m.Groups[2].Value.Trim();
                    if (k.Length == 0 || v.Length == 0 || v == "?") continue; // ? = 别的工具没写步数
                    if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"') v = v.Substring(1, v.Length - 2).Replace("\\\"", "\"");
                    string label;
                    d.AddParam(A1111KeyLabels.TryGetValue(k, out label) ? label : k, v);
                }
            }
            catch (RegexMatchTimeoutException) { }
        }

        // ---------- ComfyUI（API 格式 prompt 图：从主采样器反向追踪正/负向条件） ----------
        /// <summary>
        /// 主采样器 = 首轮采样：正向条件不直接来自另一个采样器（+2）、重绘幅度为 1 且不是从中间步开始（高清修复 / 二次采样，+1）；
        /// 不在「保存 / 预览图片」上游的采样器 +10（悬空的分支）。同级取节点号最小。识别模型（MetadataClassify）与右侧详情共用。
        /// </summary>
        private static string FindComfyMainSampler(IDictionary<string, object> graph, HashSet<string> reach, out int samplerCount, out int bestRank)
        {
            var list = RankComfySamplers(graph, reach);
            samplerCount = list.Count;
            bestRank = list.Count > 0 ? list[0].Value : int.MaxValue;
            return list.Count > 0 ? list[0].Key : null;
        }

        /// <summary>全部采样器按「主采样器」优先级排序（rank 小在前，同级节点号小在前）。</summary>
        private static List<KeyValuePair<string, int>> RankComfySamplers(IDictionary<string, object> graph, HashSet<string> reach)
        {
            var res = new List<KeyValuePair<string, int>>();
            foreach (var kv in graph.OrderBy(x => ComfyNodeOrder(x.Key)))
            {
                var node = kv.Value as IDictionary<string, object>;
                if (!IsComfySamplerNode(node)) continue;
                var inputs = ComfyInputs(node);
                int rank = 0;
                string upId; int upSlot; object upNode;
                if (inputs.ContainsKey("positive") && TryParseComfyLink(inputs["positive"], out upId, out upSlot) && graph.TryGetValue(upId, out upNode) && IsComfySamplerNode(upNode as IDictionary<string, object>)) rank += 2;
                double dn, st;
                if (double.TryParse(ToInvariantString(JGet(inputs, "denoise")), NumberStyles.Float, CultureInfo.InvariantCulture, out dn) && dn < 0.999) rank += 1;
                else if (double.TryParse(ToInvariantString(JGet(inputs, "start_at_step")), NumberStyles.Float, CultureInfo.InvariantCulture, out st) && st > 0) rank += 1;
                if (reach != null && !reach.Contains(kv.Key)) rank += 10;
                res.Add(new KeyValuePair<string, int>(kv.Key, rank));
            }
            // 稳定排序：同 rank 保持节点号顺序
            return res.Select((x, i) => new { x, i }).OrderBy(t => t.x.Value).ThenBy(t => t.i).Select(t => t.x).ToList();
        }

        /// <summary>采样器的正 / 负向条件来源：SamplerCustomAdvanced 等经 guider（CFGGuider / BasicGuider）转一层。</summary>
        private static IDictionary<string, object> ComfySamplerCondSource(IDictionary<string, object> graph, IDictionary<string, object> sampler)
        {
            object guiderLink;
            if (sampler != null && sampler.TryGetValue("guider", out guiderLink)) { var gi = ResolveComfyLinkInputs(graph, guiderLink); if (gi != null) return gi; }
            // pipe 采样器：沿 pipe（easy pipeIn / pipeOut / fullLoader…）找到带 positive / negative 的节点
            var cur = sampler;
            for (int i = 0; cur != null && i < 8 && !cur.ContainsKey("positive"); i++)
            {
                object pl;
                if (!cur.TryGetValue("pipe", out pl) && !cur.TryGetValue("basic_pipe", out pl)) break;
                cur = ResolveComfyLinkInputs(graph, pl);
            }
            if (cur != null && cur.ContainsKey("positive")) return cur;
            return sampler ?? new Dictionary<string, object>();
        }

        private static void FillComfyDetail(ImageRecord rec, Dictionary<string, string> chunks, PromptDetail d)
        {
            IDictionary<string, object> graph = ParseComfyApiGraph(GetDict(chunks, "prompt"));
            if (graph == null)
            {
                // 没有 API 格式图：保存节点写了 A1111 参数就按它显示；否则把界面格式 workflow 转成图再追踪
                if (GetDict(chunks, "parameters").Trim().Length > 0) { FillA1111Detail(rec, chunks, d); return; }
                graph = ConvertComfyUiWorkflow(GetDict(chunks, "workflow"));
            }
            if (graph == null) { SplitUcPrompt(StripStealthPrefix(rec.prompt), d); return; }

            var ordered = graph.OrderBy(kv => ComfyNodeOrder(kv.Key)).ToList();
            var ranked = RankComfySamplers(graph, ComfyImageOutputAncestors(graph));
            int samplerCount = ranked.Count;
            string samplerId = ranked.Count > 0 ? ranked[0].Key : null;
            // 同级有多个采样器时，取模型与缓存里识别出的模型一致的那个（与扫描时的选择保持一致）
            if (ranked.Count > 1 && !string.IsNullOrEmpty(rec.model))
                foreach (var cand in ranked)
                {
                    if (cand.Value > ranked[0].Value) break;
                    if (TraceComfyModelFromSampler(graph, cand.Key) == rec.model) { samplerId = cand.Key; break; }
                }
            IDictionary<string, object> sampler = samplerId != null ? ComfyInputs(graph[samplerId] as IDictionary<string, object>) : null;

            if (sampler != null)
            {
                IDictionary<string, object> condSrc = ComfySamplerCondSource(graph, sampler);
                object posLink = condSrc.ContainsKey("positive") ? condSrc["positive"] : (condSrc.ContainsKey("conditioning") ? condSrc["conditioning"] : JGet(condSrc, "cond1") ?? JGet(condSrc, "conditioning1")); // 后两个：DualCFGGuider（OmniGen2 等）
                object negLink = condSrc.ContainsKey("negative") ? condSrc["negative"] : null;
                d.Positive = string.Join("\n\n", CollectComfyTexts(graph, posLink, false).ToArray());
                d.Negative = string.Join("\n\n", CollectComfyTexts(graph, negLink, true).ToArray());

                var paramSources = new List<IDictionary<string, object>> { sampler };
                foreach (string k in new[] { "noise", "sampler", "sigmas", "guider" })
                {
                    object l;
                    if (sampler.TryGetValue(k, out l)) { var si = ResolveComfyLinkInputs(graph, l); if (si != null) paramSources.Add(si); }
                }
                AddComfyParam(d, graph, paramSources, "种子", "seed", "noise_seed");
                AddComfyParam(d, graph, paramSources, "步数", "steps");
                AddComfyParam(d, graph, paramSources, "CFG", "cfg");
                AddComfyParam(d, graph, paramSources, "采样器", "sampler_name");
                AddComfyParam(d, graph, paramSources, "调度器", "scheduler");
                AddComfyParam(d, graph, paramSources, "重绘幅度", "denoise");
            }
            else
            {
                // 没有采样器：API 生图节点（GPT Image / Gemini …）的提示词输入；再不行显示缓存原文
                string apiId;
                string apiModel = DetectComfyApiModel(graph, ComfyImageOutputAncestors(graph), out apiId);
                var api = apiId != null ? ComfyInputs(graph[apiId] as IDictionary<string, object>) : null;
                if (api != null)
                {
                    var pos = new List<string>(); var neg = new List<string>();
                    foreach (string k in new[] { "prompt", "positive", "text", "positive_prompt", "user_prompt" }) { object v; if (api.TryGetValue(k, out v)) pos.AddRange(CollectComfyTexts(graph, v, false)); }
                    foreach (string k in new[] { "negative", "negative_prompt" }) { object v; if (api.TryGetValue(k, out v)) neg.AddRange(CollectComfyTexts(graph, v, true)); }
                    d.Positive = string.Join("\n\n", pos.Distinct().ToArray());
                    d.Negative = string.Join("\n\n", neg.Distinct().ToArray());
                    d.AddParam("生图 API", apiModel.StartsWith(ApiModelPrefix, StringComparison.Ordinal) ? apiModel.Substring(ApiModelPrefix.Length) : apiModel);
                    d.AddParam("种子", JGet(api, "seed"));
                    d.AddParam("尺寸", JGet(api, "size"));
                    d.AddParam("比例", JGet(api, "aspect_ratio"));
                }
                if (d.Positive.Length == 0 && d.Negative.Length == 0) SplitUcPrompt(StripStealthPrefix(rec.prompt), d);
            }

            foreach (var kv in ordered)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null) continue;
                string ct = ComfyClassType(node);
                if (ct.IndexOf("FluxGuidance", StringComparison.OrdinalIgnoreCase) >= 0) d.AddParam("Flux Guidance", JGet(inputs, "guidance"));
                if (ct.IndexOf("Latent", StringComparison.OrdinalIgnoreCase) >= 0 && ct.IndexOf("Empty", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string w = ToInvariantString(JGet(inputs, "width")), h = ToInvariantString(JGet(inputs, "height"));
                    if (w.Length > 0 && h.Length > 0) d.AddParam("尺寸", w + " × " + h);
                }
            }
            if (samplerCount > 1) d.AddParam("采样节点", samplerCount + " 个（以上取自节点 #" + samplerId + "）");
            CollectComfyLoras(ordered, d);
        }

        private static void AddComfyParam(PromptDetail d, IDictionary<string, object> graph, List<IDictionary<string, object>> sources, string label, params string[] keys)
        {
            foreach (var src in sources)
                foreach (string k in keys)
                {
                    string v = ToInvariantString(ComfyLinkedValue(graph, JGet(src, k), keys));
                    if (v.Length > 0) { d.AddParam(label, v); return; }
                }
        }

        /// <summary>
        /// 参数不是直接写着、而是从别的节点接进来的（种子节点、PrimitiveInt……）：顺着连线往上取，最多 6 层。
        /// 上游只认同名的一格和 value / int / float / number；要算一下才知道的（加减乘除节点）取不到就不显示，不猜。
        /// </summary>
        private static object ComfyLinkedValue(IDictionary<string, object> graph, object v, string[] keys)
        {
            string id; int slot; double num;
            if (!TryParseComfyLink(v, out id, out slot)) return v; // 直接写着的
            for (int hop = 0; hop < 6 && TryParseComfyLink(v, out id, out slot); hop++)
            {
                var up = ResolveComfyLinkInputs(graph, v);
                if (up == null) return null;
                v = null;
                foreach (string k in keys) if ((v = JGet(up, k)) != null) break;
                if (v != null) continue;
                foreach (string k in new[] { "value", "int", "float", "number" })
                    if ((v = JGet(up, k)) != null) { if (v is string && !double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out num)) v = null; break; } // 算式不是数字
            }
            return v is IList || v is bool ? null : v;
        }

        private static bool IsComfySamplerNode(IDictionary<string, object> node)
        {
            var inputs = ComfyInputs(node);
            // easy fullkSampler / ImpactKSamplerBasicPipe 等经 pipe 取模型与条件
            return inputs != null && ComfyClassType(node).IndexOf("sampler", StringComparison.OrdinalIgnoreCase) >= 0
                && (inputs.ContainsKey("positive") || inputs.ContainsKey("guider") || inputs.ContainsKey("pipe") || inputs.ContainsKey("basic_pipe"));
        }

        private static List<string> CollectComfyTexts(IDictionary<string, object> graph, object link, bool negative)
        {
            var res = new List<string>();
            string id; int slot;
            if (TryParseComfyLink(link, out id, out slot)) WalkComfyCond(graph, id, negative, 0, new HashSet<string>(), res);
            else { string s = link as string; if (!string.IsNullOrWhiteSpace(s)) res.Add(s.Trim()); }
            return res;
        }

        private static void WalkComfyCond(IDictionary<string, object> graph, string id, bool negative, int depth, HashSet<string> visited, List<string> res)
        {
            if (depth > 30 || !visited.Add(id + (negative ? ":n" : ":p"))) return;
            object nodeObj;
            if (!graph.TryGetValue(id, out nodeObj)) return;
            var node = nodeObj as IDictionary<string, object>;
            var inputs = ComfyInputs(node);
            if (inputs == null) return;
            if (ComfyClassType(node).IndexOf("ZeroOut", StringComparison.OrdinalIgnoreCase) >= 0) { AddUnique(res, "（ConditioningZeroOut：空条件）"); return; }

            // 同时接收 positive / negative 的透传节点（ControlNetApplyAdvanced、KSampler (Efficient) 等）：
            // 各节点输出槽编号约定不一，按当前追踪的正/负极性选择同名输入，而不是按槽号
            if (inputs.ContainsKey("positive") && inputs.ContainsKey("negative"))
            {
                string pid; int ps;
                object sel = inputs[negative ? "negative" : "positive"];
                if (TryParseComfyLink(sel, out pid, out ps)) WalkComfyCond(graph, pid, negative, depth + 1, visited, res);
                else { string st = sel as string; if (st != null && LooksLikePromptText(st) && st.Trim().Length > 0) AddUnique(res, st.Trim()); } // Efficient Loader 等把提示词直接写在加载器里
                return;
            }
            bool isLoader = ComfyClassType(node).IndexOf("loader", StringComparison.OrdinalIgnoreCase) >= 0; // 加载器的「prompt_writer」等选项不是提示词
            foreach (var kv in inputs)
            {
                string s = kv.Value as string;
                if (s != null)
                {
                    if (!isLoader && IsComfyTextKey(kv.Key) && LooksLikePromptText(s)) AddUnique(res, s.Trim());
                    continue;
                }
                if (IsComfyNonTextLinkKey(kv.Key)) continue;
                string cid; int cs;
                if (TryParseComfyLink(kv.Value, out cid, out cs)) WalkComfyCond(graph, cid, negative, depth + 1, visited, res);
            }
        }

        private static bool IsComfyTextKey(string key)
        {
            string k = key.ToLowerInvariant();
            if (k.StartsWith("temp")) return false;
            // text_device / prompt_mode / string_format / text_encoder 之类是选项，不是文本
            if (k.Contains("device") || k.Contains("mode") || k.Contains("format") || k.Contains("method") || k.Contains("delimiter") || k.Contains("separator")
                || k.Contains("path") || k.Contains("file") || k.Contains("dir") || k.Contains("_type") || k.Contains("lang") || k.Contains("encoder")
                || k.Contains("seed") || k.Contains("count") || k.Contains("length") || k.Contains("weight") || k.Contains("strength") || k.Contains("token")
                || k.Contains("system") || k.Contains("instruction") || k.Contains("rule"))   // 提示词扩写 / 打标 LLM 节点的系统提示与规则
                return false;
            return k.Contains("text") || k.Contains("prompt") || k.Contains("string") || k.Contains("wildcard") || k == "value" || k.StartsWith("positive")
                || k == "clip_l" || k == "clip_g" || k == "t5xxl"; // CLIPTextEncodeFlux / SD3 的文本输入
        }

        private static bool IsComfyNonTextLinkKey(string key)
        {
            if (ComfyNonTextInputs.Contains(key)) return true;
            string k = key.ToLowerInvariant();
            return k.Contains("clip") || k.Contains("model") || k.Contains("vae") || k.Contains("mask") || k.Contains("latent")
                || k.Contains("upscale") || k.Contains("control") || k.Contains("image");
        }

        private static bool LooksLikePromptText(string s)
        {
            string t = s.Trim().ToLowerInvariant();
            if (t.Length == 0) return false;
            string[] fileExts = { ".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".png", ".jpg", ".jpeg", ".webp", ".gguf" };
            return !fileExts.Any(e => t.EndsWith(e));
        }

        private static void CollectComfyLoras(List<KeyValuePair<string, object>> ordered, PromptDetail d)
        {
            foreach (var kv in ordered)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null || ComfyClassType(node).IndexOf("lora", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string ln = JGet(inputs, "lora_name") as string;
                if (!string.IsNullOrEmpty(ln) && !ln.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    string wm = ToInvariantString(JGet(inputs, "strength_model"));
                    if (wm.Length == 0) wm = ToInvariantString(JGet(inputs, "strength"));
                    string wc = ToInvariantString(JGet(inputs, "strength_clip"));
                    d.AddLora(CleanModelName(ln), (wc.Length > 0 && wc != wm) ? (wm + " / clip " + wc) : wm);
                }
                foreach (var ikv in inputs)
                {
                    // WeiLin 等节点把 LoRA 列表存成 JSON 字符串：[{"name":..., "weight":...}]（temp_* 为界面临时数据，跳过）
                    string sv = ikv.Value as string;
                    if (sv != null && sv.TrimStart().StartsWith("[") && !ikv.Key.StartsWith("temp", StringComparison.OrdinalIgnoreCase) && sv.IndexOf("name", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        IList arr = null;
                        try { arr = NewJson().DeserializeObject(sv) as IList; } catch { }
                        if (arr != null)
                            foreach (object o in arr)
                            {
                                var ld = o as IDictionary<string, object>;
                                if (ld == null) continue;
                                object en;
                                if ((ld.TryGetValue("on", out en) || ld.TryGetValue("enabled", out en) || ld.TryGetValue("active", out en)) && en is bool && !(bool)en) continue;
                                string n = FirstNonEmpty(JStr(ld, "name"), JStr(ld, "lora"), JStr(ld, "lora_name"));
                                if (n.Length > 0) d.AddLora(CleanModelName(n), FirstNonEmpty(JStr(ld, "weight"), JStr(ld, "strength"), JStr(ld, "model_weight")));
                            }
                        continue;
                    }
                    var sub = ikv.Value as IDictionary<string, object>; // rgthree Power Lora Loader: lora_1 = { on, lora, strength }
                    if (sub != null && sub.ContainsKey("lora"))
                    {
                        object on;
                        if (sub.TryGetValue("on", out on) && on is bool && !(bool)on) continue;
                        string n = sub["lora"] as string;
                        if (!string.IsNullOrEmpty(n) && !n.Equals("None", StringComparison.OrdinalIgnoreCase)) d.AddLora(CleanModelName(n), ToInvariantString(JGet(sub, "strength")));
                    }
                    else if (ikv.Key.StartsWith("lora_name_", StringComparison.OrdinalIgnoreCase)) // LoRA Stacker
                    {
                        string n = ikv.Value as string;
                        if (string.IsNullOrEmpty(n) || n.Equals("None", StringComparison.OrdinalIgnoreCase)) continue;
                        string idx = ikv.Key.Substring("lora_name_".Length);
                        string w = ToInvariantString(JGet(inputs, "lora_wt_" + idx));
                        if (w.Length == 0) w = ToInvariantString(JGet(inputs, "model_str_" + idx));
                        d.AddLora(CleanModelName(n), w);
                    }
                }
            }
        }

        private static IDictionary<string, object> ResolveComfyLinkInputs(IDictionary<string, object> graph, object link)
        {
            string id; int slot; object nodeObj;
            if (!TryParseComfyLink(link, out id, out slot) || !graph.TryGetValue(id, out nodeObj)) return null;
            return ComfyInputs(nodeObj as IDictionary<string, object>);
        }

        private static bool TryParseComfyLink(object v, out string id, out int slot)
        {
            id = null; slot = 0;
            var list = v as IList;
            if (list == null || v is string || list.Count != 2 || list[0] == null) return false;
            id = Convert.ToString(list[0], CultureInfo.InvariantCulture);
            return int.TryParse(ToInvariantString(list[1]), out slot) && !string.IsNullOrEmpty(id);
        }

        private static string ComfyClassType(IDictionary<string, object> node) { return node == null ? "" : JStr(node, "class_type"); }
        private static IDictionary<string, object> ComfyInputs(IDictionary<string, object> node) { return node == null ? null : JGet(node, "inputs") as IDictionary<string, object>; }

        private static int ComfyNodeOrder(string key)
        {
            int n;
            string head = (key ?? "").Split(':')[0];
            return int.TryParse(head, out n) ? n : int.MaxValue;
        }

        // ---------- ComfyUI 工作流导出（优先 UI 格式 workflow，其次 API 格式 prompt；两者都可直接拖进 ComfyUI） ----------
        private static byte[] ExportComfyWorkflow(ImageRecord rec, out string fileName)
        {
            fileName = null;
            if (rec == null || rec.source != "comfyui") return null;
            var chunks = ReadRawMetadataChunks(rec);
            string wf = GetDict(chunks, "workflow").Trim(), api = GetDict(chunks, "prompt").Trim();
            string stem = Path.GetFileNameWithoutExtension(rec.name);
            if (wf.StartsWith("{")) { fileName = stem + "_workflow.json"; return Encoding.UTF8.GetBytes(wf); }
            if (api.StartsWith("{") && api.IndexOf("class_type", StringComparison.Ordinal) >= 0) { fileName = stem + "_api.json"; return Encoding.UTF8.GetBytes(api); }
            return null;
        }

        private static string BuildAttachmentDisposition(string fileName)
        {
            return BuildContentDisposition("attachment", string.IsNullOrEmpty(fileName) ? "workflow.json" : fileName);
        }

        /// <summary>type = attachment（下载）或 inline（照常显示，但浏览器拖出 / 另存时用这个文件名）。</summary>
        private static string BuildContentDisposition(string type, string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) fileName = "file";
            var ascii = new StringBuilder();
            foreach (char c in fileName) ascii.Append(c >= 0x20 && c < 0x7F && c != '"' && c != '\\' ? c : '_');
            return type + "; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(fileName);
        }

        // ---------- JSON 小工具 ----------
        private static object JGet(IDictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v : null; }
        private static string JStr(IDictionary<string, object> d, string key) { return ToInvariantString(JGet(d, key)); }

        private static object JNested(IDictionary<string, object> d, params string[] path)
        {
            object cur = d;
            foreach (string k in path) { var cd = cur as IDictionary<string, object>; if (cd == null) return null; cur = JGet(cd, k); }
            return cur;
        }
        private static string JNestedStr(IDictionary<string, object> d, params string[] path) { return ToInvariantString(JNested(d, path)); }
        private static IList JNestedList(IDictionary<string, object> d, params string[] path) { return (JNested(d, path) as IList) ?? new ArrayList(); }

        private static string FirstNonEmpty(params string[] values) { foreach (string v in values) if (!string.IsNullOrWhiteSpace(v)) return v.Trim(); return ""; }
        private static void AddUnique(List<string> list, string s) { if (!list.Contains(s)) list.Add(s); }
    }
}
