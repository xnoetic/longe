namespace Longe.Llm;

/// <summary>One model's resolved descriptor.</summary>
public sealed record ModelDescriptor(
    string Id,
    int ContextTokens,
    int MaxOutputTokens,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> ReasoningEfforts)
{
    /// <summary>provider 声明的显示名称；未声明时使用模型 id。</summary>
    public string Name { get; init; } = Id;

    /// <summary>provider 声明的模型描述（advisory，进入 modelCatalog wire 的 <c>description</c>）。</summary>
    public string? Description { get; init; }

    /// <summary>未显式选择推理等级时由运行时应用的默认值。</summary>
    public string? DefaultReasoningEffort { get; init; }

    /// <summary>
    /// dsh <c>systemPromptUpdate</c> 目录声明：目前唯一合法值是 <c>"in-history"</c>
    /// （模型把 messages 任意位置最新 system 消息读作完整有效 prompt）；缺席表示
    /// 只读取 leading system 消息。
    /// </summary>
    public string? SystemPromptUpdate
    {
        get => _systemPromptUpdate;
        init
        {
            if (value is not null && value != "in-history")
            {
                throw new ArgumentOutOfRangeException(
                    nameof(SystemPromptUpdate),
                    "systemPromptUpdate must be \"in-history\" when present.");
            }

            _systemPromptUpdate = value;
        }
    }

    private readonly string? _systemPromptUpdate;

    /// <summary>
    /// dsh <c>toolUpdate</c> 目录声明：该 route 消费增量工具更新的模式
    /// （<c>"in-history"</c> 或 <c>"addition-only"</c>）；缺席表示不支持 in-history 工具变更。
    /// </summary>
    public string? ToolUpdate
    {
        get => _toolUpdate;
        init
        {
            if (value is not null && value is not "in-history" and not "addition-only")
            {
                throw new ArgumentOutOfRangeException(
                    nameof(ToolUpdate),
                    "toolUpdate must be \"in-history\" or \"addition-only\" when present.");
            }

            _toolUpdate = value;
        }
    }

    private readonly string? _toolUpdate;

    /// <summary>
    /// dsh <c>imagePixelBudget</c> 目录声明：该模型每张请求图片的总像素预算
    /// （<c>"low"</c> 已解析为 512×512）。只有显式声明时非 null；缺席回落到
    /// provider 级 request image pixel budget，DeepSeek 路由最终为 null 时走
    /// token 网格求解器。仅 image-capable 模型可携带。
    /// </summary>
    public long? ImagePixelBudget { get; init; }

    /// <summary>
    /// dsh <c>imageMaxBytes</c> 目录声明：该模型每张请求图片的字节上限；
    /// 缺席回落到 provider 级 request image max bytes（DeepSeek 缺省 2 MiB，
    /// 其余路线缺省 1 MiB）。仅 image-capable 模型可携带。
    /// </summary>
    public long? ImageMaxBytes { get; init; }

    /// <summary>Gets whether the model admits image input.</summary>
    public bool AdmitsImages => InputModalities.Contains("image", StringComparer.Ordinal);
}
