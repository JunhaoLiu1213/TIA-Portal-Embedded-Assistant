using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
namespace TiaAssistant.AddIn
{
    [DataContract]
    public sealed class AgentConfig
    {
        internal const string CloudKind = "ksyun-agent";

        [DataMember(Order = 1, Name = "id")]
        public string Id { get; set; }

        [DataMember(Order = 2, Name = "name")]
        public string Name { get; set; }

        [DataMember(Order = 3, Name = "kind")]
        public string Kind { get; set; }

        [DataMember(Order = 4, Name = "baseUrl")]
        public string BaseUrl { get; set; }

        [DataMember(Order = 5, Name = "apiKey")]
        public string ApiKey { get; set; }

        [DataMember(Order = 6, Name = "model")]
        public string Model { get; set; }

        [DataMember(Order = 7, Name = "systemPrompt")]
        public string SystemPrompt { get; set; }

        [DataMember(Order = 8, Name = "projectConsent", EmitDefaultValue = false)]
        internal string ProjectConsent { get; set; }

        // Separate from project data consent: a model may read a project for
        // teaching while remaining unable to edit it.
        [DataMember(Order = 9, Name = "writeConsent", EmitDefaultValue = false)]
        internal string WriteConsent { get; set; }

        // Ksyun AgentKit's hosted /v1/responses runtime has no client-supplied
        // function tools: its request schema drops "tools" and the agent runs
        // its own tools in the cloud. Project reads/writes therefore use a
        // separate OpenAI-compatible cloud model endpoint (function calling
        // verified against the Ksyun Xingliu endpoint), while all TIA tools
        // still execute locally through TiaBridge. The hosted Agent stays the
        // knowledge-QA brain. These fields are only used when IsCloud.
        [DataMember(Order = 10, Name = "toolBaseUrl", EmitDefaultValue = false)]
        public string ToolBaseUrl { get; set; }

        [DataMember(Order = 11, Name = "toolApiKey", EmitDefaultValue = false)]
        public string ToolApiKey { get; set; }

        [DataMember(Order = 12, Name = "toolModel", EmitDefaultValue = false)]
        public string ToolModel { get; set; }

        // Optional vision-capable model name. It reuses ToolBaseUrl/ToolApiKey
        // for cloud agents (or BaseUrl/ApiKey for a plain OpenAI-compatible
        // agent). Keep it out of Destination so existing consents do not break.
        [DataMember(Order = 13, Name = "visionModel", EmitDefaultValue = false)]
        public string VisionModel { get; set; }

        private string Destination
        {
            get
            {
                if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(Model)) return null;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var parts = new List<string> { Id, Kind, BaseUrl.TrimEnd('/'), Model };
                    // Keep the legacy hash for non-cloud agents so existing
                    // consents survive this upgrade. Cloud consents also bind
                    // the tool endpoint, its model and its credential.
                    if (IsCloud)
                    {
                        parts.Add(ToolBaseUrl == null ? string.Empty : ToolBaseUrl.TrimEnd('/'));
                        parts.Add(ToolModel ?? string.Empty);
                        parts.Add(ToolApiKey ?? string.Empty);
                    }
                    return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(
                        Json.Write(parts.ToArray()))));
                }
            }
        }

        internal bool IsCloud => string.Equals(Kind, CloudKind, StringComparison.OrdinalIgnoreCase);

        internal bool HasToolEndpoint =>
            !string.IsNullOrWhiteSpace(ToolBaseUrl)
            && !string.IsNullOrWhiteSpace(ToolApiKey)
            && !string.IsNullOrWhiteSpace(ToolModel);

        // A hosted cloud agent can receive project data only when a tool model
        // endpoint is configured; otherwise there is no way for it to act on
        // the project and the consent checkbox stays unavailable.
        internal bool AllowsProject =>
            ProjectConsent != null && ProjectConsent == Destination && (!IsCloud || HasToolEndpoint);

        internal void SetProjectConsent(bool allow)
        {
            var granted = allow && (!IsCloud || HasToolEndpoint);
            ProjectConsent = granted ? Destination : null;
            if (!granted) WriteConsent = null;
        }

        internal bool AllowsWrites => AllowsProject && WriteConsent != null && WriteConsent == Destination;

        internal void SetWriteConsent(bool allow) =>
            WriteConsent = allow && AllowsProject ? Destination : null;

        internal string HistoryScope => Destination + (AllowsProject ? ":project" : ":chat")
            + (AllowsWrites ? ":write" : ":read");

        internal static bool SessionChanged(AgentConfig before, AgentConfig after)
        {
            if (before == null || after == null) return before != after;
            return before.HistoryScope != after.HistoryScope || before.ApiKey != after.ApiKey
                || before.SystemPrompt != after.SystemPrompt;
        }

        public bool Ready =>
            !string.IsNullOrWhiteSpace(BaseUrl) &&
            !string.IsNullOrWhiteSpace(ApiKey) &&
            !string.IsNullOrWhiteSpace(Model);

        public string DisplayName =>
            string.IsNullOrWhiteSpace(Name) ? "博途学习助手" : Name.Trim();

        public AgentConfig Clone()
        {
            return new AgentConfig
            {
                Id = Id,
                Name = Name,
                Kind = Kind,
                BaseUrl = BaseUrl,
                ApiKey = ApiKey,
                Model = Model,
                ProjectConsent = ProjectConsent,
                WriteConsent = WriteConsent,
                SystemPrompt = SystemPrompt,
                ToolBaseUrl = ToolBaseUrl,
                ToolApiKey = ToolApiKey,
                ToolModel = ToolModel,
                VisionModel = VisionModel
            };
        }
    }

}
