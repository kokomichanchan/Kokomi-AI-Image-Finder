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
        private static void ParseQqJsonExport(string filePath, Dictionary<string, string> extracted)
        {
            // QCE 导出是「每条消息一行」：逐行按 JSON 解析（不整体反序列化大文件），
            // 同时写入旧映射（qq_map）和图片来源档案。引用里的图片按 senderUin 归属原发送者。
            if (ParseQqJsonByLines(filePath, extracted)) return;
            var fi = new FileInfo(filePath);
            if (fi.Length <= 25 * 1024 * 1024)
            {
                try { WalkQqJson(NewJson().DeserializeObject(ReadFileAutoEncoding(filePath)), "", extracted); return; } catch { }
            }
            ParseQqTextOrHtmlExport(filePath, extracted);
        }

        /// <summary>逐行解析「一行一个 JSON 对象」的导出文件（行尾逗号会被忽略）。返回是否至少解析出一行。</summary>
        private static bool ParseQqJsonByLines(string filePath, Dictionary<string, string> extracted)
        {
            var src = BeginSourceImport(filePath);
            try { return ReadQqJsonLines(filePath, extracted, src); }
            catch { if (src.NewRows.Count > 0) CommitSourceImport(src, filePath); throw; } // 读到一半出错：去重键已经进内存了，读到的要先写进库，不然下次重读会被当成已经有了
        }

        private static bool ReadQqJsonLines(string filePath, Dictionary<string, string> extracted, SourceImport src)
        {
            var jss = NewJson();
            int parsed = 0, failed = 0;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (t.EndsWith(",")) t = t.Substring(0, t.Length - 1).TrimEnd();
                    if (t.StartsWith("\"chatInfo\"", StringComparison.Ordinal))
                    {
                        int brace = t.IndexOf('{');
                        if (brace > 0) { try { SourceImportChatInfo(src, jss.DeserializeObject(t.Substring(brace)) as IDictionary<string, object>); } catch { } }
                        continue;
                    }
                    if (t.Length < 2 || t[0] != '{' || t[t.Length - 1] != '}') continue;
                    parsed++;
                    if (!LineMayContainImageKey(t)) continue;
                    try
                    {
                        object obj = jss.DeserializeObject(t);
                        WalkQqJson(obj, "", extracted);
                        SourceImportMessage(src, obj as IDictionary<string, object>, 0, null, 0);
                    }
                    catch { failed++; parsed--; }
                }
            }
            if (parsed > 0)
            {
                LogInfo("QQ 导出逐行解析 " + Path.GetFileName(filePath) + "：" + parsed + " 条消息" + (failed > 0 ? "，失败 " + failed : ""));
                CommitSourceImport(src, filePath);
            }
            return parsed > 0;
        }

        private static void ParseQqJsonlExport(string filePath, Dictionary<string, string> extracted)
        {
            var jss = NewJson();
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (string.IsNullOrEmpty(t)) continue;
                    bool parsed = false;
                    if (t.StartsWith("{")) { try { WalkQqJson(jss.DeserializeObject(t), "", extracted); parsed = true; } catch { } }
                    if (!parsed)
                    {
                        Match mKey = KeyQqRe.Match(t);
                        if (mKey.Success && !IsLikelyDate(mKey.Groups[1].Value)) ExtractImageKeysFromString(t, mKey.Groups[1].Value, extracted);
                    }
                }
            }
        }

        private static void WalkQqJson(object node, string currentQq, Dictionary<string, string> extracted)
        {
            if (node == null) return;
            var dict = node as IDictionary<string, object>;
            if (dict != null)
            {
                string localQq = TryExtractQqFromDict(dict);
                if (string.IsNullOrEmpty(localQq)) localQq = currentQq;
                if (!string.IsNullOrEmpty(localQq))
                {
                    foreach (var kv in dict)
                    {
                        string sv = kv.Value as string;
                        if (string.IsNullOrEmpty(sv)) continue;
                        string kl = kv.Key.ToLowerInvariant();
                        if (kl.Contains("file") || kl.Contains("name") || kl.Contains("md5") || kl.Contains("hash") || kl.Contains("url") || kl.Contains("src") || kl.Contains("path") || kl.Contains("content") || kl.Contains("raw") || kl.Contains("text") || kl.Contains("image") || kl.Contains("pic"))
                            ExtractImageKeysFromString(sv, localQq, extracted);
                    }
                }
                foreach (var kv in dict) if (!(kv.Value is string)) WalkQqJson(kv.Value, localQq, extracted);
                return;
            }
            var list = node as IEnumerable;
            if (list != null && !(node is string)) foreach (object item in list) WalkQqJson(item, currentQq, extracted);
        }

        private static string TryExtractQqFromDict(IDictionary<string, object> dict)
        {
            string[] directKeys = new string[] { "sender_qq", "senderUin", "sender_uin", "user_id", "uin", "qq", "fromUin", "senderId", "sender_id" };
            foreach (string k in directKeys)
                foreach (var kv in dict)
                    if (kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                    {
                        string q = CleanQqCandidate(kv.Value.ToString());
                        if (!string.IsNullOrEmpty(q)) return q;
                    }
            foreach (var kv in dict)
                if (kv.Key.Equals("sender", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("author", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("user", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = kv.Value as IDictionary<string, object>;
                    string q = sub != null ? TryExtractQqFromDict(sub) : (kv.Value != null ? CleanQqCandidate(kv.Value.ToString()) : "");
                    if (!string.IsNullOrEmpty(q)) return q;
                }
            return "";
        }

        private const string QceAvatarUrl = "q.qlogo.cn/g?b=qq&nk=";

        private static void ParseQqTextOrHtmlExport(string filePath, Dictionary<string, string> extracted)
        {
            string currentQq = "";
            bool inScriptOrStyle = false, byAvatar = false; int lineNo = 0;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string low = line.ToLowerInvariant();
                    if (++lineNo <= 5 && low.StartsWith("[qqchatexporter", StringComparison.Ordinal)) return; // QCE 的文本导出里没有 QQ 号，猜出来的都是聊天里打的号码
                    if (low.Contains("<style") || low.Contains("<script")) inScriptOrStyle = true;
                    if (inScriptOrStyle) { if (low.Contains("</style>") || low.Contains("</script>")) inScriptOrStyle = false; continue; }

                    // QCE 的网页：每条消息开头的头像网址里带着发送者的 QQ 号；认准它，不再从正文里猜（聊天里常有人打号码）
                    if (low.Contains("class=\"message-block")) { byAvatar = true; currentQq = ""; } // 新的一条；没有头像网址的（系统消息、查不到号码的人）不能算到上一个人头上
                    int nk = low.IndexOf(QceAvatarUrl, StringComparison.Ordinal);
                    if (nk >= 0)
                    {
                        byAvatar = true; int a = nk + QceAvatarUrl.Length, b = a;
                        while (b < line.Length && line[b] >= '0' && line[b] <= '9') b++;
                        currentQq = PureQqRe.IsMatch(line.Substring(a, b - a)) ? line.Substring(a, b - a) : "";
                    }
                    Match mTxt = byAvatar ? Match.Empty : TxtHeaderQqRe.Match(line);
                    if (byAvatar) { }
                    else if (mTxt.Success && !IsLikelyDate(mTxt.Groups[1].Value)) currentQq = mTxt.Groups[1].Value;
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
                    if (!string.IsNullOrEmpty(currentQq) && LineMayContainImageKey(line)) ExtractImageKeysFromString(line, currentQq, extracted);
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
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return; // 图片直接写在网页里，不是文件名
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

        /// <summary>快速预筛：一行里没有 32 位十六进制串、图片扩展名、CQ 图片码或 img 标签时，不可能提取出任何图片键，跳过 JSON 解析。</summary>
        private static bool LineMayContainImageKey(string t)
        {
            return t.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf(".jpg", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf(".jpeg", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf(".webp", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf(".gif", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf(".image", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("[CQ:image", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("<img", StringComparison.OrdinalIgnoreCase) >= 0
                || Hex32Re.IsMatch(t);
        }
    }
}
