using System;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Last-resort guard for data sent to hosted / cloud models.
    /// Credentials are ALWAYS blocked. Local paths, UNC paths and TIA project
    /// extensions are blocked unless the agent holds an explicit project-data
    /// consent for its exact destination (token is bound to Id/Kind/endpoint/
    /// model and tool endpoint). The project-data gate is deliberately separate
    /// from the credential gate so that an explicit grant cannot open a path for
    /// API keys or access tokens.
    /// </summary>
    internal static class CloudOutboundGuard
    {
        internal const string BlockedMessage =
            "检测到疑似本机路径、TIA 工程文件扩展名或密钥，已阻止本次云端发送。请改用本机模式，或删除这些内容后重试。";

        internal const string CredentialBlockedMessage =
            "检测到疑似密钥或访问令牌，已阻止本次云端发送。请删除这些内容后重试。";

        private static readonly Regex[] ProjectDataPatterns =
        {
            // C:\... or C:/...; the lookbehind prevents matching the "p:/" in https://.
            new Regex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/](?![\\/])[^\r\n]{1,240}", RegexOptions.Compiled),
            // UNC path such as \\server\share
            new Regex(@"\\\\[^\\\r\n\s]+\\[^\r\n]{1,200}", RegexOptions.Compiled),
            // TIA Portal project container extensions (V15 through V29).
            new Regex(@"(?i)\.(?:ap(?:1[5-9]|2\d)|zap(?:1[5-9]|2\d))\b", RegexOptions.Compiled),
        };

        private static readonly Regex[] CredentialPatterns =
        {
            // Obvious credential formats: OpenAI-style keys, AWS access keys, or a bearer token.
            new Regex(@"(?i)(?:sk-[A-Za-z0-9_\-]{16,}|AKIA[0-9A-Z]{16}|Bearer\s+[A-Za-z0-9_\-\.]{20,})",
                RegexOptions.Compiled),
            // Ksyun AgentKit API keys are "ak-" followed by 32 hex characters.
            new Regex(@"(?i)\bak-[0-9a-f]{32}\b", RegexOptions.Compiled),
        };

        internal static bool ContainsSensitiveData(string value)
        {
            return ContainsProjectData(value) || ContainsCredential(value);
        }

        internal static bool ContainsProjectData(string value)
        {
            return MatchesAny(ProjectDataPatterns, value);
        }

        internal static bool ContainsCredential(string value)
        {
            return MatchesAny(CredentialPatterns, value);
        }

        private static bool MatchesAny(Regex[] patterns, string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var pattern in patterns)
            {
                if (pattern.IsMatch(value)) return true;
            }
            return false;
        }

        // Default: no project-data consent in hand, so keep the original strict gate.
        internal static void AssertCloudSafe(string payload)
        {
            AssertCloudSafe(payload, false);
        }

        internal static void AssertCloudSafe(string payload, bool projectDataAllowed)
        {
            if (ContainsCredential(payload))
                throw new AiRequestException(CredentialBlockedMessage);
            if (!projectDataAllowed && ContainsProjectData(payload))
                throw new AiRequestException(BlockedMessage);
        }
    }
}
