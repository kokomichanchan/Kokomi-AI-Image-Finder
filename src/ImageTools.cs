using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // === 复制图片到剪贴板 + 导出带参数的 PNG ===
    internal static partial class Program
    {
        // ---------- Tiefsee 图标：运行时从用户配置的 Tiefsee.exe 里提取（不把第三方软件图标打包进本程序），供网页按钮显示 ----------
        private static readonly object _tiefseeIconLock = new object();
        private static string _tiefseeIconKey;
        private static byte[] _tiefseeIconPng;

        /// <summary>返回 64px PNG；没绑定 Tiefsee 或提取失败返回 null（前端退回 emoji）。按 路径+修改时间 缓存。</summary>
        private static byte[] GetTiefseeIconPng()
        {
            string exe = (_config.tiefsee_exe ?? "").Trim();
            if (exe.Length == 0 || !File.Exists(exe)) return null;
            string key;
            try { key = exe + "|" + File.GetLastWriteTimeUtc(exe).Ticks; } catch { return null; }
            lock (_tiefseeIconLock)
            {
                if (key == _tiefseeIconKey) return _tiefseeIconPng;
                byte[] png = null;
                var handles = new IntPtr[1];
                var ids = new int[1];
                try
                {
                    if (NativeMethods.PrivateExtractIcons(exe, 0, 64, 64, handles, ids, 1, 0) > 0 && handles[0] != IntPtr.Zero)
                        using (var ico = Icon.FromHandle(handles[0])) png = IconToPng(ico);
                }
                catch (Exception ex) { LogError("提取 Tiefsee 图标失败", ex); }
                finally { if (handles[0] != IntPtr.Zero) NativeMethods.DestroyIcon(handles[0]); }
                if (png == null)
                {
                    try { using (var ico = Icon.ExtractAssociatedIcon(exe)) if (ico != null) png = IconToPng(ico); } catch { }
                }
                _tiefseeIconKey = key;
                _tiefseeIconPng = png;
                return png;
            }
        }

        private static byte[] IconToPng(Icon ico)
        {
            using (var bmp = ico.ToBitmap())
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        // ---------- 复制到剪贴板：同时放「原文件」和「位图」，粘贴到 QQ 走原文件（原画质），粘贴到网页 / 画图软件走位图 ----------
        private static Dictionary<string, object> CopyImageToClipboard(ImageRecord rec)
        {
            if (rec == null || !File.Exists(rec.path)) return new Dictionary<string, object> { { "error", "未找到该图片文件，请刷新后重试" } };
            if (_uiForm == null || _uiForm.IsDisposed) return new Dictionary<string, object> { { "error", "程序界面线程不可用" } };
            Bitmap bmp = null;
            byte[] png = null;
            try
            {
                using (var ms = new MemoryStream(File.ReadAllBytes(rec.path)))
                using (var img = Image.FromStream(ms))
                {
                    var orient = GetExifRotateFlip(img);
                    bmp = new Bitmap(img);
                    if (orient != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(orient);
                }
                using (var pms = new MemoryStream()) { bmp.Save(pms, ImageFormat.Png); png = pms.ToArray(); }
            }
            catch { if (bmp != null) bmp.Dispose(); bmp = null; png = null; } // WebP 等无法解码：只放原文件

            string err = null;
            string dropFile = ClipboardFileFor(rec); // 粘贴出去的文件名按真实格式（GIF 动图不再是 .jpg）
            if (_quietForTest) { if (bmp != null) bmp.Dispose(); LogInfo("（测试）不动剪贴板，要复制的是 " + dropFile); return new Dictionary<string, object> { { "ok", true }, { "with_bitmap", png != null } }; }
            try
            {
                _uiForm.Invoke((MethodInvoker)delegate
                {
                    try
                    {
                        var data = new DataObject();
                        var files = new StringCollection();
                        files.Add(dropFile);
                        data.SetFileDropList(files);
                        if (bmp != null) { data.SetImage(bmp); data.SetData("PNG", false, new MemoryStream(png)); }
                        Clipboard.SetDataObject(data, true, 5, 100);
                    }
                    catch (Exception ex) { err = ex.Message; }
                });
            }
            finally { if (bmp != null) bmp.Dispose(); }
            if (err != null) { LogWarn("复制图片到剪贴板失败：" + err); return new Dictionary<string, object> { { "error", "复制失败：" + err } }; }
            return new Dictionary<string, object> { { "ok", true }, { "with_bitmap", png != null } };
        }

        // ---------- 导出带参数的 PNG ----------
        // QQ 转发后的图常丢了 PNG 文本块（参数只剩在隐写或 EXIF 里）。这里把识别到的原始参数重新写成 tEXt 块：
        // NovelAI 写回 Title/Description/Software/Source/Comment 等（拖进 NAI 官网可复用参数），ComfyUI 写回 prompt/workflow（拖进 ComfyUI 可加载），
        // A1111 写回 parameters。原图本身是 PNG 时像素数据逐字节保留（隐写也保留），JPEG 则无损转为 PNG。
        private static byte[] BuildMetadataPng(ImageRecord rec, out string fileName, out string error)
        {
            fileName = null; error = null;
            if (rec == null || !File.Exists(rec.path)) { error = "未找到该图片文件"; return null; }
            if (rec.source == "none") { error = "该图片没有可写入的 AI 参数"; return null; }

            var chunks = ReadRawMetadataChunks(rec);
            var text = new List<KeyValuePair<string, string>>();
            string[] order = rec.source == "novelai"
                ? new[] { "Title", "Description", "Software", "Source", "Generation time", "Comment" }
                : (rec.source == "comfyui" ? new[] { "prompt", "workflow" } : new[] { "parameters" });
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string k in order) { string v = GetDict(chunks, k); if (v.Length > 0) { text.Add(new KeyValuePair<string, string>(k, v)); used.Add(k); } }
            foreach (var kv in chunks)
                if (!used.Contains(kv.Key) && !kv.Key.StartsWith("_") && !string.IsNullOrEmpty(kv.Value) && kv.Key.Length <= 79)
                    text.Add(new KeyValuePair<string, string>(kv.Key, kv.Value));
            if (text.Count == 0 && rec.source == "other_ai" && !string.IsNullOrEmpty(rec.prompt))
                text.Add(new KeyValuePair<string, string>("parameters", StripStealthPrefix(rec.prompt)));
            if (text.Count == 0) { error = "没能从该图片中读到可写回的原始参数"; return null; }

            byte[] src = (IsTomatoRecord(rec) ? GetTomatoRestoredPng(rec) : null) ?? File.ReadAllBytes(rec.path); // 混淆图：导出还原后的图
            byte[] basePng;
            if (src.Length > 8 && src[0] == 0x89 && src[1] == 0x50 && src[2] == 0x4E && src[3] == 0x47) basePng = src;
            else
            {
                try
                {
                    using (var ms = new MemoryStream(src))
                    using (var img = Image.FromStream(ms))
                    using (var bmp = new Bitmap(img))
                    using (var outMs = new MemoryStream()) { bmp.Save(outMs, ImageFormat.Png); basePng = outMs.ToArray(); }
                }
                catch { error = "无法解码该图片格式（如 WebP），暂不支持导出"; return null; }
            }
            byte[] result = RewritePngTextChunks(basePng, text);
            if (result == null) { error = "PNG 结构异常，导出失败"; return null; }
            fileName = Path.GetFileNameWithoutExtension(rec.name) + "_with_meta.png";
            return result;
        }

        /// <summary>保留除旧文本块外的全部 PNG 块，在 IHDR 之后插入新的 tEXt 块（值按 UTF-8 写入，与 NovelAI 官方图一致）。</summary>
        private static byte[] RewritePngTextChunks(byte[] png, List<KeyValuePair<string, string>> text)
        {
            var outMs = new MemoryStream();
            outMs.Write(png, 0, 8);
            int pos = 8;
            bool inserted = false;
            while (pos + 12 <= png.Length)
            {
                // 用 long 计算：畸形 PNG 的块长度接近 int 上限时 pos + 12 + len 会溢出成负数而通过检查（审查 H5）
                long len = ((long)png[pos] << 24) | ((long)png[pos + 1] << 16) | ((long)png[pos + 2] << 8) | png[pos + 3];
                if (len > int.MaxValue - 12 || (long)pos + 12 + len > png.Length) return null;
                int ilen = (int)len;
                string type = Encoding.ASCII.GetString(png, pos + 4, 4);
                bool isText = type == "tEXt" || type == "zTXt" || type == "iTXt";
                if (!isText) outMs.Write(png, pos, 12 + ilen);
                if (type == "IHDR" && !inserted)
                {
                    foreach (var kv in text) WritePngChunk(outMs, "tEXt", BuildTextChunkData(kv.Key, kv.Value));
                    inserted = true;
                }
                pos += 12 + ilen;
                if (type == "IEND") break;
            }
            return inserted ? outMs.ToArray() : null;
        }

        private static byte[] BuildTextChunkData(string key, string value)
        {
            byte[] k = Encoding.GetEncoding(28591).GetBytes(key);
            byte[] v = Encoding.UTF8.GetBytes(value ?? "");
            byte[] data = new byte[k.Length + 1 + v.Length];
            Buffer.BlockCopy(k, 0, data, 0, k.Length);
            Buffer.BlockCopy(v, 0, data, k.Length + 1, v.Length);
            return data;
        }

        private static void WritePngChunk(Stream s, string type, byte[] data)
        {
            byte[] t = Encoding.ASCII.GetBytes(type);
            byte[] len = { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length };
            s.Write(len, 0, 4); s.Write(t, 0, 4); s.Write(data, 0, data.Length);
            uint crc = Crc32Update(Crc32Update(0xFFFFFFFFu, t), data) ^ 0xFFFFFFFFu;
            byte[] c = { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc };
            s.Write(c, 0, 4);
        }

        private static uint[] _crcTable;
        private static uint Crc32Update(uint crc, byte[] data)
        {
            if (_crcTable == null)
            {
                var tbl = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; tbl[n] = c; }
                _crcTable = tbl;
            }
            foreach (byte b in data) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        // ---------- 拖出原图（2026-12）----------
        // 网格显示的是缩略图 JPEG（没有元数据）；拖动时前端改为带出原文件，这里提供真实格式与文件名。

        /// <summary>只读文件头 16 字节判断真实格式（NTQQ Thumb 里常有 .jpg 扩展名的 PNG）。</summary>
        private static string ReadImageMimeQuick(string path)
        {
            try
            {
                byte[] head = new byte[16];
                int n;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) n = fs.Read(head, 0, head.Length);
                if (n < head.Length) Array.Resize(ref head, Math.Max(0, n));
                return DetectImageMime(head, path);
            }
            catch { return DetectImageMime(null, path); }
        }

        /// <summary>拖出 / 下载时用的文件名：保留原名，扩展名与真实格式不符时改正（abc.jpg 里装的是 PNG → abc.png）。</summary>
        private static string DragFileName(ImageRecord rec, string mime)
        {
            string name = rec == null ? "" : (string.IsNullOrEmpty(rec.name) ? Path.GetFileName(rec.path ?? "") : rec.name);
            if (string.IsNullOrEmpty(name)) name = "image";
            string want = mime == "image/png" ? ".png" : mime == "image/webp" ? ".webp" : mime == "image/gif" ? ".gif" : mime == "image/bmp" ? ".bmp" : mime == "image/avif" ? ".avif" : ".jpg";
            string ext = (Path.GetExtension(name) ?? "").ToLowerInvariant();
            bool ok = want == ".jpg" ? (ext == ".jpg" || ext == ".jpeg" || ext == ".jfif") : ext == want;
            if (!ok) name = Path.GetFileNameWithoutExtension(name) + want;
            return name;
        }

        /// <summary>按文件内容改正扩展名后的文件名（QQ 把 GIF 动图存成 abc.jpg → abc.gif）；复制到剪贴板、复制到文件夹时用。</summary>
        private static string RealFileName(ImageRecord rec) { return DragFileName(rec, ReadImageMimeQuick(rec.path)); }

        private static string CopyTempDir { get { return Path.Combine(DropDir, "copy"); } }

        /// <summary>
        /// 复制到剪贴板时放进去的文件：扩展名和内容相符就用原文件；不符（QQ 的 .jpg 里其实是 GIF）就复制一份改对扩展名的临时文件
        /// （%TEMP%\KokomiDrop\copy，启动时清空），原文件不动。
        /// </summary>
        private static string ClipboardFileFor(ImageRecord rec)
        {
            string real = RealFileName(rec);
            if (string.Equals(real, Path.GetFileName(rec.path), StringComparison.OrdinalIgnoreCase)) return rec.path;
            try
            {
                Directory.CreateDirectory(CopyTempDir);
                string tmp = Path.Combine(CopyTempDir, real);
                File.Copy(rec.path, tmp, true);
                return tmp;
            }
            catch (Exception ex) { LogWarn("准备改正扩展名的副本失败，复制原文件：" + ex.Message); return rec.path; }
        }

        private static Dictionary<string, object> GetDragInfo(ImageRecord rec)
        {
            if (rec == null || !File.Exists(rec.path)) return new Dictionary<string, object> { { "ok", false } };
            if (IsTomatoRecord(rec)) return new Dictionary<string, object> { { "ok", true }, { "id", rec.id }, { "name", TomatoRestoredName(rec) }, { "mime", "image/png" }, { "size", 0 } }; // 拖出的是还原后的 PNG
            string mime = ReadImageMimeQuick(rec.path);
            long size = 0;
            try { size = new FileInfo(rec.path).Length; } catch { }
            return new Dictionary<string, object> { { "ok", true }, { "id", rec.id }, { "name", DragFileName(rec, mime) }, { "mime", mime }, { "size", size } };
        }
    }
}
