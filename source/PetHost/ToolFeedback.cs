using System;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal static class ToolFeedback
    {
        // Remove path-bearing lines from local reports before sending them to the model.
        // Explicitly requested source content is handled separately and kept intact.
        private static readonly Regex LocalPath = new Regex(
            @"[A-Za-z]:[\\/]|\\\\|file:/{1,3}|//[^/\s]+/|(?:^|[\s：:])/(?:home|Users|tmp|var|mnt)/",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string Report(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return Regex.Replace(text, @"[^\r\n]+", line =>
                LocalPath.IsMatch(line.Value) ? "[已省略含本机路径的行]" : line.Value);
        }

        internal static ToolResult Format(BridgeResponse response)
        {
            if (response == null) return new ToolResult { Stop = true, Text = "网关没有响应。" };
            if (!response.Ok)
            {
                var error = response.Error;
                if (error == null) return new ToolResult { Stop = true, Text = "操作失败（无错误详情）。" };
                var local = error.Message ?? "";
                if (error.Details?.Blocks?.Count > 0 && (local.Length == 0
                    || (local.IndexOf("当前块：", StringComparison.Ordinal) < 0
                        && local.IndexOf("相关块：", StringComparison.Ordinal) < 0
                        && local.IndexOf("工程里的块：", StringComparison.Ordinal) < 0)))
                    local += "；相关块：" + string.Join("、", error.Details.Blocks);
                var status = error.RolledBack ? "（已验证回滚）" : "";
                return new ToolResult {
                    Text = Limit("失败[" + error.Code + "]：" + local), Code = error.Code, PreviewOnly = error.PreviewOnly, RolledBack = error.RolledBack,
                    Stop = ChangeReview.StopAfter(error),
                    ModelText = Limit("失败[" + error.Code + "]" + status + Environment.NewLine + Report(local))
                };
            }
            var data = response.Data;
            if (data == null) return new ToolResult { Stop = true, Text = "缺少网关回执。" };
            var localText = string.IsNullOrWhiteSpace(data.Text) ? "完成。" : data.Text;
            var model = data.Wrote ? "网关确认本次写入成功。" + Environment.NewLine + Report(localText)
                : data.Context ?? Report(localText);
            return new ToolResult { Text = Limit(localText), ModelText = Limit(model), Wrote = data.Wrote };
        }

        private static string Limit(string value)
        {
            const int max = 12000;
            if (value == null || value.Length <= max) return value;
            var size = char.IsHighSurrogate(value[max-1]) ? max-1 : max;
            return value.Substring(0, size) + "…[工具结果已截断]";
        }
    }
}

