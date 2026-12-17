using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>Immutable durable form of one effective provider request configuration.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class LlmCallConfigSnapshot
{
    private readonly ReadOnlyCollection<string>? _stopSequences;

    /// <summary>Creates a detached provider request configuration.</summary>
    /// <param name="provider">Provider route identifier.</param>
    /// <param name="model">Provider model identifier.</param>
    /// <param name="temperature">Optional sampling temperature.</param>
    /// <param name="topP">Optional nucleus-sampling probability.</param>
    /// <param name="maxOutputTokens">Optional output-token limit.</param>
    /// <param name="stopSequences">Optional ordered stop strings.</param>
    /// <param name="reasoningEffort">Optional provider-neutral reasoning effort identifier.</param>
    public LlmCallConfigSnapshot(
        string provider,
        string model,
        float? temperature = null,
        float? topP = null,
        int? maxOutputTokens = null,
        IReadOnlyList<string>? stopSequences = null,
        string? reasoningEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (temperature is { } temperatureValue && !float.IsFinite(temperatureValue))
        {
            throw new ArgumentOutOfRangeException(nameof(temperature));
        }

        if (topP is { } topPValue && (!float.IsFinite(topPValue) || topPValue is < 0 or > 1))
        {
            throw new ArgumentOutOfRangeException(nameof(topP));
        }

        if (maxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        }

        Provider = provider;
        Model = model;
        Temperature = temperature;
        TopP = topP;
        MaxOutputTokens = maxOutputTokens;
        _stopSequences = stopSequences is null
            ? null
            : Array.AsReadOnly(stopSequences.Select(sequence =>
            {
                ArgumentException.ThrowIfNullOrEmpty(sequence);
                return sequence;
            }).ToArray());
        ReasoningEffort = string.IsNullOrEmpty(reasoningEffort) ? null : reasoningEffort;
    }

    /// <summary>Gets the provider route identifier.</summary>
    public string Provider { get; }

    /// <summary>Gets the provider model identifier.</summary>
    public string Model { get; }

    /// <summary>Gets the optional sampling temperature.</summary>
    public float? Temperature { get; }

    /// <summary>Gets the optional nucleus-sampling probability.</summary>
    public float? TopP { get; }

    /// <summary>Gets the optional output-token limit.</summary>
    public int? MaxOutputTokens { get; }

    /// <summary>Gets the immutable ordered stop strings.</summary>
    public IReadOnlyList<string>? StopSequences => _stopSequences;

    /// <summary>Gets the optional provider-neutral reasoning effort identifier.</summary>
    public string? ReasoningEffort { get; }
}

/// <summary>Why a complete request-header snapshot was added to a session log.</summary>
public enum RequestHeaderReason
{
    /// <summary>The first request produced by a newly created agent driver.</summary>
    [JsonStringEnumMemberName("initial")]
    Initial,

    /// <summary>The first request produced after attaching a new driver to existing state.</summary>
    [JsonStringEnumMemberName("resume")]
    Resume,

    /// <summary>A later request whose effective inputs differ from the previous snapshot.</summary>
    [JsonStringEnumMemberName("change")]
    Change,

    /// <summary>An unchanged header began an explicitly distinct message series or followed a surface replacement.</summary>
    [JsonStringEnumMemberName("series")]
    Series,
}

/// <summary>
/// Immutable request state outside derived message history: effective call configuration
/// and ordered model-visible tool schemas. The system prompt is derived history — it lives
/// on <c>system/message</c> surface nodes, never on this snapshot（dsh V3 EpochHeader 等价）。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RequestHeaderSnapshot
{
    private readonly ReadOnlyCollection<ToolSchemaSnapshot>? _tools;

    /// <summary>Creates a detached request-header snapshot.</summary>
    /// <param name="config">Effective provider, model, and sampling configuration.</param>
    /// <param name="tools">Ordered model-visible tool schemas.</param>
    public RequestHeaderSnapshot(
        LlmCallConfigSnapshot config,
        IReadOnlyList<ToolSchemaSnapshot>? tools = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        var detached = tools?.Select(tool => new ToolSchemaSnapshot(
            tool.Name,
            tool.Description,
            tool.Parameters.Clone(),
            tool.Output?.Clone())).ToArray();
        _tools = detached is { Length: > 0 } ? Array.AsReadOnly(detached) : null;
    }

    /// <summary>Gets the effective provider, model, and sampling configuration.</summary>
    public LlmCallConfigSnapshot Config { get; }

    /// <summary>Gets detached schemas in their authoritative model-visible order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ToolSchemaSnapshot>? Tools => _tools;
}

/// <summary>Payload of one complete log-only <c>request/header</c> snapshot.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RequestHeaderEventData
{
    /// <summary>Creates one request-header event payload.</summary>
    /// <param name="header">The complete immutable request state.</param>
    /// <param name="reason">Why this snapshot was emitted.</param>
    /// <param name="startsSeries">A changed header also begins a distinct model-message series（dsh <c>startsSeries?: true</c> canonical marker——只写 true，不写 false）。</param>
    public RequestHeaderEventData(
        RequestHeaderSnapshot header,
        RequestHeaderReason reason,
        bool startsSeries = false)
    {
        Header = header ?? throw new ArgumentNullException(nameof(header));
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        Reason = reason;
        StartsSeries = startsSeries;
    }

    /// <summary>Gets the complete request state.</summary>
    public RequestHeaderSnapshot Header { get; }

    /// <summary>Gets why this snapshot was emitted.</summary>
    public RequestHeaderReason Reason { get; }

    /// <summary>Gets whether this changed header also begins a distinct model-message series.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StartsSeries { get; }
}
