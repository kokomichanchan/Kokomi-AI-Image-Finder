using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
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
        // 缓存里每条提示词文本的上限（审查 S7）。NAI 99.9% 在 9k 以内；超长的多是工作流里夹带的 API 返回体等杂项。
        private const int MaxCachedPromptChars = 20000;
        // ComfyUI「其它文本」（既不在正向也不在负向链路上的字符串）最多保留多少字，避免笔记 / 日志撑爆缓存
        private const int MaxComfyOtherTextChars = 6000;
        private const string UcMarker = "[UC] ";
        private const string MainPromptMarker = "[主提示词] "; // 只在主提示词和 Description / prompt 不一样时出现（v1.47）

        private static void ClassifyPngChunks(Dictionary<string, string> chunks, MetaResult res)
        {
            if (chunks == null || chunks.Count == 0) return;
            string sw = (GetDict(chunks, "Software") + " " + GetDict(chunks, "Source")).ToLowerInvariant();
            string cmt = GetDict(chunks, "Comment");
            bool isNai = sw.IndexOf("novelai", StringComparison.Ordinal) >= 0
                || (chunks.ContainsKey("uc") && (chunks.ContainsKey("prompt") || chunks.ContainsKey("Description")))
                || (cmt.IndexOf("\"uc\"", StringComparison.Ordinal) >= 0 && (cmt.IndexOf("\"prompt\"", StringComparison.Ordinal) >= 0 || cmt.IndexOf("\"v4_prompt\"", StringComparison.Ordinal) >= 0));
            string prefix = GetDict(chunks, "_from_stealth") == "1" ? "[隐写识别]\n" : "";

            if (isNai) { res.Source = "novelai"; res.Model = ExtractNovelAiModel(chunks); res.Prompt = CapPrompt((prefix + FormatNovelAiPrompt(chunks)).Trim()); return; }
            string comfyP = GetDict(chunks, "prompt"), comfyW = GetDict(chunks, "workflow");
            if (comfyP.IndexOf("class_type", StringComparison.Ordinal) >= 0 || comfyW.IndexOf("\"nodes\"", StringComparison.Ordinal) >= 0)
            {
                res.Source = "comfyui";
                string model, prompt;
                AnalyzeComfy(comfyP, comfyW, GetDict(chunks, "parameters"), out model, out prompt);
                res.Model = model;
                res.Prompt = CapPrompt((prefix + prompt).Trim());
                return;
            }
            string foreignModel, foreign = ForeignToA1111(chunks, out foreignModel); // SwarmUI / Fooocus / InvokeAI / Draw Things / Easy Diffusion / Midjourney（MetaForeign.cs）
            if (foreign != null)
            {
                res.Source = "other_ai";
                res.Model = foreignModel.Length > 0 ? CleanMainModelName(foreignModel) : ExtractOtherAiModel(foreign);
                res.Prompt = CapPrompt((prefix + foreign).Trim());
                return;
            }
            string other = GetDict(chunks, "parameters");
            if (string.IsNullOrEmpty(other)) other = GetDict(chunks, "invokeai_metadata");
            if (string.IsNullOrEmpty(other)) other = GetDict(chunks, "Dream");
            if (!string.IsNullOrEmpty(other)) { res.Source = "other_ai"; res.Model = ExtractOtherAiModel(other); res.Prompt = CapPrompt((prefix + other.Trim()).Trim()); }
        }

        private static string CapPrompt(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= MaxCachedPromptChars) return s;
            int cut = MaxCachedPromptChars;
            if (char.IsHighSurrogate(s[cut - 1])) cut--;
            return s.Substring(0, cut);
        }

        // ---------- 模型名清理 ----------
        private static readonly string[] ModelFileExts = new string[] { ".safetensors", ".ckpt", ".sft", ".pt", ".pth", ".bin", ".gguf" };

        /// <summary>LoRA 等名字：只取文件名、去扩展名。</summary>
        private static string CleanModelName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim().Trim('"', '\'').Trim().Replace('/', '\\');
            int slash = s.LastIndexOf('\\');
            if (slash >= 0 && slash < s.Length - 1) s = s.Substring(slash + 1);
            s = StripModelExt(s).Trim();
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        private static string StripModelExt(string s)
        {
            foreach (string ext in ModelFileExts) if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && s.Length > ext.Length) return s.Substring(0, s.Length - ext.Length);
            return s;
        }

        // 只看文件名分不出是哪个模型时（turbo.safetensors、transformer/diffusion_pytorch_model.safetensors），带上父目录名
        private static readonly Regex GenericModelStemRe = new Regex(@"^(?:model|models|transformer|transformers|diffusion_pytorch_model|diffusion_model|pytorch_model|unet|dit|turbo|base|main|checkpoint|ckpt|weights?|model[\-_.]fp16|.*-\d{5}-of-\d{5})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GenericModelDirRe = new Regex(@"^(?:models?|diffusion_models|unet|unets|checkpoints?|transformers?|dit|stable-diffusion|comfyui|[a-z]:)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>主模型名：取文件名去扩展名；文件名是 turbo / model / transformer 这类通用名时保留最近一级有意义的父目录（如「krea2/turbo」）。</summary>
        private static string CleanMainModelName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim().Trim('"', '\'').Trim().Replace('/', '\\').TrimEnd('\\');
            string[] segs = s.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) return "";
            string last = StripModelExt(segs[segs.Length - 1]).Trim();
            string name = last;
            if (GenericModelStemRe.IsMatch(last))
            {
                for (int i = segs.Length - 2; i >= 0; i--)
                {
                    string seg = segs[i].Trim();
                    if (seg.Length == 0 || GenericModelDirRe.IsMatch(seg)) continue;
                    name = seg + "/" + last;
                    break;
                }
            }
            return name.Length > 80 ? name.Substring(0, 80) : name;
        }

        // ---------- NovelAI ----------
        private static bool IsNaiPlaceholderModel(string s)
        {
            string t = (s ?? "").Trim();
            return t.Length == 0 || t.Equals("NovelAI", StringComparison.OrdinalIgnoreCase) || t.Equals("Cleaned", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractNovelAiModel(Dictionary<string, string> chunks)
        {
            string src = GetDict(chunks, "Source").Trim();
            // 正常情况：Source = 「NovelAI Diffusion V5 0ADF9AB7」
            if (!IsNaiPlaceholderModel(src)) return src.Length > 80 ? src.Substring(0, 80) : src;
            string comment = GetDict(chunks, "Comment");
            if (!string.IsNullOrEmpty(comment))
            {
                try
                {
                    var obj = DeserializeLooseJson(comment) as IDictionary<string, object>;
                    if (obj != null)
                    {
                        string v = JStr(obj, "source");
                        if (!IsNaiPlaceholderModel(v)) return Trunc80(v);
                        // 新版官网 JPEG 的 Comment 里带 model_name + model_hash（「NovelAI Diffusion V5」「0ADF9AB7」）
                        string mn = JStr(obj, "model_name"), mh = JStr(obj, "model_hash");
                        if (mn.Length > 0) return Trunc80(mh.Length > 0 && mn.IndexOf(mh, StringComparison.OrdinalIgnoreCase) < 0 ? mn + " " + mh : mn);
                        v = JStr(obj, "model");
                        if (!IsNaiPlaceholderModel(v)) return Trunc80(v);
                        if (obj.ContainsKey("v4_prompt") && src.Length == 0) return "NovelAI V4+";
                    }
                }
                catch { }
            }
            // WebP / JPEG 的 EXIF 只有 Software 一栏时，里面就是「NovelAI Diffusion V5 0ADF9AB7」
            string sw = GetDict(chunks, "Software").Trim();
            if (sw.IndexOf("Diffusion", StringComparison.OrdinalIgnoreCase) >= 0 && sw.IndexOf("NovelAI", StringComparison.OrdinalIgnoreCase) >= 0) return Trunc80(sw);
            // 占位名（Cleaned = 清元数据工具留的标记）照原样保留，型号确实未知，系列归「NovelAI（未知型号）」（审查 S3）
            return src.Length > 0 ? src : "NovelAI";
        }

        private static string Trunc80(string s) { s = (s ?? "").Trim(); return s.Length > 80 ? s.Substring(0, 80) : s; }

        private static string ExtractOtherAiModel(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            try
            {
                // 先看参数那一行：提示词排在它前面，里面也可能写着「model: xxx」
                int st = text.LastIndexOf("\nSteps: ", StringComparison.Ordinal);
                Match m = st >= 0 ? A1111ModelRe.Match(text, st) : null;
                if (m == null || !m.Success) m = A1111ModelRe.Match(text);
                if (m.Success) return CleanMainModelName(m.Groups[1].Value);
                Match jm = JsonModelNameRe.Match(text);
                if (jm.Success) return CleanMainModelName(jm.Groups[1].Value);
                // Civitai 站内生成：没有 Model 字段，底模写在「Civitai resources」里（type = checkpoint 的 modelName + modelVersionName）
                Match cm = CivitaiCheckpointRe.Match(text);
                if (cm.Success) return Trunc80(cm.Groups[1].Value + (cm.Groups[2].Success && cm.Groups[2].Value.Length > 0 ? " " + cm.Groups[2].Value : ""));
                // SwarmUI：{"sui_image_params": {"model": "xxx.safetensors", ...}}
                if (text.IndexOf("sui_image_params", StringComparison.Ordinal) >= 0)
                {
                    Match sm = SwarmModelRe.Match(text);
                    if (sm.Success) return CleanMainModelName(sm.Groups[1].Value);
                }
                return "";
            }
            catch (RegexMatchTimeoutException) { return ""; }
        }

        private static readonly Regex SwarmModelRe = new Regex(@"""model""\s*:\s*""([^""]+)""", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));
        private static readonly Regex CivitaiCheckpointRe = new Regex(@"""type""\s*:\s*""checkpoint""[^{}]*?""modelName""\s*:\s*""([^""]+)""(?:[^{}]*?""modelVersionName""\s*:\s*""([^""]*)"")?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));

        private static string FormatNovelAiPrompt(Dictionary<string, string> chunks)
        {
            var parts = new List<string>();
            string desc = GetDict(chunks, "Description").Trim();
            if (!string.IsNullOrEmpty(desc)) parts.Add(desc);
            string comment = GetDict(chunks, "Comment");
            if (!string.IsNullOrEmpty(comment))
            {
                try
                {
                    var obj = DeserializeLooseJson(comment) as IDictionary<string, object>;
                    if (obj != null)
                    {
                        if (obj.ContainsKey("prompt") && obj["prompt"] != null) { string p = obj["prompt"].ToString().Trim(); if (!string.IsNullOrEmpty(p) && !parts.Any(x => SameIgnoringSpaces(x, p))) parts.Add(p); }
                        // NAI V4+ 的主提示词（右栏优先显示的就是它）：第三方工具 / 改过元数据的图可能只写了这一栏，Description 和 prompt 是空的或另一段文字
                        // （见过 Description / prompt 写一篇小作文、主提示词写「There's nothing here」的），以前不写进缓存，右栏看得到、搜索和过滤规则却看不到（v1.47）。
                        // 和前两栏都不一样时单独标成「[主提示词] 」，过滤规则按它判断（和右栏显示的一致）
                        string basePos = JNestedStr(obj, "v4_prompt", "caption", "base_caption").Trim();
                        if (basePos.Length > 0 && !(parts.Count > 0 && parts.All(x => SameIgnoringSpaces(x, basePos)))) parts.Add(MainPromptMarker + basePos);
                        // NAI V4+ 角色提示词：写进缓存文本，使角色名可被搜索（放在 [UC] 之前，正向/负向拆分不受影响）
                        AppendNaiCharCaptions(obj, "v4_prompt", "[角色{0}] ", parts);
                        string ucText = obj.ContainsKey("uc") && obj["uc"] != null ? obj["uc"].ToString().Trim() : "";
                        if (ucText.Length > 0) parts.Add("[UC] " + ucText);
                        string baseNeg = JNestedStr(obj, "v4_negative_prompt", "caption", "base_caption").Trim();
                        if (baseNeg.Length > 0 && !SameIgnoringSpaces(baseNeg, ucText)) parts.Add("[UC] " + baseNeg);
                        AppendNaiCharCaptions(obj, "v4_negative_prompt", "[角色{0} 负向] ", parts);
                    }
                    else parts.Add(comment.Length > 1500 ? comment.Substring(0, 1500) : comment);
                }
                catch { parts.Add(comment.Length > 1500 ? comment.Substring(0, 1500) : comment); }
            }
            else if (chunks.ContainsKey("prompt"))
            {
                string p = GetDict(chunks, "prompt").Trim(); if (!string.IsNullOrEmpty(p)) parts.Add(p);
                string uc = GetDict(chunks, "uc").Trim(); if (!string.IsNullOrEmpty(uc)) parts.Add("[UC] " + uc);
            }
            return string.Join("\n", parts.ToArray());
        }

        /// <summary>两段文字除了空白以外是否一样（同一段提示词在各栏里常常只差首尾空格或连续空格）。</summary>
        private static bool SameIgnoringSpaces(string a, string b)
        {
            a = a ?? ""; b = b ?? "";
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && char.IsWhiteSpace(a[i])) i++;
                while (j < b.Length && char.IsWhiteSpace(b[j])) j++;
                if (i >= a.Length || j >= b.Length) return i >= a.Length && j >= b.Length;
                if (a[i] != b[j]) return false;
                i++; j++;
            }
        }

        private static void AppendNaiCharCaptions(IDictionary<string, object> comment, string key, string labelFormat, List<string> parts)
        {
            var list = JNestedList(comment, key, "caption", "char_captions");
            for (int i = 0; i < list.Count; i++)
            {
                var cc = list[i] as IDictionary<string, object>;
                string t = cc != null ? JStr(cc, "char_caption") : "";
                if (t.Length > 0) parts.Add(string.Format(labelFormat, i + 1) + t);
            }
        }

        // =====================================================================================
        // ComfyUI（审查 S1）：定位主采样器 → 沿 model 连线回溯到加载器；没有采样器时识别 API 生图节点；都不行才用旧的「第一个像模型文件的字符串」。
        // 提示词：能追踪到主采样器（或 API 节点）时缓存为「正向 + 其它文本 + "[UC] " + 负向」，与 NAI 的格式一致，供搜索拆分正向 / 负向。
        // =====================================================================================

        private static void AnalyzeComfy(string promptJson, string workflowJson, string parameters, out string model, out string prompt)
        {
            model = ""; prompt = "";
            _comfyModelVia = "";
            IDictionary<string, object> apiGraph = ParseComfyApiGraph(promptJson);
            IDictionary<string, object> uiGraph = null;
            bool uiTried = false;
            parameters = (parameters ?? "").Trim();

            // 1) API 格式图（PNG 的 prompt 块）：最准
            if (apiGraph != null) { AnalyzeComfyGraph(apiGraph, ref model, ref prompt); if (model.Length > 0) _comfyModelVia = "api-" + _comfyGraphVia; }

            // 2) 只有界面格式 workflow：把它转成同样的图再追踪（忽略停用 / 绕过的节点，展开子图）
            if (apiGraph == null || model.Length == 0)
            {
                uiGraph = ConvertComfyUiWorkflow(workflowJson); uiTried = true;
                if (uiGraph != null)
                {
                    string uiPrompt = "";
                    string uiModel = "";
                    AnalyzeComfyGraph(uiGraph, ref uiModel, ref uiPrompt);
                    if (model.Length == 0 && uiModel.Length > 0) { model = uiModel; _comfyModelVia = "ui-" + _comfyGraphVia; }
                    if (prompt.Length == 0 && parameters.Length == 0) prompt = uiPrompt;
                }
            }

            // 3) 保存节点写的 A1111 风格 parameters（「Model: xxx」+ 提示词）
            if (parameters.Length > 0)
            {
                if (model.Length == 0)
                {
                    string pm = ExtractOtherAiModel(parameters);
                    if (!IsNonGenerativeModelName(pm)) { model = pm; if (pm.Length > 0) _comfyModelVia = "parameters"; }   // 保存节点偶尔把放大模型记成 Model
                }
                if (prompt.Length == 0) prompt = ConvertA1111ToUcPrompt(parameters);
            }

            // 4) 兜底：旧的启发式（跳过放大 / 检测 / 打标模型）
            if (model.Length == 0)
            {
                if (apiGraph != null) { model = ComfyModelHeuristic(apiGraph); if (model.Length > 0) _comfyModelVia = "heuristic-api"; }
                if (model.Length == 0)
                {
                    if (!uiTried) { uiGraph = ConvertComfyUiWorkflow(workflowJson); uiTried = true; }
                    if (uiGraph != null) { model = ComfyModelHeuristic(uiGraph); if (model.Length > 0) _comfyModelVia = "heuristic-ui"; }
                }
            }
            if (prompt.Length == 0)
            {
                // 追踪不到主采样器：沿用旧格式（不加 [UC]，全部算正向），但去掉明显不是提示词的杂项（API 返回体、文件名、JSON）
                if (apiGraph != null) prompt = ComfyFallbackTexts(apiGraph);
                else if (uiGraph != null) prompt = ComfyFallbackTexts(uiGraph);
                else prompt = ExtractComfyPrompts(!string.IsNullOrEmpty(promptJson) ? promptJson : workflowJson);
            }
        }

        /// <summary>在一张（API 格式或由界面格式转换来的）图上找主采样器 / API 节点，得出模型名与格式化后的提示词。</summary>
        // 只供诊断 / 测试：最近一次 AnalyzeComfy 的模型名来自哪一步（每个线程各自一份）
        [ThreadStatic] private static string _comfyModelVia;
        [ThreadStatic] private static string _comfyGraphVia;

        private static void AnalyzeComfyGraph(IDictionary<string, object> graph, ref string model, ref string prompt)
        {
            _comfyGraphVia = "";
            HashSet<string> reach = ComfyImageOutputAncestors(graph);
            var ranked = RankComfySamplers(graph, reach);
            string samplerId = ranked.Count > 0 ? ranked[0].Key : null;
            int rank = ranked.Count > 0 ? ranked[0].Value : int.MaxValue;
            string apiId = null, apiModel = "";
            if (samplerId == null || rank >= 10) apiModel = DetectComfyApiModel(graph, reach, out apiId);

            if (samplerId != null && !(rank >= 10 && apiModel.Length > 0))
            {
                if (model.Length == 0)
                {
                    // 同级的几个采样器里，跳过模型是放大 / 检测模型的那个（如用 KSampler 跑 SeedVR2 放大）
                    string first = null, firstId = null;
                    foreach (var cand in ranked)
                    {
                        if (cand.Value > rank) break;
                        string m = TraceComfyModelFromSampler(graph, cand.Key);
                        if (first == null) { first = m; firstId = cand.Key; }
                        if (m.Length > 0 && !IsNonGenerativeModelName(m)) { model = m; samplerId = cand.Key; break; }
                    }
                    // 只剩放大模型（用 KSampler 跑 SeedVR2 的纯放大流程）：不把它当主模型，模型留空；提示词仍取这个采样器
                    if (model.Length == 0 && first != null) { samplerId = firstId; if (!IsNonGenerativeModelName(first)) model = first; }
                    _comfyGraphVia = "sampler";
                }
                var sampler = ComfyInputs(graph[samplerId] as IDictionary<string, object>);
                if (prompt.Length == 0)
                {
                    IDictionary<string, object> condSrc = ComfySamplerCondSource(graph, sampler);
                    object posLink = condSrc.ContainsKey("positive") ? condSrc["positive"] : (condSrc.ContainsKey("conditioning") ? condSrc["conditioning"] : null);
                    object negLink = condSrc.ContainsKey("negative") ? condSrc["negative"] : null;
                    var pos = CleanCondTexts(CollectComfyTexts(graph, posLink, false));
                    var neg = CleanCondTexts(CollectComfyTexts(graph, negLink, true));
                    prompt = FormatComfyPrompt(pos, CollectComfyOtherTexts(graph, pos, neg), neg);
                }
                if (model.Length == 0 && samplerId != null && apiModel.Length == 0) apiModel = DetectComfyApiModel(graph, reach, out apiId);
                if (model.Length == 0 && apiModel.Length > 0) { model = apiModel; _comfyGraphVia = "apinode"; }
                return;
            }
            if (apiModel.Length > 0)
            {
                if (model.Length == 0) { model = apiModel; _comfyGraphVia = "apinode"; }
                if (prompt.Length == 0)
                {
                    var api = ComfyInputs(graph[apiId] as IDictionary<string, object>);
                    var pos = new List<string>(); var neg = new List<string>();
                    foreach (string k in new[] { "prompt", "positive", "text", "positive_prompt", "user_prompt" })
                    { object v; if (api.TryGetValue(k, out v)) pos.AddRange(CleanCondTexts(CollectComfyTexts(graph, v, false))); }
                    foreach (string k in new[] { "negative", "negative_prompt" })
                    { object v; if (api.TryGetValue(k, out v)) neg.AddRange(CleanCondTexts(CollectComfyTexts(graph, v, true))); }
                    pos = pos.Distinct().ToList(); neg = neg.Distinct().ToList();
                    if (pos.Count > 0 || neg.Count > 0) prompt = FormatComfyPrompt(pos, CollectComfyOtherTexts(graph, pos, neg), neg);
                }
            }
        }

        private static List<string> CleanCondTexts(List<string> texts)
        {
            var res = new List<string>();
            foreach (string t in texts)
            {
                if (string.IsNullOrWhiteSpace(t) || t.StartsWith("（ConditioningZeroOut", StringComparison.Ordinal)) continue;
                string s = t.Trim();
                if (!res.Contains(s)) res.Add(s);
            }
            return res;
        }

        /// <summary>正向（每段一行起）→ 其它文本 → 「[UC] 负向」。文本里自带的行首「[UC] 」改写掉，免得被误当成负向起点。</summary>
        private static string FormatComfyPrompt(List<string> pos, List<string> others, List<string> neg)
        {
            var sb = new StringBuilder();
            foreach (string s in pos) { if (sb.Length > 0) sb.Append('\n'); sb.Append(EscapeUcLines(s)); }
            int otherBudget = MaxComfyOtherTextChars;
            foreach (string s in others)
            {
                if (s.Length > otherBudget) continue;
                otherBudget -= s.Length;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(EscapeUcLines(s));
            }
            if (neg.Count > 0)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(UcMarker);
                for (int i = 0; i < neg.Count; i++) { if (i > 0) sb.Append('\n'); sb.Append(neg[i]); }
            }
            return sb.ToString();
        }

        private static string EscapeUcLines(string s)
        {
            if (s.StartsWith(UcMarker, StringComparison.Ordinal)) s = "[UC]: " + s.Substring(UcMarker.Length);
            return s.IndexOf("\n" + UcMarker, StringComparison.Ordinal) >= 0 ? s.Replace("\n" + UcMarker, "\n[UC]: ") : s;
        }

        /// <summary>A1111 文本 → 「正向 + [UC] 负向」（Steps 参数行不进提示词）。</summary>
        private static string ConvertA1111ToUcPrompt(string text)
        {
            text = (text ?? "").Replace("\r\n", "\n").Trim();
            if (text.Length == 0) return "";
            if (text.StartsWith("{")) return text;
            int stepsIdx = text.StartsWith("Steps: ", StringComparison.Ordinal) ? 0 : text.LastIndexOf("\nSteps: ", StringComparison.Ordinal);
            string head = stepsIdx >= 0 ? text.Substring(0, stepsIdx) : text;
            const string negMark = "Negative prompt:";
            int negIdx = head.StartsWith(negMark, StringComparison.Ordinal) ? 0 : head.IndexOf("\n" + negMark, StringComparison.Ordinal);
            string pos = negIdx >= 0 ? head.Substring(0, negIdx).Trim() : head.Trim();
            string neg = negIdx >= 0 ? head.Substring(negIdx).Trim().Substring(negMark.Length).Trim() : "";
            var p = new List<string>(); if (pos.Length > 0) p.Add(pos);
            var n = new List<string>(); if (neg.Length > 0) n.Add(neg);
            return FormatComfyPrompt(p, new List<string>(), n);
        }

        // ---------- 图解析 ----------
        private static readonly Regex JsonNanRe = new Regex(@"(?<=[:\[,]\s*)-?(?:NaN|Infinity)(?=\s*[,\]\}])", RegexOptions.Compiled);

        private static object DeserializeLooseJson(string json)
        {
            try { return NewJson().DeserializeObject(json); }
            catch
            {
                // ComfyUI 偶尔写出 NaN / Infinity（Python json 默认允许），JavaScriptSerializer 不认
                bool nan = json.IndexOf("NaN", StringComparison.Ordinal) >= 0 || json.IndexOf("Infinity", StringComparison.Ordinal) >= 0;
                if (nan) { try { return NewJson().DeserializeObject(JsonNanRe.Replace(json, "null")); } catch { } }
                // 有的工具把 Danbooru 的 \( \{ 原样写进 JSON，或者字符串里直接有换行：改成合规的写法再试一次（v1.47）
                string t = json.TrimStart();
                if (t.Length == 0 || (t[0] != '{' && t[0] != '[')) return null;
                string fixedJson = FixJsonEscapes(t);
                if (fixedJson == t) return null;
                try { return NewJson().DeserializeObject(nan ? JsonNanRe.Replace(fixedJson, "null") : fixedJson); } catch { return null; }
            }
        }

        private static IDictionary<string, object> ParseComfyApiGraph(string promptJson)
        {
            if (string.IsNullOrEmpty(promptJson) || promptJson.IndexOf("class_type", StringComparison.Ordinal) < 0) return null;
            var d = DeserializeLooseJson(promptJson) as IDictionary<string, object>;
            if (d == null) return null;
            foreach (var kv in d) if (kv.Value is IDictionary<string, object> && ((IDictionary<string, object>)kv.Value).ContainsKey("class_type")) return d;
            return null;
        }

        /// <summary>
        /// 界面格式 workflow（nodes + links）→ 与 API 格式相同结构的图：节点号 → { class_type, inputs, _ui }。
        /// 停用（mode 2）的节点丢弃；绕过（mode 4）的节点在解析连线时按类型透传；Reroute、GetNode/SetNode、PrimitiveNode 解开；
        /// 子图（definitions.subgraphs）按实例展开，内部节点号为「实例号:内部号」，跨子图边界的连线接上。
        /// 控件值没有名字时：像提示词的字符串记为 text / text_1…，其余记为 widget_N。
        /// </summary>
        private sealed class UiScope
        {
            public string Prefix = "";
            public readonly Dictionary<string, IDictionary<string, object>> Nodes = new Dictionary<string, IDictionary<string, object>>(StringComparer.Ordinal);
            public readonly Dictionary<string, string[]> Links = new Dictionary<string, string[]>(StringComparer.Ordinal); // 连线号 → { 源节点, 源槽, 类型 }
            public UiScope Parent;
            public IDictionary<string, object> Instance;   // 子图实例节点（在 Parent 里）
            public IDictionary<string, object> Def;        // 子图定义
        }

        private sealed class UiContext
        {
            public readonly Dictionary<string, IDictionary<string, object>> SubgraphDefs = new Dictionary<string, IDictionary<string, object>>(StringComparer.Ordinal);
            public readonly Dictionary<string, KeyValuePair<UiScope, IDictionary<string, object>>> SetNodes = new Dictionary<string, KeyValuePair<UiScope, IDictionary<string, object>>>(StringComparer.Ordinal);
            public readonly Dictionary<string, UiScope> ChildScopes = new Dictionary<string, UiScope>(StringComparer.Ordinal); // 实例全名 → 子作用域
        }

        private static IDictionary<string, object> ConvertComfyUiWorkflow(string workflowJson)
        {
            if (string.IsNullOrEmpty(workflowJson) || workflowJson.IndexOf("\"nodes\"", StringComparison.Ordinal) < 0) return null;
            var wf = DeserializeLooseJson(workflowJson) as IDictionary<string, object>;
            if (wf == null) return null;
            var ctx = new UiContext();
            foreach (object o in JNestedList(wf, "definitions", "subgraphs"))
            {
                var d = o as IDictionary<string, object>;
                if (d != null) { string id = JStr(d, "id"); if (id.Length > 0) ctx.SubgraphDefs[id] = d; }
            }
            var root = BuildUiScope(JGet(wf, "nodes") as IList, JGet(wf, "links") as IList, "", null, null, null);
            if (root.Nodes.Count == 0) return null;
            var allScopes = new List<UiScope>();
            CollectUiScopes(root, ctx, allScopes, 0);
            foreach (var sc in allScopes)
                foreach (var n in sc.Nodes.Values)
                    if (JStr(n, "type") == "SetNode")
                    {
                        string nm = UiFirstWidgetString(n);
                        if (nm.Length > 0 && !ctx.SetNodes.ContainsKey(nm)) ctx.SetNodes[nm] = new KeyValuePair<UiScope, IDictionary<string, object>>(sc, n);
                    }

            var graph = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var sc in allScopes)
                foreach (var kv in sc.Nodes)
                {
                    var n = kv.Value;
                    int mode = UiNodeMode(n);
                    if (mode == 2 || mode == 4) continue;
                    string type = JStr(n, "type");
                    if (type == "Reroute" || type == "GetNode" || type == "SetNode" || type == "PrimitiveNode" || type == "Note" || type == "MarkdownNote") continue;
                    var inputs = new Dictionary<string, object>(StringComparer.Ordinal);
                    LabelUiWidgets(n, type, inputs);
                    var inList = JGet(n, "inputs") as IList;
                    if (inList != null)
                        foreach (object io in inList)
                        {
                            var inp = io as IDictionary<string, object>;
                            if (inp == null) continue;
                            string name = JStr(inp, "name"), linkId = ToInvariantString(JGet(inp, "link"));
                            if (name.Length == 0 || linkId.Length == 0) continue;
                            object resolved = ResolveUiLink(sc, linkId, ctx, 0);
                            if (resolved != null) inputs[name] = resolved;
                        }
                    graph[sc.Prefix + kv.Key] = new Dictionary<string, object> { { "class_type", type }, { "inputs", inputs }, { "_ui", true } };
                }
            return graph.Count > 0 ? graph : null;
        }

        private static UiScope BuildUiScope(IList nodes, IList linkList, string prefix, UiScope parent, IDictionary<string, object> instance, IDictionary<string, object> def)
        {
            var sc = new UiScope { Prefix = prefix, Parent = parent, Instance = instance, Def = def };
            if (nodes != null)
                foreach (object o in nodes)
                {
                    var n = o as IDictionary<string, object>;
                    if (n == null) continue;
                    string id = ToInvariantString(JGet(n, "id"));
                    if (id.Length > 0 && !sc.Nodes.ContainsKey(id)) sc.Nodes[id] = n;
                }
            if (linkList != null)
                foreach (object o in linkList)
                {
                    var ld = o as IDictionary<string, object>;
                    if (ld != null) { sc.Links[JStr(ld, "id")] = new string[] { JStr(ld, "origin_id"), JStr(ld, "origin_slot"), JStr(ld, "type") }; continue; }
                    var arr = o as IList;
                    if (arr != null && !(o is string) && arr.Count >= 3)
                        sc.Links[ToInvariantString(arr[0])] = new string[] { ToInvariantString(arr[1]), ToInvariantString(arr[2]), arr.Count >= 6 ? ToInvariantString(arr[5]) : "" };
                }
            return sc;
        }

        /// <summary>递归展开启用中的子图实例（最多 4 层）。</summary>
        private static void CollectUiScopes(UiScope sc, UiContext ctx, List<UiScope> all, int depth)
        {
            all.Add(sc);
            if (depth >= 4) return;
            foreach (var kv in sc.Nodes)
            {
                IDictionary<string, object> def;
                if (!ctx.SubgraphDefs.TryGetValue(JStr(kv.Value, "type"), out def)) continue;
                int mode = UiNodeMode(kv.Value);
                if (mode == 2 || mode == 4) continue;
                var child = BuildUiScope(JGet(def, "nodes") as IList, JGet(def, "links") as IList, sc.Prefix + kv.Key + ":", sc, kv.Value, def);
                ctx.ChildScopes[sc.Prefix + kv.Key] = child;
                CollectUiScopes(child, ctx, all, depth + 1);
            }
        }

        private static int UiNodeMode(IDictionary<string, object> n)
        {
            int m;
            return int.TryParse(ToInvariantString(JGet(n, "mode")), out m) ? m : 0;
        }

        private static string UiFirstWidgetString(IDictionary<string, object> n)
        {
            var wv = JGet(n, "widgets_values") as IList;
            return (wv != null && wv.Count > 0) ? (wv[0] as string ?? "") : "";
        }

        private static object ResolveUiLink(UiScope sc, string linkId, UiContext ctx, int depth)
        {
            string[] l;
            if (depth > 40 || sc == null || !sc.Links.TryGetValue(linkId, out l)) return null;
            int slot;
            int.TryParse(l[1], out slot);
            if (l[0] == "-10")
            {
                // 子图的输入口：接到实例节点在外层的同序号输入
                if (sc.Parent == null || sc.Instance == null) return null;
                // 按子图定义里该输入口的名字找实例上的同名输入（实例的 inputs 顺序不一定与定义一致）
                var defInputs = JGet(sc.Def, "inputs") as IList;
                var defIn = defInputs != null && slot >= 0 && slot < defInputs.Count ? defInputs[slot] as IDictionary<string, object> : null;
                string inName = defIn != null ? JStr(defIn, "name") : "";
                var inList = JGet(sc.Instance, "inputs") as IList;
                IDictionary<string, object> inp = null;
                int idx = -1;
                if (inList != null)
                {
                    for (int i = 0; i < inList.Count && inp == null; i++)
                    {
                        var d = inList[i] as IDictionary<string, object>;
                        if (d != null && inName.Length > 0 && JStr(d, "name") == inName) { inp = d; idx = i; }
                    }
                    if (inp == null && inName.Length == 0 && slot < inList.Count) { inp = inList[slot] as IDictionary<string, object>; idx = slot; }
                }
                string outer = inp != null ? ToInvariantString(JGet(inp, "link")) : "";
                if (outer.Length > 0) return ResolveUiLink(sc.Parent, outer, ctx, depth + 1);
                // 提升到子图外的控件（如底模加载器子图的 unet_name）：取实例上的值
                object wv0 = UiInstanceWidgetValue(sc.Instance, inList, idx, inName);
                if (wv0 == null && inp == null && defInputs != null)
                {
                    // 旧版前端：实例不列出控件输入，widgets_values 按子图定义里「控件类」输入的顺序排列
                    var iwv = JGet(sc.Instance, "widgets_values") as IList;
                    if (iwv != null)
                    {
                        int k = 0, mine = -1, total = 0;
                        for (int i = 0; i < defInputs.Count; i++)
                        {
                            var d = defInputs[i] as IDictionary<string, object>;
                            string ty = d != null ? JStr(d, "type").ToUpperInvariant() : "";
                            if (!(ty == "COMBO" || ty == "INT" || ty == "FLOAT" || ty == "STRING" || ty == "BOOLEAN")) continue;
                            if (i == slot) mine = k;
                            k++; total++;
                        }
                        if (mine >= 0 && total == iwv.Count && (iwv[mine] is string || iwv[mine] is ValueType)) wv0 = iwv[mine];
                    }
                }
                return wv0;
            }
            IDictionary<string, object> src;
            if (!sc.Nodes.TryGetValue(l[0], out src)) return null;
            int mode = UiNodeMode(src);
            if (mode == 2) return null;
            string type = JStr(src, "type");
            if (type == "Reroute") return ResolveUiFirstInput(sc, src, null, ctx, depth);
            if (type == "GetNode")
            {
                KeyValuePair<UiScope, IDictionary<string, object>> setNode;
                return ctx.SetNodes.TryGetValue(UiFirstWidgetString(src), out setNode) ? ResolveUiFirstInput(setNode.Key, setNode.Value, null, ctx, depth) : null;
            }
            if (type == "PrimitiveNode")
            {
                var wv = JGet(src, "widgets_values") as IList;
                return (wv != null && wv.Count > 0) ? wv[0] : null;
            }
            if (mode == 4) return ResolveUiFirstInput(sc, src, l[2], ctx, depth); // 绕过：取同类型的输入透传
            UiScope child;
            if (ctx.ChildScopes.TryGetValue(sc.Prefix + l[0], out child))
            {
                // 子图实例的输出口：接到子图内部连到输出的那条线
                var outs = JGet(child.Def, "outputs") as IList;
                var od = outs != null && slot >= 0 && slot < outs.Count ? outs[slot] as IDictionary<string, object> : null;
                var linkIds = od != null ? JGet(od, "linkIds") as IList : null;
                if (linkIds != null && linkIds.Count > 0) return ResolveUiLink(child, ToInvariantString(linkIds[0]), ctx, depth + 1);
            }
            return new ArrayList { sc.Prefix + l[0], slot };
        }

        private static object UiInstanceWidgetValue(IDictionary<string, object> instance, IList inList, int slot, string defName)
        {
            var inp = inList != null && slot >= 0 && slot < inList.Count ? inList[slot] as IDictionary<string, object> : null;
            var w = inp != null ? JGet(inp, "widget") as IDictionary<string, object> : null;
            string name = w != null ? JStr(w, "name") : "";
            var named = JGet(instance, "widgets_values_named") as IDictionary<string, object>;
            object v;
            if (named != null)
            {
                if (name.Length > 0 && named.TryGetValue(name, out v)) return (v is string || v is ValueType) ? v : null;
                if (!string.IsNullOrEmpty(defName) && named.TryGetValue(defName, out v)) return (v is string || v is ValueType) ? v : null;
            }
            if (w == null) return null;
            var wv = JGet(instance, "widgets_values") as IList;
            if (wv == null) return null;
            int k = 0, total = 0, mine = -1;
            for (int i = 0; i < inList.Count; i++)
            {
                var d = inList[i] as IDictionary<string, object>;
                if (d == null || !(JGet(d, "widget") is IDictionary<string, object>)) continue;
                if (i == slot) mine = k;
                k++; total++;
            }
            if (mine < 0 || total != wv.Count) return null;
            v = wv[mine];
            return (v is string || v is ValueType) ? v : null;
        }

        private static object ResolveUiFirstInput(UiScope sc, IDictionary<string, object> node, string wantType, UiContext ctx, int depth)
        {
            var inList = JGet(node, "inputs") as IList;
            if (inList == null) return null;
            foreach (object io in inList)
            {
                var inp = io as IDictionary<string, object>;
                if (inp == null) continue;
                string linkId = ToInvariantString(JGet(inp, "link"));
                if (linkId.Length == 0) continue;
                if (!string.IsNullOrEmpty(wantType) && wantType != "*" && !string.Equals(JStr(inp, "type"), wantType, StringComparison.OrdinalIgnoreCase)) continue;
                return ResolveUiLink(sc, linkId, ctx, depth + 1);
            }
            return null;
        }

        private static void LabelUiWidgets(IDictionary<string, object> n, string type, Dictionary<string, object> inputs)
        {
            object wvObj = JGet(n, "widgets_values");
            var wd = wvObj as IDictionary<string, object>;
            if (wd != null) { foreach (var kv in wd) if (kv.Value is string || kv.Value is ValueType) inputs[kv.Key] = kv.Value; return; }
            var wv = wvObj as IList;
            if (wv == null || wvObj is string) return;
            var names = new List<string>();
            var inList = JGet(n, "inputs") as IList;
            if (inList != null)
                foreach (object io in inList)
                {
                    var inp = io as IDictionary<string, object>;
                    var w = inp != null ? JGet(inp, "widget") as IDictionary<string, object> : null;
                    if (w != null) { string wn = JStr(w, "name"); if (wn.Length > 0) names.Add(wn); }
                }
            if (names.Count == wv.Count && names.Count > 0)
            {
                for (int i = 0; i < wv.Count; i++) if (wv[i] is string || wv[i] is ValueType) inputs[names[i]] = wv[i];
                return;
            }
            if (LabelSeedWidgets(type, names, wv, inputs)) return;
            string lt = type.ToLowerInvariant();
            bool textNode = lt.Contains("text") || lt.Contains("prompt") || lt.Contains("string") || lt.Contains("wildcard") || lt.Contains("cliptextencode");
            int textIdx = 0;
            for (int i = 0; i < wv.Count; i++)
            {
                object v = wv[i];
                string s = v as string;
                if (s != null && LooksLikePromptText(s) && !LooksLikeModelFile(s) && (textNode || IsPromptishWidget(s)))
                {
                    inputs[textIdx == 0 ? "text" : "text_" + textIdx] = s;
                    textIdx++;
                }
                else if (s != null || v is ValueType) inputs["widget_" + i] = v;
            }
        }

        /// <summary>种子后面界面会多塞一个「生成后怎么变」（randomize / fixed……），个数和控件名对不上；老的工作流连控件名都没有。对得上才认，对不上照旧。</summary>
        private static bool LabelSeedWidgets(string type, List<string> names, IList wv, Dictionary<string, object> inputs)
        {
            if (LabelSeedWidgetsBy(type, names, wv, inputs)) return true;
            string order = type == "KSampler" ? "seed steps cfg sampler_name scheduler denoise"
                : type == "KSamplerAdvanced" ? "add_noise noise_seed steps cfg sampler_name scheduler start_at_step end_at_step return_with_leftover_noise" : null;
            return order != null && LabelSeedWidgetsBy(type, order.Split(' ').ToList(), wv, inputs);
        }
        private static bool LabelSeedWidgetsBy(string type, List<string> names, IList wv, Dictionary<string, object> inputs)
        {
            if (names.Count == 0 || wv.Count <= names.Count) return false;
            var got = new List<object>(); int j = 0, extra = wv.Count - names.Count;
            foreach (string nm in names)
            {
                if (j >= wv.Count) return false;
                object v = wv[j++]; got.Add(v); string s = v as string;
                if (s != null && s.Length > 0 && !IsComfyTextKey(nm) && IsPromptishWidget(s) && LooksLikePromptText(s) && type.IndexOf("sampler", StringComparison.OrdinalIgnoreCase) < 0) return false; // 名字看不出是提示词：照旧按内容认
                string next = extra > 0 && v is ValueType && j < wv.Count ? wv[j] as string : null;
                if (next == "fixed" || next == "randomize" || next == "increment" || next == "decrement") { j++; extra--; }
            }
            if (j != wv.Count) return false;
            for (int i = 0; i < got.Count; i++) if (got[i] is string || got[i] is ValueType) inputs[names[i]] = got[i];
            return true;
        }

        private static bool IsPromptishWidget(string s)
        {
            string t = s.Trim();
            if (t.Length < 2) return false;
            return t.IndexOf(' ') >= 0 || t.IndexOf(',') >= 0 || t.IndexOf('\n') >= 0 || t.Length >= 16;
        }

        /// <summary>从「保存 / 预览图片」节点往上游能到达的全部节点；图里没有这类节点时返回 null（不做限制）。</summary>
        private static HashSet<string> ComfyImageOutputAncestors(IDictionary<string, object> graph)
        {
            var roots = new List<string>();
            foreach (var kv in graph)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null) continue;
                string ct = ComfyClassType(node).ToLowerInvariant();
                if (!(ct.Contains("save") || ct.Contains("preview"))) continue;
                string id; int slot;
                foreach (var ikv in inputs)
                    if ((ikv.Key == "images" || ikv.Key == "image") && TryParseComfyLink(ikv.Value, out id, out slot)) { roots.Add(kv.Key); break; }
            }
            if (roots.Count == 0) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>(roots);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                if (!seen.Add(cur)) continue;
                object nodeObj;
                if (!graph.TryGetValue(cur, out nodeObj)) continue;
                var inputs = ComfyInputs(nodeObj as IDictionary<string, object>);
                if (inputs == null) continue;
                foreach (var ikv in inputs)
                {
                    string id; int slot;
                    if (TryParseComfyLink(ikv.Value, out id, out slot) && !seen.Contains(id)) stack.Push(id);
                }
            }
            return seen;
        }

        // ---------- 沿 model 连线回溯主模型 ----------
        private static readonly HashSet<string> ComfyLoaderModelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ckpt_name", "unet_name", "base_ckpt_name", "checkpoint_name", "diffusion_model", "model_name", "model_path", "dit", "dit_name",
            "transformer", "gguf_name", "model_file", "ckpt", "model", "modelname", "unet", "base_model_name"
        };
        private static readonly string[] ComfyModelLinkKeys = new string[] { "model", "unet", "MODEL", "base_model", "model1", "diffusion_model", "model_a" };
        private static readonly Regex EmsModelIdRe = new Regex(@"^EMS-\d+-EMS$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string TraceComfyModelFromSampler(IDictionary<string, object> graph, string samplerId)
        {
            var sampler = ComfyInputs(graph[samplerId] as IDictionary<string, object>);
            if (sampler == null) return "";
            object guiderLink;
            if (!sampler.ContainsKey("model") && sampler.TryGetValue("guider", out guiderLink))
            {
                string gid; int gs;
                if (TryParseComfyLink(guiderLink, out gid, out gs)) return TraceComfyModel(graph, gid, 0, new HashSet<string>(StringComparer.Ordinal), true);
            }
            return TraceComfyModel(graph, samplerId, 0, new HashSet<string>(StringComparer.Ordinal), true);
        }

        /// <summary>
        /// 从某节点出发找产出 MODEL 的加载器：先走 model 类连线（LoRA / 补丁 / 采样设置节点都是透传）；开关节点按开关值或第一个有连线的分支；
        /// 节点本身没有 model 连线时，若有「模型文件」类的输入就是加载器；否则（H3 bundle、easy pipe 等）沿其它非条件 / 图像连线继续找。
        /// </summary>
        private static string TraceComfyModel(IDictionary<string, object> graph, string id, int depth, HashSet<string> visited, bool isStart)
        {
            if (depth > 40 || !visited.Add(id)) return "";
            object nodeObj;
            if (!graph.TryGetValue(id, out nodeObj)) return "";
            var node = nodeObj as IDictionary<string, object>;
            var inputs = ComfyInputs(node);
            if (inputs == null) return "";
            string ct = ComfyClassType(node);
            string lct = ct.ToLowerInvariant();

            // 1) model 类连线
            foreach (string k in ComfyModelLinkKeys)
            {
                object v; string up; int slot;
                if (inputs.TryGetValue(k, out v) && TryParseComfyLink(v, out up, out slot))
                {
                    string r = TraceComfyModel(graph, up, depth + 1, visited, false);
                    if (r.Length > 0) return r;
                }
            }
            foreach (var kv in inputs)
            {
                string kl = kv.Key.ToLowerInvariant();
                if (!kl.Contains("model") || IsSideModelInputKey(kl)) continue;
                string up; int slot;
                if (TryParseComfyLink(kv.Value, out up, out slot))
                {
                    string r = TraceComfyModel(graph, up, depth + 1, visited, false);
                    if (r.Length > 0) return r;
                }
            }

            // 2) 开关节点
            if (IsComfySwitchNode(lct, inputs))
            {
                foreach (object branch in ComfySwitchBranches(inputs))
                {
                    string up; int slot;
                    if (TryParseComfyLink(branch, out up, out slot))
                    {
                        string r = TraceComfyModel(graph, up, depth + 1, visited, false);
                        if (r.Length > 0) return r;
                    }
                }
                return "";
            }

            // 3) 加载器：模型文件类输入
            if (!isStart)
            {
                string file = ComfyLoaderModelValue(graph, node, inputs);
                if (file.Length > 0) return file;
            }

            // 4) 其它连线（bundle / pipe 等）；条件、图像、潜空间、采样参数类不走
            foreach (var kv in inputs)
            {
                string kl = kv.Key.ToLowerInvariant();
                if (IsNonModelLinkKey(kl)) continue;
                string up; int slot;
                if (TryParseComfyLink(kv.Value, out up, out slot))
                {
                    string r = TraceComfyModel(graph, up, depth + 1, visited, false);
                    if (r.Length > 0) return r;
                }
            }
            return "";
        }

        private static bool IsSideModelInputKey(string kl)
        {
            return kl.Contains("upscale") || kl.Contains("clip") || kl.Contains("vae") || kl.Contains("patch") || kl.Contains("sam") || kl.Contains("bbox")
                || kl.Contains("segm") || kl.Contains("control") || kl.Contains("ipadapter") || kl.Contains("style") || kl.Contains("lllite") || kl.Contains("llm")
                || kl.Contains("llama") || kl.Contains("birefnet") || kl.Contains("detector") || kl.Contains("vision") || kl.Contains("tagger") || kl.Contains("refiner")
                || kl.Contains("insightface") || kl.Contains("face");
        }

        private static bool IsNonModelLinkKey(string kl)
        {
            return kl == "positive" || kl == "negative" || kl.Contains("conditioning") || kl.Contains("latent") || kl.Contains("image") || kl.Contains("pixels")
                || kl.Contains("mask") || kl.Contains("clip") || kl.Contains("vae") || kl == "samples" || kl == "noise" || kl == "sigmas" || kl == "sampler"
                || kl.Contains("seed") || kl.Contains("text") || kl.Contains("prompt") || kl.Contains("string") || kl.Contains("control") || kl.Contains("upscale")
                || kl == "steps" || kl == "cfg" || kl == "denoise" || kl.Contains("width") || kl.Contains("height") || kl.Contains("guider") || kl.Contains("audio")
                || kl.Contains("context") || IsSideModelInputKey(kl);
        }

        private static bool IsComfySwitchNode(string lct, IDictionary<string, object> inputs)
        {
            if (lct.Contains("switch") || lct.Contains("ifelse") || lct.Contains("if else") || lct.Contains("selector")) return true;
            return inputs.ContainsKey("on_true") || inputs.ContainsKey("any_01") || inputs.ContainsKey("input1");
        }

        /// <summary>开关节点的分支顺序：布尔开关按当前值；rgthree Any Switch 等取第一个有连线的输入；Impact Switch 按 select 序号。</summary>
        private static List<object> ComfySwitchBranches(IDictionary<string, object> inputs)
        {
            var res = new List<object>();
            object sw = null;
            foreach (string k in new[] { "boolean", "switch", "Input", "condition", "value" }) { object v; if (inputs.TryGetValue(k, out v) && (v is bool || v is string || v is int)) { sw = v; break; } }
            if (inputs.ContainsKey("on_true") || inputs.ContainsKey("on_false"))
            {
                bool? b = null;
                if (sw is bool) b = (bool)sw;
                else if (sw is string) { string s = ((string)sw).Trim().ToLowerInvariant(); if (s == "true" || s == "on") b = true; else if (s == "false" || s == "off") b = false; }
                if (b == false) { AddIfPresent(inputs, "on_false", res); AddIfPresent(inputs, "on_true", res); }
                else { AddIfPresent(inputs, "on_true", res); AddIfPresent(inputs, "on_false", res); }
                return res;
            }
            object sel;
            int idx;
            if (inputs.TryGetValue("select", out sel) && int.TryParse(ToInvariantString(sel), out idx)) AddIfPresent(inputs, "input" + idx, res);
            var keys = inputs.Keys.Where(k => !(inputs[k] is string)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            foreach (string k in keys) if (!res.Contains(inputs[k])) res.Add(inputs[k]);
            return res;
        }

        private static void AddIfPresent(IDictionary<string, object> d, string key, List<object> res) { object v; if (d.TryGetValue(key, out v) && v != null) res.Add(v); }

        /// <summary>节点里代表主模型文件的输入值（已清理）；不是加载器返回空串。</summary>
        private static string ComfyLoaderModelValue(IDictionary<string, object> graph, IDictionary<string, object> node, IDictionary<string, object> inputs)
        {
            string lct = ComfyClassType(node).ToLowerInvariant();
            if (lct.Contains("lora") && !lct.Contains("checkpoint")) return "";
            bool isUi = JGet(node, "_ui") is bool;
            // 吐司（TensorArt）ECHO 加载器：ckpt_name 是「EMS-数字-EMS」编号，tams_ckpt_name 才是模型原名
            object tams;
            if (inputs.TryGetValue("tams_ckpt_name", out tams) && tams is string && ((string)tams).Trim().Length > 0)
            {
                object ck;
                string cks = inputs.TryGetValue("ckpt_name", out ck) ? ck as string ?? "" : "";
                if (cks.Length == 0 || EmsModelIdRe.IsMatch(CleanModelName(cks))) return CleanMainModelName((string)tams);
            }
            // 两轮：先取像模型文件 / 目录的值，再取严格键名下的其它字符串（如 HF 仓库名）
            for (int pass = 0; pass < 2; pass++)
                foreach (var kv in inputs)
                {
                    string kl = kv.Key.ToLowerInvariant();
                    if (kl.StartsWith("_")) continue;
                    bool strictKey = ComfyLoaderModelKeys.Contains(kv.Key);
                    bool keyOk = strictKey || ((kl.EndsWith("_model") || kl.EndsWith("model_name") || kl.EndsWith("ckpt_name") || kl.EndsWith("unet_name")) && !IsSideModelInputKey(kl) && !kl.Contains("text") && !kl.Contains("lora") && !kl.Contains("tams"));
                    if (!keyOk) continue;
                    string sv = kv.Value as string;
                    if (sv == null)
                    {
                        // 模型名由另一个节点（字符串 / 模型列表）提供
                        string up; int slot; object upObj;
                        if (TryParseComfyLink(kv.Value, out up, out slot) && graph.TryGetValue(up, out upObj))
                        {
                            var upIn = ComfyInputs(upObj as IDictionary<string, object>);
                            if (upIn != null) foreach (var ukv in upIn) { string us = ukv.Value as string; if (us != null && LooksLikeModelFile(us)) { sv = us; break; } }
                        }
                        if (sv == null) continue;
                    }
                    string low = sv.Trim().ToLowerInvariant();
                    bool fileLike = HasModelExt(low) || low.IndexOf('\\') >= 0 || low.IndexOf('/') >= 0;
                    if (pass == 0 ? (fileLike && IsValidLoaderValue(sv, kl)) : (strictKey && IsValidLoaderValue(sv, kl))) return CleanMainModelName(sv);
                }
            if (isUi)
            {
                // 界面格式的控件值没有名字：取第一个像模型文件的字符串
                if (lct.Contains("vae") || lct.Contains("clip") || lct.Contains("upscale") || lct.Contains("controlnet")) return "";
                foreach (var kv in inputs)
                {
                    string sv = kv.Value as string;
                    if (sv != null && kv.Key.StartsWith("widget_", StringComparison.Ordinal) && LooksLikeModelFile(sv)) return CleanMainModelName(sv);
                }
            }
            return "";
        }

        private static bool IsValidLoaderValue(string sv, string keyLower)
        {
            string s = sv.Trim();
            if (s.Length < 2 || s.Length > 300) return false;
            string low = s.ToLowerInvariant();
            if (low == "none" || low == "default" || low == "auto" || low == "disabled" || low == "true" || low == "false" || low.StartsWith("disabled")) return false;
            if (LooksLikeModelFile(s) || HasModelExt(low)) return true;
            if (s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0) return true;               // 目录（MOSSImageHFLoader 的 model_path）或 HF 仓库名
            if (keyLower == "model" || keyLower == "name") return low.IndexOf(' ') < 0 && low.Length >= 4 && !IsAllDigits(low);
            return !IsAllDigits(low);
        }

        private static bool HasModelExt(string low)
        {
            foreach (string ext in ModelFileExts) if (low.EndsWith(ext)) return true;
            return false;
        }

        private static bool IsAllDigits(string s) { foreach (char c in s) if (!char.IsDigit(c) && c != '.' && c != '-') return false; return true; }

        private static bool IsExcludedLoaderType(string lowType)
        {
            return !string.IsNullOrEmpty(lowType) && (lowType.Contains("lora") || lowType.Contains("vae") || lowType.Contains("clip") || lowType.Contains("controlnet") || lowType.Contains("upscale") || lowType.Contains("ipadapter") || lowType.Contains("embedding") || lowType.Contains("hypernet") || lowType.Contains("style") || lowType.Contains("pulid") || lowType.Contains("instantid") || lowType.Contains("insightface") || lowType.Contains("detailer") || lowType.Contains("yolo") || lowType.Contains("sam") || lowType.Contains("seedvr") || lowType.Contains("detector") || lowType.Contains("tagger") || lowType.Contains("llm") || lowType.Contains("llama") || lowType.Contains("qwente") || lowType.Contains("vosr") || lowType.Contains("caption"));
        }

        private static bool IsMainModelLoaderType(string classType)
        {
            if (string.IsNullOrEmpty(classType)) return false;
            string low = classType.ToLowerInvariant();
            if (IsExcludedLoaderType(low)) return false;
            return low.Contains("checkpoint") || low.Contains("unet") || low.Contains("diffusionmodel") || low.Contains("diffusion_model") || low.Contains("modelloader") || low.Contains("model_loader") || low.Contains("loadmodel") || low.Contains("efficient loader") || low.Contains("eff. loader") || low.Contains("ckpt") || low.Contains("hfloader") || low.Contains("ditloader");
        }

        private static bool LooksLikeModelFile(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length < 3 || s.Length > 260) return false;
            string low = s.Trim().ToLowerInvariant();
            if (low.EndsWith(".safetensors") || low.EndsWith(".ckpt") || low.EndsWith(".gguf") || low.EndsWith(".sft") || low.EndsWith(".pt") || low.EndsWith(".pth"))
                return !(low.Contains("vae") || low.Contains("t5xxl") || low.Contains("clip_l") || low.Contains("clip_g") || low.Contains("umt5"));
            return false;
        }

        /// <summary>旧的启发式（没有可追踪的主采样器时用）：先找主模型加载器类节点，再找任意像模型文件的字符串；跳过放大 / 检测 / 打标模型。</summary>
        private static string ComfyModelHeuristic(IDictionary<string, object> graph)
        {
            var ordered = graph.OrderBy(kv => ComfyNodeOrder(kv.Key)).ToList();
            foreach (var kv in ordered)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null || !IsMainModelLoaderType(ComfyClassType(node))) continue;
                string v = ComfyLoaderModelValue(graph, node, inputs);
                if (v.Length > 0 && !IsNonGenerativeModelName(v)) return v;
            }
            string[] strictKeys = new string[] { "ckpt_name", "unet_name", "base_ckpt_name", "checkpoint_name", "diffusion_model" };
            foreach (var kv in ordered)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null || IsExcludedLoaderType(ComfyClassType(node).ToLowerInvariant())) continue;
                foreach (string sk in strictKeys)
                {
                    object v;
                    string sv = inputs.TryGetValue(sk, out v) ? v as string : null;
                    if (!string.IsNullOrWhiteSpace(sv) && !sv.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        string name = CleanMainModelName(sv);
                        if (name.Length > 0 && !IsNonGenerativeModelName(name)) return name;
                    }
                }
            }
            foreach (var kv in ordered)
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null || IsExcludedLoaderType(ComfyClassType(node).ToLowerInvariant())) continue;
                foreach (var ikv in inputs)
                {
                    string sv = ikv.Value as string;
                    if (sv == null || !LooksLikeModelFile(sv)) continue;
                    string kl = ikv.Key.ToLowerInvariant();
                    if (kl.Contains("lora") || IsSideModelInputKey(kl)) continue;
                    string name = CleanMainModelName(sv);
                    if (name.Length > 0 && !IsNonGenerativeModelName(name)) return name;
                }
            }
            return "";
        }

        // ---------- API 生图节点 ----------
        // 类名关键字（小写）→ 是生图 API 节点。本地同名节点（FluxKontextImageScale、MiniMaxH3*）不在其中。
        private static readonly string[] ComfyApiImageHints = new string[]
        {
            "gptimage", "gpt_image", "gpt-image", "dalle", "openaiimage", "openai_image",
            "geminiimage", "gemini_image", "nanobanana", "nano_banana", "imagen",
            "seedream", "seededit", "bytedanceimage", "doubao", "jimeng", "dreamina",
            "fluxpro", "flux_pro", "fluxkontextpro", "fluxkontextmax", "fluxultra", "bfl_",
            "ideogram", "recraft", "klingimage", "kling_image", "kolors", "minimaximage", "hailuoimage",
            "stabilitystableimage", "stableimageultra", "lumaimage", "runwaytexttoimage", "midjourney", "mj_imagine",
            "generatenaid", "texttoimageapi", "imagetoimageapi", "imageapi", "image_api"
        };
        private static readonly string[] ComfyApiVendorPrefixes = new string[] { "customendpoint", "rh_", "comfly", "grsai", "bizyair" };
        private static readonly string[] ComfyApiNonImageHints = new string[]
        {
            "llm", "chat", "stream", "caption", "tagger", "enhancer", "prompt", "translate", "describe", "vision", "video", "sora", "tts", "audio",
            "speech", "3d", "mesh", "upscale", "provider", "config", "removebg", "background", "music", "lipsync", "loader"
        };

        private static bool IsComfyApiImageNode(string classType)
        {
            string low = (classType ?? "").ToLowerInvariant();
            if (low.Length == 0) return false;
            foreach (string h in ComfyApiNonImageHints) if (low.Contains(h)) return false;
            foreach (string h in ComfyApiImageHints) if (low.Contains(h)) return true;
            foreach (string p in ComfyApiVendorPrefixes)
                if (low.StartsWith(p) && (low.Contains("image") || low.Contains("img") || low.Contains("banana") || low.Contains("gpt") || low.Contains("flux") || low.Contains("draw") || low.Contains("paint")))
                    return true;
            return false;
        }

        private static readonly Dictionary<string, string> ComfyApiClassLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "OpenAIGPTImage1", "GPT Image 1" }, { "OpenAIDalle3", "DALL·E 3" }, { "OpenAIDalle2", "DALL·E 2" },
            { "FluxProUltraImageNode", "FLUX 1.1 Pro Ultra" }, { "FluxProImageNode", "FLUX 1.1 Pro" },
            { "FluxKontextProImageNode", "FLUX.1 Kontext Pro" }, { "FluxKontextMaxImageNode", "FLUX.1 Kontext Max" },
            { "FluxProExpandNode", "FLUX.1 Pro Fill" }, { "FluxProFillNode", "FLUX.1 Pro Fill" }, { "FluxProCannyNode", "FLUX.1 Pro Canny" }, { "FluxProDepthNode", "FLUX.1 Pro Depth" },
            { "IdeogramV1", "Ideogram V1" }, { "IdeogramV2", "Ideogram V2" }, { "IdeogramV3", "Ideogram V3" },
            { "StabilityStableImageUltraNode", "Stable Image Ultra" }, { "RunwayTextToImageNode", "Runway Gen-4 Image" },
            { "ByteDanceImageEditNode", "SeedEdit 3.0" }, { "GenerateNAID", "NovelAI" }
        };

        /// <summary>找图片输出上游的生图 API 节点，返回「API: 模型」；没有返回空串。</summary>
        private static string DetectComfyApiModel(IDictionary<string, object> graph, HashSet<string> reach, out string apiId)
        {
            apiId = null;
            foreach (var kv in graph.OrderBy(x => ComfyNodeOrder(x.Key)))
            {
                if (reach != null && !reach.Contains(kv.Key)) continue;
                var node = kv.Value as IDictionary<string, object>;
                string ct = ComfyClassType(node);
                if (!IsComfyApiImageNode(ct)) continue;
                var inputs = ComfyInputs(node) ?? new Dictionary<string, object>();
                string label = ComfyApiModelValue(graph, inputs, 0);
                if (label.Length == 0) { string fixedLabel; label = ComfyApiClassLabels.TryGetValue(ct, out fixedLabel) ? fixedLabel : HumanizeApiClass(ct); }
                apiId = kv.Key;
                string name = ApiModelPrefix + label.Trim();
                return name.Length > 80 ? name.Substring(0, 80) : name;
            }
            return "";
        }

        private static string ComfyApiModelValue(IDictionary<string, object> graph, IDictionary<string, object> inputs, int depth)
        {
            foreach (string k in new[] { "model", "model_name", "model_id", "model_version", "modelname", "api_model" })
            {
                object v;
                if (!inputs.TryGetValue(k, out v)) continue;
                string s = v as string;
                if (!string.IsNullOrWhiteSpace(s) && !s.Equals("none", StringComparison.OrdinalIgnoreCase) && !s.Equals("auto", StringComparison.OrdinalIgnoreCase)) return s.Trim();
            }
            if (depth > 2) return "";
            foreach (var kv in inputs)
            {
                string kl = kv.Key.ToLowerInvariant();
                if (!(kl.Contains("provider") || kl.Contains("config") || kl.Contains("option") || kl.Contains("client") || kl == "api" || kl.Contains("setting") || kl.Contains("model"))) continue;
                string up; int slot; object upObj;
                if (TryParseComfyLink(kv.Value, out up, out slot) && graph.TryGetValue(up, out upObj))
                {
                    var upIn = ComfyInputs(upObj as IDictionary<string, object>);
                    if (upIn == null) continue;
                    string r = ComfyApiModelValue(graph, upIn, depth + 1);
                    if (r.Length > 0) return r;
                }
            }
            return "";
        }

        private static string HumanizeApiClass(string ct)
        {
            string s = ct ?? "";
            foreach (string suf in new[] { "ImageToImage", "TextToImage", "Image2Image", "Text2Image", "Node", "_Zho" })
                if (s.EndsWith(suf, StringComparison.Ordinal) && s.Length > suf.Length) s = s.Substring(0, s.Length - suf.Length);
            s = s.Replace('_', ' ');
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (i > 0 && char.IsUpper(c) && sb.Length > 0 && sb[sb.Length - 1] != ' ')
                {
                    char p = s[i - 1];
                    bool nextLower = i + 1 < s.Length && char.IsLower(s[i + 1]);
                    if (char.IsLower(p) || (char.IsUpper(p) && nextLower) || char.IsDigit(p)) sb.Append(' ');
                }
                sb.Append(c);
            }
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        // ---------- 文本 ----------
        /// <summary>既不在正向也不在负向链路上的文本节点内容（去重、去杂项）。显示类节点（ShowText 等）里常是 API 返回体，同样按规则过滤。</summary>
        private static List<string> CollectComfyOtherTexts(IDictionary<string, object> graph, List<string> pos, List<string> neg)
        {
            var res = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string s in pos) seen.Add(s.Trim());
            foreach (string s in neg) seen.Add(s.Trim());
            foreach (var kv in graph.OrderBy(x => ComfyNodeOrder(x.Key)))
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null) continue;
                bool isLoader = ComfyClassType(node).IndexOf("loader", StringComparison.OrdinalIgnoreCase) >= 0;
                foreach (var ikv in inputs)
                {
                    string sv = ikv.Value as string;
                    if (sv == null || !IsComfyTextKey(ikv.Key) || !LooksLikePromptText(sv)) continue;
                    if (isLoader && !ikv.Key.StartsWith("positive", StringComparison.OrdinalIgnoreCase) && sv.IndexOf("<lora:", StringComparison.OrdinalIgnoreCase) < 0) continue; // LoRA Manager 的 <lora:…> 文本保留（可按 LoRA 名搜索）
                    string s = sv.Trim();
                    if (IsJunkComfyText(s) || !seen.Add(s)) continue;
                    res.Add(s);
                }
            }
            return res;
        }

        private static readonly Regex JunkPathRe = new Regex(@"^(?:[A-Za-z]:[\\/]|\\\\|/[^\s]*$|https?://\S+$|%date)", RegexOptions.Compiled);

        /// <summary>明显不是提示词的字符串：JSON / API 返回体、文件路径与文件名、纯数字、URL。</summary>
        private static bool IsJunkComfyText(string s)
        {
            if (s.Length < 2) return true;
            char c0 = s[0];
            if ((c0 == '{' || c0 == '[') && (s.IndexOf("\":", StringComparison.Ordinal) >= 0 || s.IndexOf("\": ", StringComparison.Ordinal) >= 0)) return true;
            if (s.IndexOf("b64_json", StringComparison.Ordinal) >= 0 || s.IndexOf("\"inlineData\"", StringComparison.Ordinal) >= 0 || s.IndexOf("base64,", StringComparison.Ordinal) >= 0) return true;
            if (IsAllDigits(s)) return true;
            if (JunkPathRe.IsMatch(s) && s.IndexOf('\n') < 0) return true;
            // 保存文件名模板（「放大/%date:yyyy-MM-dd%/…」「%seed%」）
            if (s.IndexOf('\n') < 0 && (s.IndexOf("%date", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("%time", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("%seed%", StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            string low = s.ToLowerInvariant();
            if (s.IndexOf(' ') < 0 && s.IndexOf('\n') < 0 && (low.EndsWith(".png") || low.EndsWith(".jpg") || low.EndsWith(".jpeg") || low.EndsWith(".webp") || low.EndsWith(".txt") || low.EndsWith(".json") || low.EndsWith(".mp3") || low.EndsWith(".mp4"))) return true;
            return false;
        }

        /// <summary>没有可追踪采样器时的提示词（旧格式：各段以 --- 分隔、全部算正向），去掉杂项。</summary>
        private static string ComfyFallbackTexts(IDictionary<string, object> graph)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in graph.OrderBy(x => ComfyNodeOrder(x.Key)))
            {
                var node = kv.Value as IDictionary<string, object>;
                var inputs = ComfyInputs(node);
                if (inputs == null) continue;
                bool isLoader = ComfyClassType(node).IndexOf("loader", StringComparison.OrdinalIgnoreCase) >= 0;
                foreach (var ikv in inputs)
                {
                    string sv = ikv.Value as string;
                    if (sv == null) continue;
                    string kl = ikv.Key.ToLowerInvariant();
                    bool polar = kl.StartsWith("positive") || kl.StartsWith("negative");
                    if (!polar && ((isLoader && sv.IndexOf("<lora:", StringComparison.OrdinalIgnoreCase) < 0) || !IsComfyTextKey(ikv.Key))) continue;
                    string s = sv.Trim();
                    if (!LooksLikePromptText(s) || IsJunkComfyText(s) || !seen.Add(s)) continue;
                    found.Add(s);
                }
            }
            return string.Join("\n---\n", found.ToArray());
        }

        private static string ExtractComfyPrompts(string jsonStr)
        {
            var found = new List<string>();
            var seen = new HashSet<string>();
            if (string.IsNullOrEmpty(jsonStr)) return "";
            object root = DeserializeLooseJson(jsonStr);
            if (root == null) return jsonStr.Length > 2000 ? jsonStr.Substring(0, 2000) : jsonStr;
            WalkComfyJson(root, found, seen);
            return string.Join("\n---\n", found.ToArray());
        }

        private static void WalkComfyJson(object node, List<string> found, HashSet<string> seen)
        {
            if (node == null) return;
            var dict = node as IDictionary<string, object>;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    string kl = kv.Key.ToLowerInvariant(), sv = kv.Value as string;
                    if (sv != null)
                    {
                        if (kl.IndexOf("text", StringComparison.Ordinal) >= 0 || kl.IndexOf("prompt", StringComparison.Ordinal) >= 0 || kl.IndexOf("positive", StringComparison.Ordinal) >= 0 || kl.IndexOf("negative", StringComparison.Ordinal) >= 0 || kl.IndexOf("string", StringComparison.Ordinal) >= 0 || kl.IndexOf("wildcard", StringComparison.Ordinal) >= 0)
                        {
                            string s = sv.Trim(), sl = s.ToLowerInvariant();
                            if (s.Length >= 2 && !sl.EndsWith(".safetensors") && !sl.EndsWith(".ckpt") && !sl.EndsWith(".pt") && !sl.EndsWith(".pth") && !sl.EndsWith(".bin") && !sl.EndsWith(".png") && !IsJunkComfyText(s))
                                if (seen.Add(s)) found.Add(s);
                        }
                    }
                    else WalkComfyJson(kv.Value, found, seen);
                }
                return;
            }
            var list = node as IEnumerable;
            if (list != null && !(node is string)) foreach (object item in list) WalkComfyJson(item, found, seen);
        }
    }
}
