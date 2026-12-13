using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 模型系列归类：把几百个具体模型名（含版本号、量化后缀、NAI 哈希）归成「大型号 / 系列」，供模型下拉与筛选 ===
    // 只在查询时计算（按 来源+模型名 缓存），不改缓存文件格式。
    internal static partial class Program
    {
        private const string OtherFamily = "其它模型";
        private const string NaiUnknownFamily = "NovelAI（未知型号）";
        private static readonly ConcurrentDictionary<string, string> _familyCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // NovelAI 图片 Source 字段里的模型哈希 → 大型号。
        // 依据（2026-12-02 用本机 1.4 万张 NAI 图核对）：请求类型（NativeInfillingRequest = 局部重绘模型）、
        // 步数（Turbo 几乎都是 14 步）、提示词涉黄比例（Curated 为全年龄模型，比例明显低：V5 DB276663 11.7%、V4.5 C02D4F98 6.2%，Full 约 35~40%）。
        private static readonly Dictionary<string, string> NaiHashFamilies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "0ADF9AB7", "NAI V5 Full" },
            { "81E2A1BD", "NAI V5 Full" },
            { "70AB5786", "NAI V5 Full Turbo" },
            { "DB276663", "NAI V5 Curated" },
            { "657484A5", "NAI V5 Full Inpainting" },
            { "4BDE2A90", "NAI V4.5 Full" },
            { "C02D4F98", "NAI V4.5 Curated" },
            { "1229B44F", "NAI V4.5 Full Inpainting" },
            { "37442FCA", "NAI V4 Full" },
        };

        private static readonly Regex NaiApiNameRe = new Regex(@"nai-diffusion-(\d+)(?:-(\d+))?(?:-(full|curated|furry))?(-medium|-turbo)?(-inpainting)?", RegexOptions.Compiled);
        // 哈希紧跟在「V5 / V4.5 / NAIv5 / XL」后面；后面可能粘着乱码（如「4BDE2A90AI generated image」），所以只取前 8 位
        private static readonly Regex NaiHashRe = new Regex(@"(?:v\d+(?:\.\d+)?|xl)\s+([0-9A-Fa-f]{8})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NaiVersionRe = new Regex(@"(?:novelai diffusion v|naiv)(\d+(?:\.\d+)?)", RegexOptions.Compiled);
        private static readonly Regex FamilyFlatRe = new Regex(@"[\s_\-\.,()\[\]/\\]+", RegexOptions.Compiled);
        private static readonly Regex IllustriousSuffixRe = new Regex(@"_il(?:v?\d)", RegexOptions.Compiled);
        private static readonly Regex NaiFamilyVerRe = new Regex(@"^NAI V(\d+(?:\.\d+)?)", RegexOptions.Compiled);

        // 以下几条在「分词串」上匹配（见 ModelNameTokens：词之间、首尾都是空格），用来做词边界判断（审查 S9）
        // Anima：anima 后面是数字 / 词尾 / yume、pulse（AnimaYume、AnimaPulse 是 Anima 微调）；animaPencil（SDXL）、animatediff、animal 不算
        private static readonly Regex FamAnimaRe = new Regex(@"anima(?:(?=\d)|(?= )(?! pencil )|(?=yume|pulse))", RegexOptions.Compiled);
        // Illustrious 缩写 illu / illust 只认整词结尾或接 XL（redLilyIllu_v10、raehoshiIllustXL），illusionMix、illustration 不算
        private static readonly Regex FamIlluRe = new Regex(@"illu(?:st)?(?=[0-9 ]|xl)", RegexOptions.Compiled);
        // SAM 分割模型：整词 sam / sam2 / sam3 …（samaritan 不算）
        private static readonly Regex FamSamRe = new Regex(@" sam\d*[a-z]? ", RegexOptions.Compiled);
        private static readonly Regex FamZImageRe = new Regex(@"(?<![a-z0-9])z ?image", RegexOptions.Compiled);
        private static readonly Regex FamQwenLlmRe = new Regex(@" (?:vl|instruct|abliterated|mmproj|qwen[23]\d*[a-z]*) ", RegexOptions.Compiled);

        private const string ApiModelPrefix = "API: ";
        private const string OtherApiFamily = "其它 API";

        /// <summary>记录的模型系列；无数据或没识别出模型名时返回空串。</summary>
        private static string ModelFamilyOf(ImageRecord r)
        {
            if (r == null || r.source == "none" || string.IsNullOrEmpty(r.model)) return "";
            string key = r.source + "\n" + r.model;
            string fam;
            if (_familyCache.TryGetValue(key, out fam)) return fam;
            if (r.source == "novelai") fam = NaiFamily(r.model);
            else if (r.model.StartsWith(ApiModelPrefix, StringComparison.Ordinal)) fam = ApiFamily(r.model);
            else fam = SeriesFamily(r.model);
            _familyCache[key] = fam;
            return fam;
        }

        /// <summary>
        /// 模型名分词：只有 ASCII 字母数字算词内字符（中文、符号都当分隔）；小写→大写、「大写串→大写+小写」处断开（camelCase），
        /// 字母与数字不拆开。返回全小写、词间单空格、首尾各一个空格的串，如 "kirazuriAnima_v40" → " kirazuri anima v40 "。
        /// </summary>
        private static string ModelNameTokens(string model)
        {
            string s = model ?? "";
            var sb = new System.Text.StringBuilder(s.Length + 8);
            sb.Append(' ');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool lower = c >= 'a' && c <= 'z', upper = c >= 'A' && c <= 'Z', digit = c >= '0' && c <= '9';
                if (!lower && !upper && !digit) { if (sb[sb.Length - 1] != ' ') sb.Append(' '); continue; }
                if (upper && i > 0 && sb[sb.Length - 1] != ' ')
                {
                    char p = s[i - 1];
                    bool prevLower = p >= 'a' && p <= 'z', prevUpper = p >= 'A' && p <= 'Z';
                    bool nextLower = i + 1 < s.Length && s[i + 1] >= 'a' && s[i + 1] <= 'z';
                    if (prevLower || (prevUpper && nextLower)) sb.Append(' ');
                }
                sb.Append(upper ? (char)(c + 32) : c);
            }
            if (sb[sb.Length - 1] != ' ') sb.Append(' ');
            return sb.ToString();
        }

        /// <summary>
        /// 放大 / 检测 / 分割 / 打标 / 控制网 / 语言模型等「不是生图主模型」的文件名（工作流解析时不把它们当主模型；系列归到「其它模型」）。
        /// </summary>
        private static bool IsNonGenerativeModelName(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            string low = model.ToLowerInvariant();
            string flat = FamilyFlatRe.Replace(low, "");
            string t = ModelNameTokens(model);
            if (flat.Contains("yolo") || flat.Contains("groundingdino") || flat.Contains("esrgan") || flat.Contains("seedvr") || flat.Contains("upscale")
                || flat.Contains("remacri") || flat.Contains("ultrasharp") || flat.Contains("swinir") || flat.Contains("vosr") || flat.Contains("nmkd")
                || flat.Contains("birefnet") || flat.Contains("rmbg") || flat.Contains("depthanything") || flat.Contains("dwpose") || flat.Contains("openpose")
                || flat.Contains("controlnet") || flat.Contains("lllite") || flat.Contains("ipadapter") || flat.Contains("clipvision") || flat.Contains("florence")
                || flat.Contains("wd14") || flat.Contains("tagger") || flat.Contains("joycaption") || flat.Contains("llava") || flat.Contains("gemma")
                || flat.Contains("huihui") || flat.Contains("segmentanything"))
                return true;
            if (FamSamRe.IsMatch(t) || t.Contains(" sr ") || t.Contains(" segm ") || t.Contains(" bbox ") || t.Contains(" 4x ") || t.Contains(" llama ") || flat.StartsWith("4x") || flat.StartsWith("2x"))
                return true;
            // 语言 / 多模态模型（打标、提示词扩写、文本编码）；Qwen Image 生图模型除外
            if (FamQwenLlmRe.IsMatch(t) && !(flat.Contains("image") || flat.Contains("mage") || flat.Contains("edit"))) return true;
            return false;
        }

        // API 生图（ComfyUI 里的 OpenAI / Gemini / 即梦等节点，模型名记为「API: xxx」）→ 按服务商归类
        private static readonly string[][] ApiFamilyRules = new string[][]
        {
            new string[] { "GPT Image（API）", "gptimage", "dalle", "openai", "gpt4o", "chatgpt", "sora" },
            new string[] { "Gemini（API）", "gemini", "imagen", "nanobanana", "banana", "google", "flashlite" },
            new string[] { "Seedream（API）", "seedream", "seededit", "doubao", "bytedance", "jimeng", "dreamina", "即梦", "豆包" },
            new string[] { "FLUX（API）", "flux", "kontext", "bfl" },
            new string[] { "Ideogram（API）", "ideogram" },
            new string[] { "Recraft（API）", "recraft" },
            new string[] { "Kling（API）", "kling", "kolors", "可灵" },
            new string[] { "MiniMax（API）", "minimax", "hailuo", "image01", "海螺" },
            new string[] { "Stability（API）", "stability", "stableimage", "sd35", "sd3", "stablediffusion" },
            new string[] { "Midjourney（API）", "midjourney", "niji" },
            new string[] { "NovelAI（API）", "naidiffusion", "novelai" },
            new string[] { "Qwen / 万相（API）", "qwen", "wanx", "wan2", "tongyi", "通义", "万相" },
        };

        private static string ApiFamily(string model)
        {
            string rest = (model ?? "").Length > ApiModelPrefix.Length ? model.Substring(ApiModelPrefix.Length) : "";
            string flat = FamilyFlatRe.Replace(rest.ToLowerInvariant(), "");
            foreach (string[] rule in ApiFamilyRules)
                for (int i = 1; i < rule.Length; i++)
                    if (flat.Contains(rule[i])) return rule[0];
            return OtherApiFamily;
        }

        private static bool IsApiFamily(string family)
        {
            if (family == OtherApiFamily) return true;
            foreach (string[] rule in ApiFamilyRules) if (rule[0] == family) return true;
            return false;
        }

        private static string NaiFamily(string model)
        {
            string m = (model ?? "").Trim();
            string low = m.ToLowerInvariant();
            // 占位名：Source 被清元数据工具改成「Cleaned」、或只写了「NovelAI」—— 型号确实未知（审查 S3）
            if (low == "cleaned" || low == "novelai" || low.Length == 0) return NaiUnknownFamily;

            // 1) 第三方工具写的 API 模型名：nai-diffusion-5-full / nai-diffusion-4-5-curated / nai-diffusion-5-full-medium ...
            var am = NaiApiNameRe.Match(low);
            if (am.Success)
            {
                string ver = am.Groups[1].Value + (am.Groups[2].Success && am.Groups[2].Value.Length > 0 ? "." + am.Groups[2].Value : "");
                if (ver == "3") return "NAI V3";
                string name = "NAI V" + ver;
                string variant = am.Groups[3].Value;
                if (variant.Length > 0) name += " " + char.ToUpperInvariant(variant[0]) + variant.Substring(1);
                if (am.Groups[4].Value.Length > 0) name += " Turbo";   // -medium 与哈希 70AB5786 特征一致（14 步），归为 Turbo
                if (am.Groups[5].Value.Length > 0) name += " Inpainting";
                return name;
            }

            // 2) 官方 Source：「NovelAI Diffusion V5 0ADF9AB7」「DiffusionModelMetaName.NAIv5 DB276663」——按哈希
            var hm = NaiHashRe.Match(m);
            string fam;
            if (hm.Success && NaiHashFamilies.TryGetValue(hm.Groups[1].Value, out fam)) return fam;

            // 3) 认不出具体哪个型号：按大版本归到「其它」
            if (low.Contains("stable diffusion xl")) return "NAI V3";
            var vm = NaiVersionRe.Match(low);
            if (vm.Success) return "NAI V" + vm.Groups[1].Value + "（其它）";
            return NaiUnknownFamily;
        }

        /// <summary>
        /// ComfyUI / 其它 AI 的模型系列：按文件名里的关键词，先具体后宽泛。
        /// 关键词按词边界匹配（ModelNameTokens 分词），避免 animaPencil / illusionMix / samaritan 这类子串误归（审查 S9）。
        /// </summary>
        private static string SeriesFamily(string model)
        {
            string low = (model ?? "").ToLowerInvariant();
            string flat = FamilyFlatRe.Replace(low, "");
            if (flat.Length == 0) return OtherFamily;
            string t = ModelNameTokens(model);

            // 工作流里被误当成主模型的检测 / 放大 / 打标 / 控制网 / 语言模型
            if (IsNonGenerativeModelName(model)) return OtherFamily;

            if (flat.Contains("qwen"))
            {
                if (flat.Contains("edit")) return "Qwen Image Edit";
                if (flat.Contains("qwenimage21") || flat.Contains("qwen21")) return "Qwen Image 2.1";
                return "Qwen Image";   // 含 qwen_mage_rapid-AIO 等融合模型
            }
            if (t.Contains(" midjourney")) return "Midjourney";
            if (t.Contains(" moss")) return "MOSS Image";
            if (flat.Contains("krea2") || flat.Contains("kera2")) return "Krea 2";
            if (flat.Contains("animagine")) return "Animagine XL";
            if (FamAnimaRe.IsMatch(t) || flat.Contains("novaanimeam")) return "Anima";   // novaAnimeAM_v6029B = Nova 动漫 AM（Anima 2.9B）
            if (flat.Contains("minimax") || flat.Contains("h3image")) return "MiniMax H3";
            if (t.Contains(" flux2") || (t.Contains(" flux ") && flat.Contains("flux2"))) return "FLUX.2";
            if (t.Contains(" flux")) return "FLUX";
            if (FamZImageRe.IsMatch(t)) return "Z-Image";
            if (t.Contains(" pony")) return "Pony";
            if (flat.Contains("noob") || flat.Contains("naixl") || flat.Contains("shadowforge") || flat.Contains("shadowneoforge")) return "NoobAI";
            if (flat.Contains("illustri") || FamIlluRe.IsMatch(t) || IllustriousSuffixRe.IsMatch(low)
                || flat.Contains("oneobsession") || flat.Contains("plantmilk") || flat.Contains("miaomiao"))
                return "Illustrious";
            if (flat.Contains("sdxl")) return "SDXL";
            return OtherFamily;
        }

        /// <summary>
        /// 下拉框排序：NAI 按大版本新→旧、Full → Turbo → Curated → Inpainting → 其它；本地模型系列（50000）由前端按张数排；
        /// API 生图系列排在本地系列之后（60000，同级按张数，「其它 API」在 API 里垫底），「其它模型」再往后。
        /// </summary>
        private static int FamilyRank(string family)
        {
            if (string.IsNullOrEmpty(family)) return 100000;
            if (family == NaiUnknownFamily) return 99000;
            if (family == OtherFamily) return 98000;
            if (family == OtherApiFamily) return 60900;
            if (IsApiFamily(family)) return 60000;
            var vm = NaiFamilyVerRe.Match(family);
            if (!vm.Success) return 50000;
            double ver;
            if (!double.TryParse(vm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ver)) ver = 0;
            int variant = 8;
            string rest = family.Substring(vm.Length).Trim();
            if (rest == "" || rest == "Full") variant = 0;
            else if (rest == "Full Turbo") variant = 1;
            else if (rest == "Curated") variant = 2;
            else if (rest == "Curated Turbo") variant = 3;
            else if (rest == "Full Inpainting") variant = 4;
            else if (rest == "Curated Inpainting") variant = 5;
            else if (rest == "Furry") variant = 6;
            return (int)Math.Round((100 - ver) * 100) + variant;
        }
    }
}
