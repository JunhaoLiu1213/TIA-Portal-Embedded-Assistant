using System;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal static class TurnPolicy
    {
        private static readonly string[] Strong =
        {
            "只分析", "仅建议", "仅预览", "先给方案", "先给我方案", "先看看", "先别动", "别动",
            "不要动", "不动程序", "不要改", "别改", "先不改", "不要改变", "不许写", "不要写",
            "别写", "别删", "不需要改", "不要直接改", "不要修改", "不要真的修改", "不做任何修改",
            "不要删除", "不要写入", "禁止编辑", "只看", "只读不写", "只读一下", "只读模式",
            "只读预览", "不修改", "别修改", "不要编辑", "不改程序", "禁止写入", "不允许修改", "仅分析", "不做修改", "只给方案", "不要执行", "不要实际操作", "donotmodify", "dryrun", "readonly"
        };

        internal static bool ForbidWrite(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var s = Normalize(text);
            foreach (var p in Strong) if (s.Contains(p)) return true;
            return Standalone(s, "只读", false) || Standalone(text.ToLowerInvariant(), "read-only", true);
        }

        private static string Normalize(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (var c in text.ToLowerInvariant())
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            return sb.ToString();
        }

        private static bool Standalone(string s, string p, bool needLeft)
        {
            int i = 0;
            while ((i = s.IndexOf(p, i, StringComparison.Ordinal)) >= 0)
            {
                int j = i + p.Length;
                bool r = j >= s.Length || (!char.IsLetterOrDigit(s[j]) && s[j] != '-');
                bool l = !needLeft || i == 0 || (!char.IsLetterOrDigit(s[i - 1]) && s[i - 1] != '-');
                if (r && l) return true;
                i = j;
            }
            return false;
        }
    }
}
