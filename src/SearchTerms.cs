using System;
using System.Collections.Generic;
using System.Text;

namespace TiefseeFilterApp
{
    /// <summary>搜索框里的一个词（一个标签或一小段文字）。</summary>
    internal sealed class SearchTerm
    {
        public string Text = "";   // 小写
        public bool Not;           // 前面有减号：不要带它的图
        public bool Exact;         // 加了双引号：两侧必须是标签的边界
        public string Anchor = ""; // Text 里最长的一段不含空格 / 下划线 / 逗号的字，先找它再核对两边，快得多
        public int AnchorAt;
    }

    // === 搜索提示词的写法（电脑和手机共用这一份）===
    // · 逗号（中文英文都行）隔开几个标签，都要有；空格不再拆词（v2.0，以前「silver hair」会当成两个词分开找）
    // · 单个空格和单个下划线算同一个字：silver hair = silver_hair；提示词里的中文逗号和英文逗号也一样
    // · 前面加减号 = 不要：「silver hair, -nsfw」，写成「silver hair -nsfw」也行
    // · 加双引号（中英文都行）= 只找完整的标签："girl" 不会搜出 1girl；引号里的逗号不拆
    internal static partial class Program
    {
        private const string TagDelimiters = ",，、\r\n()（）[]{}:：|<>\u0001";

        private static bool IsTermSeparator(char c) { return c == ',' || c == '，' || c == '、' || c == '\r' || c == '\n'; }
        private static bool IsQuoteChar(char c) { return c == '"' || c == '“' || c == '”'; }

        internal static List<SearchTerm> ParseSearchTerms(string q)
        {
            var terms = new List<SearchTerm>();
            q = (q ?? "").ToLowerInvariant();
            int i = 0;
            while (i < q.Length)
            {
                if (char.IsWhiteSpace(q[i]) || IsTermSeparator(q[i])) { i++; continue; }
                bool not = q[i] == '-';
                if (not) { i++; while (i < q.Length && char.IsWhiteSpace(q[i])) i++; if (i >= q.Length || IsTermSeparator(q[i])) continue; }
                if (IsQuoteChar(q[i]))
                {
                    int j = i + 1;
                    while (j < q.Length && !IsQuoteChar(q[j])) j++;
                    if (j < q.Length) { AddSearchTerm(terms, q.Substring(i + 1, j - i - 1), not, true); i = j + 1; continue; }
                    i++; // 只打了一半的引号：先当没有
                }
                int k = i;
                while (k < q.Length && !IsTermSeparator(q[k]) && !IsQuoteChar(q[k]))
                {
                    if (char.IsWhiteSpace(q[k]))
                    {
                        int n = k + 1;
                        while (n < q.Length && char.IsWhiteSpace(q[n])) n++;
                        if (n < q.Length && q[n] == '-') break; // 「silver hair -nsfw」：减号前面不写逗号也行
                    }
                    k++;
                }
                AddSearchTerm(terms, q.Substring(i, k - i), not, false);
                i = k;
            }
            return terms;
        }

        private static void AddSearchTerm(List<SearchTerm> terms, string text, bool not, bool exact)
        {
            // 各种空白（全角空格、Tab）都当普通空格，连着打了几个算一个
            var sb = new StringBuilder(text.Length);
            foreach (char c in text.Trim())
            {
                if (!char.IsWhiteSpace(c)) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != ' ') sb.Append(' ');
            }
            if (sb.Length == 0) return;
            var t = new SearchTerm { Text = sb.ToString(), Not = not, Exact = exact };
            for (int a = 0; a < t.Text.Length; )
            {
                if (IsLooseChar(t.Text[a])) { a++; continue; }
                int b = a;
                while (b < t.Text.Length && !IsLooseChar(t.Text[b])) b++;
                if (b - a > t.Anchor.Length) { t.Anchor = t.Text.Substring(a, b - a); t.AnchorAt = a; }
                a = b;
            }
            terms.Add(t);
        }

        private static bool IsLooseChar(char c) { return c == ' ' || c == '_' || c == ',' || c == '，'; }

        private static bool SameSearchChar(char a, char b)
        {
            return a == b || ((a == ' ' || a == '_') && (b == ' ' || b == '_')) || ((a == ',' || a == '，') && (b == ',' || b == '，'));
        }

        /// <summary>从 start 起找这个词，范围是 text 的 [from, to)；返回开头位置，没有返回 -1。text 要是小写的。</summary>
        private static int IndexOfTerm(string text, SearchTerm t, int start, int from, int to)
        {
            int len = t.Text.Length;
            if (t.Anchor.Length == len) return start <= to - len ? text.IndexOf(t.Text, start, to - start, StringComparison.Ordinal) : -1;
            for (int s = start; s <= to - len; s++)
            {
                if (t.Anchor.Length > 0)
                {
                    int a = text.IndexOf(t.Anchor, s + t.AnchorAt, to - s - t.AnchorAt, StringComparison.Ordinal);
                    if (a < 0) return -1;
                    s = a - t.AnchorAt;
                    if (s > to - len) return -1;
                }
                int i = 0;
                while (i < len && SameSearchChar(text[s + i], t.Text[i])) i++;
                if (i == len) return s;
            }
            return -1;
        }

        /// <summary>text 的 [from, to) 里有没有这个词。加了引号的：两侧必须是标签分隔符（逗号、换行、括号、冒号等）或区间边界。</summary>
        internal static bool TermInText(string text, SearchTerm t, int from, int to)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int idx = from; (idx = IndexOfTerm(text, t, idx, from, to)) >= 0; idx++)
                if (!t.Exact || (IsTagBoundary(text, idx - 1, -1, from, to) && IsTagBoundary(text, idx + t.Text.Length, 1, from, to))) return true;
            return false;
        }

        /// <summary>模型名：普通的词包含就算，加了引号的要整个一样。</summary>
        internal static bool TermInModel(string modelLower, SearchTerm t)
        {
            if (string.IsNullOrEmpty(modelLower)) return false;
            int at = IndexOfTerm(modelLower, t, 0, 0, modelLower.Length);
            return at >= 0 && (!t.Exact || modelLower.Length == t.Text.Length);
        }

        private static bool IsTagBoundary(string s, int i, int dir, int from, int to)
        {
            while (i >= from && i < to && (s[i] == ' ' || s[i] == '\t')) i += dir;
            return i < from || i >= to || TagDelimiters.IndexOf(s[i]) >= 0;
        }
    }
}
