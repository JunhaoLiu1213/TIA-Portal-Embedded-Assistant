using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal static class LocalLookup
    {
        private const int MaxInputLength = 200;

        private static readonly Regex EditIntentPattern = new Regex(
            @"修改|删掉|删除|新增|新建|创建|增加|添加|插入|写入|保存|编译|下载|上传|回退|还原|替换|覆盖|清空|移除|重命名|改名|编辑|改动|改一下",
            RegexOptions.CultureInvariant);

        private static readonly Regex QuestionIntentPattern = new Regex(
            @"是什么|什么|怎么|怎样|如何|为什么|为何|干嘛|干吗|有什么用|作用|原理|区别|含义|意思|教程|用法|方法|在哪|哪里|吗|？|\?",
            RegexOptions.CultureInvariant);

        private static readonly Regex FindRelatedPattern = new Regex(
            @"\A(?:请\s*)?(?:帮我\s*|帮忙\s*|给我\s*)?(?:查找|寻找|搜索|查询|搜|找)(?:一下|下)?\s*(?<kw>.+?)\s*(?:相关|有关)的?\s*(?:程序)?块\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex FindContainingPattern = new Regex(
            @"\A(?:请\s*)?(?:帮我\s*|帮忙\s*|给我\s*)?(?:查找|寻找|搜索|查询|搜|找)(?:一下|下)?\s*(?:(?:名字|名称)(?:里|中)?)?\s*(?:包含|含有|包括|带有|带)\s*(?<kw>.+?)\s*的?\s*(?:程序)?块\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex WhichBlocksPattern = new Regex(
            @"\A(?:请问\s*)?(?:哪些|哪几个|哪个|什么)\s*(?:程序)?块\s*(?:的)?\s*(?:(?:名字|名称|名)(?:里|中)?|里|中)?\s*(?:带有|带|有|包含|含有|包括)\s*(?<kw>.+?)\s*\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex SearchNaturalPattern = new Regex(
            @"\A(?:请\s*)?(?:帮我\s*|帮忙\s*|给我\s*)?(?:搜索|查找|查询|搜|找)(?:一下|下)?\s*(?<kw>.+?)\s*\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex[] NaturalQueryPatterns = new Regex[]
        {
            FindRelatedPattern,
            FindContainingPattern,
            WhichBlocksPattern,
            SearchNaturalPattern
        };

        private static readonly Regex PickBothPattern = new Regex(
            @"\A\s*(?:(?:看一下|看下|看看|查看|看|选择|选|挑)\s*)?第\s*(?<index>[0-9]+)\s*(?:个|项|条)\s*[\s，,、]*的?\s*(?:第\s*)?(?<network>[0-9]+)\s*(?:个)?\s*(?:网络|程序段)\s*\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex PickSinglePattern = new Regex(
            @"\A\s*(?:(?:看一下|看下|看看|查看|看|选择|选|挑)\s*)?(?:第\s*)?(?<index>[0-9]+)\s*(?:个|项|条)?\s*\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex FollowAfterPattern = new Regex(
            @"\A\s*(?:(?:那么|那)\s*)?(?:(?:再|继续|接着)?(?:看下|看一下|看看|查看|看|打开|显示|转到)\s*)?第\s*(?<network>[0-9]+)\s*(?:个)?\s*(?:网络|程序段)\s*(?:[呢吧啊吗])?\s*[?？]?\s*\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex FollowBeforePattern = new Regex(
            @"\A\s*(?:(?:那么|那)\s*)?(?:(?:再|继续|接着)?(?:看下|看一下|看看|查看|看|打开|显示|转到)\s*)?(?:网络|程序段)\s*(?:第\s*)?(?<network>[0-9]+)\s*(?:个)?\s*(?:[呢吧啊吗])?\s*[?？]?\s*\z",
            RegexOptions.CultureInvariant);

        internal static string Query(string input, bool agentEnabled)
        {
            var text = NormalizeInput(input);
            if (text == null) return null;

            if (text.StartsWith("/查块", StringComparison.Ordinal)
                || text.StartsWith("／查块", StringComparison.Ordinal))
            {
                var rest = text.Substring(3);
                if (rest.Length == 0) return string.Empty;
                if (rest[0] == ':' || rest[0] == '：' || char.IsWhiteSpace(rest[0]))
                {
                    var keyword = rest.TrimStart();
                    if (keyword.Length > 0 && (keyword[0] == ':' || keyword[0] == '：'))
                    {
                        keyword = keyword.Substring(1);
                    }
                    return keyword.Trim();
                }
                return null;
            }

            if (agentEnabled) return null;
            if (EditIntentPattern.IsMatch(text)) return null;

            for (var i = 0; i < NaturalQueryPatterns.Length; i++)
            {
                var match = NaturalQueryPatterns[i].Match(text);
                if (!match.Success) continue;
                var keyword = match.Groups["kw"].Value.Trim();
                if (!IsUsableKeyword(keyword)) return null;
                if (NaturalQueryPatterns[i] == SearchNaturalPattern)
                {
                    // Bare searches must identify a block. Leave general questions to chat.
                    if (keyword.EndsWith("程序块", StringComparison.Ordinal))
                        keyword = keyword.Substring(0, keyword.Length - 3).Trim();
                    else if (!Regex.IsMatch(keyword, @"^(?:(?:DB|FB|OB|FC)\s*\d+|[A-Za-z_][A-Za-z0-9_.-]*)$", RegexOptions.IgnoreCase))
                        return null;
                    if (!IsUsableKeyword(keyword)) return null;
                }
                return keyword;
            }
            return null;
        }

        internal static bool TryPick(string input, out int index, out int? network)
        {
            index = 0;
            network = null;
            var text = NormalizeInput(input);
            if (text == null) return false;

            var both = PickBothPattern.Match(text);
            if (both.Success)
            {
                int picked;
                int net;
                if (!TryPositiveInt(both.Groups["index"].Value, out picked)
                    || !TryPositiveInt(both.Groups["network"].Value, out net))
                {
                    return false;
                }
                index = picked;
                network = net;
                return true;
            }

            var single = PickSinglePattern.Match(text);
            if (!single.Success) return false;
            int only;
            if (!TryPositiveInt(single.Groups["index"].Value, out only)) return false;
            index = only;
            return true;
        }

        internal static int? FollowNetwork(string input)
        {
            var text = NormalizeInput(input);
            if (text == null) return null;

            var match = FollowAfterPattern.Match(text);
            if (!match.Success) match = FollowBeforePattern.Match(text);
            if (!match.Success) return null;

            int network;
            if (!TryPositiveInt(match.Groups["network"].Value, out network)) return null;
            return network;
        }

        private static string NormalizeInput(string input)
        {
            if (input == null || input.Length > MaxInputLength) return null;
            var text = input.Replace('\u3000', ' ').Trim();
            if (text.Length == 0 || text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0) return null;
            return text;
        }

        private static bool IsUsableKeyword(string keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword)) return false;
            var hasAll = keyword.IndexOf("所有", StringComparison.Ordinal) >= 0
                         || keyword.IndexOf("全部", StringComparison.Ordinal) >= 0;
            if ((hasAll && keyword.IndexOf("块", StringComparison.Ordinal) >= 0)
                || keyword == "所有" || keyword == "全部")
            {
                return false;
            }
            if (keyword == "块" || keyword == "程序块"
                || keyword == "当前块" || keyword == "当前程序块")
            {
                return false;
            }
            if (EditIntentPattern.IsMatch(keyword) || QuestionIntentPattern.IsMatch(keyword))
            {
                return false;
            }
            return true;
        }

        private static bool TryPositiveInt(string text, out int value)
        {
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
                   && value > 0;
        }
    }
}
