using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TiefseeFilterApp
{
    // === 把图片拖进网页查看元数据（v2.1，2026-12-03）===
    // 浏览器拿不到被拖进来文件的路径，只能把文件内容发过来：POST /api/inspect_drop?name=文件名，Content-Type: application/octet-stream。
    // 后台存成临时文件（%TEMP%\KokomiDrop，最多留 30 个，启动时清空），用和图库同一套读取方法解析，生成一条「临时记录」：
    // 只放在 _dropRecords 里，不进图库列表、不写缓存；GetRecordById 能找到它，所以 /api/img、/api/prompt_detail、
    // /api/export_meta_png、/api/comfy_workflow 等接口都能直接用。内容的 MD5 在图库里有同一张图时，带上它的发送者信息。
    internal static partial class Program
    {
        private const int MaxDropBytes = 200 * 1024 * 1024;
        private const int MaxDropRecords = 30;
        private static readonly object _dropLock = new object();
        private static readonly Dictionary<int, ImageRecord> _dropRecords = new Dictionary<int, ImageRecord>();
        private static readonly List<int> _dropOrder = new List<int>();
        private static readonly Dictionary<string, int> _dropByMd5 = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly HashSet<int> _dropUntomato = new HashSet<int>(); // 自动解除过小番茄混淆的（v1.1）

        private static string DropDir { get { return Path.Combine(Path.GetTempPath(), "KokomiDrop"); } }

        private static ImageRecord GetDropRecord(int id)
        {
            lock (_dropLock) { ImageRecord r; return _dropRecords.TryGetValue(id, out r) ? r : null; }
        }

        /// <summary>启动时清掉上次留下的临时文件（只删 KokomiDrop 里本程序起名的 drop_*）。</summary>
        private static void CleanupDropDir()
        {
            try
            {
                if (!Directory.Exists(DropDir)) return;
                foreach (string f in Directory.GetFiles(DropDir, "drop_*")) { try { File.Delete(f); } catch { } }
                if (Directory.Exists(TomatoOutDir)) foreach (string f in Directory.GetFiles(TomatoOutDir, "*.png")) { try { File.Delete(f); } catch { } } // 「复制混淆图」和混淆图还原后留下的
                if (Directory.Exists(CopyTempDir)) foreach (string f in Directory.GetFiles(CopyTempDir)) { try { File.Delete(f); } catch { } } // 「复制图片」时改正扩展名的副本
            }
            catch { }
        }

        private static string ImageExtFromBytes(byte[] b)
        {
            if (b == null || b.Length < 12) return null;
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return ".webp";
            if (IsAvifHead(b, b.Length)) return ".avif";
            if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) return ".gif";
            if (b[0] == 0x42 && b[1] == 0x4D) return ".bmp";
            return null;
        }

        private static string SafeDropName(string name)
        {
            string n = "";
            try { n = Path.GetFileName(Uri.UnescapeDataString(name ?? "")); } catch { n = ""; }
            foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c.ToString(), "");
            n = n.Trim();
            if (n.Length > 120) n = n.Substring(n.Length - 120);
            return n.Length == 0 ? "拖入的图片" : n;
        }

        private static Dictionary<string, object> InspectDroppedImage(string query, byte[] data, int length)
        {
            if (data == null || length <= 0) return new Dictionary<string, object> { { "error", "没有收到图片内容" } };
            string ext = ImageExtFromBytes(data);
            if (ext == null) return new Dictionary<string, object> { { "error", "这不是图片（只支持 PNG / JPEG / WebP / GIF / BMP）" } };
            string md5;
            using (var h = MD5.Create()) md5 = BitConverter.ToString(h.ComputeHash(data, 0, length)).Replace("-", "").ToLowerInvariant();
            string displayName = SafeDropName(GetQueryParam(query, "name"));

            lock (_dropLock)
            {
                int oldId;
                if (_dropByMd5.TryGetValue(md5, out oldId) && _dropRecords.ContainsKey(oldId) && File.Exists(_dropRecords[oldId].path))
                {
                    string stem0 = Path.GetFileNameWithoutExtension(displayName);
                    _dropRecords[oldId].name = _dropUntomato.Contains(oldId) ? (string.IsNullOrEmpty(stem0) ? "拖入的图片" : stem0) + "_已还原.png" : displayName;
                    return DropResult(_dropRecords[oldId]);
                }
            }

            Directory.CreateDirectory(DropDir);
            string file = Path.Combine(DropDir, "drop_" + md5 + ext);
            using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read)) fs.Write(data, 0, length);
            // 浏览器给的原文件修改时间（毫秒）：显示的日期用它，而不是拖进来的时间
            long lm;
            if (long.TryParse(GetQueryParam(query, "lm"), out lm) && lm > 0 && lm < 253402300799000L)
            {
                try { File.SetLastWriteTimeUtc(file, new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(lm)); } catch { }
            }
            // 单张图：隐写按完整 RGB 检查（不只看透明通道），慢一点也只是一张
            MetaResult meta = ClassifyMetadata(file, true, false);
            if (meta.ReadFailed) return new Dictionary<string, object> { { "error", "读取这张图失败，请再拖一次" } };
            // 没读出元数据：看看是不是被小番茄混淆过（打乱像素躲审核），是的话换成还原后的图，再从它身上读元数据（NAI 隐写会跟着还原回来）
            // v1.45：带元数据的 PNG 也看（有的混淆工具把原图的文本块原样留着），还原图里放回原来的文本块
            bool untomato = false;
            bool hadMeta = meta.Source != "none";
            if (!hadMeta || ext == ".png")
            {
                string tomatoDetail;
                string restored = TryUndoTomato(file, Path.Combine(DropDir, "drop_" + md5 + "_restored.png"), out tomatoDetail);
                if (restored != null && hadMeta)
                {
                    try { File.WriteAllBytes(restored, CopyPngTextChunks(file, File.ReadAllBytes(restored))); }
                    catch (Exception ex) { LogWarn("还原图写回文本块失败：" + ex.Message); }
                }
                if (restored != null)
                {
                    MetaResult meta2 = ClassifyMetadata(restored, true, false);
                    if (!meta2.ReadFailed && !(hadMeta && meta2.Source == "none")) // 文本块没放回去（不该发生）：宁可不还原，也不丢元数据
                    {
                        try { File.Delete(file); } catch { }
                        file = restored; meta = meta2; untomato = true;
                        string stem = Path.GetFileNameWithoutExtension(displayName);
                        displayName = (string.IsNullOrEmpty(stem) ? "拖入的图片" : stem) + "_已还原.png";
                    }
                }
                if (untomato || !hadMeta) LogInfo("小番茄混淆检查：" + (untomato ? "是，已还原（来源 " + meta.Source + "）" : "不是") + "，" + tomatoDetail);
            }
            var rec = NewRecordFromMeta(new FileInfo(file), meta, "");
            rec.name = displayName;
            rec.md5 = md5;
            rec.origin_tag = "drop";
            // 图库里有同一张图（NTQQ 原图的文件名就是内容 MD5）：带上它的发送者信息
            ImageRecord lib = null;
            lock (_stateLock) { if (_recByMd5 != null) _recByMd5.TryGetValue(md5, out lib); }
            if (lib != null)
            {
                rec.sender_qq = lib.sender_qq; rec.sender_name = lib.sender_name; rec.group_id = lib.group_id; rec.source_kind = lib.source_kind;
            }
            rec.id = System.Threading.Interlocked.Increment(ref _nextRecordId);
            RegisterDropRecord(rec, md5, untomato);
            var res = DropResult(rec);
            if (lib != null) res["library_id"] = lib.id;
            LogInfo("拖入图片查看元数据：" + displayName + "（" + length + " 字节，来源 " + rec.source + (untomato ? "，解除了小番茄混淆" : "") + (lib != null ? "，图库里有同一张" : "") + "）");
            return res;
        }

        /// <summary>
        /// 拖入查看的图「手动解混淆」（自动没认出来的）：不判断像不像混淆图，按更平滑的方向直接还原，
        /// 存成 PNG 后从它身上重新读元数据（NAI 隐写会跟着回来），作为一条新的拖入记录返回（原来那条不动，网页可以切回去）。
        /// </summary>
        private static Dictionary<string, object> ForceUntomatoDrop(ImageRecord rec)
        {
            if (rec == null || rec.origin_tag != "drop" || !File.Exists(rec.path)) return new Dictionary<string, object> { { "error", "这张拖入的图已经不在了，请重新拖进来" } };
            int w, h; bool alpha; string why;
            int[] px = LoadArgbPixels(rec.path, false, out w, out h, out alpha, out why);
            if (px == null) return new Dictionary<string, object> { { "error", "没法解混淆：" + why } };
            int dir; double ratio; string detail;
            int[] outPx = ForceTomatoPixels(px, w, h, out dir, out ratio, out detail);
            string md5 = string.IsNullOrEmpty(rec.md5) ? Guid.NewGuid().ToString("N") : rec.md5;
            string outFile = Path.Combine(DropDir, "drop_" + md5 + "_manual" + dir + ".png");
            try
            {
                SaveArgbPng(outPx, w, h, alpha, outFile);
                if (rec.source != "none") File.WriteAllBytes(outFile, CopyPngTextChunks(rec.path, File.ReadAllBytes(outFile))); // 原图带的文本块放回去
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "保存还原图失败：" + ex.Message } }; }
            MetaResult meta = ClassifyMetadata(outFile, true, false);
            var nrec = NewRecordFromMeta(new FileInfo(outFile), meta, "");
            string stem = Path.GetFileNameWithoutExtension(rec.name ?? "");
            nrec.name = (string.IsNullOrEmpty(stem) ? "拖入的图片" : stem) + "_已还原.png";
            nrec.md5 = rec.md5; nrec.origin_tag = "drop";
            nrec.sender_qq = rec.sender_qq; nrec.sender_name = rec.sender_name; nrec.group_id = rec.group_id; nrec.source_kind = rec.source_kind;
            nrec.id = System.Threading.Interlocked.Increment(ref _nextRecordId);
            RegisterDropRecord(nrec, rec.md5, true);
            LogInfo("拖入图片手动解混淆：" + nrec.name + "（" + detail + "，平滑度 " + ratio.ToString("0.00") + "，来源 " + nrec.source + "）");
            var res = DropResult(nrec);
            res["ratio"] = Math.Round(ratio, 2);
            if (ratio > 1.1) res["warn"] = "解出来不太像原图：这张图可能不是小番茄混淆图，或者被 QQ 缩小 / 压缩过，没法还原。可以点「撤销解混淆」切回原图。";
            return res;
        }

        private static void RegisterDropRecord(ImageRecord rec, string md5, bool untomato)
        {
            lock (_dropLock)
            {
                _dropRecords[rec.id] = rec; _dropOrder.Add(rec.id); if (!string.IsNullOrEmpty(md5)) _dropByMd5[md5] = rec.id;
                if (untomato) _dropUntomato.Add(rec.id);
                while (_dropOrder.Count > MaxDropRecords)
                {
                    int victim = _dropOrder[0]; _dropOrder.RemoveAt(0);
                    ImageRecord vr;
                    if (_dropRecords.TryGetValue(victim, out vr))
                    {
                        _dropRecords.Remove(victim); _dropUntomato.Remove(victim);
                        if (vr.md5 != null) { int cur; if (_dropByMd5.TryGetValue(vr.md5, out cur) && cur == victim) _dropByMd5.Remove(vr.md5); }
                        try { File.Delete(vr.path); } catch { }
                    }
                }
            }
        }

        private static Dictionary<string, object> DropResult(ImageRecord r)
        {
            Dictionary<string, object> item;
            lock (_srcLock) { EnsureSourcesLoadedLocked(); item = ItemJsonLocked(r, null); }
            item["drop"] = true;
            lock (_dropLock) { if (_dropUntomato.Contains(r.id)) item["untomato"] = true; }
            return new Dictionary<string, object> { { "ok", true }, { "item", item } };
        }

        private static string GetQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return "";
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                string k = eq >= 0 ? part.Substring(0, eq) : part;
                if (k == key) return eq >= 0 ? part.Substring(eq + 1).Replace('+', ' ') : "";
            }
            return "";
        }
    }
}
