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
        private static Dictionary<string, string> ReadStealthPng(string filePath, bool fastAlphaOnly)
        {
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // v1.47 起自己解 PNG：先读开头几十行判断有没有标记，有才读完整张，而且只还原藏了数据的那几列——大图小图都能读，也不受 GDI+ 色彩校正影响
                string payload;
                if (!ReadStealthDirect(filePath, !fastAlphaOnly, out payload))
                {
                    // 自己解不了的（隔行扫描、16 位、调色板……）：交给 GDI+ 整张解码
                    byte[] buf; int w, h, stride; bool hasAlpha;
                    if (!LoadStealthBgra(filePath, fastAlphaOnly, out buf, out w, out h, out stride, out hasAlpha)) return chunks;
                    payload = ReadStealthPixels(buf, w, h, stride, hasAlpha, fastAlphaOnly);
                }
                return StealthPayloadToChunks(payload);
            }
            catch (IOException) { throw; } // 没读完：调用的地方要接住
            catch { }
            return chunks;
        }

        private static string ReadStealthPixels(byte[] buf, int w, int h, int stride, bool hasAlpha, bool fastAlphaOnly)
        {
            string payload = hasAlpha ? ExtractStealthPayload(buf, w, h, stride, true) : null;
            if (string.IsNullOrEmpty(payload) && !fastAlphaOnly) payload = ExtractStealthPayload(buf, w, h, stride, false);
            return payload;
        }

        /// <summary>隐写里的文字（一份「PNG 文字块字典」的 JSON）→ 和 PNG 文字块同名的字典；带 _from_stealth 标记。没有内容时返回空字典。</summary>
        private static Dictionary<string, string> StealthPayloadToChunks(string payload)
        {
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (string.IsNullOrEmpty(payload)) return chunks;
                try
                {
                    var jss = NewJson();
                    var dict = DeserializeLooseJson(payload) as IDictionary<string, object>;
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                            if (kv.Value != null)
                                chunks[kv.Key] = (kv.Value is IDictionary<string, object> || kv.Value is IList) ? jss.Serialize(kv.Value) : kv.Value.ToString();
                        UnescapeChunkTexts(chunks);
                        chunks["_from_stealth"] = "1";
                        return chunks;
                    }
                }
                catch { }
                // 不是 JSON：多半是图被压缩 / 缩放过、隐写位已损坏的残片——去掉控制字符并限长，免得几万字的乱码进缓存（审查 S7）
                chunks["parameters"] = CleanStealthText(payload); chunks["_from_stealth"] = "1";
            }
            catch { }
            return chunks;
        }

