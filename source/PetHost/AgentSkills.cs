using System;
using System.IO;
using System.Linq;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Client-side triggers for local copies of the cloud-registered Skills.
    /// The same SKILL.md is uploaded to the Ksyun Skills Center; these local
    /// copies let the existing engineering tool loop follow them too. Read-only
    /// matching turns have write tools turned off before the loop starts.
    /// </summary>
    internal static class AgentSkills
    {
        internal const string EngineeringCheckup = "engineering-checkup";
        internal const string QuickCheckup = "quick-checkup";
        internal const string LadderAnalysis = "ladder-analysis";
        internal const string FaultDiagnosis = "fault-diagnosis";
        internal const string AutoProgramming = "auto-programming";

        private static readonly string[] AllIds =
        {
            EngineeringCheckup, QuickCheckup, LadderAnalysis, FaultDiagnosis, AutoProgramming
        };

        internal static bool IsKnown(string id)
        {
            return !string.IsNullOrEmpty(id) && AllIds.Any(x => string.Equals(x, id, StringComparison.Ordinal));
        }

        internal static string Title(string id)
        {
            switch (id)
            {
                case EngineeringCheckup: return "工程体检";
                case QuickCheckup: return "快速工程体检";
                case LadderAnalysis: return "梯形图分析";
                case FaultDiagnosis: return "故障诊断";
                case AutoProgramming: return "自动编程";
                default: return "技能";
            }
        }

        /// <summary>Only automatic programming is allowed to write; all other skills are read-only.</summary>
        internal static bool IsReadOnly(string id)
        {
            return IsKnown(id) && !string.Equals(id, AutoProgramming, StringComparison.Ordinal);
        }

        /// <summary>Return the matched skill id, or null for an ordinary message.</summary>
        internal static string MatchSkill(string text)
        {
            var t = (text ?? string.Empty).Trim();
            if (t.Length == 0) return null;

            // Quick checkup must be tested before the generic checkup trigger.
            if (t.StartsWith("/快检", StringComparison.Ordinal) || t.StartsWith("／快检", StringComparison.Ordinal)
                || t.IndexOf("快速体检", StringComparison.Ordinal) >= 0
                || t.IndexOf("快速工程体检", StringComparison.Ordinal) >= 0
                || t.IndexOf("快速检查工程", StringComparison.Ordinal) >= 0
                || t.IndexOf("快速检查当前工程", StringComparison.Ordinal) >= 0
                || t.IndexOf("快速工程检查", StringComparison.Ordinal) >= 0
                || t.IndexOf("一分钟体检", StringComparison.Ordinal) >= 0
                || t.IndexOf("1分钟体检", StringComparison.Ordinal) >= 0)
                return QuickCheckup;

            if (IsCheckupRequest(t)) return EngineeringCheckup;

            // Ladder analysis: only when the user asks to understand a block/network.
            var hasLadderSubject = t.IndexOf("梯形图", StringComparison.Ordinal) >= 0
                || t.IndexOf("网络", StringComparison.Ordinal) >= 0
                || t.IndexOf("程序段", StringComparison.Ordinal) >= 0
                || t.IndexOf("当前块", StringComparison.Ordinal) >= 0
                || t.IndexOf("这个块", StringComparison.Ordinal) >= 0
                || t.IndexOf("Main", StringComparison.OrdinalIgnoreCase) >= 0;
            var hasAnalyzeWord = t.IndexOf("分析", StringComparison.Ordinal) >= 0
                || t.IndexOf("解释", StringComparison.Ordinal) >= 0
                || t.IndexOf("解读", StringComparison.Ordinal) >= 0
                || t.IndexOf("什么意思", StringComparison.Ordinal) >= 0
                || t.IndexOf("怎么理解", StringComparison.Ordinal) >= 0
                || t.IndexOf("逐网络", StringComparison.Ordinal) >= 0
                || t.IndexOf("逐网", StringComparison.Ordinal) >= 0;
            if (t.StartsWith("/梯形图分析", StringComparison.Ordinal) || t.StartsWith("／梯形图分析", StringComparison.Ordinal)
                || t.StartsWith("/分析网络", StringComparison.Ordinal) || t.StartsWith("／分析网络", StringComparison.Ordinal)
                || (hasLadderSubject && hasAnalyzeWord)
                || t.IndexOf("梯形图分析", StringComparison.Ordinal) >= 0
                || t.IndexOf("分析梯形图", StringComparison.Ordinal) >= 0)
                return LadderAnalysis;

            // Fault diagnosis: a visible symptom + a diagnostic intent.
            if (t.StartsWith("/故障诊断", StringComparison.Ordinal) || t.StartsWith("／故障诊断", StringComparison.Ordinal)
                || t.IndexOf("故障诊断", StringComparison.Ordinal) >= 0
                || t.IndexOf("诊断故障", StringComparison.Ordinal) >= 0
                || t.IndexOf("故障排查", StringComparison.Ordinal) >= 0
                || t.IndexOf("排查故障", StringComparison.Ordinal) >= 0
                || t.IndexOf("查故障", StringComparison.Ordinal) >= 0
                || t.IndexOf("故障分析", StringComparison.Ordinal) >= 0
                || (t.IndexOf("故障", StringComparison.Ordinal) >= 0
                    && (t.IndexOf("诊断", StringComparison.Ordinal) >= 0
                        || t.IndexOf("排查", StringComparison.Ordinal) >= 0
                        || t.IndexOf("原因", StringComparison.Ordinal) >= 0
                        || t.IndexOf("怎么回事", StringComparison.Ordinal) >= 0
                        || t.IndexOf("怎么修", StringComparison.Ordinal) >= 0
                        || t.IndexOf("报错", StringComparison.Ordinal) >= 0))
                || (t.IndexOf("报错", StringComparison.Ordinal) >= 0
                    && (t.IndexOf("工程", StringComparison.Ordinal) >= 0
                        || t.IndexOf("PLC", StringComparison.OrdinalIgnoreCase) >= 0
                        || t.IndexOf("程序", StringComparison.Ordinal) >= 0)))
                return FaultDiagnosis;

            // Auto programming: require an explicit request to write/generate, not a "what is" question.
            if (!t.StartsWith("什么是", StringComparison.Ordinal)
                && (t.StartsWith("/自动编程", StringComparison.Ordinal) || t.StartsWith("／自动编程", StringComparison.Ordinal)
                    || t.StartsWith("/编程", StringComparison.Ordinal) || t.StartsWith("／编程", StringComparison.Ordinal)
                    || t.IndexOf("自动编程", StringComparison.Ordinal) >= 0))
                return AutoProgramming;

            var hasWriteWord = t.IndexOf("帮我写", StringComparison.Ordinal) >= 0
                || t.IndexOf("写一个", StringComparison.Ordinal) >= 0
                || t.IndexOf("写一段", StringComparison.Ordinal) >= 0
                || t.IndexOf("写段", StringComparison.Ordinal) >= 0
                || t.IndexOf("修改", StringComparison.Ordinal) >= 0
                || t.IndexOf("编写", StringComparison.Ordinal) >= 0
                || t.IndexOf("生成", StringComparison.Ordinal) >= 0
                || t.IndexOf("新建", StringComparison.Ordinal) >= 0
                || t.IndexOf("创建", StringComparison.Ordinal) >= 0
                || t.IndexOf("新增", StringComparison.Ordinal) >= 0;
            var hasProgramSubject = t.IndexOf("梯形图", StringComparison.Ordinal) >= 0
                || t.IndexOf("程序块", StringComparison.Ordinal) >= 0
                || t.IndexOf("SCL", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("结构化文本", StringComparison.Ordinal) >= 0
                || t.IndexOf("网络", StringComparison.Ordinal) >= 0
                || t.IndexOf("自锁", StringComparison.Ordinal) >= 0
                || t.IndexOf("起保停", StringComparison.Ordinal) >= 0
                || t.IndexOf("置位", StringComparison.Ordinal) >= 0
                || t.IndexOf("复位", StringComparison.Ordinal) >= 0
                || t.IndexOf("程序", StringComparison.Ordinal) >= 0;
            if (hasWriteWord && hasProgramSubject) return AutoProgramming;

            return null;
        }

        internal static bool IsCheckupRequest(string text)
        {
            var t = (text ?? string.Empty).Trim();
            if (t.Length == 0) return false;
            if (t.StartsWith("/体检", StringComparison.Ordinal) || t.StartsWith("／体检", StringComparison.Ordinal)) return true;
            if (t.IndexOf("工程体检", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("体检工程", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("工程检查", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("检查工程", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("工程健康", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("体检一下", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("体检", StringComparison.Ordinal) >= 0 && t.IndexOf("工程", StringComparison.Ordinal) >= 0) return true;
            if (t.IndexOf("检查", StringComparison.Ordinal) >= 0 && t.IndexOf("当前工程", StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>Load a local SKILL.md embedded in PetHost. Returns empty if missing.</summary>
        internal static string LoadSkill(string id)
        {
            if (!IsKnown(id)) return string.Empty;
            try
            {
                var assembly = typeof(AgentSkills).Assembly;
                var suffix = id + ".SKILL.md";
                var name = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                if (name == null) return string.Empty;
                using (var stream = assembly.GetManifestResourceStream(name))
                {
                    if (stream == null) return string.Empty;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        internal static string LoadCheckup()
        {
            return LoadSkill(EngineeringCheckup);
        }
    }
}
