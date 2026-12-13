using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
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
        // === 元数据与模型名解析（按文件头魔数分流） ===
        private static MetaResult ClassifyMetadata(string filePath, bool enableStealth, bool fastAlphaOnly)
        {
            var res = new MetaResult();
            bool isRealPng = false, isOther = false, losslessWebp = false;
            int w = 0, h = 0; byte colorType = 0;
            var blobSb = new StringBuilder();
            Dictionary<string, string> exifChunks = null;
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
                {
                    byte[] head = new byte[12];
                    int n = ReadExact(fs, head, 0, 12);
                    if (n < 4) return res;
                    if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
                    {
                        isRealPng = true; fs.Seek(8, SeekOrigin.Begin);
                        res.Chunks = ReadPngTextChunksFromStream(fs, out w, out h, out colorType);
                    }
                    else if (n >= 12 && head[0] == 0x52 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x46 && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50)
                    {
                        isOther = true; fs.Seek(12, SeekOrigin.Begin); exifChunks = ReadWebpMetadataChunks(fs, blobSb, out losslessWebp);
                    }
                    else if (head[0] == 0xFF && head[1] == 0xD8)
                    {
                        isOther = true; fs.Seek(2, SeekOrigin.Begin); exifChunks = ReadJpegMetadataChunks(fs, blobSb);
                    }
                    else if (IsAvifHead(head, n)) { isOther = true; int aw, ah; exifChunks = ReadAvifMetadataChunks(fs, out aw, out ah); }
                }
            }
            catch (Exception ex)
            {
                // 读不了文件（被 QQ 占用 / 正在写入 / 权限）：标记失败，调用方不缓存，下次再读（审查 D9）
                res.ReadFailed = true;
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) LogWarn("读取元数据异常 " + filePath + "：" + ex.GetType().Name + " " + ex.Message);
                return res;
            }

            if (isRealPng)
            {
                ClassifyPngChunks(res.Chunks, res);
                if (res.Source == "none" && enableStealth && ShouldScanStealth(w, h, colorType, fastAlphaOnly))
                {
                    var stealth = ReadStealthPng(filePath, fastAlphaOnly);
                    if (stealth.Count > 0) { foreach (var kv in stealth) res.Chunks[kv.Key] = kv.Value; ClassifyPngChunks(res.Chunks, res); }
                }
                return res;
            }

            if (!isOther) return res;
            // JPEG / WebP（审查 S2/S4）：EXIF / XMP / COM 先整理成与 PNG 文本块同名的字典，走同一套识别
            if (exifChunks != null && exifChunks.Count > 0)
            {
                res.Chunks = exifChunks;
                ClassifyPngChunks(exifChunks, res);
                if (res.Source != "none") return res;
            }
            if (losslessWebp && enableStealth) // 无损 WebP 的像素和 PNG 一样原样保留，也可能藏着同一份信息
            {
                var stealth = ReadStealthWebp(filePath, fastAlphaOnly);
                if (stealth.Count > 0) { res.Chunks = stealth; ClassifyPngChunks(stealth, res); if (res.Source != "none") return res; }
            }
            // 兜底：整理不出来时按原始文本粗判。先 ComfyUI / A1111，最后才看 novelai 字样（避免工作流里提到 novelai 就被判成 NAI）
            string blob = blobSb.ToString();
            if (blob.Length == 0) return res;
            string low = blob.ToLowerInvariant();
            if (blob.IndexOf("class_type", StringComparison.Ordinal) >= 0 || (blob.IndexOf("\"nodes\"", StringComparison.Ordinal) >= 0 && low.IndexOf("workflow", StringComparison.Ordinal) >= 0))
            {
                var tmp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                MergeBlobJsonIntoChunks(blob, tmp);
                res.Source = "comfyui";
                string model, prompt;
                AnalyzeComfy(GetDict(tmp, "prompt"), GetDict(tmp, "workflow"), "", out model, out prompt);
                res.Model = model;
                res.Prompt = CapPrompt(prompt.Length > 0 ? prompt : CleanBinaryNoise(blob));
            }
            else if (low.IndexOf("steps:", StringComparison.Ordinal) >= 0 && low.IndexOf("sampler:", StringComparison.Ordinal) >= 0)
            {
                string clean = CtrlCharsRe.Replace(blob, " ").Trim();
                res.Source = "other_ai"; res.Model = ExtractOtherAiModel(clean); res.Prompt = CleanBinaryNoise(blob);
            }
            else if (low.IndexOf("novelai", StringComparison.Ordinal) >= 0)
            {
                res.Source = "novelai"; res.Prompt = CleanBinaryNoise(blob);
                Match nm = null;
                try { nm = NaiSourceBlobRe.Match(blob); } catch (RegexMatchTimeoutException) { }
                res.Model = nm != null && nm.Success ? Regex.Replace(nm.Groups[1].Value, @"\s+", " ").Trim() : "NovelAI";
            }
            return res;
        }

        // 以前小于 100KB、边长不到 512、大于 4096×4096 的图直接跳过（最早的版本要把整张图解码出来才能看，跳过是为了省时间）；
        // 现在先只读开头几十行，没有标记就不往下读，所以不再按大小跳过（v1.47，用户问起才发现漏了）
        private static bool ShouldScanStealth(int w, int h, byte colorType, bool fastAlphaOnly)
        {
            if ((long)w * h < 160) return false;
            return fastAlphaOnly ? (colorType == 6) : (colorType == 6 || colorType == 2);
        }

        private const int PngSeqReadBufBytes = 256 * 1024;
        private const long PngSeqSkipLimitBytes = 2L * 1024 * 1024;
        [ThreadStatic] private static byte[] _pngScanBuf;

        private sealed class PngSeqReader
        {
            private readonly Stream _fs;
            private readonly byte[] _buf;
            private readonly long _fileLen;
            private long _pos;
            private int _bufPos;
            private int _bufLen;

            public PngSeqReader(Stream fs, byte[] buf, long fileLen)
            {
                _fs = fs;
                _buf = buf;
                _fileLen = fileLen;
                _pos = fs.Position;
                _bufPos = 0;
                _bufLen = 0;
            }

            public long Remaining { get { return _fileLen - _pos; } }

            public int ReadExact(byte[] dst, int offset, int count)
            {
                int t = 0;
                while (t < count)
                {
                    int avail = _bufLen - _bufPos;
                    if (avail > 0)
                    {
                        int take = Math.Min(avail, count - t);
                        Buffer.BlockCopy(_buf, _bufPos, dst, offset + t, take);
                        _bufPos += take;
                        _pos += take;
                        t += take;
                        continue;
                    }
                    int n = _fs.Read(_buf, 0, _buf.Length);
                    if (n <= 0) break;
                    _bufPos = 0;
                    _bufLen = n;
                }
                return t;
            }

            public bool Skip(long skip)
            {
                if (skip < 0 || skip > _fileLen - _pos) return false;
                if (skip == 0) return true;
                int avail = _bufLen - _bufPos;
                if (skip <= avail)
                {
                    _bufPos += (int)skip;
                    _pos += skip;
                    return true;
                }
                if (skip <= PngSeqSkipLimitBytes)
                {
                    _pos += avail;
                    long rem = skip - avail;
                    _bufPos = 0;
                    _bufLen = 0;
                    while (rem > 0)
                    {
                        int n = _fs.Read(_buf, 0, _buf.Length);
                        if (n <= 0) return false;
                        if (rem <= n)
                        {
                            _bufPos = (int)rem;
                            _bufLen = n;
                            _pos += rem;
                            return true;
                        }
                        rem -= n;
                        _pos += n;
                    }
                    return true;
                }
                long target = _pos + skip;
                _bufPos = 0;
                _bufLen = 0;
                if (_fs.Seek(target, SeekOrigin.Begin) != target) return false;
                _pos = target;
                return true;
            }
        }

        private static Dictionary<string, string> ReadPngTextChunksFromStream(Stream fs, out int w, out int h, out byte colorType)
        {
            w = 0; h = 0; colorType = 0;
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var exifBlocks = new List<byte[]>(); // PNG 里的 EXIF（eXIf 块）
            try
            {
                byte[] buf = _pngScanBuf;
                if (buf == null) _pngScanBuf = buf = new byte[PngSeqReadBufBytes];
                var reader = new PngSeqReader(fs, buf, fs.Length);
                byte[] hdr = new byte[8];
                while (reader.ReadExact(hdr, 0, 8) == 8)
                {
                    uint len = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
                    string ctype = Encoding.ASCII.GetString(hdr, 4, 4);
                    if (ctype == "IEND" || len > reader.Remaining) break;
                    if (ctype == "IHDR" && len == 13)
                    {
                        byte[] ihdr = new byte[13];
                        if (reader.ReadExact(ihdr, 0, 13) == 13)
                        {
                            w = (ihdr[0] << 24) | (ihdr[1] << 16) | (ihdr[2] << 8) | ihdr[3];
                            h = (ihdr[4] << 24) | (ihdr[5] << 16) | (ihdr[6] << 8) | ihdr[7];
                            colorType = ihdr[9];
                        }
                        if (reader.Remaining >= 4 && !reader.Skip(4)) break;
                    }
                    else if ((ctype == "tEXt" || ctype == "iTXt" || ctype == "zTXt") && len < 8 * 1024 * 1024)
                    {
                        byte[] data = new byte[len];
                        if (reader.ReadExact(data, 0, (int)len) == (int)len) ParsePngChunk(ctype, data, chunks);
                        if (reader.Remaining >= 4 && !reader.Skip(4)) break;
                    }
                    else if (ctype == "eXIf" && len < 8 * 1024 * 1024)
                    {
                        byte[] data = new byte[len];
                        if (ReadExact(fs, data, 0, (int)len) == (int)len) exifBlocks.Add(data);
                        if (fs.Position + 4 <= fs.Length) fs.Seek(4, SeekOrigin.Current);
                    }
                    else
                    {
                        long skip = (long)len + 4;
                        if (!reader.Skip(skip)) break;
                    }
                }
            }
            catch { }
            try { MergePngExifXmp(exifBlocks, chunks); } catch { }
            UnescapeChunkTexts(chunks);
            return chunks;
        }

        // ======================= JPEG / WebP 元数据（审查 S2 / S4） =======================
        // EXIF（TIFF 结构）按标签逐个解码：ImageDescription / Software / Make / Model / UserComment（ASCII / UNICODE 两种字节序 / 带 BOM）/ XP* 。
        // 再把其中的 JSON（NAI 的 Title/Description/Software/Source/Comment 包装、ComfyUI 的 prompt / workflow、NAI Comment 本体）
        // 和 A1111 文本整理成与 PNG 文本块同名的字典（键名供识别与「导出带参数 PNG」使用；内部字段以 _ 开头）。
        // blob 同时收集旧式的「原始字节按 UTF-8 解码去 \0」文本，供整理不出来时兜底。

        private const int MaxMetaSegmentBytes = 16 * 1024 * 1024;

        private static Dictionary<string, string> ReadWebpMetadataChunks(FileStream fs, StringBuilder blob, out bool lossless)
        {
            lossless = false;
            var exifBlocks = new List<byte[]>();
            var texts = new List<string>();
            try
            {
                byte[] hdr = new byte[8];
                while (ReadExact(fs, hdr, 0, 8) == 8)
                {
                    string fourcc = Encoding.ASCII.GetString(hdr, 0, 4);
                    uint sz = BitConverter.ToUInt32(hdr, 4);
                    if (fourcc == "VP8L") lossless = true;
                    if (sz > fs.Length - fs.Position) break;
                    if ((fourcc == "EXIF" || fourcc == "XMP ") && sz < MaxMetaSegmentBytes)
                    {
                        byte[] data = new byte[sz];
                        if (ReadExact(fs, data, 0, (int)sz) == (int)sz)
                        {
                            blob.AppendLine(DecodeMetadataBlob(data));
                            if (fourcc == "EXIF") exifBlocks.Add(data); else texts.AddRange(ExtractXmpTexts(DecodeText(data, 0, data.Length)));
                        }
                        if ((sz & 1) == 1 && fs.Position < fs.Length) fs.Seek(1, SeekOrigin.Current);
                    }
                    else { long skip = (long)sz + (sz & 1); if (fs.Position + skip > fs.Length) break; fs.Seek(skip, SeekOrigin.Current); }
                }
            }
            catch { }
            return BuildChunksFromImageMeta(exifBlocks, texts);
        }

        private static Dictionary<string, string> ReadJpegMetadataChunks(FileStream fs, StringBuilder blob)
        {
            var exifBlocks = new List<byte[]>();
            var texts = new List<string>();
            var extXmp = new Dictionary<string, byte[]>(StringComparer.Ordinal); // 超过 64KB 的 XMP 会拆成好几段：按编号拼回来
            try
            {
                byte[] lenBuf = new byte[2];
                while (true)
                {
                    int c = fs.ReadByte(); if (c < 0) break; if (c != 0xFF) continue;
                    int marker; do { marker = fs.ReadByte(); } while (marker == 0xFF);
                    if (marker < 0 || marker == 0xDA || marker == 0xD9 || marker == 0x00) break;
                    if ((marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) continue;
                    if (ReadExact(fs, lenBuf, 0, 2) < 2) break;
                    int segLen = (lenBuf[0] << 8) | lenBuf[1];
                    if (segLen < 2) break;
                    int payloadLen = segLen - 2;
                    if (payloadLen > fs.Length - fs.Position) break;
                    if (((marker >= 0xE0 && marker <= 0xEF) || marker == 0xFE) && payloadLen > 0)
                    {
                        byte[] data = new byte[payloadLen];
                        if (ReadExact(fs, data, 0, payloadLen) == payloadLen)
                        {
                            string text = DecodeMetadataBlob(data);
                            if (text.IndexOf("NovelAI", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("class_type", StringComparison.Ordinal) >= 0 || text.IndexOf("parameters", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Steps:", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("\"nodes\"", StringComparison.Ordinal) >= 0)
                                blob.AppendLine(text);
                            if (marker == 0xE1 && payloadLen > 6 && data[0] == 'E' && data[1] == 'x' && data[2] == 'i' && data[3] == 'f' && data[4] == 0) exifBlocks.Add(data);
                            else if (marker == 0xE1 && StartsWithAscii(data, "http://ns.adobe.com/xap/1.0/")) texts.AddRange(ExtractXmpTexts(DecodeText(data, 0, data.Length)));
                            else if (marker == 0xE1 && data.Length > 75 && StartsWithAscii(data, "http://ns.adobe.com/xmp/extension/")) AddExtendedXmp(data, extXmp);
                            else if (marker == 0xFE) texts.Add(DecodeText(data, 0, data.Length).TrimEnd('\0'));
                        }
                    }
                    else fs.Seek(payloadLen, SeekOrigin.Current);
                }
            }
            catch { }
            foreach (byte[] whole in extXmp.Values) texts.AddRange(ExtractXmpTexts(DecodeText(whole, 0, whole.Length)));
            return BuildChunksFromImageMeta(exifBlocks, texts);
        }

        private static bool StartsWithAscii(byte[] data, string prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++) if (data[i] != (byte)prefix[i]) return false;
            return true;
        }

        private static string DecodeMetadataBlob(byte[] data) { string s = Encoding.UTF8.GetString(data); return s.IndexOf('\0') >= 0 ? s.Replace("\0", "") : s; }

        private static readonly Regex XmpLiRe = new Regex(@"<rdf:li[^>]*>([\s\S]*?)</rdf:li>", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));
        private static readonly Regex XmpAttrRe = new Regex(@"(?:UserComment|description|ImageDescription|parameters|prompt|workflow)=""([^""]*)""", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500));

        private static readonly Regex XmpElemRe = new Regex(@"<(?:\w+:)?(UserComment|description|ImageDescription|parameters|prompt|workflow)\b[^>]*>([\s\S]*?)</", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500));

        /// <summary>XMP 里 rdf:li 元素内容与常见属性值（已反转义）。</summary>
        private static List<string> ExtractXmpTexts(string xmp)
        {
            var res = new List<string>();
            try
            {
                foreach (Match m in XmpLiRe.Matches(xmp)) res.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
                foreach (Match m in XmpAttrRe.Matches(xmp)) res.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
                foreach (Match m in XmpElemRe.Matches(xmp)) if (m.Groups[2].Value.IndexOf('<') < 0) res.Add(WebUtility.HtmlDecode(m.Groups[2].Value)); // <exif:UserComment>正文</exif:UserComment>
            }
            catch (RegexMatchTimeoutException) { }
            return res;
        }

        private static Dictionary<string, string> BuildChunksFromImageMeta(List<byte[]> exifBlocks, List<string> extraTexts)
        {
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var tags = new Dictionary<int, string>();
            foreach (byte[] b in exifBlocks) { try { ParseExifTags(b, tags); } catch { } }

            // 1) 文本型字段里的 JSON / A1111 / ComfyUI 前缀（UserComment、XPComment、COM、XMP、Make/Model 等）
            int[] textTags = { 0x9286, 0x9C9C, 0x010F, 0x0110, 0x010E, 0x9C9B, 0x9C9F, 0x013B, 0x8298 };
            bool descUsed = false;
            foreach (int t in textTags)
            {
                string v;
                if (tags.TryGetValue(t, out v) && AbsorbMetaText(v, chunks) && t == 0x010E) descUsed = true;
            }
            foreach (string raw in extraTexts) AbsorbMetaText(raw, chunks);

            // 2) 普通 EXIF 字段只在缺少时补上（NAI 的 WebP：DocumentName = Title，ImageDescription = Description，Software = 「NovelAI Diffusion V5 …」）
            string desc, sw, title;
            if (tags.TryGetValue(0x0131, out sw) && !chunks.ContainsKey("Software") && sw.Trim().Length > 0 && sw.Length < 300 && !sw.TrimStart().StartsWith("{")) chunks["Software"] = sw.Trim();
            if (tags.TryGetValue(0x010D, out title) && !chunks.ContainsKey("Title") && title.Trim().Length > 0 && title.Length < 300) chunks["Title"] = title.Trim();
            bool naiLike = (GetDict(chunks, "Software") + " " + GetDict(chunks, "Source")).IndexOf("NovelAI", StringComparison.OrdinalIgnoreCase) >= 0;
            if (naiLike && !descUsed && tags.TryGetValue(0x010E, out desc) && !chunks.ContainsKey("Description") && desc.Trim().Length > 0 && !desc.TrimStart().StartsWith("{")) chunks["Description"] = desc.Trim();
            UnescapeChunkTexts(chunks);
            return chunks;
        }

        /// <summary>把一段元数据文本并入字典：去掉 ComfyUI 的「prompt: / workflow:」前缀；JSON 按内容判断归属；A1111 文本记为 parameters。返回是否被采用。</summary>
        private static bool AbsorbMetaText(string raw, Dictionary<string, string> chunks)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            string t = raw.Trim().Trim('\0').Trim();
            if (t.Length < 2) return false;
            string forced = null;
            int colon = t.IndexOf(':');
            if (colon > 0 && colon <= 12)
            {
                string head = t.Substring(0, colon).Trim().ToLowerInvariant();
                if ((head == "prompt" || head == "workflow") && t.Substring(colon + 1).TrimStart().StartsWith("{")) { forced = head; t = t.Substring(colon + 1).Trim(); }
            }
            bool any = false;
            if (t.StartsWith("{"))
            {
                foreach (string js in ExtractJsonObjects(t, 8)) any |= AbsorbMetaJson(js, forced, chunks);
                if (any) return true;
            }
            else if (t.IndexOf('{') > 0 && (t.IndexOf("class_type", StringComparison.Ordinal) >= 0 || t.IndexOf("\"nodes\"", StringComparison.Ordinal) >= 0 || t.IndexOf("\"uc\"", StringComparison.Ordinal) >= 0))
            {
                foreach (string js in ExtractJsonObjects(t, 8)) any |= AbsorbMetaJson(js, null, chunks);
            }
            if (!chunks.ContainsKey("parameters") && t.IndexOf("Steps:", StringComparison.Ordinal) >= 0 && (t.IndexOf("Sampler:", StringComparison.Ordinal) >= 0 || t.IndexOf("Seed:", StringComparison.Ordinal) >= 0))
            {
                chunks["parameters"] = t;
                return true;
            }
            return any;
        }

        private static bool AbsorbMetaJson(string js, string forced, Dictionary<string, string> chunks)
        {
            IDictionary<string, object> obj = null;
            try { obj = DeserializeLooseJson(js) as IDictionary<string, object>; } catch { }
            if (obj == null) return false;
            if (forced == "workflow" || (obj.ContainsKey("nodes") && obj.ContainsKey("links"))) { if (!chunks.ContainsKey("workflow")) chunks["workflow"] = js; return true; }
            if (forced == "prompt" || obj.Values.Any(v => v is IDictionary<string, object> && ((IDictionary<string, object>)v).ContainsKey("class_type"))) { if (!chunks.ContainsKey("prompt")) chunks["prompt"] = js; return true; }
            // NAI 包装：{"Title","Description","Software","Source","Generation time","Comment"}（WebP 的 UserComment）
            string[] naiKeys = { "Title", "Description", "Software", "Source", "Generation time", "Comment" };
            int hit = 0;
            foreach (string k in naiKeys) if (obj.ContainsKey(k)) hit++;
            if (hit >= 2 && (obj.ContainsKey("Comment") || obj.ContainsKey("Source")))
            {
                var jss = NewJson();
                foreach (var kv in obj)
                {
                    if (kv.Value == null || kv.Key.Length == 0 || kv.Key.StartsWith("_")) continue;
                    string v = (kv.Value is IDictionary<string, object> || kv.Value is IList) ? jss.Serialize(kv.Value) : Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture);
                    chunks[kv.Key] = v;
                }
                return true;
            }
            // 其它生图工具写的 JSON（SwarmUI、Fooocus、InvokeAI、Draw Things……）：整理成 WebUI 的写法
            string foreignModel, foreign = ForeignJsonToA1111(obj, out foreignModel);
            if (foreign != null) { if (!chunks.ContainsKey("parameters")) chunks["parameters"] = foreign; return true; }
            // NAI Comment 本体（JPEG 的 COM 段）
            if (obj.ContainsKey("uc") || obj.ContainsKey("v4_prompt") || (obj.ContainsKey("prompt") && (obj.ContainsKey("steps") || obj.ContainsKey("sampler") || obj.ContainsKey("scale"))))
            {
                if (!chunks.ContainsKey("Comment")) chunks["Comment"] = js;
                return true;
            }
            return false;
        }

        // ---------- EXIF（TIFF）解析：只取文本类标签 ----------
        private static void ParseExifTags(byte[] data, Dictionary<int, string> tags)
        {
            int baseOff = 0;
            if (data.Length >= 6 && data[0] == 'E' && data[1] == 'x' && data[2] == 'i' && data[3] == 'f' && data[4] == 0 && data[5] == 0) baseOff = 6;
            if (data.Length < baseOff + 8) return;
            bool le;
            if (data[baseOff] == 'I' && data[baseOff + 1] == 'I') le = true;
            else if (data[baseOff] == 'M' && data[baseOff + 1] == 'M') le = false;
            else return;
            if (ExifU16(data, baseOff + 2, le) != 42) return;
            long ifd0 = ExifU32(data, baseOff + 4, le);
            var visited = new HashSet<long>();
            ParseExifIfd(data, baseOff, ifd0, le, tags, visited, 0);
        }

        private static void ParseExifIfd(byte[] data, int baseOff, long ifdOff, bool le, Dictionary<int, string> tags, HashSet<long> visited, int depth)
        {
            if (depth > 4 || ifdOff <= 0 || !visited.Add(ifdOff)) return;
            long p = baseOff + ifdOff;
            if (p + 2 > data.Length) return;
            int count = ExifU16(data, (int)p, le);
            if (count > 512) return;
            for (int i = 0; i < count; i++)
            {
                long e = p + 2 + 12L * i;
                if (e + 12 > data.Length) return;
                int tag = ExifU16(data, (int)e, le), type = ExifU16(data, (int)e + 2, le);
                long cnt = ExifU32(data, (int)e + 4, le);
                if (tag == 0x8769) { ParseExifIfd(data, baseOff, ExifU32(data, (int)e + 8, le), le, tags, visited, depth + 1); continue; } // Exif 子 IFD
                int unit = (type == 3 || type == 8) ? 2 : ((type == 4 || type == 9 || type == 11) ? 4 : ((type == 5 || type == 10 || type == 12) ? 8 : 1));
                long size = cnt * unit;
                if (size <= 0 || size > MaxMetaSegmentBytes) continue;
                bool isText = type == 2 || tag == 0x9286 || (tag >= 0x9C9B && tag <= 0x9C9F) || ((type == 7 || type == 1) && (tag == 0x010E || tag == 0x0131 || tag == 0x010F || tag == 0x0110));
                if (!isText) continue;
                long vOff = size <= 4 ? e + 8 : baseOff + ExifU32(data, (int)e + 8, le);
                if (vOff < 0 || vOff + size > data.Length) continue;
                string val;
                if (tag == 0x9286) val = DecodeExifUserComment(data, (int)vOff, (int)size, le);
                else if (tag >= 0x9C9B && tag <= 0x9C9F) val = Encoding.Unicode.GetString(data, (int)vOff, (int)size & ~1);
                else val = DecodeText(data, (int)vOff, (int)size);
                val = val.TrimEnd('\0').Trim();
                if (val.Length > 0 && !tags.ContainsKey(tag)) tags[tag] = val;
            }
        }

        private static int ExifU16(byte[] d, int o, bool le) { return le ? (d[o] | (d[o + 1] << 8)) : ((d[o] << 8) | d[o + 1]); }
        private static long ExifU32(byte[] d, int o, bool le)
        {
            if (o + 4 > d.Length) return 0;
            return le ? ((long)d[o] | ((long)d[o + 1] << 8) | ((long)d[o + 2] << 16) | ((long)d[o + 3] << 24))
                      : (((long)d[o] << 24) | ((long)d[o + 1] << 16) | ((long)d[o + 2] << 8) | (long)d[o + 3]);
        }

        /// <summary>EXIF UserComment：8 字节编码头 ASCII / UNICODE / JIS / 全 0；UNICODE 的字节序两种都见过（piexif 写大端，不管 TIFF 字节序），也有不带编码头只带 BOM 的。</summary>
        private static string DecodeExifUserComment(byte[] d, int off, int len, bool tiffLe)
        {
            if (len <= 0) return "";
            if (len >= 8)
            {
                if (MatchBytes(d, off, "ASCII\0\0\0")) return DecodeText(d, off + 8, len - 8);
                if (MatchBytes(d, off, "UNICODE\0")) return DecodeUtf16Guess(d, off + 8, len - 8, tiffLe);
                if (MatchBytes(d, off, "JIS\0\0\0\0\0")) { try { return Encoding.GetEncoding(932).GetString(d, off + 8, len - 8); } catch { return ""; } }
                bool zeros = true;
                for (int i = 0; i < 8; i++) if (d[off + i] != 0) { zeros = false; break; }
                if (zeros) return DecodeAutoText(d, off + 8, len - 8, tiffLe);
            }
            return DecodeAutoText(d, off, len, tiffLe);
        }

        private static bool MatchBytes(byte[] d, int off, string s)
        {
            if (off + s.Length > d.Length) return false;
            for (int i = 0; i < s.Length; i++) if (d[off + i] != (byte)s[i]) return false;
            return true;
        }

        /// <summary>没有编码头的文本：BOM → 对应编码；零字节很多 → UTF-16；否则 UTF-8（失败按 Latin-1）。</summary>
        private static string DecodeAutoText(byte[] d, int off, int len, bool tiffLe)
        {
            if (len >= 3 && d[off] == 0xEF && d[off + 1] == 0xBB && d[off + 2] == 0xBF) return DecodeText(d, off + 3, len - 3);
            if (len >= 2 && ((d[off] == 0xFF && d[off + 1] == 0xFE) || (d[off] == 0xFE && d[off + 1] == 0xFF))) return DecodeUtf16Guess(d, off, len, tiffLe);
            int zeros = 0, n = Math.Min(len, 4096);
            for (int i = 0; i < n; i++) if (d[off + i] == 0) zeros++;
            if (n >= 4 && zeros * 4 >= n) return DecodeUtf16Guess(d, off, len, tiffLe);
            return DecodeText(d, off, len);
        }

        private static string DecodeUtf16Guess(byte[] d, int off, int len, bool tiffLe)
        {
            len &= ~1;
            if (len <= 0) return "";
            if (d[off] == 0xFF && d[off + 1] == 0xFE) return Encoding.Unicode.GetString(d, off + 2, len - 2);
            if (d[off] == 0xFE && d[off + 1] == 0xFF) return Encoding.BigEndianUnicode.GetString(d, off + 2, len - 2);
            int evenZero = 0, oddZero = 0, n = Math.Min(len, 8192);
            for (int i = 0; i < n; i++) if (d[off + i] == 0) { if ((i & 1) == 0) evenZero++; else oddZero++; }
            if (evenZero > oddZero * 2) return Encoding.BigEndianUnicode.GetString(d, off, len);   // 「\0k\0a」：高字节在前
            if (oddZero > evenZero * 2) return Encoding.Unicode.GetString(d, off, len);
            // 几乎没有 ASCII（全是中日文）：两种都解，取「常见字符」多的
            string be = Encoding.BigEndianUnicode.GetString(d, off, len), lit = Encoding.Unicode.GetString(d, off, len);
            int sb = CommonCharScore(be), sl = CommonCharScore(lit);
            if (sb == sl) return tiffLe ? lit : be;
            return sb > sl ? be : lit;
        }

        private static int CommonCharScore(string s)
        {
            int score = 0, n = Math.Min(s.Length, 4096);
            for (int i = 0; i < n; i++)
            {
                char c = s[i];
                if ((c >= 0x20 && c < 0x7F) || c == '\n' || c == '\r' || (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3040 && c <= 0x30FF) || (c >= 0x3000 && c <= 0x303F) || (c >= 0xFF00 && c <= 0xFFEF) || (c >= 0xAC00 && c <= 0xD7AF)) score++;
            }
            return score;
        }

        private static void ParsePngChunk(string ctype, byte[] data, Dictionary<string, string> chunks)
        {
            int nullIdx = Array.IndexOf(data, (byte)0);
            if (nullIdx <= 0) return;
            string key = Encoding.GetEncoding(28591).GetString(data, 0, nullIdx), val = "";
            try
            {
                if (ctype == "tEXt") val = DecodeText(data, nullIdx + 1, data.Length - nullIdx - 1);
                else if (ctype == "zTXt" && nullIdx + 2 < data.Length) { byte[] dec = ZlibDecompress(data, nullIdx + 2, data.Length - nullIdx - 2); val = DecodeText(dec, 0, dec.Length); }
                else if (ctype == "iTXt" && nullIdx + 3 < data.Length)
                {
                    byte compFlag = data[nullIdx + 1];
                    int idx = Array.IndexOf(data, (byte)0, nullIdx + 3);
                    if (idx < 0 || idx + 1 >= data.Length) return;
                    idx = Array.IndexOf(data, (byte)0, idx + 1);
                    if (idx < 0 || idx + 1 >= data.Length) return;
                    int start = idx + 1, len = data.Length - start;
                    if (compFlag == 1) { byte[] dec = ZlibDecompress(data, start, len); val = DecodeText(dec, 0, dec.Length); }
                    else val = DecodeText(data, start, len);
                }
            }
            catch { return; }
            if (!string.IsNullOrEmpty(val)) chunks[key] = val;
        }

        private static bool IsLikelyDate(string s) { return s.Length == 8 && Date8Re.IsMatch(s); }
        private static string CleanBinaryNoise(string s) { string c = CtrlCharsRe.Replace(s ?? "", " ").Trim(); return c.Length > 3000 ? c.Substring(0, 3000) : c; }
        private static string GetDict(Dictionary<string, string> d, string key) { string v; return (d != null && d.TryGetValue(key, out v) && v != null) ? v : ""; }
        private static int ReadExact(Stream s, byte[] buf, int offset, int count) { int t = 0; while (t < count) { int n = s.Read(buf, offset + t, count - t); if (n <= 0) break; t += n; } return t; }
        private static string DecodeText(byte[] data, int offset, int count) { try { return new UTF8Encoding(false, true).GetString(data, offset, count); } catch { return Encoding.GetEncoding(28591).GetString(data, offset, count); } }

        // 解压上限（审查 S7）：zTXt / iTXt / 隐写数据解压后超过 16MB 视为异常（压缩炸弹或损坏），整块放弃
        private const int MaxInflatedBytes = 16 * 1024 * 1024;

        private static byte[] ZlibDecompress(byte[] data, int offset, int count)
        {
            if (count <= 2) return new byte[0];
            int hdr = ((data[offset + 1] & 0x20) != 0) ? 6 : 2;
            if (count <= hdr) return new byte[0];
            using (var ms = new MemoryStream(data, offset + hdr, count - hdr))
            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
                return ReadAllCapped(ds, MaxInflatedBytes);
        }

        private static byte[] GZipDecompress(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var gs = new GZipStream(ms, CompressionMode.Decompress))
                return ReadAllCapped(gs, MaxInflatedBytes);
        }

        private static byte[] ReadAllCapped(Stream s, int max)
        {
            using (var outMs = new MemoryStream())
            {
                byte[] buf = new byte[81920];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (outMs.Length + n > max) throw new InvalidDataException("解压数据超过上限");
                    outMs.Write(buf, 0, n);
                }
                return outMs.ToArray();
            }
        }

        private static string DetectImageMime(byte[] bytes, string filePath)
        {
            if (bytes != null && bytes.Length >= 12)
            {
                if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
                if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return "image/webp";
                if (bytes[0] == 0xFF && bytes[1] == 0xD8) return "image/jpeg";
                // GIF（QQ 常把动图存成 .jpg）、BMP：拖出 / 另存 / 复制时据此把扩展名改回来
                if (bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8') return "image/gif";
                if (bytes[0] == 'B' && bytes[1] == 'M') return "image/bmp";
                if (IsAvifHead(bytes, bytes.Length)) return "image/avif";
            }
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            if (ext == ".gif") return "image/gif";
            if (ext == ".bmp") return "image/bmp";
            return ext == ".png" ? "image/png" : (ext == ".webp" ? "image/webp" : "image/jpeg");
        }
    }
}