#if !KOKOMI_ANDROID
        /// <summary>读出整张图的 32 位像素（内存顺序 B G R A，同 LockBits Format32bppArgb）。太大 / 太小、只查透明通道但没有透明通道时返回 false。
        /// 安卓版（android 文件夹）用自己的同名实现。</summary>
        private static bool LoadStealthBgra(string filePath, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
        {
            buf = null; stride = 0;
            using (var bmp = new Bitmap(filePath))
            {
                w = bmp.Width; h = bmp.Height;
                hasAlpha = Image.IsAlphaPixelFormat(bmp.PixelFormat);
                if ((long)w * h > 4096L * 4096L || (long)w * h < 160) return false;
                if (fastAlphaOnly && !hasAlpha) return false;
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try { stride = bd.Stride; if (stride <= 0) return false; buf = new byte[stride * h]; Marshal.Copy(bd.Scan0, buf, 0, buf.Length); }
                finally { bmp.UnlockBits(bd); }
            }
            return true;
        }
#endif

        private static string CleanStealthText(string payload)
        {
            int ctrl = 0;
            foreach (char c in payload) if (c < 0x20 && c != '\n' && c != '\r' && c != '\t') ctrl++;
            if (ctrl == 0) return payload;
            string s = CtrlCharsRe.Replace(payload, " ").Trim();
            return s.Length > 4000 ? s.Substring(0, 4000) : s;
        }

        private const int StealthHeadBits = 19 * 8;                 // 15 字节标记 + 4 字节长度
        private const long MaxStealthPixels = 200L * 1000 * 1000;   // 只防异常文件：逐行解压，占用的内存和图片大小无关
        private const int MaxStealthBodyBytes = 2 * 1024 * 1024;

        /// <summary>
        /// 直接从 PNG 数据里读隐写（8 位、不隔行的 RGB / RGBA）。按列存放：第 0 列从上到下、再第 1 列……Alpha 模式每像素 1 位，RGB 模式每像素 R G B 各 1 位。
        /// 返回 false = 这种 PNG 自己解不了，调用方换别的办法；true = 有结论（payload 为 null 就是没有隐写）。
        /// </summary>
        private static bool ReadStealthDirect(string filePath, bool checkRgb, out string payload)
        {
            payload = null;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            {
                byte[] hdr = new byte[8];
                if (ReadExact(fs, hdr, 0, 8) != 8 || hdr[0] != 0x89 || hdr[1] != 0x50 || hdr[2] != 0x4E || hdr[3] != 0x47) return false;
                int w = 0, h = 0, colorType = -1; uint idatLen = 0; long idatPos = -1;
                while (ReadExact(fs, hdr, 0, 8) == 8)
                {
                    uint len = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
                    string type = Encoding.ASCII.GetString(hdr, 4, 4);
                    if (len > fs.Length - fs.Position) return false;
                    if (type == "IDAT") { idatLen = len; idatPos = fs.Position; break; }
                    if (type == "IEND") return true;
                    if (type == "IHDR")
                    {
                        byte[] ih = new byte[13];
                        if (len != 13 || ReadExact(fs, ih, 0, 13) != 13) return false;
                        w = (ih[0] << 24) | (ih[1] << 16) | (ih[2] << 8) | ih[3];
                        h = (ih[4] << 24) | (ih[5] << 16) | (ih[6] << 8) | ih[7];
                        colorType = ih[9];
                        if (ih[8] != 8 || ih[12] != 0 || (colorType != 6 && colorType != 2)) return false;
                        fs.Seek(4, SeekOrigin.Current);
                        continue;
                    }
                    fs.Seek((long)len + 4, SeekOrigin.Current);
                }
                if (idatPos < 0 || w <= 0 || h <= 0) return false;
                if ((long)w * h > MaxStealthPixels) return true;
                int bpp = colorType == 6 ? 4 : 3;
                // 1) 只解开头够读「标记 + 长度」的几行（图很矮时多解几列）
                int rows, cols; byte[] head = null; int headRows = 0, headCols = 0;
                if (colorType == 6) { StealthArea(h, 1, StealthHeadBits, out rows, out cols); headRows = rows; headCols = cols; }
                if (checkRgb) { StealthArea(h, 3, StealthHeadBits, out rows, out cols); headRows = Math.Max(headRows, rows); headCols = Math.Max(headCols, cols); }
                if (headRows == 0 || headCols > w) return true;
                head = DecodePngLeft(fs, idatPos, idatLen, w, bpp, headRows, headCols);
                if (head == null) return false;
                for (int mode = colorType == 6 ? 0 : 1; mode < (checkRgb ? 2 : 1); mode++)
                {
                    bool alpha = mode == 0; int per = alpha ? 1 : 3;
                    byte[] magic = StealthBits(head, headCols, h, bpp, alpha, 0, 19);
                    string sig = Encoding.ASCII.GetString(magic, 0, 15);
                    bool comp = sig == (alpha ? "stealth_pngcomp" : "stealth_rgbcomp");
                    if (!comp && sig != (alpha ? "stealth_pnginfo" : "stealth_rgbinfo")) continue;
                    long bits = ((long)magic[15] << 24) | ((long)magic[16] << 16) | ((long)magic[17] << 8) | magic[18];
                    int bytes = (int)(bits / 8);
                    if (bits < 8 || bits + StealthHeadBits > (long)w * h * per || bits / 8 > MaxStealthBodyBytes) return true; // 标记还在、长度不对：数据坏了
                    // 2) 有标记：再读一遍，这次解完需要的列
                    StealthArea(h, per, StealthHeadBits + bytes * 8, out rows, out cols);
                    byte[] left = DecodePngLeft(fs, idatPos, idatLen, w, bpp, rows, cols);
                    if (left == null) return true;
                    payload = DecodeStealthBody(StealthBits(left, cols, h, bpp, alpha, StealthHeadBits, bytes), comp);
                    if (!string.IsNullOrEmpty(payload)) return true;
                }
                return true;
            }
        }

        /// <summary>按列存放 bits 位（每像素 per 位）要用到左边多少列、上面多少行。</summary>
        private static void StealthArea(int h, int per, int bits, out int rows, out int cols)
        {
            int px = (bits + per - 1) / per;
            cols = (px + h - 1) / h; rows = cols == 1 ? px : h;
        }

        /// <summary>从左边 cols 列的像素里，按「从上到下、从左到右」取最低位拼成字节。</summary>
        private static byte[] StealthBits(byte[] left, int cols, int h, int bpp, bool alpha, int startBit, int count)
        {
            var res = new byte[count]; int per = alpha ? 1 : 3, pos = startBit;
            for (int i = 0; i < count; i++)
            {
                int b = 0;
                for (int k = 0; k < 8; k++, pos++)
                {
                    int px = pos / per, x = px / h, y = px % h;
                    b = (b << 1) | (left[(y * cols + x) * bpp + (alpha ? 3 : pos % 3)] & 1);
                }
                res[i] = (byte)b;
            }
            return res;
        }

        /// <summary>解压 PNG 像素的前 rows 行，只还原并返回每行最左边 cols 个像素（PNG 每行的滤波只依赖左边和上一行，右边的不用算）。数据不完整返回 null。</summary>
        private static byte[] DecodePngLeft(FileStream fs, long idatPos, uint idatLen, int w, int bpp, int rows, int cols)
        {
            try
            {
                fs.Seek(idatPos, SeekOrigin.Begin);
                var idat = new PngIdatStream(fs, idatLen);
                int cmf = idat.ReadByte(), flg = idat.ReadByte();
                if (cmf < 0 || flg < 0 || (cmf & 0x0F) != 8 || (flg & 0x20) != 0) return null;
                using (var ds = new DeflateStream(idat, CompressionMode.Decompress, true))
                {
                    int rowBytes = w * bpp, keep = cols * bpp;
                    var res = new byte[(long)rows * keep];
                    byte[] row = new byte[rowBytes], cur = new byte[keep], prev = new byte[keep];
                    for (int y = 0; y < rows; y++)
                    {
                        int ft = ds.ReadByte();
                        if (ft < 0 || ReadExact(ds, row, 0, rowBytes) != rowBytes) return null;
                        Buffer.BlockCopy(row, 0, cur, 0, keep);
                        if (!UnfilterPngRow(ft, cur, prev, bpp)) return null;
                        Buffer.BlockCopy(cur, 0, res, y * keep, keep);
                        byte[] t = prev; prev = cur; cur = t;
                    }
                    return res;
                }
            }
            catch (InvalidDataException) { return null; }
        }

        private static bool UnfilterPngRow(int filter, byte[] cur, byte[] prev, int bpp)
        {
            int n = cur.Length;
            switch (filter)
            {
                case 0: return true;
                case 1: for (int i = bpp; i < n; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]); return true;
                case 2: for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + prev[i]); return true;
                case 3:
                    for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + (((i >= bpp ? cur[i - bpp] : 0) + prev[i]) >> 1));
                    return true;
                case 4:
                    for (int i = 0; i < n; i++)
                    {
                        int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                        cur[i] = (byte)(cur[i] + ((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c)));
                    }
                    return true;
                default: return false;
            }
        }

        /// <summary>把连续的 IDAT 块拼成一个只读流（不读 IDAT 之后的内容）。</summary>
        private sealed class PngIdatStream : Stream
        {
            private readonly FileStream _fs;
            private long _remaining;
            private bool _done;
            public PngIdatStream(FileStream fs, uint firstLen) { _fs = fs; _remaining = firstLen; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                while (_remaining == 0)
                {
                    if (_done) return 0;
                    byte[] hdr = new byte[12];   // 上一块的 CRC + 下一块的长度与类型
                    if (ReadExact(_fs, hdr, 0, 12) != 12) { _done = true; return 0; }
                    uint len = ((uint)hdr[4] << 24) | ((uint)hdr[5] << 16) | ((uint)hdr[6] << 8) | hdr[7];
                    if (hdr[8] != 'I' || hdr[9] != 'D' || hdr[10] != 'A' || hdr[11] != 'T') { _done = true; return 0; }
                    _remaining = len;
                }
                int n = _fs.Read(buffer, offset, (int)Math.Min(count, _remaining));
                if (n <= 0) { _done = true; _remaining = 0; return 0; }
                _remaining -= n;
                return n;
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        private sealed class StealthBitReader
        {
            private readonly byte[] _buf; private readonly int _w, _h, _stride; private readonly bool _isAlpha; private int _x, _y, _ch;
            public StealthBitReader(byte[] buf, int w, int h, int stride, bool isAlpha) { _buf = buf; _w = w; _h = h; _stride = stride; _isAlpha = isAlpha; }
            public bool TryReadBytes(int count, out byte[] result)
            {
                result = new byte[count];
                for (int i = 0; i < count; i++)
                {
                    int b = 0;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if (_x >= _w) return false;
                        int px = _y * _stride + _x * 4, val;
                        if (_isAlpha) { val = _buf[px + 3] & 1; _y++; if (_y >= _h) { _y = 0; _x++; } }
                        else { int off = (_ch == 0) ? 2 : ((_ch == 1) ? 1 : 0); val = _buf[px + off] & 1; _ch++; if (_ch >= 3) { _ch = 0; _y++; if (_y >= _h) { _y = 0; _x++; } } }
                        b = (b << 1) | val;
                    }
                    result[i] = (byte)b;
                }
                return true;
            }
        }

        private static string ExtractStealthPayload(byte[] buf, int w, int h, int stride, bool isAlpha)
        {
            var reader = new StealthBitReader(buf, w, h, stride, isAlpha);
            byte[] sigBytes; if (!reader.TryReadBytes(15, out sigBytes)) return null;
            string sig = Encoding.ASCII.GetString(sigBytes);
            bool compressed;
            if (isAlpha) { if (sig == "stealth_pngcomp") compressed = true; else if (sig == "stealth_pnginfo") compressed = false; else return null; }
            else { if (sig == "stealth_rgbcomp") compressed = true; else if (sig == "stealth_rgbinfo") compressed = false; else return null; }

            byte[] lenBytes; if (!reader.TryReadBytes(4, out lenBytes)) return null;
            uint bitLen = ((uint)lenBytes[0] << 24) | ((uint)lenBytes[1] << 16) | ((uint)lenBytes[2] << 8) | lenBytes[3];
            int byteLen = (int)(bitLen / 8), maxBytes = (w * h * (isAlpha ? 1 : 3)) / 8;
            if (byteLen <= 0 || byteLen > maxBytes || byteLen > 4 * 1024 * 1024) return null;
            byte[] raw; if (!reader.TryReadBytes(byteLen, out raw)) return null;
            return DecodeStealthBody(raw, compressed);
        }

        private static string DecodeStealthBody(byte[] raw, bool compressed)
        {
            try
            {
                if (compressed) { try { raw = GZipDecompress(raw); } catch { raw = ZlibDecompress(raw, 0, raw.Length); } }
                return Encoding.UTF8.GetString(raw).Trim();
            }
            catch { return null; }
        }
    }
}
