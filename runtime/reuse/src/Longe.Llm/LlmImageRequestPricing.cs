using Longe.Core;

namespace Longe.Llm;

/// <summary>从当前 provider generation 同步解析图片压力规则，不访问凭证或存储。</summary>
public interface ILlmImageRequestPricingResolver
{
    /// <summary>按有效请求的 provider/model 解析规则；未声明时返回 null。</summary>
    ILlmImageRequestPricing? Resolve(string provider, string model);
}

/// <summary>按 model surface 中每次图片出现计算的路线规则。</summary>
public interface ILlmImageRequestPricing
{
    /// <summary>按原顺序返回等长价格列表，重复引用仍单独计价。</summary>
    IReadOnlyList<LlmImageRequestPrice> PriceImages(IReadOnlyList<LlmImageOccurrence> occurrences);

    /// <summary>按本次执行世界解析临时访问路径；默认实现保持无路径估算。</summary>
    ValueTask<IReadOnlyList<LlmImageRequestPrice>> PriceImagesAsync(IReadOnlyList<LlmImageOccurrence> occurrences,
        Func<MessageAttachment, CancellationToken, ValueTask<string?>> resolveExecutionPath, CancellationToken cancellation = default)
        => ValueTask.FromResult(PriceImages(occurrences));
}

/// <summary>
/// 一次图片出现的定价输入：durable 引用加上 <c>image/offload</c> 投影给出的
/// 已卸载标记。已卸载 occurrence 不再发送字节，只计占位文本。
/// </summary>
/// <param name="Attachment">The durable image reference.</param>
/// <param name="Offloaded">Whether a durable image/offload event has retired this occurrence.</param>
public sealed record LlmImageOccurrence(MessageAttachment Attachment, bool Offloaded);

/// <summary>一次图片出现的视觉估算及实际投影文本；不是精确账单。</summary>
/// <param name="VisualTokens">非负视觉 token 估算。</param>
/// <param name="Text">请求投影使用的 handle 或替代文本。</param>
/// <param name="IncludeImage">是否保留图片；prepared request 的发送端复用此投影决定。</param>
public sealed record LlmImageRequestPrice(long VisualTokens, string Text, bool IncludeImage = true)
{
    /// <summary>仅供本次请求重新渲染实际 preview 尺寸；不得写入 durable reference。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ExecutionPath { get; init; }
}

/// <summary>根据已编码图片的实际尺寸生成一次请求中的说明文本。</summary>
public interface ILlmImageRequestText
{
    /// <summary>只返回 model-visible 文本，不写入 durable reference。</summary>
    string RenderImageText(MessageAttachment occurrence, int width, int height);

    /// <summary>复用本次已解析的执行路径渲染实际编码尺寸。</summary>
    string RenderImageText(MessageAttachment occurrence, int width, int height, string? executionPath)
        => RenderImageText(occurrence, width, height);
}
