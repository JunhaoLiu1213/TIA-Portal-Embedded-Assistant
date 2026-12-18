using System;
using System.Collections.Generic;

using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class AgentResponse
    {
        [DataMember(Name = "choices")]
        public List<AgentChoice> Choices { get; set; }
    }

    [DataContract]
    internal sealed class AgentChoice
    {
        [DataMember(Name = "message")]
        public AgentMessage Message { get; set; }

        [DataMember(Name = "finish_reason")]
        public string FinishReason { get; set; }
    }

    [DataContract]
    internal sealed class AgentMessage
    {
        [DataMember(Name = "content")]
        public string Content { get; set; }

        [DataMember(Name = "tool_calls")]
        public List<AgentToolCall> ToolCalls { get; set; }
    }

    [DataContract]
    internal sealed class AgentToolCall
    {
        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "function")]
        public AgentFunction Function { get; set; }
    }

    [DataContract]
    internal sealed class AgentFunction
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "arguments")]
        public string Arguments { get; set; }
    }

    internal static partial class AgentClient
    {
        internal static async Task<string> RunLoopAsync(
            string model, Func<string, Task<AgentResponse>> send,
            string systemPrompt,
            string userText,
            string toolsJson,
            Func<string, string, Task<ToolResult>> executeTool,
            int maxRounds,
            Action<string> onStatus, ToolReceipt receipt,
            Action<string, ToolResult> onToolResult = null,
            IList<ChatTurn> history = null)
        {
            var messages = new List<string>
            {
                Message("system", systemPrompt)
            };
            if (history != null)
            {
                foreach (var turn in history)
                {
                    if (turn == null || string.IsNullOrWhiteSpace(turn.Role)) continue;
                    messages.Add(Message(turn.Role, turn.Content ?? string.Empty));
                }
            }
            messages.Add(Message("user", userText));

            // 本轮的编译失败自动纠错状态机（纯策略；实际的 preview→确认→写入仍由 executeTool 负责）。
            var autoCorrection = new AutoCorrection();
            for (var round = 0; round < maxRounds; round++)
            {
                ProjectSession.Active.Value.ThrowIfCancellationRequested();
                var body = new StringBuilder();
                body.Append("{\"model\":").Append(Quote(model));
                body.Append(",\"messages\":[").Append(string.Join(",", messages.ToArray())).Append(']');
                body.Append(",\"tools\":").Append(string.IsNullOrWhiteSpace(toolsJson) ? "[]" : toolsJson);
                body.Append(",\"tool_choice\":\"auto\",\"temperature\":0.2,\"stream\":false}");

                var response = await send(body.ToString()).ConfigureAwait(false);
                ProjectSession.Active.Value.ThrowIfCancellationRequested();
                if (response == null || response.Choices == null || response.Choices.Count == 0)
                {
                    return receipt.Halt("模型没有返回内容。");
                }

                var choice = response.Choices[0];
                if (choice?.Message == null || choice.FinishReason == "length" || choice.FinishReason == "content_filter")
                    return receipt.Halt("模型回复不完整，已停止本轮操作。");
                var message = choice.Message;
                var calls = message == null ? null : message.ToolCalls;
                if (calls == null || calls.Count == 0)
                {
                    var answer = message == null || string.IsNullOrWhiteSpace(message.Content)
                        ? receipt.Halt("模型没有给出结果。")
                        : message.Content.Trim();

                    return answer;
                }

                // Validate the whole batch before dispatching even the first action.
                if (!string.IsNullOrEmpty(choice.FinishReason) && choice.FinishReason != "tool_calls"
                    && choice.FinishReason != "stop")
                    return receipt.Halt("模型未正常结束工具请求，本批次未执行。");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var call in calls)
                {
                    if (string.IsNullOrWhiteSpace(call?.Id) || !ids.Add(call.Id)
                        || string.IsNullOrWhiteSpace(call.Function?.Name) || !ValidArguments(call.Function.Arguments, call.Function.Name))
                        return receipt.Halt("工具调用不完整或标识重复，本批次未执行。");
                }
                messages.Add(AssistantWithToolCalls(calls));
                // 同一批次的全部 tool 回执必须先紧跟 assistant.tool_calls 发完；
                // 纠错指导等本批次结束后再追加，避免把 user 消息插在 tool 回执之间破坏协议。
                var pendingGuidance = new List<string>();
                for (var callIndex = 0; callIndex < calls.Count; callIndex++)
                {
                    var call = calls[callIndex];
                    if (onStatus != null)
                    {
                        onStatus("模型正在调用 " + call.Function.Name + "…");
                    }

                    ProjectSession.Active.Value.ThrowIfCancellationRequested();
                    var callArguments = call.Function.Arguments ?? "{}";
                    // 与一笔已回滚的编译失败参数完全相同的“修正版”不得再次提交，直接停止（不能绕过本机确认重试）。
                    if (autoCorrection.IsRepeatOfFailedWrite(call.Function.Name, callArguments))
                        return receipt.Halt("自动纠错已停止：修正版仍是一笔已编译失败并回滚的写入，参数完全相同，未再次提交（没有绕过本机确认重试）。请向用户说明根因与可行修复方案。");
                    ToolResult toolResult;
                    try
                    {
                        toolResult = await executeTool(call.Function.Name, callArguments).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        toolResult = new ToolResult { Stop = true, Text = "工具执行失败：" + ex.Message };
                    }

                    var result = toolResult == null ? string.Empty : (toolResult.Text ?? string.Empty);
                    receipt.Record(call.Function.Name, toolResult);
                    if (onToolResult != null)
                    {
                        onToolResult(call.Function.Name, toolResult);
                    }
                    if (receipt.Stopped)
                        return string.IsNullOrWhiteSpace(result) ? "工具没有返回有效回执，已停止。" : result;
                    // 只在“编译失败且已验证回滚且未停止”时开启纠错；其它失败/取消/回滚未验证已在上面的 Stopped 分支停止。
                    var correction = autoCorrection.Observe(call.Function.Name, callArguments, toolResult);
                    if (correction.RollbacksResolved > 0)
                        receipt.NoteAutoCorrected(correction.RollbacksResolved);
                    messages.Add(ToolMessage(call.Id, toolResult.ModelText ?? ToolFeedback.Report(result)));
                    if (correction.Stop)
                        return receipt.Halt(correction.StopText
                            + (string.IsNullOrWhiteSpace(result) ? string.Empty : Environment.NewLine + result));
                    if (!string.IsNullOrEmpty(correction.Guidance))
                    {
                        pendingGuidance.Add(correction.Guidance);
                        // 编译失败后本批次剩余调用一律不执行：先让模型分析根因、给出方案，
                        // 下一次回复再重新发起修正版写工具（仍走 preview→本机确认→ticket）。
                        for (var rest = callIndex + 1; rest < calls.Count; rest++)
                            messages.Add(ToolMessage(calls[rest].Id,
                                "因本批次前一次写入编译失败并已验证回滚，本次调用未执行。请先在下次回复中分析根因、给出修复方案，再重新调用写工具。"));
                        break;
                    }
                }
                // 若同批次里后续写入已经成功闭环，就不再追加过时的“上一次失败”指导。
                if (pendingGuidance.Count > 0 && autoCorrection.WaitingForCorrection)
                {
                    foreach (var guidance in pendingGuidance)
                        messages.Add(Message("user", guidance));
                }
            }

            return receipt.Halt("已达到 " + maxRounds + " 轮工具调用上限，请核对本轮回执。");
        }

        private static bool ValidArguments(string arguments, string name)
        {
            if (arguments == null) return name == "list_blocks" || name == "compile";
            var value = arguments.Trim();
            if (!value.StartsWith("{", StringComparison.Ordinal) || !value.EndsWith("}", StringComparison.Ordinal))
                return false;
            try
            {
                using (var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(value), System.Xml.XmlDictionaryReaderQuotas.Max))
                    while (reader.Read()) { }
                return true;
            }
            catch (System.Xml.XmlException) { return false; }
        }

        private static string Message(string role, string content)
        {
            return "{\"role\":" + Quote(role) + ",\"content\":" + Quote(content) + "}";
        }

        private static string ToolMessage(string callId, string content)
        {
            return "{\"role\":\"tool\",\"tool_call_id\":" + Quote(callId) + ",\"content\":" + Quote(content) + "}";
        }

        private static string AssistantWithToolCalls(List<AgentToolCall> calls)
        {
            var builder = new StringBuilder("{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[");
            for (var i = 0; i < calls.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                var call = calls[i];
                builder.Append("{\"id\":").Append(Quote(call.Id))
                    .Append(",\"type\":\"function\",\"function\":{\"name\":").Append(Quote(call.Function.Name))
                    .Append(",\"arguments\":").Append(Quote(call.Function.Arguments ?? "{}"))
                    .Append("}}");
            }

            builder.Append("]}");
            return builder.ToString();
        }

        private static string Quote(string value)
        {
            if (value == null)
            {
                return "null";
            }

            var builder = new StringBuilder(value.Length + 16);
            builder.Append('"');
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (ch < ' ')
                        {
                            builder.Append("\\u").Append(((int)ch).ToString("x4"));
                        }
                        else
                        {
                            builder.Append(ch);
                        }

                        break;
                }
            }

            builder.Append('"');
            return builder.ToString();
        }
    }
}
