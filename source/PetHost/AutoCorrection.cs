using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>一次工具回执给自动纠错状态机的结论；不含任何执行/审批能力。</summary>
    internal sealed class AutoCorrectionStep
    {
        /// <summary>是否必须立刻停止本轮（达到上限、重复参数、相同失败等）。</summary>
        internal bool Stop { get; set; }
        internal string StopText { get; set; }

        /// <summary>追加给模型的纠错指导（非空时紧接着 tool 消息作为一条 user 消息发送）。</summary>
        internal string Guidance { get; set; }

        /// <summary>本次成功写入闭环了多少笔此前“编译失败且已验证回滚”的回滚。</summary>
        internal int RollbacksResolved { get; set; }
    }

    /// <summary>
    /// 编译失败自动纠错的纯状态机。
    ///
    /// 只做策略判断与提示文本生成：不执行工具、不审批、不写工程，也不能替代 preview→本机确认→ticket。
    /// 仅当写工具回执为 COMPILE_FAILED 且 RolledBack=true 且未停止（已验证回滚）时才开启纠错；
    /// 每轮用户请求最多允许 2 次修正版写入；相同写入参数或相同编译失败立即停止；
    /// 回滚未验证/用户取消/超时/其它失败继续沿用既有的停止规则，绝不在这里放行重试。
    /// </summary>
    internal sealed class AutoCorrection
    {
        internal const int MaxCorrections = 2;
        internal const string GuidanceMarker = "【自动纠错指导】";

        // 已回滚且编译失败的写参数签名（规范化 JSON）。同一参数不得再次提交。
        private readonly HashSet<string> _failedArguments = new HashSet<string>(StringComparer.Ordinal);
        // 已经出现过的编译失败指纹（错误码+报错正文规范化）。相同失败不重复。
        private readonly HashSet<string> _failureFingerprints = new HashSet<string>(StringComparer.Ordinal);
        private int _allowed;
        private int _corrected;
        private int _pendingRollbacks;
        private int _consecutiveFailures;

        /// <summary>已经发出的修正机会数（0..MaxCorrections）。</summary>
        internal int Allowed { get { return _allowed; } }
        /// <summary>已被后续成功写入闭环的自动纠错次数（等于被闭环的回滚笔数）。</summary>
        internal int Corrected { get { return _corrected; } }
        internal int ConsecutiveFailures { get { return _consecutiveFailures; } }
        internal int PendingRollbacks { get { return _pendingRollbacks; } }
        internal bool WaitingForCorrection { get { return _pendingRollbacks > 0; } }

        /// <summary>只有“编译失败+已验证回滚+未停止”的写工具回执才允许进入自动纠错。</summary>
        internal static bool IsCorrectable(ToolResult result)
        {
            return result != null
                && !result.Stop
                && result.RolledBack
                && string.Equals(result.Code, "COMPILE_FAILED", StringComparison.Ordinal);
        }

        /// <summary>可以真正修复目标的写工具；revert_block 只是恢复备份，不能冒充“自动修正成功”。</summary>
        internal static bool IsRevisionWrite(string name)
        {
            name = (name ?? string.Empty).Trim();
            return ToolPolicy.IsWrite(name) && !string.Equals(name, "revert_block", StringComparison.Ordinal);
        }

        /// <summary>本次写入是否和一笔已回滚的编译失败写入参数完全相同（应阻止再次提交）。</summary>
        internal bool IsRepeatOfFailedWrite(string name, string arguments)
        {
            if (!IsRevisionWrite(name)) return false;
            return _failedArguments.Contains(WriteSignature(name, arguments));
        }

        /// <summary>
        /// 在 AgentLoop 记录回执之后调用，返回是否应停止、是否要追加纠错指导、闭环了多少回滚。
        /// </summary>
        internal AutoCorrectionStep Observe(string name, string arguments, ToolResult result)
        {
            var step = new AutoCorrectionStep();
            if (IsCorrectable(result))
            {
                // 自动纠错只认“写工具”的回执；非写工具即便带同样的错误码也不开启。
                if (!IsRevisionWrite(name))
                {
                    step.Stop = true;
                    step.StopText = "自动纠错已停止：编译失败回执并非来自可修正的写工具，未重试。请核对回执并向用户报告。";
                    return step;
                }

                _failedArguments.Add(WriteSignature(name, arguments));
                _pendingRollbacks++;
                _consecutiveFailures++;
                // ToolReceipt 已经先记过一笔 Reverted；在成功闭环前 HasIssue 保持为真。

                var fingerprint = FailureFingerprint(result);
                var repeated = !_failureFingerprints.Add(fingerprint);
                if (repeated)
                {
                    step.Stop = true;
                    step.StopText = "自动纠错已停止：修正版再次编译失败，且编译报错与之前相同，不重复同一失败。工具已验证回滚，未再重试；请向用户说明各次回执、根因与可行修复方案。";
                    return step;
                }

                if (_allowed >= MaxCorrections)
                {
                    step.Stop = true;
                    step.StopText = "自动纠错已达上限（每轮最多 " + MaxCorrections + " 次修正）：修正版仍编译失败，工具已验证回滚，未再重试。请核对各次回执并向用户说明根因与修复方案。";
                    return step;
                }

                _allowed++;
                step.Guidance = BuildGuidance(_allowed, name);
                return step;
            }

            // 只有重新走完写工具（preview→本机确认→ticket）、返回 Wrote 且无回滚/停止的成功写入，
            // 才算把此前的编译失败回滚闭环。revert_block 不算。
            if (IsRevisionWrite(name) && result != null && result.Wrote && !result.RolledBack && !result.Stop
                && _pendingRollbacks > 0)
            {
                step.RollbacksResolved = _pendingRollbacks;
                _corrected += _pendingRollbacks;
                _consecutiveFailures = 0;
                _pendingRollbacks = 0;
            }

            return step;
        }

        private static string BuildGuidance(int attempt, string toolName)
        {
            var last = attempt >= MaxCorrections;
            var text = new StringBuilder();
            text.Append(GuidanceMarker);
            text.Append("上一次写入")
                .Append(string.IsNullOrWhiteSpace(toolName) ? "（写工具）" : "（" + toolName.Trim() + "）")
                .Append("因编译失败已被工具自动回滚，且上一条 tool 消息是完整编译报错（失败[COMPILE_FAILED]（已验证回滚））。")
                .Append("不要直接结束本轮，也不要把回滚当成成功。请严格按下面顺序继续：").Append('\n')
                .Append("1. 分析根因：用中文引用具体编译错误中的块/网络/指令/变量/行号，说明为什么会编译失败；不要泛泛猜测。").Append('\n')
                .Append("2. 给出修复方案：说明改哪一处、改成什么、为什么不影响其它逻辑；如果信息不足或无法安全修复，就如实说明并停止，绝不编造“已修正”。").Append('\n')
                .Append("3. 生成与上一次不同的修正版参数，然后重新调用写工具。必须重新经过工具内的 preview→本机确认→ticket 流程；不得跳过本机确认、不得复用旧 ticket 或旧审批，也不得改用 revert_block 冒充修正。").Append('\n')
                .Append("4. 只有新回执确认写入成功（Wrote=true 且无回滚）后，才以回执里的编译/回读结果为准，向用户总结“原失败→回滚→根因分析→修复方案→本机确认→成功”。").Append('\n')
                .Append("同一写入参数不会再次提交；相同的编译失败也不会重复。")
                .Append(last
                    ? "这是最后一次机会（第 " + attempt + "/" + MaxCorrections + " 次）：若修正版仍编译失败，将立即停止重试并把各次回执交给你向用户如实报告。"
                    : "这是第 " + attempt + "/" + MaxCorrections + " 次自动纠错机会；若仍失败，还有 1 次修正机会。");
            return text.ToString();
        }

        // ---- 参数签名 / 失败指纹：只用于“是否相同”的判定，不落盘、不外发。 ----

        internal static string WriteSignature(string name, string arguments)
        {
            return (name ?? string.Empty).Trim() + "\n" + CanonicalJson(arguments);
        }

        private static string FailureFingerprint(ToolResult result)
        {
            var text = result.ModelText ?? result.Text ?? string.Empty;
            var builder = new StringBuilder("COMPILE_FAILED:");
            var space = false;
            foreach (var ch in text)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!space)
                    {
                        builder.Append(' ');
                        space = true;
                    }
                    continue;
                }
                builder.Append(ch);
                space = false;
            }
            return builder.ToString().Trim();
        }

        /// <summary>
        /// 规范化 JSON：对象键排序、去掉无意义空白、统一字符串转义；解析失败时退回原文 Trim。
        /// 这样仅格式不同的同一参数也会被识别为重复，而内容确有变化的修正版不会被误拦。
        /// </summary>
        internal static string CanonicalJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "{}";
            try
            {
                var at = 0;
                var value = ParseValue(text, ref at);
                SkipWhite(text, ref at);
                return at == text.Length ? value : text.Trim();
            }
            catch (FormatException)
            {
                return text.Trim();
            }
        }

        private static void SkipWhite(string text, ref int at)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        }

        private static string ParseValue(string text, ref int at)
        {
            SkipWhite(text, ref at);
            if (at >= text.Length) throw new FormatException();
            var ch = text[at];
            if (ch == '{') return ParseObject(text, ref at);
            if (ch == '[') return ParseArray(text, ref at);
            if (ch == '"') return EncodeString(ParseString(text, ref at));
            var start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] != ',' && text[at] != '}' && text[at] != ']') at++;
            if (at == start) throw new FormatException();
            return text.Substring(start, at - start);
        }

        private static string ParseObject(string text, ref int at)
        {
            at++; // {
            var pairs = new List<KeyValuePair<string, string>>();
            SkipWhite(text, ref at);
            if (at < text.Length && text[at] == '}')
            {
                at++;
                return "{}";
            }
            while (true)
            {
                SkipWhite(text, ref at);
                if (at >= text.Length || text[at] != '"') throw new FormatException();
                var key = ParseString(text, ref at);
                SkipWhite(text, ref at);
                if (at >= text.Length || text[at] != ':') throw new FormatException();
                at++;
                var value = ParseValue(text, ref at);
                pairs.Add(new KeyValuePair<string, string>(key, value));
                SkipWhite(text, ref at);
                if (at >= text.Length) throw new FormatException();
                if (text[at] == ',')
                {
                    at++;
                    continue;
                }
                if (text[at] == '}')
                {
                    at++;
                    break;
                }
                throw new FormatException();
            }
            pairs.Sort((a, b) =>
            {
                var order = string.CompareOrdinal(a.Key, b.Key);
                return order != 0 ? order : string.CompareOrdinal(a.Value, b.Value);
            });
            var builder = new StringBuilder("{");
            for (var i = 0; i < pairs.Count; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append(EncodeString(pairs[i].Key)).Append(':').Append(pairs[i].Value);
            }
            builder.Append('}');
            return builder.ToString();
        }

        private static string ParseArray(string text, ref int at)
        {
            at++; // [
            var builder = new StringBuilder("[");
            SkipWhite(text, ref at);
            if (at < text.Length && text[at] == ']')
            {
                at++;
                return "[]";
            }
            var first = true;
            while (true)
            {
                var value = ParseValue(text, ref at);
                if (!first) builder.Append(',');
                first = false;
                builder.Append(value);
                SkipWhite(text, ref at);
                if (at >= text.Length) throw new FormatException();
                if (text[at] == ',')
                {
                    at++;
                    continue;
                }
                if (text[at] == ']')
                {
                    at++;
                    break;
                }
                throw new FormatException();
            }
            builder.Append(']');
            return builder.ToString();
        }

        private static string ParseString(string text, ref int at)
        {
            at++; // opening quote
            var builder = new StringBuilder();
            while (at < text.Length)
            {
                var ch = text[at++];
                if (ch == '"') return builder.ToString();
                if (ch != '\\')
                {
                    builder.Append(ch);
                    continue;
                }
                if (at >= text.Length) throw new FormatException();
                var escape = text[at++];
                switch (escape)
                {
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case '/': builder.Append('/'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'u':
                        if (at + 4 > text.Length) throw new FormatException();
                        builder.Append((char)int.Parse(text.Substring(at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        at += 4;
                        break;
                    default: throw new FormatException();
                }
            }
            throw new FormatException();
        }

        private static string EncodeString(string value)
        {
            var builder = new StringBuilder(value.Length + 2);
            builder.Append('"');
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (ch < ' ') builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else builder.Append(ch);
                        break;
                }
            }
            builder.Append('"');
            return builder.ToString();
        }
    }
}
