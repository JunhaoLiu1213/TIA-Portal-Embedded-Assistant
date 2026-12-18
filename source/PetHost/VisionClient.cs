using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TiaAssistant.AddIn
{
    internal sealed class VisionRequest
    {
        internal string Path { get; set; }
        internal string Question { get; set; }
    }

    /// <summary>
    /// One-shot image recognition against an OpenAI-compatible vision model.
    /// It reuses the configured tool/API endpoint (cloud: ToolBaseUrl; plain
    /// agent: BaseUrl). This is intentionally not a TIA tool: it neither reads
    /// nor changes the project, and the user explicitly sends a screenshot.
    /// </summary>
    internal static class VisionClient
    {
        // 20261217 提速：云端默认识图模型由 hunyuan-t1-vision-20250916 换成
        // seed-2.0-mini（同一 ToolBaseUrl/ToolApiKey，实测 2.7–4.7 倍提速且
        // 关键文字识别不降级）。只改“没有显式配置 visionModel”时的默认值；
        // 旧默认模型保留为失败回落，用户的显式配置不受影响。
        internal const string DefaultVisionModel = "seed-2.0-mini";
        internal const string LegacyVisionModel = "hunyuan-t1-vision-20250916";
        internal const int MaxImageBytes = 12 * 1024 * 1024;
        /// <summary>单次识图回复的输出上限；只作用于一次视觉请求，不是聊天上下文长度。</summary>
        internal const int MaxOutputTokens = 4096;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(240) };

        /// <summary>
        /// Ctrl+V 时是否把剪贴板当成图片附件：只有"有图片且没有文本"才接管，
        /// 避免把 Excel 等同时复制文本+图片的剪贴板误当成截图。
        /// </summary>
        internal static bool ShouldAttachClipboardImage(bool hasImage, bool hasText)
        {
            return hasImage && !hasText;
        }

        internal static bool TryParse(string text, out VisionRequest request)
        {
            request = null;
            var t = (text ?? string.Empty).Trim();
            string rest = null;
            if (t.StartsWith("/识图", StringComparison.Ordinal)) rest = t.Substring(3);
            else if (t.StartsWith("／识图", StringComparison.Ordinal)) rest = t.Substring(3);
            else if (t.StartsWith("识图", StringComparison.Ordinal)) rest = t.Substring(2);
            else if (t.StartsWith("识别图片", StringComparison.Ordinal)) rest = t.Substring(4);
            else return false;

            rest = rest.Trim();
            var path = string.Empty;
            var question = rest;
            if (rest.Length > 0)
            {
                if (rest[0] == '"' || rest[0] == '“')
                {
                    var close = rest.IndexOfAny(rest[0] == '"' ? new[] { '"' } : new[] { '”' }, 1);
                    if (close > 1)
                    {
                        path = rest.Substring(1, close - 1).Trim();
                        question = rest.Substring(close + 1).Trim();
                    }
                }
                if (path.Length == 0 && File.Exists(rest))
                {
                    path = rest;
                    question = string.Empty;
                }
                if (path.Length == 0 && rest.IndexOf(' ') > 0)
                {
                    for (var i = 1; i < rest.Length; i++)
                    {
                        if (rest[i] != ' ') continue;
                        var candidate = rest.Substring(0, i).Trim();
                        if (!File.Exists(candidate)) continue;
                        path = candidate;
                        question = rest.Substring(i + 1).Trim();
                        break;
                    }
                }
            }
            request = new VisionRequest { Path = path, Question = question };
            return true;
        }

        internal static string ResolveModel(AgentConfig agent)
        {
            if (agent == null) return DefaultVisionModel;
            if (!string.IsNullOrWhiteSpace(agent.VisionModel)) return agent.VisionModel.Trim();
            // A plain OpenAI-compatible agent is configured with its own model;
            // for the hosted cloud agent, use the faster default vision model.
            return agent.IsCloud ? DefaultVisionModel : (agent.Model ?? string.Empty).Trim();
        }

        /// <summary>
        /// 默认快速视觉模型失败时，只有“云端 agent 且用户没有显式配置 visionModel”
        /// 才回落到旧默认模型；显式配置和普通 OpenAI 兼容 agent 都不自动换模型。
        /// </summary>
        internal static string ResolveFallbackModel(AgentConfig agent, string model)
        {
            if (agent == null || !agent.IsCloud) return null;
            if (!string.IsNullOrWhiteSpace(agent.VisionModel)) return null;
            return string.Equals(model, DefaultVisionModel, StringComparison.Ordinal) ? LegacyVisionModel : null;
        }

        /// <summary>
        /// Capture the requested image or the current clipboard image and
        /// normalize it to a reasonably sized PNG. Must run on the UI thread
        /// because clipboard access is apartment-bound.
        /// </summary>
        internal static byte[] Capture(VisionRequest request, out string source, out string error)
        {
            source = string.Empty;
            error = null;
            try
            {
                BitmapSource bitmap = null;
                if (!string.IsNullOrWhiteSpace(request.Path))
                {
                    var path = request.Path.Trim();
                    if (!File.Exists(path))
                    {
                        error = "找不到图片文件：" + path;
                        return null;
                    }
                    using (var stream = File.OpenRead(path))
                    {
                        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        if (decoder.Frames.Count > 0) bitmap = decoder.Frames[0];
                    }
                    source = Path.GetFileName(path);
                }
                else
                {
                    if (!Clipboard.ContainsImage())
                    {
                        error = "剪贴板里没有图片。请先截图（Win+Shift+S）或复制图片，再发送 /识图；也可以输入：/识图 \"图片路径\"";
                        return null;
                    }
                    bitmap = Clipboard.GetImage();
                    source = "剪贴板截图";
                }
                if (bitmap == null)
                {
                    error = "图片格式无法读取。";
                    return null;
                }
                var png = Encode(bitmap, 1600);
                if (png.Length > MaxImageBytes)
                {
                    png = Encode(bitmap, 1000);
                }
                if (png.Length > MaxImageBytes)
                {
                    error = "图片太大（压缩后仍超过 12 MB），请裁剪或缩小后重试。";
                    return null;
                }
                return png;
            }
            catch (Exception ex)
            {
                error = "无法读取图片：" + ex.Message;
                return null;
            }
        }

        private static byte[] Encode(BitmapSource source, double maxEdge)
        {
            BitmapSource frame = source;
            var edge = Math.Max(source.PixelWidth, source.PixelHeight);
            if (edge > maxEdge)
            {
                var scale = maxEdge / edge;
                var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                frame = new FormatConvertedBitmap(scaled, PixelFormats.Pbgra32, null, 0);
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }

        internal static async Task<string> AskAsync(AgentConfig agent, byte[] png, string question, CancellationToken token)
        {
            if (agent == null || !agent.Ready)
                throw new InvalidOperationException("还没有配置可用的模型。");
            string baseUrl, apiKey;
            if (agent.IsCloud)
            {
                if (string.IsNullOrWhiteSpace(agent.ToolBaseUrl) || string.IsNullOrWhiteSpace(agent.ToolApiKey))
                    throw new InvalidOperationException("视觉识别需要先配置星流工具地址和工具密钥（后台云端模型）。");
                baseUrl = agent.ToolBaseUrl;
                apiKey = agent.ToolApiKey;
            }
            else
            {
                baseUrl = agent.BaseUrl;
                apiKey = agent.ApiKey;
            }
            var model = ResolveModel(agent);
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException("还没有配置视觉模型名。");
            var endpoint = ModelEndpoint.Resolve(baseUrl);
            var prompt = string.IsNullOrWhiteSpace(question)
                ? "你是西门子 TIA Portal / PLC 工程助手。请先客观识别这张图片（可能是 TIA Portal 界面、梯形图或现场照片），用中文简明说明你看到的内容，再给出与 PLC 工程相关的初步观察或诊断建议。信息不足或看不清时请直接说明，不要编造；这是只读分析，不要声称修改了工程。"
                : question.Trim() + "\n\n请基于图片用中文回答；看不清或信息不足时直接说明，不要编造；这是只读分析。";

            var dataUrl = "data:image/png;base64," + Convert.ToBase64String(png);
            try
            {
                var answer = await AskModelAsync(endpoint, apiKey, model, prompt, dataUrl, token).ConfigureAwait(false);
                return "视觉识别（" + model + "）：" + Environment.NewLine + answer;
            }
            catch (InvalidOperationException first)
            {
                // 默认快速模型暂时不可用（HTTP 错误、超时、空回答等）时，用旧默认模型
                // 再试一次。用户点“停止”触发的是 OperationCanceledException，不会走到这里。
                var fallback = ResolveFallbackModel(agent, model);
                if (fallback == null || token.IsCancellationRequested) throw;
                try
                {
                    var answer = await AskModelAsync(endpoint, apiKey, fallback, prompt, dataUrl, token).ConfigureAwait(false);
                    return "视觉识别（" + fallback + "）：" + Environment.NewLine + answer;
                }
                catch (InvalidOperationException second)
                {
                    throw new InvalidOperationException(first.Message + "；默认视觉模型 " + model
                        + " 失败后自动改用 " + fallback + " 仍失败：" + second.Message);
                }
            }
        }

        private static async Task<string> AskModelAsync(string endpoint, string apiKey, string model,
            string prompt, string dataUrl, CancellationToken token)
        {
            var payload = "{\"model\":" + Json.Write(model)
                + ",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":" + Json.Write(prompt)
                + "},{\"type\":\"image_url\",\"image_url\":{\"url\":" + Json.Write(dataUrl) + "}}]}],\"max_tokens\":" + MaxOutputTokens + "}";

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                    using (var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    {
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                        {
                            var detail = (body ?? string.Empty).Trim();
                            if (detail.Length > 240) detail = detail.Substring(0, 240) + "…";
                            throw new InvalidOperationException("视觉模型返回 HTTP " + (int)response.StatusCode +
                                                                (detail.Length > 0 ? "：" + detail : "。"));
                        }
                        VisionResponse parsed;
                        try { parsed = Json.Read<VisionResponse>(body); }
                        catch (Exception) { throw new InvalidOperationException("视觉模型返回了无法解析的内容。"); }
                        if (parsed == null || parsed.Choices == null || parsed.Choices.Count == 0 || parsed.Choices[0].Message == null)
                            throw new InvalidOperationException("视觉模型没有返回内容。");
                        var message = parsed.Choices[0].Message;
                        var answer = CleanAnswer(message.Content, message.ReasoningContent);
                        if (string.IsNullOrWhiteSpace(answer)) throw new InvalidOperationException("视觉模型返回了空回答。");
                        if (answer.Length > 5000) answer = answer.Substring(0, 5000) + "…";
                        return answer;
                    }
                }
            }
            catch (TaskCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException("视觉模型响应超时，请稍后重试或缩小图片。");
            }
            catch (HttpRequestException) { throw new InvalidOperationException("连接视觉模型失败，请检查网络或端点。"); }
        }

        private static string CleanAnswer(string content, string reasoning)
        {
            var text = (content ?? string.Empty).Trim();
            var match = Regex.Match(text, @"<answer>([\s\S]*?)(?:</answer>|$)", RegexOptions.IgnoreCase);
            if (match.Success) text = match.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(text)) text = (reasoning ?? string.Empty).Trim();
            return text.Trim();
        }

        [DataContract]
        private sealed class VisionResponse
        {
            [DataMember(Name = "choices")]
            public List<VisionChoice> Choices { get; set; }
        }

        [DataContract]
        private sealed class VisionChoice
        {
            [DataMember(Name = "message")]
            public VisionMessage Message { get; set; }
        }

        [DataContract]
        private sealed class VisionMessage
        {
            [DataMember(Name = "content")]
            public string Content { get; set; }

            [DataMember(Name = "reasoning_content")]
            public string ReasoningContent { get; set; }
        }
    }
}
