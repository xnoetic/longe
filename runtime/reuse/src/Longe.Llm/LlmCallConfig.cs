using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>Immutable provider, model, and sampling configuration for one conversation request.</summary>
public sealed class LlmCallConfig
{
    private readonly ReadOnlyCollection<string>? _stopSequences;

    /// <summary>Creates a validated request configuration.</summary>
    /// <param name="provider">Provider route identifier.</param>
    /// <param name="model">Provider model identifier.</param>
    /// <param name="temperature">Optional sampling temperature.</param>
    /// <param name="topP">Optional nucleus-sampling probability.</param>
    /// <param name="maxOutputTokens">Optional output-token limit.</param>
    /// <param name="stopSequences">Optional ordered stop strings.</param>
    /// <param name="reasoningEffort">Optional provider-neutral reasoning effort.</param>
    /// <param name="credentialRecordKey">Optional per-call credential record address (<c>owner/owner-id</c>); overrides the profile's credential address for this call.</param>
    public LlmCallConfig(
        string provider,
        string model,
        float? temperature = null,
        float? topP = null,
        int? maxOutputTokens = null,
        IEnumerable<string>? stopSequences = null,
        ReasoningEffort? reasoningEffort = null,
        string? credentialRecordKey = null)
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
        ReasoningEffort = reasoningEffort;
        CredentialRecordKey = credentialRecordKey;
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

    /// <summary>Gets the optional provider-neutral reasoning effort.</summary>
    public ReasoningEffort? ReasoningEffort { get; }

    /// <summary>
    /// 本次调用指定的 credential record 地址；缺席时按 profile 的凭据地址解析。
    /// 经 <see cref="CreateChatOptions"/> 透传到 <c>longe:credential-record-key</c>。
    /// </summary>
    public string? CredentialRecordKey { get; }

    /// <summary>Creates fresh MEAI options for a single dispatch.</summary>
    /// <param name="tools">Detached declarations visible to the model.</param>
    /// <returns>A new mutable transport options object owned by the caller.</returns>
    public ChatOptions CreateChatOptions(IEnumerable<AIFunctionDeclaration> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return new ChatOptions
        {
            ModelId = Model,
            AdditionalProperties = CredentialRecordKey is { } recordKey
                ? new AdditionalPropertiesDictionary
                {
                    ["longe:provider"] = Provider,
                    ["longe:credential-record-key"] = recordKey,
                }
                : new AdditionalPropertiesDictionary
                {
                    ["longe:provider"] = Provider,
                },
            Temperature = Temperature,
            TopP = TopP,
            MaxOutputTokens = MaxOutputTokens,
            StopSequences = _stopSequences is null ? null : [.. _stopSequences],
            Reasoning = ReasoningEffort is { } effort
                ? new ReasoningOptions { Effort = effort }
                : null,
            Tools = [.. tools],
        };
    }
}
