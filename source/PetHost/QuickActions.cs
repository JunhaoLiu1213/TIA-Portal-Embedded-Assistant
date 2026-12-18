using System;
using System.Collections.Generic;
using System.Linq;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 快捷操作菜单里的一项。只放数据、不引用 WPF，方便离线验证与 UIA 对照。
    /// Command 是点击后填进输入框的原文（带参数的项保留结尾空格，等用户补参数）。
    /// 菜单项只负责填入，绝不自动发送；真正的命令解析仍在 PetWindow.SendAsync 里。
    /// </summary>
    internal sealed class QuickActionItem
    {
        public string Id { get; set; }
        /// <summary>菜单上显示的文字（名称 + 命令样式，如 “快速体检  /快检”）。</summary>
        public string Header { get; set; }
        /// <summary>点击后填入输入框的原文。</summary>
        public string Command { get; set; }
        /// <summary>效果说明，写清只读 / 改本机设置 / 不改工程。</summary>
        public string Description { get; set; }
        /// <summary>约耗时（随口说明，不保证精确）。</summary>
        public string Duration { get; set; }
        /// <summary>true = 只读，不改工程内容。</summary>
        public bool ReadOnly { get; set; }
        /// <summary>true = 命令后面要由用户补参数（关键词、变量名、图片路径等）。</summary>
        public bool NeedsArgument { get; set; }

        public string ReadOnlyText
        {
            get { return ReadOnly ? "只读" : "改本机状态"; }
        }

        /// <summary>鼠标悬停 / UIA HelpText 用的完整说明。</summary>
        public string ToolTipText
        {
            get
            {
                return (Description ?? string.Empty).Trim()
                    + " " + (Duration ?? string.Empty).Trim()
                    + " 点击只填入输入框，按 Enter 才发送（不会自动发送）。";
            }
        }
    }

    internal sealed class QuickActionGroup
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Hint { get; set; }
        public IList<QuickActionItem> Items { get; set; }
    }

    /// <summary>点击快捷项后对输入框的处理结果：只做“填入”或“保留草稿”，从不发送。</summary>
    internal sealed class QuickDraftResult
    {
        public bool Applied { get; set; }
        public string Text { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// 快捷操作菜单的数据与草稿策略。命令全部来自现有实现：
    /// /快检、/体检（AgentSkills，只读技能）；可以分析当前梯形图吗（LadderAnalysis）；
    /// 列出程序块（ProjectCommandRouter）；追踪变量（交给模型的 trace_variable 提示）；
    /// /查块（LocalLookup）；/识图（VisionClient）；/笔记（ProjectNotes）；/经验（ExperienceCards）；
    /// /云端记录（CloudRunLog）；/记忆状态、/隐私模式 开|关、/记忆开关 开|关（MemoryPolicy）。
    /// 不新增任何命令，也不改 SendAsync 的解析。
    /// </summary>
    internal static class QuickActions
    {
        private static readonly IList<QuickActionGroup> GroupsValue = BuildGroups();
        private static readonly IList<QuickActionItem> AllValue = GroupsValue.SelectMany(g => g.Items).ToList();

        public static IList<QuickActionGroup> Groups { get { return GroupsValue; } }
        public static IList<QuickActionItem> All { get { return AllValue; } }

        private static IList<QuickActionGroup> BuildGroups()
        {
            return new List<QuickActionGroup>
            {
                new QuickActionGroup
                {
                    Id = "checkup",
                    Title = "工程检查",
                    Hint = "只读体检，不修改工程",
                    Items = new List<QuickActionItem>
                    {
                        Item("quick-checkup", "快速体检  /快检", "/快检",
                            "快速工程体检（只读，不改工程）", "约 1 分钟", true, false),
                        Item("full-checkup", "完整工程体检  /体检", "/体检",
                            "完整工程体检（只读，不改工程）", "约 2–4 分钟", true, false)
                    }
                },
                new QuickActionGroup
                {
                    Id = "understand",
                    Title = "读懂程序",
                    Hint = "读取当前梯形图、程序块清单、跨块变量追踪与查块",
                    Items = new List<QuickActionItem>
                    {
                        Item("active-ladder", "当前梯形图  可以分析当前梯形图吗", "可以分析当前梯形图吗",
                            "读取并分析当前编辑的梯形图块（只读）", "约 10–30 秒", true, false),
                        Item("list-blocks", "程序块清单  列出程序块", "列出程序块",
                            "列出当前工程的程序块（只读）", "约 5–10 秒", true, false),
                        Item("trace-variable", "追踪变量（输入变量名）", "追踪变量 ",
                            "跨块追踪变量的 DB 定义、读写它的块/网络（只读）", "约 10–60 秒", true, true),
                        Item("find-block", "查块  /查块 关键词", "/查块 ",
                            "按名称或编号在本机查找程序块（只读，不发送给模型）", "约 1–3 秒", true, true)
                    }
                },
                new QuickActionGroup
                {
                    Id = "image-notes",
                    Title = "图片与笔记",
                    Hint = "识图、本机加密笔记、经验卡与云端请求记录",
                    Items = new List<QuickActionItem>
                    {
                        Item("vision", "识图  /识图 图片路径", "/识图 ",
                            "识别剪贴板截图或图片文件；可先 Ctrl+V 粘贴图片，或补图片路径（只读识图，不改工程）", "约 5–20 秒", true, true),
                        Item("note", "记笔记  /笔记 内容", "/笔记 ",
                            "把内容加密保存为本机工程笔记（写本机笔记，不改工程）", "即时", false, true),
                        Item("experience", "经验卡  /经验", "/经验",
                            "查看本机保存的工程经验卡（只读）", "即时", true, false),
                        Item("cloud-log", "云端记录  /云端记录", "/云端记录",
                            "查看本机云端请求记录（只读）", "即时", true, false)
                    }
                },
                new QuickActionGroup
                {
                    Id = "memory-privacy",
                    Title = "记忆与隐私",
                    Hint = "云端长期记忆开关与隐私模式；切换只改本机设置，不改工程",
                    Items = new List<QuickActionItem>
                    {
                        Item("memory-status", "记忆状态  /记忆状态", "/记忆状态",
                            "查看云端记忆开关、隐私模式与托管记忆通道状态（只读）", "即时", true, false),
                        Item("privacy-on", "隐私模式：开  /隐私模式 开", "/隐私模式 开",
                            "开启隐私模式：停用托管记忆，普通问答改走非记忆模型（改本机设置，不改工程）", "即时", false, false),
                        Item("privacy-off", "隐私模式：关  /隐私模式 关", "/隐私模式 关",
                            "关闭隐私模式（改本机设置，不改工程）", "即时", false, false),
                        Item("memory-on", "记忆开关：开  /记忆开关 开", "/记忆开关 开",
                            "开启云端长期记忆（改本机设置，不改工程）", "即时", false, false),
                        Item("memory-off", "记忆开关：关  /记忆开关 关", "/记忆开关 关",
                            "关闭云端长期记忆（改本机设置，不改工程）", "即时", false, false)
                    }
                }
            };
        }

        private static QuickActionItem Item(string id, string header, string command, string description,
            string duration, bool readOnly, bool needsArgument)
        {
            return new QuickActionItem
            {
                Id = id,
                Header = header,
                Command = command,
                Description = description,
                Duration = duration,
                ReadOnly = readOnly,
                NeedsArgument = needsArgument
            };
        }

        /// <summary>按命令原文（含结尾空格）精确查找；MenuItem.Tag 存的就是这个原文。</summary>
        public static QuickActionItem Find(string command)
        {
            if (command == null) return null;
            return AllValue.FirstOrDefault(x => string.Equals(x.Command, command, StringComparison.Ordinal));
        }

        /// <summary>
        /// 输入框为空（或只有空白）时填入命令；已有任何草稿时原样保留，不覆盖、不追加、不自动发送。
        /// 输入框已经是同一命令时只聚焦（由调用方处理），文本保持不变。
        /// </summary>
        public static QuickDraftResult ApplyToDraft(string current, QuickActionItem item)
        {
            if (item == null) throw new ArgumentNullException("item");
            var text = current ?? string.Empty;
            var command = item.Command ?? string.Empty;
            if (command.Trim().Length == 0)
                return new QuickDraftResult { Applied = false, Text = text, Message = "快捷命令为空，未做修改。" };

            if (string.IsNullOrWhiteSpace(text))
            {
                return new QuickDraftResult
                {
                    Applied = true,
                    Text = command,
                    Message = "已填入 " + command.Trim() + "，按 Enter 发送（不会自动发送）。"
                };
            }

            if (string.Equals(text.Trim(), command.Trim(), StringComparison.Ordinal))
            {
                return new QuickDraftResult
                {
                    Applied = true,
                    Text = text,
                    Message = "输入框里已经是这条命令，按 Enter 发送。"
                };
            }

            return new QuickDraftResult
            {
                Applied = false,
                Text = text,
                Message = "已保留当前草稿。请先发送或清空输入框，再使用快捷命令。"
            };
        }
    }
}
