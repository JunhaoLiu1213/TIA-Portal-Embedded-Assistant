using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 最小可用的工具循环：把工具定义发给模型，模型自己决定调哪个、看结果再决定下一步，
    /// 直到它给出最终文字。决策权在模型手里，程序只负责执行和回传观察结果。
    /// </summary>
    internal static partial class AgentClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(240) };

        public static Task<string> RunAsync(
            AgentConfig agent,
            string systemPrompt,
            string userText,
            string toolsJson,
            Func<string, string, Task<ToolResult>> executeTool,
            int maxRounds,
            Action<string> onStatus, ToolReceipt receipt,
            Action<string, ToolResult> onToolResult = null,
            IList<ChatTurn> history = null)
        {
            if (agent == null || !agent.AllowsProject)
                throw new InvalidOperationException("此模型未获准接收工程数据。");
            if (agent.IsCloud && !agent.HasToolEndpoint)
                throw new InvalidOperationException("云端 Agent 还没有配置工程工具模型端点，无法读取或修改工程。");
            var model = agent.IsCloud ? agent.ToolModel : agent.Model;
            return RunLoopAsync(model, body => PostAsync(agent, body), systemPrompt, userText,
                toolsJson, executeTool, maxRounds, onStatus, receipt, onToolResult, history);
        }

        private static async Task<AgentResponse> PostAsync(AgentConfig agent, string body)
        {
            if (agent.IsCloud)
            {
                // An explicit, destination-bound consent is the only thing that
                // lets project data (paths, XML, tool results) leave the
                // machine here. Credentials remain blocked in every mode.
                CloudOutboundGuard.AssertCloudSafe(body, true);
                LogCloudToolSend(agent, body);
            }
            try { return await SendModelAsync(agent, body).ConfigureAwait(false); }
            catch (HttpRequestException) { throw new InvalidOperationException(ModelFailure.Connection); }
        }

        private static async Task<AgentResponse> SendModelAsync(AgentConfig agent, string body)
        {
            // Ksyun AgentKit's hosted runtime does not accept client tools, so
            // cloud tool rounds go to the configured OpenAI-compatible cloud
            // model endpoint. Every TIA tool still executes locally.
            var endpoint = ModelEndpoint.Resolve(agent.IsCloud ? agent.ToolBaseUrl : agent.BaseUrl);
            var apiKey = agent.IsCloud ? agent.ToolApiKey : agent.ApiKey;
            using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using (var response = await Http.SendAsync(request, ProjectSession.Active.Value).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(
                            ModelFailure.Describe((int)response.StatusCode));
                    }

                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return Json.Read<AgentResponse>(text);
                }
            }
        }

        private static void LogCloudToolSend(AgentConfig agent, string body)
        {
            try
            {
                var host = new Uri(ModelEndpoint.Resolve(agent.ToolBaseUrl)).Host;
                AppLog.Info("cloud-tool send host=" + host + " model=" + agent.ToolModel +
                    " bytes=" + Encoding.UTF8.GetByteCount(body) + " projectConsent=true write=" + agent.AllowsWrites);
            }
            catch
            {
                // Diagnostics must never break a model request.
            }
        }

    }
}
