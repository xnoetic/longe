namespace Longe.Llm;

/// <summary>Provider endpoint normalization shared by adapters and their auxiliary API clients.</summary>
public static class LlmEndpoints
{
    /// <summary>
    /// DeepSeek Messages 协议的 API 根（上游 <c>messagesApiRoot</c>，dsh ddefc45f）：
    /// 去掉尾部斜杠后，路径已以 <c>/v1</c> 结尾则原样使用，否则补 <c>/v1</c>。
    /// </summary>
    /// <param name="baseUrl">适配器 baseURL（如 <c>https://api.deepseek.com/anthropic</c>）。</param>
    /// <returns>可直接追加 <c>/messages</c>、<c>/files</c> 的根地址。</returns>
    public static string MessagesApiRoot(string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var basePath = baseUrl.TrimEnd('/');
        return new Uri(basePath, UriKind.Absolute).AbsolutePath.EndsWith("/v1", StringComparison.Ordinal)
            ? basePath
            : basePath + "/v1";
    }
}
