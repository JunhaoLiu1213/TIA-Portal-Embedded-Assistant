using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class MemoryPolicyState
    {
        [DataMember(Name = "enabled")]
        public bool Enabled { get; set; }

        [DataMember(Name = "privacy")]
        public bool Privacy { get; set; }
    }

    /// <summary>
    /// Client-side policy for the hosted Agent's automatic Kcmem memory.
    /// It can only decide what this client sends to the memory-writing hosted
    /// Agent; it cannot control how the platform extracts/summarises content.
    /// - Memory switch off or privacy mode on: hosted calls are not used; plain
    ///   chat falls back to the non-memory starflow model and search_knowledge
    ///   is disabled. Local TIA tools keep working.
    /// - Memory on: outbound hosted content that looks like source code, a
    ///   project path/extension, an enterprise secret or a credential is blocked.
    /// </summary>
    internal static class MemoryPolicy
    {
        private static readonly object Sync = new object();
        private static bool _loaded;
        private static bool _enabled = true;
        private static bool _privacy;

        private static readonly Regex[] SourcePatterns =
        {
            new Regex(@"(?is)<\s*(?:SW\.Blocks|Document|NetworkSource|FlgNet|SW\.Interfaces|SW\.Types|CompileUnit|Parts|Wires)\b", RegexOptions.Compiled),
            new Regex(@"(?i)\b(?:NetworkSource|SimaticML|FlgNet)\b", RegexOptions.Compiled),
            new Regex(@"(?i)\bEND_IF\b|\bEND_CASE\b|\bEND_FOR\b", RegexOptions.Compiled),
        };

        private static readonly Regex[] EnterprisePatterns =
        {
            new Regex(@"(?i)(商业秘密|公司机密|企业机密|内部机密|内部资料|内部文件|绝密|招标控制价|客户名单|客户信息|合同金额|身份证号|银行卡号|统一社会信用代码)", RegexOptions.Compiled),
        };

        private static readonly Regex WindowsPathPattern = new Regex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/](?![\\/])[^\r\n]{1,240}", RegexOptions.Compiled);
        private static readonly Regex UncPathPattern = new Regex(@"\\\\[^\\\r\n\s]+\\[^\r\n]{1,200}", RegexOptions.Compiled);
        private static readonly Regex ProjectExtensionPattern = new Regex(@"(?i)\.(?:ap(?:1[5-9]|2\d)|zap(?:1[5-9]|2\d))\b", RegexOptions.Compiled);
        private static readonly Regex EmailPattern = new Regex(@"(?i)\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);
        private static readonly Regex PhonePattern = new Regex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.Compiled);

        internal static string FilePath => Path.Combine(AppPaths.Dir, "memory-policy.json");

        internal static bool Enabled
        {
            get { EnsureLoaded(); lock (Sync) { return _enabled; } }
        }

        internal static bool PrivacyMode
        {
            get { EnsureLoaded(); lock (Sync) { return _privacy; } }
        }

        internal static bool AllowsHostedAgent
        {
            get { EnsureLoaded(); lock (Sync) { return _enabled && !_privacy; } }
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (Sync)
            {
                if (_loaded) return;
                try
                {
                    if (File.Exists(FilePath))
                    {
                        var state = Json.Read<MemoryPolicyState>(File.ReadAllText(FilePath, Encoding.UTF8));
                        if (state != null)
                        {
                            _enabled = state.Enabled;
                            _privacy = state.Privacy;
                        }
                    }
                }
                catch (Exception)
                {
                    // A damaged policy file keeps the safe defaults (memory on, privacy off).
                }
                _loaded = true;
            }
        }

        internal static void Reload()
        {
            lock (Sync) { _loaded = false; }
            EnsureLoaded();
        }

        private static void Save()
        {
            try
            {
                AppPaths.Ensure();
                File.WriteAllText(FilePath, Json.Write(new MemoryPolicyState { Enabled = _enabled, Privacy = _privacy }),
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // Policy still applies in this process; the next run falls back to defaults.
            }
        }

        internal static void SetEnabled(bool value)
        {
            EnsureLoaded();
            lock (Sync) { _enabled = value; Save(); }
        }

        internal static void SetPrivacy(bool value)
        {
            EnsureLoaded();
            lock (Sync) { _privacy = value; Save(); }
        }

        private static string Normalize(string text)
        {
            var t = (text ?? string.Empty).Trim();
            if (t.StartsWith("／", StringComparison.Ordinal)) t = "/" + t.Substring(1);
            return t;
        }

        internal static bool Handles(string command)
        {
            var t = Normalize(command);
            return t == "/记忆状态" || t == "/记忆开关" || t == "/隐私模式" || t == "/记忆管理"
                || t.StartsWith("/记忆开关 ", StringComparison.Ordinal)
                || t.StartsWith("/隐私模式 ", StringComparison.Ordinal);
        }

        private static bool? ParseSwitch(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var t = text.Trim().ToLowerInvariant();
            if (t == "开" || t == "开启" || t == "on" || t == "true" || t == "1") return true;
            if (t == "关" || t == "关闭" || t == "off" || t == "false" || t == "0") return false;
            return null;
        }

        internal static string Execute(string command)
        {
            var t = Normalize(command);
            if (!Handles(t)) return "无法识别的记忆设置命令。";
            if (t == "/记忆状态") return StatusText();
            if (t == "/记忆管理")
            {
                var info = new StringBuilder(StatusText()).AppendLine();
                info.AppendLine("本机确认偏好：输入 /记忆 查看；/记忆改 序号 新内容 修改；/忘记 序号 删除。");
                info.AppendLine("云端 Kcmem：在金山云控制台 → 记忆库 → tia-contest-memory-20261215 的“记忆概览/记忆检索”查看（客户端暂无官方逐条读写 API）。已尝试打开控制台记忆库页面。");
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://agentkit.console.ksyun.com/#/memory")
                    {
                        UseShellExecute = true
                    });
                }
                catch (Exception) { info.AppendLine("（未能自动打开浏览器，请手动访问 https://agentkit.console.ksyun.com/#/memory）"); }
                return info.ToString();
            }

            if (t == "/记忆开关" || t.StartsWith("/记忆开关 ", StringComparison.Ordinal))
            {
                var arg = t.Length > 5 ? t.Substring(5).Trim() : string.Empty;
                bool target;
                if (arg.Length == 0) target = !Enabled;
                else
                {
                    var parsed = ParseSwitch(arg);
                    if (!parsed.HasValue) return "用法：/记忆开关 [开|关]";
                    target = parsed.Value;
                }
                SetEnabled(target);
                return "云端长期记忆已" + (target ? "开启" : "关闭") + "。\n" + StatusText();
            }

            if (t == "/隐私模式" || t.StartsWith("/隐私模式 ", StringComparison.Ordinal))
            {
                var arg = t.Length > 5 ? t.Substring(5).Trim() : string.Empty;
                bool target;
                if (arg.Length == 0) target = !PrivacyMode;
                else
                {
                    var parsed = ParseSwitch(arg);
                    if (!parsed.HasValue) return "用法：/隐私模式 [开|关]";
                    target = parsed.Value;
                }
                SetPrivacy(target);
                return "隐私模式已" + (target ? "开启" : "关闭") + "。\n" + StatusText();
            }
            return StatusText();
        }

        internal static string StatusText()
        {
            var sb = new StringBuilder();
            sb.Append("云端长期记忆：").Append(Enabled ? "开" : "关")
              .Append("；隐私模式：").Append(PrivacyMode ? "开" : "关")
              .Append("；托管记忆通道：").Append(AllowsHostedAgent ? "可用" : "已停用").AppendLine();
            if (AllowsHostedAgent)
            {
                sb.Append("托管 Agent 的自动摘要会写入 Kcmem；本地过滤会拦截源码、路径/工程扩展名、企业敏感信息和密钥。");
                sb.Append(" 输入 /记忆开关 或 /隐私模式 可切换。");
            }
            else
            {
                sb.Append("普通问答改走非记忆模型（星流），不调用托管 Agent；search_knowledge 暂不可用，工程工具仍可使用。");
            }
            return sb.ToString();
        }

        internal static bool ContainsSourceCode(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var pattern in SourcePatterns) if (pattern.IsMatch(value)) return true;
            return false;
        }

        internal static bool ContainsEnterpriseSensitive(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var pattern in EnterprisePatterns) if (pattern.IsMatch(value)) return true;
            return false;
        }

        /// <summary>
        /// Prepares text for the hosted (memory-writing) Agent. Returns null and
        /// a de-identified copy when the text may be sent; otherwise returns a
        /// short block reason. Paths, project extensions, email and phone-like
        /// strings are redacted; source code, credentials and enterprise secrets
        /// are blocked. This is a client-side heuristic, not a guarantee that the
        /// platform's extraction will only keep the allowed categories.
        /// </summary>
        internal static string PrepareHostedInput(string input, out string sanitized)
        {
            sanitized = input ?? string.Empty;
            if (sanitized.Length == 0) return null;
            if (CloudOutboundGuard.ContainsCredential(sanitized)) return "疑似密钥或访问令牌";
            if (ContainsSourceCode(sanitized)) return "疑似工程程序源码（XML/LAD/SCL）";
            if (ContainsEnterpriseSensitive(sanitized)) return "疑似企业敏感信息";
            sanitized = WindowsPathPattern.Replace(sanitized, "[工程路径已脱敏]");
            sanitized = UncPathPattern.Replace(sanitized, "[工程路径已脱敏]");
            sanitized = ProjectExtensionPattern.Replace(sanitized, "[工程文件已脱敏]");
            sanitized = EmailPattern.Replace(sanitized, "[邮箱已脱敏]");
            sanitized = PhonePattern.Replace(sanitized, "[手机号已脱敏]");
            return null;
        }

        internal static string ScreenHostedInput(string input)
        {
            string ignored;
            return PrepareHostedInput(input, out ignored);
        }

        internal static AgentConfig CreateNonMemoryFallback(AgentConfig agent)
        {
            if (agent == null || !agent.IsCloud || !agent.HasToolEndpoint) return null;
            var allowProject = agent.AllowsProject;
            var allowWrites = agent.AllowsWrites;
            var fallback = agent.Clone();
            fallback.Kind = "openai";
            fallback.BaseUrl = agent.ToolBaseUrl;
            fallback.ApiKey = agent.ToolApiKey;
            fallback.Model = agent.ToolModel;
            fallback.ProjectConsent = null;
            fallback.WriteConsent = null;
            if (allowProject) fallback.SetProjectConsent(true);
            if (allowWrites) fallback.SetWriteConsent(true);
            return fallback;
        }
    }
}
