using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal sealed class ChatSpan
    {
        internal string Text;
        internal bool Bold;
        internal bool Code;
    }

    /// <summary>
    /// Tiny Markdown parser used by the rich-text chat bubble. It understands
    /// **bold**, inline `code`, fenced code blocks and leading # headings. The
    /// chat history itself keeps the original Markdown; only the visual bubbles
    /// turn it into Inlines/Runs.
    /// </summary>
    internal static class ChatText
    {
        private static readonly Regex HeadingStart = new Regex(@"^\s{0,3}#{1,6}\s*", RegexOptions.Compiled);

        internal static List<ChatSpan> Parse(string text)
        {
            var result = new List<ChatSpan>();
            if (string.IsNullOrEmpty(text)) return result;
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var inFence = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence)
                {
                    Add(result, line, false, true);
                    if (i < lines.Length - 1) Add(result, "\n", false, true);
                    continue;
                }
                var heading = HeadingStart.IsMatch(line);
                var cleaned = heading ? HeadingStart.Replace(line, string.Empty) : line;
                ParseInline(cleaned, heading, result);
                if (i < lines.Length - 1) Add(result, "\n", false, false);
            }
            return result;
        }

        private static void ParseInline(string line, bool headingBold, List<ChatSpan> result)
        {
            if (string.IsNullOrEmpty(line)) return;
            var bold = false;
            var code = false;
            var run = new StringBuilder();
            for (var i = 0; i < line.Length; i++)
            {
                if (!code && i + 1 < line.Length && line[i] == '*' && line[i + 1] == '*')
                {
                    Flush(result, run, headingBold || bold, false);
                    bold = !bold;
                    i++;
                    continue;
                }
                if (line[i] == '`')
                {
                    Flush(result, run, headingBold || bold, code);
                    code = !code;
                    continue;
                }
                run.Append(line[i]);
            }
            Flush(result, run, headingBold || bold, code);
        }

        private static void Flush(List<ChatSpan> result, StringBuilder run, bool bold, bool code)
        {
            if (run.Length == 0) return;
            Add(result, run.ToString(), bold, code);
            run.Length = 0;
        }

        private static void Add(List<ChatSpan> result, string text, bool bold, bool code)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (result.Count > 0)
            {
                var last = result[result.Count - 1];
                if (last.Bold == bold && last.Code == code)
                {
                    last.Text += text;
                    return;
                }
            }
            result.Add(new ChatSpan { Text = text, Bold = bold, Code = code });
        }

        internal static string ForDisplay(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            var spans = Parse(text);
            var builder = new StringBuilder();
            for (var i = 0; i < spans.Count; i++) builder.Append(spans[i].Text);
            return builder.ToString();
        }
    }
}
