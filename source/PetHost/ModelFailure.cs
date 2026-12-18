namespace TiaAssistant.AddIn
{
    internal static class ModelFailure
    {
        internal const string Connection = "无法连接模型服务，请检查网络和接口地址。";
        internal static string Describe(int status)
        {
            string reason;
            switch (status)
            {
                case 400: case 422: reason = "请检查模型是否支持当前请求格式和工具调用。"; break;
                case 401: case 403: reason = "请检查模型访问权限和密钥配置。"; break;
                case 404: reason = "请核对接口地址和模型名称。"; break;
                case 408: case 504: reason = "模型服务响应超时。"; break;
                case 413: reason = "内容过长，请缩小读取范围。"; break;
                case 429: reason = "请求受限，请核对调用频率和可用额度。"; break;
                default: reason = status >= 500 ? "模型服务暂时不可用。" : "模型请求未成功。"; break;
            }
            return "模型接口（" + status + "）" + reason;
        }
    }
}
