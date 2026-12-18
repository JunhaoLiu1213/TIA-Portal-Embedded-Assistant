using System;
using System.Collections.Generic;

namespace TiaAssistant.AddIn
{
    internal static class ModelEndpoint
    {
        internal static string Resolve(string baseUrl)
        {
            var uri = Validate(baseUrl);
            var query = NormalizeQuery(uri.Query);
            const string suffix = "/chat/completions";
            var path = uri.AbsolutePath.TrimEnd('/');
            return uri.GetLeftPart(UriPartial.Authority) + path +
                (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? "" : suffix) + query;
        }

        // Ksyun AgentKit exposes the hosted Agent through the OpenAI Responses
        // API. It is not a Chat Completions endpoint.
        internal static string ResolveResponses(string baseUrl)
        {
            var uri = Validate(baseUrl);
            var query = NormalizeQuery(uri.Query);
            var authority = uri.GetLeftPart(UriPartial.Authority);
            var path = uri.AbsolutePath.TrimEnd('/');
            // Accept the common inputs explicitly:
            //   <root>                        -> <root>/v1/responses
            //   <prefix>/v1 | <prefix>/v1/    -> <prefix>/v1/responses
            //   <prefix>/v1/responses[/]      -> already a full endpoint
            //   <prefix>/responses[/]         -> already a full endpoint
            // Any other prefix is preserved rather than silently discarded.
            if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                return authority + path + query;
            if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return authority + path + "/responses" + query;
            return authority + path + "/v1/responses" + query;
        }

        private static Uri Validate(string baseUrl)
        {
            var text = (baseUrl ?? "").Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)
                || text.IndexOfAny(new[] { '#', '\\', '\r', '\n' }) >= 0 || uri.UserInfo.Length > 0)
                throw new ArgumentException("请填写模型接口地址，不要包含账号或 URL 片段。");
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
                throw new ArgumentException("远程模型请使用 HTTPS。本机模型可以使用 HTTP。");
            return uri;
        }

        // Compatibility gateways sometimes require ?api-version=...; that is
        // the only query parameter this client will forward. The value is
        // kept as a simple version token so arbitrary query payloads cannot
        // hitchhike on a configured endpoint.
        private static string NormalizeQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query) || query == "?")
                return string.Empty;

            var pairs = query.Substring(1).Split('&');
            var accepted = new List<string>();
            var seen = false;
            foreach (var pair in pairs)
            {
                if (pair.Length == 0) continue;
                var eq = pair.IndexOf('=');
                var name = eq < 0 ? pair : pair.Substring(0, eq);
                var value = eq < 0 ? string.Empty : pair.Substring(eq + 1);
                if (!string.Equals(name, "api-version", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("查询参数只允许 api-version=...，其他参数不会发送。");
                if (string.IsNullOrEmpty(value) || value.Length > 64 || !IsVersionToken(value))
                    throw new ArgumentException("api-version 的值只允许字母、数字、点、下划线和连字符。");
                if (seen)
                    throw new ArgumentException("api-version 只能填写一次。");
                seen = true;
                accepted.Add("api-version=" + value);
            }
            return accepted.Count == 0 ? string.Empty : "?" + string.Join("&", accepted);
        }

        private static bool IsVersionToken(string value)
        {
            foreach (var c in value)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') ||
                      (c >= 'A' && c <= 'Z') || c == '.' || c == '_' || c == '-'))
                    return false;
            }
            return true;
        }
    }
}
