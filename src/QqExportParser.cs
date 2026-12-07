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
        private sealed class JsonStreamScanner
        {
            private readonly TextReader _sr;
            private readonly char[] _buf = new char[65536];
            private int _pos;
            private int _len;
            private bool _eof;

            public JsonStreamScanner(TextReader sr) { _sr = sr; }

            public int Peek()
            {
                if (_pos < _len) return _buf[_pos];
                if (_eof) return -1;
                _len = _sr.Read(_buf, 0, _buf.Length);
                _pos = 0;
                if (_len <= 0) { _eof = true; return -1; }
                return _buf[0];
            }

            public int Read()
            {
                int c = Peek();
                if (c >= 0) _pos++;
                return c;
            }

            public void SkipWs()
            {
                while (true)
                {
                    int c = Peek();
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == 0xFEFF) { _pos++; continue; }
                    break;
                }
            }

            private static bool IsHexDigit(int c)
            {
                return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            }

            private static int HexVal(int c)
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                return c - 'A' + 10;
            }

            public string ReadString()
            {
                if (Read() != '"') throw new InvalidDataException("JSON 字符串缺少起始引号");
                var sb = new StringBuilder(32);
                while (true)
                {
                    int c = Read();
                    if (c < 0) throw new InvalidDataException("JSON 字符串未闭合（文件可能被截断）");
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw new InvalidDataException("JSON 字符串包含未转义控制字符");
                    if (c == '\\')
                    {
                        int esc = Read();
                        if (esc < 0) throw new InvalidDataException("JSON 转义序列未闭合");
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                int cp = 0;
                                for (int i = 0; i < 4; i++)
                                {
                                    int h = Read();
                                    if (h < 0 || !IsHexDigit(h)) throw new InvalidDataException("JSON \\u 转义格式无效");
                                    cp = (cp << 4) | HexVal(h);
                                }
                                sb.Append((char)cp);
                                break;
                            default:
                                throw new InvalidDataException("JSON 转义字符无效");
                        }
                    }
                    else
                    {
                        sb.Append((char)c);
                    }
                }
            }

            private void CopyOrSkipString(StringBuilder sb)
            {
                if (Read() != '"') throw new InvalidDataException("JSON 字符串缺少起始引号");
                if (sb != null) sb.Append('"');
                while (true)
                {
                    int c = Read();
                    if (c < 0) throw new InvalidDataException("JSON 字符串未闭合（文件可能被截断）");
                    if (sb != null) sb.Append((char)c);
                    if (c == '"') return;
                    if (c < 0x20) throw new InvalidDataException("JSON 字符串包含未转义控制字符");
                    if (c == '\\')
                    {
                        int esc = Read();
                        if (esc < 0) throw new InvalidDataException("JSON 转义序列未闭合");
                        if (sb != null) sb.Append((char)esc);
                        if (esc == '"' || esc == '\\' || esc == '/' || esc == 'b' || esc == 'f' || esc == 'n' || esc == 'r' || esc == 't') continue;
                        if (esc == 'u')
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                int h = Read();
                                if (h < 0 || !IsHexDigit(h)) throw new InvalidDataException("JSON \\u 转义格式无效");
                                if (sb != null) sb.Append((char)h);
                            }
                        }
                        else throw new InvalidDataException("JSON 转义字符无效");
                    }
                }
            }

            private void CopyOrSkipLiteral(StringBuilder sb, string expected)
            {
                for (int i = 0; i < expected.Length; i++)
                {
                    int c = Read();
                    if (c != expected[i]) throw new InvalidDataException("JSON 字面量无效");
                    if (sb != null) sb.Append((char)c);
                }
            }

            private void CopyOrSkipNumber(StringBuilder sb)
            {
                int first = Peek();
                bool anyDigit = false;
                if (first == '-') { Read(); if (sb != null) sb.Append('-'); }
                int c = Peek();
                if (c == '0') { Read(); if (sb != null) sb.Append('0'); anyDigit = true; }
                else if (c >= '1' && c <= '9')
                {
                    anyDigit = true;
                    while ((c = Peek()) >= '0' && c <= '9') { Read(); if (sb != null) sb.Append((char)c); }
                }
                if (!anyDigit) throw new InvalidDataException("JSON 数字格式无效");
                if (Peek() == '.')
                {
                    Read(); if (sb != null) sb.Append('.');
                    int frac = 0;
                    while ((c = Peek()) >= '0' && c <= '9') { Read(); if (sb != null) sb.Append((char)c); frac++; }
                    if (frac == 0) throw new InvalidDataException("JSON 小数部分缺失");
                }
                c = Peek();
                if (c == 'e' || c == 'E')
                {
                    Read(); if (sb != null) sb.Append((char)c);
                    c = Peek();
                    if (c == '+' || c == '-') { Read(); if (sb != null) sb.Append((char)c); }
                    int expDigits = 0;
                    while ((c = Peek()) >= '0' && c <= '9') { Read(); if (sb != null) sb.Append((char)c); expDigits++; }
                    if (expDigits == 0) throw new InvalidDataException("JSON 指数部分缺失");
                }
            }

            private void ProcessValue(StringBuilder sb)
            {
                SkipWs();
                int first = Peek();
                if (first < 0) throw new InvalidDataException("JSON 内容意外结束");
                if (first != '{' && first != '[')
                {
                    if (first == '"') { CopyOrSkipString(sb); return; }
                    if (first == 't') { CopyOrSkipLiteral(sb, "true"); return; }
                    if (first == 'f') { CopyOrSkipLiteral(sb, "false"); return; }
                    if (first == 'n') { CopyOrSkipLiteral(sb, "null"); return; }
                    CopyOrSkipNumber(sb);
                    return;
                }

                // 显式栈跟踪嵌套容器，避免深层 JSON 引发递归爆栈
                // 状态值：0=空容器刚开，1=期望逗号或闭合，2=期望下一个元素/属性名
                var containers = new List<char>(16);
                var states = new List<int>(16);
                Read();
                if (sb != null) sb.Append((char)first);
                containers.Add((char)first);
                states.Add(0);

                while (containers.Count > 0)
                {
                    SkipWs();
                    int top = containers.Count - 1;
                    char kind = containers[top];
                    int st = states[top];
                    int c = Peek();
                    if (c < 0) throw new InvalidDataException("JSON 容器未闭合（文件可能被截断）");

                    if (st == 1)
                    {
                        if ((kind == '{' && c == '}') || (kind == '[' && c == ']'))
                        {
                            Read(); if (sb != null) sb.Append((char)c);
                            containers.RemoveAt(top);
                            states.RemoveAt(top);
                            if (containers.Count > 0) states[containers.Count - 1] = 1;
                            continue;
                        }
                        if (c == ',')
                        {
                            Read(); if (sb != null) sb.Append(',');
                            states[top] = 2;
                            continue;
                        }
                        throw new InvalidDataException("JSON 缺少逗号或闭合括号");
                    }

                    if (st == 0 && ((kind == '{' && c == '}') || (kind == '[' && c == ']')))
                    {
                        Read(); if (sb != null) sb.Append((char)c);
                        containers.RemoveAt(top);
                        states.RemoveAt(top);
                        if (containers.Count > 0) states[containers.Count - 1] = 1;
                        continue;
                    }

                    if (kind == '{')
                    {
                        if (c != '"') throw new InvalidDataException("JSON 对象属性名必须是字符串");
                        CopyOrSkipString(sb);
                        SkipWs();
                        if (Read() != ':') throw new InvalidDataException("JSON 对象属性缺少冒号");
                        if (sb != null) sb.Append(':');
                        SkipWs();
                        c = Peek();
                        if (c < 0) throw new InvalidDataException("JSON 属性值缺失（文件可能被截断）");
                    }

                    if (c == '{' || c == '[')
                    {
                        if (containers.Count >= 512) throw new InvalidDataException("JSON 嵌套层级过深");
                        Read(); if (sb != null) sb.Append((char)c);
                        containers.Add((char)c);
                        states.Add(0);
                    }
                    else
                    {
                        if (c == '"') CopyOrSkipString(sb);
                        else if (c == 't') CopyOrSkipLiteral(sb, "true");
                        else if (c == 'f') CopyOrSkipLiteral(sb, "false");
                        else if (c == 'n') CopyOrSkipLiteral(sb, "null");
                        else CopyOrSkipNumber(sb);
                        states[top] = 1;
                    }
                }
            }

            public string ReadRawValue()
            {
                var sb = new StringBuilder(512);
                ProcessValue(sb);
                return sb.ToString();
            }

            public void SkipValue()
            {
                ProcessValue(null);
            }
        }

        private static bool IsSingleMessageRootKey(string key)
        {
            return key == "id" || key == "timestamp" || key == "time" ||
                   key == "selfUin" || key == "self_uin" ||
                   key == "sender" || key == "content" || key == "elements" || key == "resources";
        }

        private static void ParseQqJsonExport(string filePath, Dictionary<string, string> extracted)
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0) throw new InvalidDataException("空的 JSON 导出文件");
            var source = BeginSourceImport(filePath);
            var jss = NewJson();
            bool structured = false;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                var sc = new JsonStreamScanner(sr);
                sc.SkipWs();
                int first = sc.Peek();
                if (first < 0) throw new InvalidDataException("空的 JSON 导出文件");
                if (first == '[')
                {
                    sc.Read();
                    structured = true;
                    sc.SkipWs();
                    if (sc.Peek() == ']') sc.Read();
                    else
                    {
                        while (true)
                        {
                            sc.SkipWs();
                            string itemRaw = sc.ReadRawValue();
                            if (itemRaw != "null")
                            {
                                var msgDict = jss.DeserializeObject(itemRaw) as IDictionary<string, object>;
                                if (msgDict == null) throw new InvalidDataException("消息数组元素必须是 JSON 对象");
                                SourceImportMessage(source, msgDict, 0, null, 0);
                            }
                            sc.SkipWs();
                            int sep = sc.Peek();
                            if (sep == ',')
                            {
                                sc.Read();
                                sc.SkipWs();
                                if (sc.Peek() == ']') throw new InvalidDataException("JSON 数组存在多余逗号");
                                continue;
                            }
                            if (sep == ']') { sc.Read(); break; }
                            throw new InvalidDataException("JSON 数组未正常闭合或格式错误");
                        }
                    }
                }
                else if (first == '{')
                {
                    sc.Read();
                    bool seenProp = false;
                    bool isWrapper = false;
                    Dictionary<string, object> singleMsg = null;
                    while (true)
                    {
                        sc.SkipWs();
                        int c = sc.Peek();
                        if (c == '}') { sc.Read(); break; }
                        if (seenProp)
                        {
                            if (c != ',') throw new InvalidDataException("JSON 对象缺少逗号或未正常闭合");
                            sc.Read();
                            sc.SkipWs();
                            if (sc.Peek() == '}') throw new InvalidDataException("JSON 对象存在多余逗号");
                        }
                        seenProp = true;
                        if (sc.Peek() != '"') throw new InvalidDataException("JSON 对象属性名必须是字符串");
                        string key = sc.ReadString();
                        sc.SkipWs();
                        if (sc.Read() != ':') throw new InvalidDataException("JSON 对象属性缺少冒号");
                        sc.SkipWs();

                        if (key == "chatInfo")
                        {
                            isWrapper = true;
                            structured = true;
                            singleMsg = null;
                            if (sc.Peek() == 'n') sc.SkipValue();
                            else
                            {
                                var chatDict = jss.DeserializeObject(sc.ReadRawValue()) as IDictionary<string, object>;
                                if (chatDict == null) throw new InvalidDataException("chatInfo 必须是 JSON 对象");
                                SourceImportChatInfo(source, chatDict);
                            }
                        }
                        else if (key == "selfUin" || key == "self_uin" || key == "account")
                        {
                            string raw = sc.ReadRawValue();
                            object val = jss.DeserializeObject(raw);
                            SourceImportSetSelfUin(source, ToInvariantString(val));
                            if (!isWrapper && key != "account")
                            {
                                if (singleMsg == null) singleMsg = new Dictionary<string, object>();
                                singleMsg[key] = val;
                            }
                        }
                        else if (key == "messages")
                        {
                            isWrapper = true;
                            structured = true;
                            singleMsg = null;
                            if (sc.Peek() == 'n') sc.SkipValue();
                            else if (sc.Peek() == '[')
                            {
                                sc.Read();
                                sc.SkipWs();
                                if (sc.Peek() == ']') sc.Read();
                                else
                                {
                                    while (true)
                                    {
                                        sc.SkipWs();
                                        string msgRaw = sc.ReadRawValue();
                                        if (msgRaw != "null")
                                        {
                                            var msgDict = jss.DeserializeObject(msgRaw) as IDictionary<string, object>;
                                            if (msgDict == null) throw new InvalidDataException("messages 数组元素必须是 JSON 对象");
                                            SourceImportMessage(source, msgDict, 0, null, 0);
                                        }
                                        sc.SkipWs();
                                        int sep = sc.Peek();
                                        if (sep == ',')
                                        {
                                            sc.Read();
                                            sc.SkipWs();
                                            if (sc.Peek() == ']') throw new InvalidDataException("messages 数组存在多余逗号");
                                            continue;
                                        }
                                        if (sep == ']') { sc.Read(); break; }
                                        throw new InvalidDataException("messages 数组未正常闭合或格式错误");
                                    }
                                }
                            }
                            else throw new InvalidDataException("messages 字段必须是 JSON 数组");
                        }
                        else if (!isWrapper && IsSingleMessageRootKey(key))
                        {
                            if (key == "sender" || key == "content" || key == "elements" || key == "resources") structured = true;
                            if (singleMsg == null) singleMsg = new Dictionary<string, object>();
                            singleMsg[key] = jss.DeserializeObject(sc.ReadRawValue());
                        }
                        else
                        {
                            sc.SkipValue();
                        }
                    }
                    if (!isWrapper && singleMsg != null &&
                        (singleMsg.ContainsKey("sender") || singleMsg.ContainsKey("content") || singleMsg.ContainsKey("elements") || singleMsg.ContainsKey("resources")))
                    {
                        SourceImportMessage(source, singleMsg, 0, null, 0);
                    }
                }
                else
                {
                    throw new InvalidDataException("未识别到有效的 QCE JSON 结构");
                }
                sc.SkipWs();
                if (sc.Peek() >= 0) throw new InvalidDataException("JSON 文件末尾存在多余内容");
            }
            if (!structured) throw new InvalidDataException("未识别到有效的 QCE JSON 结构");
            CommitSourceImport(source, filePath, extracted);
        }

        private static int CompareNaturalNames(string a, string b)
        {
            if (a == null) a = "";
            if (b == null) b = "";
            int ia = 0, ib = 0;
            while (ia < a.Length && ib < b.Length)
            {
                char ca = a[ia], cb = b[ib];
                if (char.IsDigit(ca) && char.IsDigit(cb))
                {
                    while (ia < a.Length && a[ia] == '0') ia++;
                    while (ib < b.Length && b[ib] == '0') ib++;
                    int sa = ia, sb = ib;
                    while (ia < a.Length && char.IsDigit(a[ia])) ia++;
                    while (ib < b.Length && char.IsDigit(b[ib])) ib++;
                    int lenCmp = (ia - sa).CompareTo(ib - sb);
                    if (lenCmp != 0) return lenCmp;
                    for (int k = 0; k < ia - sa; k++)
                    {
                        int d = a[sa + k].CompareTo(b[sb + k]);
                        if (d != 0) return d;
                    }
                }
                else
                {
                    int c = char.ToLowerInvariant(ca).CompareTo(char.ToLowerInvariant(cb));
                    if (c != 0) return c;
                    ia++; ib++;
                }
            }
            return a.Length.CompareTo(b.Length);
        }

        private static void ParseQqBundleExport(string bundleDir, Dictionary<string, string> extracted)
        {
            string fullBundle = Path.GetFullPath(bundleDir).TrimEnd('\\', '/');
            string bundlePrefix = fullBundle + Path.DirectorySeparatorChar;
            string manifestPath = Path.Combine(fullBundle, "manifest.json");
            if (!File.Exists(manifestPath)) throw new FileNotFoundException("导出包缺少 manifest.json", manifestPath);
            var manifest = NewJson().DeserializeObject(ReadFileAutoEncoding(manifestPath)) as IDictionary<string, object>;
            if (manifest == null) throw new InvalidDataException("manifest.json 格式无效");
            var chatInfo = JGet(manifest, "chatInfo") as IDictionary<string, object>;
            var chunksObj = JGet(manifest, "chunks") as IList;
            if (chatInfo == null && chunksObj == null) throw new InvalidDataException("manifest.json 缺少 chatInfo 或 chunks");
            var source = BeginSourceImport(fullBundle);
            if (chatInfo != null) SourceImportChatInfo(source, chatInfo);
            SourceImportSetSelfUin(source, FirstNonEmpty(JStr(manifest, "selfUin"), JStr(manifest, "self_uin"), JStr(manifest, "account")));
            var chunkFiles = new List<string>();
            if (chunksObj != null)
            {
                foreach (object item in chunksObj)
                {
                    string rel = item as string;
                    if (string.IsNullOrEmpty(rel))
                    {
                        var dict = item as IDictionary<string, object>;
                        if (dict != null) rel = FirstNonEmpty(JStr(dict, "path"), JStr(dict, "file"), JStr(dict, "filename"), JStr(dict, "fileName"), JStr(dict, "name"));
                    }
                    if (string.IsNullOrEmpty(rel)) throw new InvalidDataException("manifest chunks 包含空路径");
                    string normRel = rel.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    if (Path.IsPathRooted(normRel)) throw new InvalidDataException("manifest 分片路径不能为绝对路径");
                    string cand = Path.GetFullPath(Path.Combine(fullBundle, normRel));
                    if (!cand.StartsWith(bundlePrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("manifest 分片路径越界：" + rel);
                    if (!File.Exists(cand) && normRel.IndexOf(Path.DirectorySeparatorChar) < 0)
                    {
                        string subCand = Path.GetFullPath(Path.Combine(fullBundle, "chunks", normRel));
                        if (subCand.StartsWith(bundlePrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(subCand)) cand = subCand;
                    }
                    if (!File.Exists(cand)) throw new FileNotFoundException("缺失分片文件：" + rel, cand);
                    chunkFiles.Add(cand);
                }
            }
            else
            {
                string chunksDir = Path.Combine(fullBundle, "chunks");
                if (!Directory.Exists(chunksDir)) throw new DirectoryNotFoundException("导出包缺少 chunks 目录");
                foreach (string f in Directory.GetFiles(chunksDir, "*.jsonl"))
                {
                    string fn = Path.GetFileName(f);
                    if (!string.IsNullOrEmpty(fn) && !fn.StartsWith(".", StringComparison.Ordinal)) chunkFiles.Add(f);
                }
                chunkFiles.Sort(CompareNaturalNames);
            }
            foreach (string cf in chunkFiles)
                ParseQqJsonlIntoImport(cf, source, true);
            CommitSourceImport(source, fullBundle, extracted);
        }

        private static void ImportQceJson(SourceImport source, object document)
        {
            var wrapper = document as IDictionary<string, object>;
            SourceImportChatInfo(source, JGet(wrapper, "chatInfo") as IDictionary<string, object>);
            SourceImportSetSelfUin(source, FirstNonEmpty(JStr(wrapper, "selfUin"), JStr(wrapper, "self_uin"), JStr(wrapper, "account")));
            var messages = (document as IList) ?? (JGet(wrapper, "messages") as IList);
            if (messages != null)
            {
                foreach (object message in messages) SourceImportMessage(source, message as IDictionary<string, object>, 0, null, 0);
            }
            else if (wrapper != null && (wrapper.ContainsKey("sender") || wrapper.ContainsKey("content") || wrapper.ContainsKey("elements") || wrapper.ContainsKey("resources")))
            {
                SourceImportMessage(source, wrapper, 0, null, 0);
            }
        }

        private static bool ParseQqJsonlIntoImport(string filePath, SourceImport src, bool allowEmptyFile)
        {
            var jss = NewJson();
            int parsed = 0;
            bool hasChatInfo = false;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim().TrimStart('\uFEFF');
                    if (t.Length == 0) continue;
                    if (t.StartsWith("\"chatInfo\"", StringComparison.Ordinal))
                    {
                        int brace = t.IndexOf('{');
                        if (brace <= 0) throw new InvalidDataException("无效的 chatInfo 行");
                        SourceImportChatInfo(src, jss.DeserializeObject(t.Substring(brace)) as IDictionary<string, object>);
                        hasChatInfo = true;
                        continue;
                    }
                    if (t.EndsWith(",")) t = t.Substring(0, t.Length - 1).TrimEnd();
                    if (t.Length < 2 || t[0] != '{' || t[t.Length - 1] != '}')
                        throw new InvalidDataException("无效的 JSONL 行");
                    object obj = jss.DeserializeObject(t);
                    var dict = obj as IDictionary<string, object>;
                    if (dict == null) throw new InvalidDataException("JSONL 行必须是 JSON 对象");
                    if (dict.ContainsKey("chatInfo")) hasChatInfo = true;
                    ImportQceJson(src, obj);
                    parsed++;
                }
            }
            if (!allowEmptyFile && parsed == 0 && !hasChatInfo)
                throw new InvalidDataException("JSONL 文件没有有效的 QCE 记录");
            return parsed > 0 || hasChatInfo;
        }

        /// <summary>逐行解析「一行一个 JSON 对象」的导出文件（行尾逗号会被忽略）。返回是否至少解析出一行。</summary>
        private static bool ParseQqJsonByLines(string filePath, Dictionary<string, string> extracted)
        {
            var src = BeginSourceImport(filePath);
            bool ok = ParseQqJsonlIntoImport(filePath, src, false);
            if (ok) CommitSourceImport(src, filePath, extracted);
            return ok;
        }

        private static void ParseQqJsonlExport(string filePath, Dictionary<string, string> extracted)
        {
            if (!ParseQqJsonByLines(filePath, extracted))
                throw new InvalidDataException("JSONL 文件没有有效的 QCE 记录");
        }

        private static void ParseQqTextOrHtmlExport(string filePath, Dictionary<string, string> extracted)
        {
            string currentQq = "";
            bool inScriptOrStyle = false;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string low = line.ToLowerInvariant();
                    if (low.Contains("<style") || low.Contains("<script")) inScriptOrStyle = true;
                    if (inScriptOrStyle) { if (low.Contains("</style>") || low.Contains("</script>")) inScriptOrStyle = false; continue; }

                    Match mTxt = TxtHeaderQqRe.Match(line);
                    if (mTxt.Success && !IsLikelyDate(mTxt.Groups[1].Value)) currentQq = mTxt.Groups[1].Value;
                    else
                    {
                        Match mKey = KeyQqRe.Match(line);
                        if (mKey.Success && !IsLikelyDate(mKey.Groups[1].Value)) currentQq = mKey.Groups[1].Value;
                        else if (low.Contains("sender") || low.Contains("nick") || low.Contains("user") || low.Contains("time") || low.Contains("msg"))
                        {
                            Match mPar = ParenQqRe.Match(line);
                            if (mPar.Success && !IsLikelyDate(mPar.Groups[1].Value)) currentQq = mPar.Groups[1].Value;
                        }
                    }
                    if (!string.IsNullOrEmpty(currentQq)) ExtractImageKeysFromString(line, currentQq, extracted);
                }
            }
        }

        private static void ExtractImageKeysFromString(string text, string qq, Dictionary<string, string> extracted)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(qq)) return;
            foreach (Match m in HtmlImgSrcRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in CqImgRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in ImgFileRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in Hex32Re.Matches(text)) extracted[m.Groups[1].Value.ToLowerInvariant()] = qq;
        }

        private static void RegisterImageKey(string rawToken, string qq, Dictionary<string, string> extracted)
        {
            if (string.IsNullOrWhiteSpace(rawToken)) return;
            string s = rawToken.Trim();
            int qIdx = s.IndexOf('?');
            if (qIdx > 0) s = s.Substring(0, qIdx);
            try { s = Uri.UnescapeDataString(s); } catch { }
            s = s.Replace('\\', '/');
            int slash = s.LastIndexOf('/');
            string fname = slash >= 0 ? s.Substring(slash + 1) : s;
            if (string.IsNullOrWhiteSpace(fname) || fname.Length > 180) return;
            extracted[fname] = qq;
            string stem = Path.GetFileNameWithoutExtension(fname);
            if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 4)
            {
                extracted[stem] = qq;
                string md5 = ExtractNtqqMd5Key(fname);
                if (!string.IsNullOrEmpty(md5)) extracted[md5] = qq;
            }
        }

        private static string CleanQqCandidate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (PureQqRe.IsMatch(s) && !IsLikelyDate(s)) return s;
            Match m = ParenQqRe.Match(s);
            return (m.Success && !IsLikelyDate(m.Groups[1].Value)) ? m.Groups[1].Value : "";
        }

        private static string ReadFileAutoEncoding(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            try { return new UTF8Encoding(false, true).GetString(bytes); } catch { return Encoding.Default.GetString(bytes); }
        }

        private static StreamReader OpenReaderAutoEncoding(string path)
        {
            byte[] sample = new byte[65536];
            int n;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) n = ReadExact(fs, sample, 0, sample.Length);
            // 样本可能恰好在一个多字节 UTF-8 字符中间截断：去掉末尾不完整的字节再校验，
            // 否则整份 UTF-8 文件会被误判为 GBK，中文乱码并导致约一半的行 JSON 解析失败
            int valid = TrimIncompleteUtf8Tail(sample, n);
            Encoding enc;
            try { new UTF8Encoding(false, true).GetString(sample, 0, valid); enc = Encoding.UTF8; } catch { enc = Encoding.Default; }
            return new StreamReader(path, enc, true);
        }

        private static int TrimIncompleteUtf8Tail(byte[] b, int n)
        {
            for (int back = 1; back <= 4 && back <= n; back++)
            {
                byte c = b[n - back];
                if ((c & 0xC0) == 0x80) continue; // 续字节，继续往前找首字节
                int need = (c & 0xE0) == 0xC0 ? 2 : ((c & 0xF0) == 0xE0 ? 3 : ((c & 0xF8) == 0xF0 ? 4 : 1));
                return need > back ? n - back : n;
            }
            return n;
        }
    }
}
