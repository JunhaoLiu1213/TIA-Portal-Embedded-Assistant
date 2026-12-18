using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// The block / network that the user is currently editing in TIA Portal.
    /// Network is null whenever it cannot be confirmed from the same UIA scan
    /// as the block. It is never inferred from the project tree selection or
    /// from an earlier scan.
    /// </summary>
    internal sealed class ActiveContext
    {
        public string Block { get; set; }
        public int? Network { get; set; }
        public string Plc { get; set; }

        public bool HasBlock
        {
            get { return !string.IsNullOrWhiteSpace(Block); }
        }
    }

    /// <summary>One UIA control that looks like a "网络 N / Network N" title.</summary>
    internal sealed class NetworkTitleCandidate
    {
        public string Text;
        public bool IsSelected;
        public bool HasFocus;
    }

    /// <summary>
    /// Pure, testable rules for the active editor context. Keeping the parsing
    /// here means a missing or ambiguous network title always degrades to
    /// "unknown" (read the whole block) instead of guessing a number.
    /// </summary>
    internal static class ActiveContextLogic
    {
        // "网络 2", "当前网络：2", "Network 2", "networkTitle_3", "网络号 2".
        // Deliberately requires the network keyword: a bare number in any text
        // control must never be mistaken for a network number.
        private static readonly Regex NetworkPattern = new Regex(
            @"(?:网络|Network|Netzwerk|Réseau|Reseau)\s*(?:号|编号|No\.?|Title|标题)?\s*[#:：_\-–—]?\s*(?<n>\d{1,4})(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool ContainsNetworkKeyword(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.IndexOf("网络", StringComparison.Ordinal) >= 0
                || text.IndexOf("Network", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static readonly string[] ContextCues =
        {
            "当前", "正在编辑", "正在改", "正在看", "这个块", "这个程序块", "这段", "这一块", "这一网络",
            "这个网络", "本块", "本网络", "这里", "刚才", "当前编辑", "现在这个", "现在这块", "编辑器里"
        };

        /// <summary>
        /// Whether the turn refers to what is open/being edited even though the
        /// request is not otherwise a "complex" plan task. Pure concept Q&amp;A
        /// ("常开与常闭的区别", "梯形图是什么") returns false so it pays no UIA wait.
        /// </summary>
        internal static bool HasContextCue(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            for (var i = 0; i < ContextCues.Length; i++)
                if (text.IndexOf(ContextCues[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        internal static bool LooksLikeNetworkTitle(string text)
        {
            return ParseNetworkNumber(text).HasValue;
        }

        internal static int? ParseNetworkNumber(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 240) return null;
            var match = NetworkPattern.Match(text);
            if (!match.Success) return null;
            int value;
            if (!int.TryParse(match.Groups["n"].Value, out value)) return null;
            if (value < 1 || value > 9999) return null;
            return value;
        }

        /// <summary>
        /// Pick a network only when the UIA evidence is unambiguous:
        /// selected items win, then keyboard focus, then a single distinct number.
        /// Two different selected/focused/visible numbers return null.
        /// </summary>
        internal static int? ChooseNetworkNumber(IEnumerable<NetworkTitleCandidate> candidates)
        {
            if (candidates == null) return null;
            var valid = new List<NetworkTitleCandidate>();
            var numbers = new List<int>();
            foreach (var candidate in candidates)
            {
                if (candidate == null) continue;
                var number = ParseNetworkNumber(candidate.Text);
                if (!number.HasValue) continue;
                valid.Add(candidate);
                numbers.Add(number.Value);
            }
            if (valid.Count == 0) return null;

            var selected = valid.Where(c => c.IsSelected).Select(c => ParseNetworkNumber(c.Text).Value)
                .Distinct().Take(2).ToArray();
            if (selected.Length == 1) return selected[0];
            if (selected.Length > 1) return null;

            var focused = valid.Where(c => c.HasFocus).Select(c => ParseNetworkNumber(c.Text).Value)
                .Distinct().Take(2).ToArray();
            if (focused.Length == 1) return focused[0];
            if (focused.Length > 1) return null;

            var unique = numbers.Distinct().Take(2).ToArray();
            return unique.Length == 1 ? (int?)unique[0] : null;
        }

        private static string OneLine(string value)
        {
            return (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        /// <summary>
        /// Prompt line injected only while project data is allowed for this
        /// agent. An empty string means "append nothing".
        /// </summary>
        internal static string PromptLine(ActiveContext context, bool allowsProject)
        {
            if (!allowsProject || context == null || !context.HasBlock) return string.Empty;
            var network = context.Network.HasValue ? context.Network.Value.ToString() : "未知";
            var line = "[当前编辑上下文] 块：" + OneLine(context.Block) + "；当前网络：" + network;
            line += context.Network.HasValue
                ? "（用户未指定网络时，可用 read_active_lad(network=" + context.Network.Value + ") 只读当前网络；要全貌时省略 network 读取整块）"
                : "（未知，不要猜测网络号；用户未指定网络时 read_active_lad 省略 network，读取整块）";
            if (!string.IsNullOrWhiteSpace(context.Plc))
                line += "；PLC：" + OneLine(context.Plc);
            return line;
        }

        /// <summary>Low-key status line shown next to the existing project selection.</summary>
        internal static string DescribeUi(ActiveContext context)
        {
            if (context == null || !context.HasBlock) return string.Empty;
            var text = "当前编辑：" + OneLine(context.Block) + " · 网络 "
                + (context.Network.HasValue ? context.Network.Value.ToString() : "未知");
            if (!string.IsNullOrWhiteSpace(context.Plc)) text += " · PLC " + OneLine(context.Plc);
            return text;
        }
    }
}
