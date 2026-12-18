using System;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal enum ProjectCommandKind
    {
        CheckStatus,
        ReadActiveLad,
        RetryLastProjectCommand,
        ListBlocks,
        ReadBlock,
        CompilePlc,
        CreateBlock,
        EditBlock
    }

    internal sealed class ProjectCommand
    {
        public ProjectCommandKind Kind { get; set; }

        // Natural "<block>是干嘛的" questions may turn out not to name a
        // block. If the bridge cannot find it, continue as ordinary chat
        // instead of showing a block-not-found error.
        public bool AllowChatFallback { get; set; }

        public string Plc { get; set; }

        public string Block { get; set; }

        public int? Network { get; set; }

        public string Template { get; set; }

        public string Language { get; set; }
    }

    internal static class ProjectCommandRouter
    {
        private const string PolitePrefix = @"(?:请(?:帮我)?|帮我|麻烦(?:你)?|能不能|可以|我想|我要|给我)?";

        private static readonly string[] ConceptTerms =
        {
            "是什么", "什么意思", "怎么写", "如何写", "怎么编", "如何编", "怎么创建", "如何创建",
            "怎么用", "如何使用", "有什么用", "有什么作用", "有什么用途", "做什么", "为什么", "原理",
            "区别", "编译失败", "编译错误", "编译不过"
        };

        private static readonly string[] ProjectTerms = { "工程", "项目", "博途", "TIA", "PLC" };
        private static readonly string[] BlockTerms = { "程序块", "块清单", "块列表", "块" };
        private static readonly string[] CapabilityTerms = { "能", "可以", "支持" };
        private static readonly string[] ReadCapabilityTerms = { "读", "读取", "读到", "看到", "获取", "访问", "连接", "连上" };
        private static readonly string[] LadTerms = { "梯形图", "梯图", "LAD", "内部图", "内部T型图", "内部梯形图" };
        private static readonly string[] LadReadTerms = { "读", "读取", "读下", "读一下", "读一读", "看到", "看", "看看", "看下", "看一下", "查看", "访问", "打开", "分析", "分析下", "分析一下", "查下", "查一下" };
        private static readonly string[] ListQuestionTerms = { "哪些", "有啥", "有什么", "都有啥", "都有什么", "多少", "几个", "几块", "都有谁", "清单", "列表", "目录" };
        private static readonly string[] ProjectReadActions =
        {
            "读", "读取", "读下", "读一下", "读一读", "读一遍", "看", "看看", "看下", "看一下", "看一遍",
            "查看", "查看一下", "打开", "分析", "分析下", "分析一下", "列出", "列一下", "显示", "展示",
            "检查", "查", "查一下", "查下"
        };
        private static readonly string[] ActiveBlockTerms =
        {
            "当前块", "当前程序块", "现在的块", "现在这个块", "这个块", "这个程序块",
            "正在编辑的块", "当前打开的块", "当前打开的程序块"
        };

        private static readonly string[] ListVerbs =
        {
            "列出", "列一下", "列出来", "列举", "枚举", "显示", "展示", "查看", "看看", "看一下", "看下",
            "瞅瞅", "获取", "读取", "读下", "读一下", "读一读", "查下", "查一下", "告诉我", "给我看看", "我想看看", "帮我看看", "输出",
            "报出来", "说说", "讲讲"
        };

        private static readonly string[] ReadVerbs =
        {
            "帮我看看", "我想看看", "读取", "读下", "读一下", "读一读", "分析下", "分析一下", "分析", "解释下", "解释一下", "解释", "查看", "查看一下",
            "看一下", "看下", "看看", "查下", "查一下", "讲讲", "说说", "介绍下", "介绍", "研究下", "打开"
        };

        private static readonly string[] ProjectPrefixes =
        {
            "这个工程里的", "这个工程里", "当前工程里的", "当前工程里", "这个项目里的", "这个项目里", "当前项目里的", "当前项目里",
            "工程里的", "工程里", "项目里的", "项目里", "博途里的", "博途里", "PLC工程里的", "PLC工程里"
        };

        public static ProjectCommand Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var input = text.Trim();
            if (IsRetryCommand(input))
            {
                return new ProjectCommand { Kind = ProjectCommandKind.RetryLastProjectCommand };
            }

            if (IsListBlocks(input))
            {
                return new ProjectCommand { Kind = ProjectCommandKind.ListBlocks };
            }

            if (IsActiveLadQuery(input))
            {
                return CreateActiveLadCommand(input);
            }

            if (IsActiveBlockQuery(input))
            {
                return CreateActiveLadCommand(input);
            }

            if (IsStatusQuery(input))
            {
                return new ProjectCommand { Kind = ProjectCommandKind.CheckStatus };
            }

            var read = ParseReadBlock(input);
            if (read != null)
            {
                return read;
            }

            var create = ParseCreateBlock(input);
            if (create != null)
            {
                return create;
            }

            var edit = ParseEditBlock(input);
            if (edit != null)
            {
                return edit;
            }

            if (IsConceptQuestion(input))
            {
                return null;
            }

            return ParseCompile(input);
        }

        private static bool IsRetryCommand(string input)
        {
            var normalized = input.Trim().Trim('？', '?', '。', '！', '!', ' ', '～', '~');
            return normalized == "再次分析"
                   || normalized == "再分析一次"
                   || normalized == "再试一次"
                   || normalized == "再读一次"
                   || normalized == "重新分析"
                   || normalized == "再分析下"
                   || normalized == "再看一次";
        }

        private static bool IsActiveLadQuery(string input)
        {
            if (IsConceptQuestion(input))
            {
                return false;
            }

            return ContainsAny(input, LadTerms) && ContainsAny(input, LadReadTerms);
        }

        private static bool IsActiveBlockQuery(string input)
        {
            if (!ContainsAny(input, ActiveBlockTerms)) return false;
            // "当前块"/"这个块" are strong project references; they override
            // the generic concept guard so a why-question still reads the block.
            return ContainsAny(input, LadReadTerms) || ContainsAny(input, CapabilityTerms)
                || ContainsAny(input, new[] { "为什么", "原因", "怎么", "如何", "什么意思", "分析", "解释", "检查" });
        }

        private static bool IsProjectRead(string input)
        {
            if (ContainsAny(input, CapabilityTerms)) return false;
            if (ContainsAny(input, LadTerms)) return false;
            return ContainsAny(input, ProjectTerms) && ContainsAny(input, ProjectReadActions);
        }

        internal static bool LooksLikeProjectReadRequest(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return false;
            if (IsConceptQuestion(input) && !ContainsAny(input, ActiveBlockTerms)) return false;
            var hasObject = ContainsAny(input, ProjectTerms) || ContainsAny(input, BlockTerms)
                || ContainsAny(input, LadTerms) || ContainsAny(input, ActiveBlockTerms)
                || input.IndexOf("网络", StringComparison.Ordinal) >= 0
                || input.IndexOf("程序段", StringComparison.Ordinal) >= 0;
            if (!hasObject) return false;
            return ContainsAny(input, ProjectReadActions)
                || ContainsAny(input, ActiveBlockTerms)
                || ContainsAny(input, new[] { "为什么", "原因", "分析" });
        }

        private static bool IsListBlocks(string input)
        {
            if (IsConceptQuestion(input))
            {
                return false;
            }
            if (IsActiveBlockQuery(input))
            {
                return false;
            }

            var normalized = input.Trim().Trim('？', '?', '。', '！', '!', ' ', '～', '~');
            if (normalized == "程序块呢"
                || normalized == "块呢"
                || normalized == "有哪些块"
                || normalized == "有哪些程序块"
                || normalized == "都有什么块"
                || normalized == "块清单"
                || normalized == "程序块清单"
                || normalized == "块列表"
                || normalized == "程序块列表")
            {
                return true;
            }

            if (IsProjectRead(input))
            {
                return true;
            }

            if (Regex.IsMatch(input, @"^(?:请|帮我|麻烦)?\s*(?:读取|查看)\s*(?:当前)?(?:博途)?工程$"))
            {
                return true;
            }

            var mentionsProject = ContainsAny(input, ProjectTerms);
            var mentionsBlocks = ContainsAny(input, BlockTerms);
            var asksForList = ContainsAny(input, ListQuestionTerms);
            if (mentionsProject && mentionsBlocks && asksForList)
            {
                return true;
            }

            return ContainsAny(input, ListVerbs) && ContainsAny(input, BlockTerms);
        }

        private static bool IsStatusQuery(string input)
        {
            if (IsConceptQuestion(input))
            {
                return false;
            }

            if (input.Contains("工程状态") || input.Contains("项目状态") || input.Contains("博途连接状态"))
            {
                return true;
            }

            return ContainsAny(input, CapabilityTerms)
                   && ContainsAny(input, ReadCapabilityTerms)
                   && ContainsAny(input, ProjectTerms);
        }

        private static ProjectCommand ParseReadBlock(string input)
        {
            if (IsConceptQuestion(input)
                && (input.StartsWith("编译", StringComparison.OrdinalIgnoreCase)
                    || input.StartsWith("程序块", StringComparison.OrdinalIgnoreCase)
                    || input.StartsWith("工程", StringComparison.OrdinalIgnoreCase)
                    || input.StartsWith("项目", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var special = Regex.Match(
                input,
                @"^(?<block>[\p{L}_][\p{L}\p{N}_.-]*?)(?:这个块)?\s*(?:(?:第\s*\d+\s*个?\s*网络|网络\s*\d+)\s*)?(?:是干什么的|是做什么的|是干嘛的|是干嘛|干嘛的|干什么|做什么|什么意思|什么逻辑|怎么工作|如何工作|做什么的|干嘛|是什么意思)$",
                RegexOptions.IgnoreCase);
            if (special.Success)
            {
                return CreateReadCommand(special.Groups["block"].Value, null, input, true);
            }

            var verbs = string.Join("|", Array.ConvertAll(ReadVerbs, Regex.Escape));
            var match = Regex.Match(
                input,
                "^" + PolitePrefix + @"\s*(?:" + verbs + @")\s*(?<body>.+)$",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return null;
            }

            var body = match.Groups["body"].Value;
            string plc = null;
            var plcMatch = Regex.Match(body, @"\bPLC_\d+\b", RegexOptions.IgnoreCase);
            if (plcMatch.Success)
            {
                plc = plcMatch.Value;
                body = body.Remove(plcMatch.Index, plcMatch.Length);
            }

            body = NormalizeBlockBody(body);
            var blockMatch = Regex.Match(body, @"(?<block>[\p{L}_][\p{L}\p{N}_.-]*)");
            return blockMatch.Success
                ? CreateReadCommand(blockMatch.Groups["block"].Value, plc, input)
                : null;
        }

        /// <summary>
        /// "新创造一个fc程序块" / "新建一个 FC 块，名字叫 FC_Motor" 这类要动作不要讲解的句子。
        /// 没说块名时给一个默认名，宁可建出来也不要退化成教学回答。
        /// </summary>
        /// <summary>
        /// "在 FC_Demo 里加一个启停自锁" / "把 FC_Demo 第 2 个网络的停止触点改成常开" 这类修改请求。
        /// 只要认出块名，剩下交给模型按 IR 生成。
        /// </summary>
        private static readonly string[] EditVerbs =
        {
            "加一个", "加个", "添加", "插入", "写上", "写一个", "写入", "删掉", "删除",
            "改成", "改为", "换成", "替换成", "改一下", "修改", "改改", "补上"
        };

        private static ProjectCommand ParseEditBlock(string input)
        {
            if (IsConceptQuestion(input))
            {
                return null;
            }

            var hasVerb = false;
            foreach (var verb in EditVerbs)
            {
                if (input.IndexOf(verb, StringComparison.Ordinal) >= 0)
                {
                    hasVerb = true;
                    break;
                }
            }

            if (!hasVerb)
            {
                return null;
            }

            string block = null;
            var verbMatch = Regex.Match(
                input,
                "(加一个|加个|添加|插入|写上|写一个|写入|删掉|删除|改成|改为|换成|替换成|改一下|修改|改改|补上)");
            if (verbMatch.Success)
            {
                // 动词前面的那段就是目标："给异常保护加一个网络" -> 异常保护
                var head = input.Substring(0, verbMatch.Index);
                head = Regex.Replace(head, @"^\s*(请|帮我|麻烦你|你)?\s*(在|给|把|对|帮|修改|编辑)?\s*", string.Empty);
                head = Regex.Replace(head, @"\s*(这个程序块|这个块|程序块|块)\s*$", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(head)
                    && !Regex.IsMatch(head, @"^(网络|程序段|触点|线圈|这个|它|第|块)\S*$")
                    && head.Length <= 24)
                {
                    block = head;
                }
            }

            return new ProjectCommand
            {
                Kind = ProjectCommandKind.EditBlock,
                Block = block
            };
        }

        private static ProjectCommand ParseCreateBlock(string input)
        {
            if (IsConceptQuestion(input))
            {
                return null;
            }

            if (!Regex.IsMatch(
                    input,
                    @"(?:新建|创建|创造|添加|加一个|做一个|搞一个|建一个)\S{0,8}(?:程序块|功能块|块|FC|FB|OB|DB)",
                    RegexOptions.IgnoreCase))
            {
                return null;
            }

            var language = Regex.IsMatch(input, @"\bSCL\b", RegexOptions.IgnoreCase) ? "SCL"
                : Regex.IsMatch(input, @"\bSTL\b", RegexOptions.IgnoreCase) ? "STL"
                : Regex.IsMatch(input, @"\bFBD\b", RegexOptions.IgnoreCase) ? "FBD"
                : "LAD";

            var name = (string)null;
            var named = Regex.Match(
                input,
                @"(?:名字叫|名字是|命名为|叫做|叫)\s*(?<name>[\p{L}_][\p{L}\p{N}_]{0,40})");
            if (named.Success)
            {
                name = named.Groups["name"].Value.Trim();
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                foreach (Match token in Regex.Matches(input, @"\b[A-Za-z_][A-Za-z0-9_]{1,40}\b"))
                {
                    var value = token.Value;
                    if (Regex.IsMatch(value, "^(FC|FB|OB|DB|LAD|FBD|SCL|STL|PLC|TIA|IO)$", RegexOptions.IgnoreCase))
                    {
                        continue;
                    }

                    name = value;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = "FC_New";
            }

            return new ProjectCommand
            {
                Kind = ProjectCommandKind.CreateBlock,
                Block = name,
                Language = language
            };
        }

        private static string NormalizeBlockBody(string body)        {
            var normalized = Regex.Replace(body.Trim(), @"^(?:一下|一哈|下|把)\s*", string.Empty);
            normalized = TrimLeadingContext(normalized);
            foreach (var prefix in ProjectPrefixes)
            {
                if (normalized.StartsWith(prefix, StringComparison.Ordinal))
                {
                    normalized = normalized.Substring(prefix.Length);
                    break;
                }
            }

            normalized = TrimLeadingContext(normalized);
            normalized = Regex.Replace(normalized, @"的?第\s*\d+\s*个?\s*网络.*$", string.Empty);
            normalized = Regex.Replace(normalized, @"的?网络\s*\d+.*$", string.Empty);
            return Regex.Replace(normalized, @"\s*(?:这个块|这个程序块)$", string.Empty).Trim();
        }

        private static string TrimLeadingContext(string value)
        {
            var normalized = value.Trim();
            if (normalized.StartsWith("里的", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(2);
            }
            else if (normalized.StartsWith("的", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(1);
            }

            return normalized.Trim();
        }

        private static ProjectCommand CreateReadCommand(string block, string plc, string input, bool allowChatFallback = false)
        {
            return new ProjectCommand
            {
                Kind = ProjectCommandKind.ReadBlock,
                Plc = plc,
                Block = block,
                Network = ParseNetwork(input),
                AllowChatFallback = allowChatFallback
            };
        }

        private static ProjectCommand CreateActiveLadCommand(string input)
        {
            return new ProjectCommand
            {
                Kind = ProjectCommandKind.ReadActiveLad,
                Network = ParseNetwork(input)
            };
        }

        private static int? ParseNetwork(string input)
        {
            var networkMatch = Regex.Match(
                input,
                @"(?:第\s*(?<first>\d+)\s*个?\s*网络|网络\s*(?<second>\d+))");
            if (!networkMatch.Success) return null;
            return int.Parse(networkMatch.Groups["first"].Success
                ? networkMatch.Groups["first"].Value
                : networkMatch.Groups["second"].Value);
        }

        private static ProjectCommand ParseCompile(string input)
        {
            var direct = Regex.Match(
                input,
                "^" + PolitePrefix + @"\s*(?:现在|立即|直接)?\s*(?:执行)?\s*(?:重新|再)?编译(?:一下)?(?:\s*(?<target>当前\s*PLC|PLC(?:_\d+)?))?\s*$",
                RegexOptions.IgnoreCase);
            if (direct.Success)
            {
                return CreateCompileCommand(direct.Groups["target"].Value);
            }

            var targetFirst = Regex.Match(
                input,
                "^" + PolitePrefix + @"\s*把\s*(?<target>当前工程|当前项目|工程|项目|当前\s*PLC|PLC(?:_\d+)?)\s*(?:重新|再)?编译一下$",
                RegexOptions.IgnoreCase);
            if (targetFirst.Success)
            {
                return CreateCompileCommand(targetFirst.Groups["target"].Value);
            }

            var give = Regex.Match(
                input,
                "^" + PolitePrefix + @"\s*给\s*(?<target>PLC(?:_\d+)?)\s*(?:重新|再)?编译一下$",
                RegexOptions.IgnoreCase);
            if (give.Success)
            {
                return CreateCompileCommand(give.Groups["target"].Value);
            }

            var run = Regex.Match(
                input,
                @"^(?:跑一下|跑下)编译(?:\s*(?<target>PLC_\d+))?\s*$",
                RegexOptions.IgnoreCase);
            return run.Success ? CreateCompileCommand(run.Groups["target"].Value) : null;
        }

        private static ProjectCommand CreateCompileCommand(string target)
        {
            var plc = !string.IsNullOrWhiteSpace(target)
                      && Regex.IsMatch(target, @"^PLC_\d+$", RegexOptions.IgnoreCase)
                ? target
                : null;
            return new ProjectCommand { Kind = ProjectCommandKind.CompilePlc, Plc = plc };
        }

        private static bool IsConceptQuestion(string input)
        {
            return ContainsAny(input, ConceptTerms);
        }

        private static bool ContainsAny(string input, string[] terms)
        {
            foreach (var term in terms)
            {
                if (input.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
