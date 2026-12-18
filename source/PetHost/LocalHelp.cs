using System;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Questions about the assistant's own local features must not be routed
    /// into the TIA project as if "笔记是" were a block name.
    /// </summary>
    internal static class LocalHelp
    {
        private static readonly Regex NoteQuestion = new Regex(
            @"^(?:(?:这个|助手的?|本机的?)?(?:工程|本机)?(?:笔记|备注))(?:是)?(?:干嘛的?|干什么的?|做什么的?|什么意思|是什么|有什么用|有啥用|怎么用|如何使用|如何用|咋用|怎么查看|怎么保存)$",
            RegexOptions.IgnoreCase);

        private static readonly Regex MemoryQuestion = new Regex(
            @"^(?:用户)?(?:偏好)?记忆(?:是)?(?:干嘛的?|干什么的?|做什么的?|什么意思|是什么|有什么用|有啥用|怎么用|如何使用|如何用|咋用)$",
            RegexOptions.IgnoreCase);

        internal static string Answer(string text)
        {
            var input = (text ?? string.Empty).Trim().Trim('？', '?', '。', '！', '!', ' ', '～', '~');
            if (NoteQuestion.IsMatch(input))
            {
                return "「笔记」是本机工程备忘：DPAPI 当前用户加密、按工程隔离，不上传，也不是模型长期记忆。"
                    + Environment.NewLine + "点「笔记」按钮只会填入 /笔记 前缀，不会自动发送。"
                    + Environment.NewLine + "用法：/笔记 查看最近 5 条；/笔记 内容 保存；/笔记:2 翻页；/笔记?关键词 搜索。";
            }

            if (MemoryQuestion.IsMatch(input))
            {
                return "「记忆」有两层："
                    + Environment.NewLine + "• 云端长期记忆：托管 Agent 自动摘要（默认开，/隐私模式 或 /记忆开关 可停用；/记忆状态 查看）。本地过滤会拦截源码、路径/工程扩展名、企业敏感信息和密钥。"
                    + Environment.NewLine + "• 本机确认偏好：对话出现“以后/每次/不要再”先出候选，/记住 才保存；/记忆 查看，/记忆改 N 新内容 修改，/忘记 N 删除，/忽略 丢弃。"
                    + Environment.NewLine + "偏好跨工程生效并加密；工程事实请用 /笔记。";
            }

            return null;
        }

        /// <summary>
        /// Models sometimes misidentify themselves (e.g. claim to be another
        /// vendor's CLI). Answer model-identity questions from the actual
        /// local configuration instead of letting the model guess.
        /// </summary>
        internal static string AnswerIdentity(string text, AgentConfig agent)
        {
            var compact = Regex.Replace((text ?? string.Empty).Trim(), @"\s+", string.Empty)
                .Trim('？', '?', '。', '！', '!', '～', '~').ToLowerInvariant();
            if (compact.Length == 0 || compact.Length > 60) return null;
            var identity = compact == "你是谁" || compact == "你叫什么" || compact == "你叫什么名字"
                || compact == "你叫啥" || compact == "介绍一下你自己" || compact == "介绍你自己"
                || compact == "自我介绍" || compact == "你的自我介绍"
                || (compact.Contains("你") && (compact.Contains("什么模型") || compact.Contains("哪个模型")
                    || compact.Contains("啥模型") || compact.Contains("什么大模型") || compact.Contains("什么ai")
                    || compact.Contains("哪种模型") || compact.Contains("模型版本")));
            if (!identity) return null;
            if (agent == null)
                return "目前没有可用的模型配置。";
            if (agent.IsCloud)
                return "当前配置（来自本机设置，不是模型自述）：" + Environment.NewLine
                    + "• 托管 Agent 模型：" + (agent.Model ?? "未填写") + Environment.NewLine
                    + "• 工程工具模型：" + (agent.ToolModel ?? "未填写") + Environment.NewLine
                    + "模型的自述可能不可靠，请以设置/控制台配置为准。";
            return "当前模型：" + (agent.Model ?? "未填写") + Environment.NewLine
                + "模型的自述可能不可靠，请以设置/控制台配置为准。";
        }
    }
}
