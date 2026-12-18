using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Read-only view of the local cloud audit lines in assistant.log.
    /// Only these two line shapes are shown: "cloud-tool send host=..." and
    /// "cloud http=...". The log never contains payloads or credentials.
    /// </summary>
    internal static class CloudRunLog
    {
        internal static bool Handles(string text)
        {
            var t = (text ?? string.Empty).Trim();
            return t == "/云端记录" || t == "／云端记录" || t == "/云端日志" || t == "／云端日志";
        }

        internal static string View(string logFile, int take = 8)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(logFile) || !File.Exists(logFile)) return "暂无云端运行记录。";
                var recent = new List<string>();
                int sends = 0, https = 0;
                foreach (var line in File.ReadAllLines(logFile, Encoding.UTF8))
                {
                    var cloudTool = line.IndexOf(" cloud-tool send ", StringComparison.Ordinal) >= 0;
                    var cloudHttp = line.IndexOf(" cloud http=", StringComparison.Ordinal) >= 0;
                    if (!cloudTool && !cloudHttp) continue;
                    if (cloudTool) sends++; else https++;
                    recent.Add(Clip(line.Trim(), 220));
                    if (recent.Count > 200) recent.RemoveAt(0);
                }
                if (recent.Count == 0) return "暂无云端运行记录。";
                var sb = new StringBuilder();
                sb.Append("本机云端运行记录 · cloud-tool send ").Append(sends)
                    .Append(" 次 / 云端 HTTP ").Append(https).AppendLine(" 次（只读自本机日志，不显示密钥）");
                foreach (var line in recent.Skip(Math.Max(0, recent.Count - take))) sb.AppendLine("• " + line);
                return sb.ToString();
            }
            catch (Exception)
            {
                return "读取本机云端运行记录失败。";
            }
        }

        private static string Clip(string value, int max)
        {
            value = value ?? string.Empty;
            return value.Length <= max ? value : value.Substring(0, max) + "…";
        }
    }
}
