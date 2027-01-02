using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core;

// D-88, R-2, R-7, S-2. Portable model invocation contract consumed by CoreAgentEngine.
// Implementations live in desktop adapters or Longe.Worker model-pool gateways; no credentials cross this type.

public sealed record CoreToolCall(
    string CallId,
    string ToolName,
    string ArgumentsJson);

public sealed record CoreModelMessage(
    string Role,
    string Content,
    IReadOnlyList<CoreToolCall>? ToolCalls = null,
    string? ToolCallId = null);

public sealed record CoreModelRequest(
    string SessionId,
    string TaskId,
    string ModelAlias,
    SensitivityLevel ModelMaxSensitivity,
    string SystemPrompt,
    IReadOnlyList<CoreModelMessage> Messages,
    IReadOnlyList<ToolDescriptor> Tools);

public sealed record CoreModelUsage(
    int InputTokens,
    int OutputTokens);

public sealed record CoreModelResponse(
    string Text,
    IReadOnlyList<CoreToolCall> ToolCalls,
    CoreModelUsage Usage)
{
    // Worker R-18. A separate complete A2UI message, never extracted from assistant text.
    // A caller must explicitly validate and project it. Ordinary history is text only.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Baici { get; init; }
}

public sealed record AgentStreamDelta(
    string SessionId,
    string TaskId,
    long Sequence,
    string TextDelta,
    bool IsFinal = false);

public interface ICoreModelClient
{
    Task<CoreModelResponse> CompleteAsync(
        CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default);
}
