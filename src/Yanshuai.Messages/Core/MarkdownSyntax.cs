using System;
using System.Collections.Generic;
using System.Text;

namespace Yanshuai.Messages.Core
{
    /// <summary>与 UI 无关的 Markdown 结构解析，供渲染器和回归测试共用。</summary>
    public static class MarkdownSyntax
    {
        public static bool IsTableAlignmentRow(string line)
        {
            var cells = SplitTableRow(line);
            if (cells.Count == 0) return false;
            foreach (var cell in cells)
            {
                string value = cell.Trim();
                if (value.Length == 0) return false;
                if (value[0] == ':') value = value.Substring(1);
                if (value.Length > 0 && value[value.Length - 1] == ':') value = value.Substring(0, value.Length - 1);
                if (value.Length == 0 || value.IndexOf('-') < 0) return false;
                foreach (char ch in value)
                    if (ch != '-') return false;
            }
            return true;
        }

        /// <summary>按未转义且不在行内代码中的竖线拆分表格行。</summary>
        public static List<string> SplitTableRow(string row)
        {
            var cells = new List<string>();
            if (row == null) return cells;
            string text = row.Trim();
            if (text.Length == 0) return cells;
            bool leadingPipe = text[0] == '|';
            bool trailingPipe = text.Length > 1 && text[text.Length - 1] == '|' && !IsEscaped(text, text.Length - 1);
            var current = new StringBuilder();
            bool inCode = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\\' && i + 1 < text.Length)
                {
                    char next = text[i + 1];
                    if (next == '|' || next == '\\')
                    {
                        current.Append(next);
                        i++;
                        continue;
                    }
                }
                if (ch == '`')
                {
                    int start = i;
                    while (i < text.Length && text[i] == '`') i++;
                    int count = i - start;
                    current.Append('`', count);
                    if (count > 0) inCode = !inCode;
                    i--;
                    continue;
                }
                if (ch == '|' && !inCode)
                {
                    cells.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }
                current.Append(ch);
            }
            cells.Add(current.ToString().Trim());
            if (leadingPipe && cells.Count > 0 && cells[0].Length == 0) cells.RemoveAt(0);
            if (trailingPipe && cells.Count > 0 && cells[cells.Count - 1].Length == 0) cells.RemoveAt(cells.Count - 1);
            return cells;
        }

        /// <summary>普通换行拼空格，行尾两空格或反斜杠保留为硬换行。</summary>
        public static string JoinParagraphLines(IReadOnlyList<string> lines)
        {
            if (lines == null || lines.Count == 0) return "";
            var result = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i] ?? "";
                bool hard = false;
                int trailingSpaces = 0;
                while (trailingSpaces < line.Length && line[line.Length - 1 - trailingSpaces] == ' ') trailingSpaces++;
                if (trailingSpaces >= 2)
                {
                    line = line.Substring(0, line.Length - trailingSpaces);
                    hard = true;
                }
                else if (EndsWithUnescapedBackslash(line))
                {
                    line = line.Substring(0, line.Length - 1);
                    hard = true;
                }
                result.Append(line);
                if (hard) result.Append('\n');
                else if (i + 1 < lines.Count) result.Append(' ');
            }
            return result.ToString();
        }

        public static bool TryParseLinkDefinition(string line, out string label, out string url)
        {
            label = "";
            url = "";
            string text = (line ?? "").Trim();
            if (text.Length < 4 || text[0] != '[') return false;
            int close = text.IndexOf("]:", StringComparison.Ordinal);
            if (close <= 1) return false;
            label = text.Substring(1, close - 1).Trim();
            if (label.Length == 0) return false;
            string target = text.Substring(close + 2).Trim();
            if (target.Length == 0) return false;
            if (target[0] == '<')
            {
                int end = target.IndexOf('>');
                if (end <= 0) return false;
                url = target.Substring(1, end - 1);
            }
            else
            {
                int space = target.IndexOfAny(new[] { ' ', '\t' });
                url = space > 0 ? target.Substring(0, space) : target;
            }
            return url.Length > 0;
        }

        /// <summary>解析 [text][ref]、[text][] 与 [ref]；不要求定义已存在。</summary>
        public static bool TryParseReferenceLink(string text, int index, out int end, out string label, out string reference)
        {
            end = -1;
            label = "";
            reference = "";
            if (text == null || index < 0 || index >= text.Length || text[index] != '[') return false;
            int close = text.IndexOf(']', index + 1);
            if (close <= index + 1) return false;
            label = text.Substring(index + 1, close - index - 1);
            if (close + 1 >= text.Length)
            {
                end = close + 1;
                return true;
            }
            if (text[close + 1] != '[')
            {
                end = close + 1;
                return true;
            }
            int refClose = text.IndexOf(']', close + 2);
            if (refClose < 0) return true;
            reference = text.Substring(close + 2, refClose - close - 2);
            end = refClose + 1;
            return true;
        }

        private static bool EndsWithUnescapedBackslash(string text)
        {
            if (string.IsNullOrEmpty(text) || text[text.Length - 1] != '\\') return false;
            return !IsEscaped(text, text.Length - 1);
        }

        private static bool IsEscaped(string text, int index)
        {
            int slashes = 0;
            for (int i = index - 1; i >= 0 && text[i] == '\\'; i--) slashes++;
            return (slashes % 2) == 1;
        }
    }
}
