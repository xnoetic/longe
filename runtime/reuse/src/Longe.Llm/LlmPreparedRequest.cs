using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Longe.Attachment;

namespace Longe.Llm;

/// <summary>Creates one process-local request authority for an exact LLM client generation.</summary>
public interface ILlmRequestPreparation
{
    /// <summary>Freezes provider-owned request state before attachments or transport are accessed.</summary>
    /// <param name="config">The provider-neutral request configuration after the Agent waterfall.</param>
    /// <param name="cancellation">Cancellation for preparation and credential resolution.</param>
    /// <returns>The exact-client-bound request authority.</returns>
    ValueTask<LlmPreparedRequest> PrepareAsync(
        LlmCallConfig config,
        CancellationToken cancellation = default);
}

/// <summary>该 route 消费增量工具更新的模式（dsh <c>ToolUpdate</c>）。</summary>
public enum ToolUpdateKind
{
    /// <summary>工具变更以 developer message 记入历史，移除项仍保留定义（<c>in-history</c>）。</summary>
    InHistory,
    /// <summary>工具变更以 developer message 记入历史，但投影只回放 additions（<c>addition-only</c>）。</summary>
    AdditionOnly,
}

/// <summary>Immutable input capabilities frozen for one logical request.</summary>
/// <param name="AdmitsImages">Whether this exact prepared route and model admit image input.</param>
/// <param name="RequestImageTarget">
/// 该 exact route 冻结的按图请求目标解析器；输入为每张图片的持久引用（含源宽高），输出为宽高与字节目标。
/// 缺席时保留 provider-neutral 主图读取。
/// </param>
/// <param name="SystemPromptUpdateInHistory">
/// 该 route 是否把 <c>messages</c> 任意位置最新 system 消息读作完整有效 system prompt
/// （dsh model 标志 <c>systemPromptUpdate: 'in-history'</c> 等价；true 时连续 series 上的
/// prompt 变更追加在历史之后而非重写 surface head）。
/// </param>
/// <param name="ToolUpdate">
/// 该 route 的增量工具更新模式（dsh model 标志 <c>toolUpdate</c>）；缺席表示不支持，
/// 工具模式变化必须开新 series 而不能记入历史。
/// </param>
public sealed record LlmInputCapabilities(
    bool AdmitsImages,
    Func<AttachmentRef, ImageRequestTarget>? RequestImageTarget = null,
    bool SystemPromptUpdateInHistory = false,
    ToolUpdateKind? ToolUpdate = null)
{
    /// <summary>把 catalog 的 <c>toolUpdate</c> 字符串解析为枚举；非法值抛出（catalog 已前置校验）。</summary>
    public static ToolUpdateKind? ParseToolUpdate(string? value) => value switch
    {
        null => null,
        "in-history" => ToolUpdateKind.InHistory,
        "addition-only" => ToolUpdateKind.AdditionOnly,
        _ => throw new ArgumentOutOfRangeException(
            nameof(value),
            value,
            "toolUpdate must be \"in-history\" or \"addition-only\" when present."),
    };
}

/// <summary>
/// Process-local authority for one logical LLM request. It is intentionally not serializable and
/// may expose provider-private immutable state only to the owning transport and policy plugins.
/// </summary>
[JsonConverter(typeof(LlmPreparedRequestJsonConverter))]
public sealed class LlmPreparedRequest
{
    /// <summary>The process-local <see cref="ChatOptions.AdditionalProperties"/> key.</summary>
    public const string ChatOptionsKey = "longe:prepared-request";

    private readonly Func<Type, object?> _services;

    /// <summary>Creates an exact-client-bound request authority.</summary>
    /// <param name="config">The effective immutable provider-neutral configuration.</param>
    /// <param name="capabilities">Capabilities frozen from the same provider generation.</param>
    /// <param name="services">Provider-private immutable service resolver.</param>
    public LlmPreparedRequest(
        LlmCallConfig config,
        LlmInputCapabilities capabilities,
        Func<Type, object?> services)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>Gets the effective configuration frozen for the logical request.</summary>
    public LlmCallConfig Config { get; }

    /// <summary>Gets the input capabilities frozen for the logical request.</summary>
    public LlmInputCapabilities Capabilities { get; }

    /// <summary>Gets provider-private immutable state, or <see langword="null"/> when unavailable.</summary>
    public object? GetService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return _services(serviceType);
    }

    /// <summary>Attaches this process-local authority to options passed to the exact client.</summary>
    public void AttachTo(ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.AdditionalProperties ??= [];
        options.AdditionalProperties[ChatOptionsKey] = this;
    }

    /// <summary>Reads a process-local authority from transport options, or returns null.</summary>
    public static LlmPreparedRequest? From(ChatOptions? options)
        => options?.AdditionalProperties?.TryGetValue(ChatOptionsKey, out var value) == true
            ? value as LlmPreparedRequest
            : null;
}

internal sealed class LlmPreparedRequestJsonConverter : JsonConverter<LlmPreparedRequest>
{
    public override LlmPreparedRequest Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
        => throw new NotSupportedException("LlmPreparedRequest is process-local and cannot be deserialized.");

    public override void Write(
        Utf8JsonWriter writer,
        LlmPreparedRequest value,
        JsonSerializerOptions options)
        => throw new NotSupportedException("LlmPreparedRequest is process-local and cannot be serialized.");
}
