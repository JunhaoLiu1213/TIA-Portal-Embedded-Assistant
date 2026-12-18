using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal enum PlanStepState
    {
        Pending,
        Active,
        Done,
        Failed,
        Skipped
    }

    internal enum AgentPlanState
    {
        Running,
        Completed,
        Failed,
        Cancelled
    }

    internal sealed class PlanStep
    {
        internal PlanStep(string title)
        {
            Title = title;
            State = PlanStepState.Pending;
        }

        public string Title { get; private set; }
        public PlanStepState State { get; internal set; }
    }

    /// <summary>
    /// A small, deterministic execution plan for one complex chat turn.
    /// Simple questions never create a plan. The plan is advanced only by
    /// tool observations reported from AgentProgress.ExecuteAsync, and it is
    /// always closed (Complete/Fail/Cancel) when the turn ends.
    /// </summary>
    internal sealed class AgentPlan
    {
        private readonly List<PlanStep> _steps = new List<PlanStep>();
        private int _current;

        private AgentPlan(string[] titles, bool canWrite, string skillId)
        {
            CanWrite = canWrite;
            SkillId = skillId;
            foreach (var title in titles) _steps.Add(new PlanStep(title));
            _steps[0].State = PlanStepState.Active;
        }

        public bool CanWrite { get; private set; }
        public string SkillId { get; private set; }
        public AgentPlanState State { get; private set; }
        public bool IsClosed { get { return State != AgentPlanState.Running; } }
        public int TotalCount { get { return _steps.Count; } }
        public int CompletedCount { get { return _steps.Count(s => s.State == PlanStepState.Done); } }
        public int CurrentIndex { get { return _current; } }

        public IList<PlanStep> Steps { get { return _steps.AsReadOnly(); } }

        public string CurrentTitle
        {
            get
            {
                if (State == AgentPlanState.Completed) return "已完成";
                if (State == AgentPlanState.Cancelled) return "已取消";
                if (_current >= 0 && _current < _steps.Count) return _steps[_current].Title;
                return "已完成";
            }
        }

        public string ProgressText
        {
            get
            {
                var progress = "执行计划 " + CompletedCount + "/" + TotalCount;
                if (State == AgentPlanState.Completed) return progress + " · 已完成";
                if (State == AgentPlanState.Cancelled) return progress + " · 已取消";
                if (State == AgentPlanState.Failed) return progress + " · 已中断：" + CurrentTitle;
                return progress + " · 当前：" + CurrentTitle;
            }
        }

        internal static string Glyph(PlanStepState state)
        {
            switch (state)
            {
                case PlanStepState.Active: return "◉";
                case PlanStepState.Done: return "✓";
                case PlanStepState.Failed: return "✕";
                case PlanStepState.Skipped: return "–";
                default: return "○";
            }
        }

        private static readonly string[] WriteWords =
        {
            "修改", "改成", "改为", "改一下", "更改", "调整", "插入", "增加", "新增", "添加", "删除", "移除",
            "替换", "补全", "修正", "修复", "编写", "写一个", "写一段", "写段", "写入", "生成", "创建",
            "新建", "实现", "加一个", "加个", "加一段", "加网络", "添一个", "优化", "组态"
        };

        private static readonly string[] DiagnoseWords =
        {
            "诊断", "排查", "故障", "报错", "编译失败", "编译错误", "不工作", "没反应", "不动作", "出错", "异常原因"
        };

        private static readonly string[] CheckWords =
        {
            "体检", "检查工程", "工程检查", "健康检查", "全面检查", "核对", "检查一下", "快检"
        };

        private static readonly string[] AnalyzeWords =
        {
            "分析", "解读", "逐网络", "逐网", "逻辑关系", "解释一下程序", "解释一下这个", "解释这段", "梳理", "盘点"
        };

        private static readonly string[] TraceWords =
        {
            "追踪", "跟踪", "交叉引用", "调用关系", "哪里用", "在哪里用", "被哪些", "引用", "关联"
        };

        private static readonly string[] QueryWords =
        {
            "读取", "读出", "查看", "看一下", "看看", "列出", "查询", "查找", "找一下", "找一找", "搜索", "读一下",
            "查一下", "统计", "汇总", "识别"
        };

        private static readonly string[] ConceptMarkers =
        {
            "什么是", "什么叫", "是什么", "什么意思", "解释", "介绍", "讲解", "说明一下", "如何理解", "怎么理解",
            "区别", "原理", "通俗", "科普"
        };

        private static readonly string[] ProjectWords =
        {
            "读取", "列出", "查找", "查询", "搜索", "修改", "诊断", "排查", "体检", "追踪", "跟踪", "检查",
            "查看", "分析", "统计", "梳理", "对比", "这个块", "这段", "当前", "我的", "工程", "项目", "网络",
            "程序块", "梯形图", "程序", "FC", "FB", "DB", "OB", "PLC", "帮我", "请"
        };

        private static string Normalize(string text)
        {
            return (text ?? string.Empty).Trim();
        }

        private static bool HasAny(string text, string[] words)
        {
            for (var i = 0; i < words.Length; i++)
                if (text.IndexOf(words[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool IsPureConcept(string text)
        {
            // A concept question that mentions the current project/block still
            // needs tools, so only skip the plan when no project subject exists.
            if (HasAny(text, ProjectWords)) return false;
            return HasAny(text, ConceptMarkers);
        }

        /// <summary>
        /// Complex = modification, diagnosis, checkup, analysis, trace, a real
        /// project query, or any matched skill. Pure concept Q&amp;A is simple.
        /// </summary>
        internal static bool IsComplex(string text, string skillId = null)
        {
            if (!string.IsNullOrWhiteSpace(skillId)) return true;
            var t = Normalize(text);
            if (t.Length == 0) return false;
            if (IsPureConcept(t)) return false;
            return HasAny(t, WriteWords) || HasAny(t, DiagnoseWords) || HasAny(t, CheckWords)
                || HasAny(t, AnalyzeWords) || HasAny(t, TraceWords) || HasAny(t, QueryWords);
        }

        internal static string[] TitlesFor(bool canWrite)
        {
            return canWrite
                ? new[] { "了解需求 / 读取现场", "分析判断", "形成 / 提交修改", "编译 / 回读验证", "总结" }
                : new[] { "了解需求 / 读取现场", "分析判断", "核对 / 验证", "总结" };
        }

        /// <summary>Returns null for a simple question: no plan card is shown.</summary>
        internal static AgentPlan Begin(string text, bool canWrite, string skillId = null)
        {
            if (!IsComplex(text, skillId)) return null;
            // A write-capable agent also analyzes, traces and diagnoses. Do not
            // show "提交修改/编译回读" steps for a read-only task just because
            // the agent is allowed to write. Only explicit write phrasing or
            // the auto-programming skill earns the 5-step write plan.
            var t = Normalize(text);
            var plansWrite = canWrite
                && (HasAny(t, WriteWords)
                    || string.Equals(skillId, AgentSkills.AutoProgramming, StringComparison.OrdinalIgnoreCase));
            return new AgentPlan(TitlesFor(plansWrite), plansWrite, skillId);
        }

        private int IndexOfTitle(string prefix)
        {
            for (var i = 0; i < _steps.Count; i++)
                if (_steps[i].Title.StartsWith(prefix, StringComparison.Ordinal)) return i;
            return -1;
        }

        private void Activate(int index)
        {
            if (index < 0 || index >= _steps.Count) return;
            _current = index;
            _steps[index].State = PlanStepState.Active;
        }

        private void FinishThrough(int index)
        {
            for (var i = 0; i <= index && i < _steps.Count; i++)
                if (_steps[i].State != PlanStepState.Done) _steps[i].State = PlanStepState.Done;
        }

        private static bool IsReadTool(string name)
        {
            switch (name)
            {
                case "list_blocks":
                case "find_blocks":
                case "read_block":
                case "read_block_xml":
                case "read_active_lad":
                case "describe_db":
                case "trace_variable":
                case "search_knowledge":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Feed one tool observation. Outcomes are only recognized from the
        /// local ToolResult (never from model text). Unknown tools do not move
        /// the plan; failed reads stay on the current step instead of advancing.
        /// </summary>
        internal void ObserveTool(string name, ToolResult result)
        {
            if (IsClosed) return;
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return;
            var failed = result == null || result.Stop || !string.IsNullOrEmpty(result.Code);

            if (ToolPolicy.IsWrite(name))
            {
                var writeIndex = IndexOfTitle("形成");
                if (writeIndex < 0) return;
                FinishThrough(writeIndex - 1);
                Activate(writeIndex);
                if (!failed && result.Wrote && !result.RolledBack)
                {
                    _steps[writeIndex].State = PlanStepState.Done;
                    Activate(writeIndex + 1);
                }
                return;
            }

            var verifyIndex = IndexOfTitle("编译");
            var hasWriteStep = verifyIndex >= 0;
            if (!hasWriteStep) verifyIndex = IndexOfTitle("核对");

            if (name == "compile")
            {
                if (verifyIndex < 0) return;
                FinishThrough(verifyIndex - 1);
                Activate(verifyIndex);
                if (!failed)
                {
                    _steps[verifyIndex].State = PlanStepState.Done;
                    Activate(verifyIndex + 1);
                }
                return;
            }

            if (!IsReadTool(name)) return;
            if (_current == 0)
            {
                if (failed) return;
                _steps[0].State = PlanStepState.Done;
                Activate(1);
                return;
            }

            if (hasWriteStep)
            {
                // Reads after a successful write are the readback verification.
                if (_current == verifyIndex && !failed)
                {
                    _steps[verifyIndex].State = PlanStepState.Done;
                    Activate(verifyIndex + 1);
                }
                return;
            }

            // Read-only plan: after the first read, each further successful
            // observation moves analysis -> verification -> summary.
            if (!failed && (_current == 1 || _current == 2)
                && _current < _steps.Count - 1)
            {
                _steps[_current].State = PlanStepState.Done;
                Activate(_current + 1);
            }
        }

        internal void Complete()
        {
            if (IsClosed) return;
            for (var i = 0; i < _steps.Count; i++) _steps[i].State = PlanStepState.Done;
            _current = _steps.Count - 1;
            State = AgentPlanState.Completed;
        }

        internal void Fail()
        {
            if (IsClosed) return;
            if (_current >= 0 && _current < _steps.Count) _steps[_current].State = PlanStepState.Failed;
            for (var i = _current + 1; i < _steps.Count; i++)
                if (_steps[i].State == PlanStepState.Pending) _steps[i].State = PlanStepState.Skipped;
            State = AgentPlanState.Failed;
        }

        internal void Cancel()
        {
            if (IsClosed) return;
            if (_current >= 0 && _current < _steps.Count && _steps[_current].State == PlanStepState.Active)
                _steps[_current].State = PlanStepState.Skipped;
            for (var i = _current + 1; i < _steps.Count; i++)
                if (_steps[i].State == PlanStepState.Pending) _steps[i].State = PlanStepState.Skipped;
            State = AgentPlanState.Cancelled;
        }

        /// <summary>Plain-text rendering used by tests and accessibility checks.</summary>
        public string ToDisplayText()
        {
            var builder = new StringBuilder(ProgressText);
            for (var i = 0; i < _steps.Count; i++)
            {
                builder.AppendLine();
                builder.Append(Glyph(_steps[i].State)).Append(' ').Append(_steps[i].Title);
            }
            return builder.ToString();
        }
    }
}
