using System.Text.Json;

namespace Longe.Core;

/// <summary>Payload of one log-only <c>model/selection</c> intent fact.</summary>
/// <remarks>
/// 用户对活会话的模型选择：append 即 durable intent，Agent 在下一次请求组装时消费
/// （dsh 的 selectionForNextRequest 语义——进行中的 turn 不受影响）。
/// </remarks>
public sealed class ModelSelectionEventData
{
    /// <summary>Creates one selection payload.</summary>
    /// <param name="provider">The selected provider route.</param>
    /// <param name="model">The selected model id.</param>
    /// <param name="reasoningEffort">Optional reasoning effort.</param>
    public ModelSelectionEventData(string provider, string model, string? reasoningEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        Provider = provider;
        Model = model;
        ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort;
    }

    /// <summary>Gets the provider route.</summary>
    public string Provider { get; }

    /// <summary>Gets the model id.</summary>
    public string Model { get; }

    /// <summary>Gets the optional reasoning effort.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; }

    /// <summary>Reads the payload as one domain selection.</summary>
    public ModelSelection ToSelection() => new(Provider, Model, ReasoningEffort);
}

/// <summary>Payload of one log-only <c>request/context</c> route fact.</summary>
/// <remarks>
/// 请求组装时记录的 exact-route 元数据（dsh 同名事件）：provider/model 恒定在场，
/// contextWindow 与 systemPromptUpdate 未知/不适用时缺席。任一字段相对最近一条
/// 记录变化才重写；context meter 的 capacity 权威是其中的 contextWindow。
/// </remarks>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(
    System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed class RequestContextEventData
{
    /// <summary>The only supported mid-conversation system prompt update mode.</summary>
    public const string SystemPromptUpdateInHistory = "in-history";

    /// <summary>Creates one route-metadata payload.</summary>
    /// <param name="provider">Registered provider route the metadata belongs to.</param>
    /// <param name="model">Provider-owned model id the metadata belongs to.</param>
    /// <param name="contextWindow">Maximum combined request and response context in tokens, when advertised.</param>
    /// <param name="systemPromptUpdate">
    /// <c>in-history</c> when the route reads the latest system message at any position as the
    /// effective system prompt; absent means only a leading system message is read.
    /// </param>
    public RequestContextEventData(
        string provider,
        string model,
        long? contextWindow = null,
        string? systemPromptUpdate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (contextWindow is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextWindow));
        }

        if (systemPromptUpdate is not null && systemPromptUpdate != SystemPromptUpdateInHistory)
        {
            throw new ArgumentOutOfRangeException(nameof(systemPromptUpdate));
        }

        Provider = provider;
        Model = model;
        ContextWindow = contextWindow;
        SystemPromptUpdate = systemPromptUpdate;
    }

    /// <summary>Gets the registered provider route.</summary>
    public string Provider { get; }

    /// <summary>Gets the provider-owned model id.</summary>
    public string Model { get; }

    /// <summary>Gets the model's total context window in tokens, when advertised.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ContextWindow { get; }

    /// <summary>Gets the declared mid-conversation system prompt handling, when any.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPromptUpdate { get; }
}
