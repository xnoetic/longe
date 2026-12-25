using System.Text.Json;

namespace Longe.Agent.Core.Ports;

// D-87, D-88, R-2, R-7, R-8, R-12. Port 5: Tool Registry & Execution Gateway Port.
// Enforces write-tool registration contracts (mandatory idempotency key + expected version or explicit versionless flag),
// fail-closed sensitivity tagging, external personal MCP taint blocking, SHA-256/version-bound confirmation cards,
// and D-87 structured error self-healing hooks.

public sealed record ToolWriteContract(
    bool RequiresExpectedVersion,
    bool RequiresIdempotencyKey,
    bool VersionlessExplicitlyDeclared = false);

public sealed record ToolDescriptor(
    string Name,
    string Description,
    bool IsWriteOrSideEffect,
    SensitivityLevel DefaultSensitivity,
    ToolWriteContract? WriteContract,
    bool IsExternalPersonalMcp,
    string? ParametersSchemaJson = null);

public sealed record ConfirmationCardProposal(
    string CardId,
    string SessionId,
    string ToolName,
    string TargetRef,
    string? ExpectedVersion,
    string PayloadJson,
    string PayloadSha256,
    string IdempotencyKey);

public sealed record ConfirmationDecision(
    string CardId,
    bool Approved,
    string SubmittedPayloadSha256,
    string? ExpectedVersion = null,
    string? Reason = null);

public sealed record ToolExecutionRequest(
    AgentPartitionKey Partition,
    string SessionId,
    string TaskId,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    SensitivityLevel CurrentSessionWatermark,
    ConfirmationDecision? ApprovedConfirmation = null,
    ConfirmationCardProposal? PendingCard = null,
    string? ExpectedVersion = null,
    string? IdempotencyKey = null);

public sealed record ToolExecutionResult(
    bool Succeeded,
    string Output,
    SensitivityLevel EffectiveSensitivity,
    IReadOnlyList<VerifiableObjectRef> ObjectRefs,
    string? ErrorCode = null,
    bool RequiresConfirmation = false,
    ConfirmationCardProposal? ConfirmationCard = null,
    bool VersionConflict = false,
    string? LatestObjectVersion = null,
    bool SelfHealingEligible = false);

public sealed record RawToolInvocationOutput(
    bool Succeeded,
    string Output,
    string? RawSensitivityTag = null,
    IReadOnlyList<VerifiableObjectRef>? ObjectRefs = null,
    string? ErrorCode = null,
    bool VersionConflict = false,
    string? LatestObjectVersion = null,
    string? TargetRef = null,
    string? CurrentObjectVersion = null,
    bool SelfHealingEligible = false);

/// <summary>
/// Port 5a: Pluggable tool provider (enterprise MCP, personal MCP, or desktop ProjectTools adapter).
/// </summary>
public interface IToolProvider
{
    string ProviderId { get; }
    IReadOnlyList<ToolDescriptor> DescribeTools();
    Task<RawToolInvocationOutput> InvokeRawAsync(ToolExecutionRequest request, CancellationToken ct = default);
}

/// <summary>
/// Port 5b: Tool registry and governed execution gateway.
/// </summary>
public interface IToolGatewayPort
{
    void RegisterProvider(IToolProvider provider);
    IReadOnlyList<ToolDescriptor> ListTools(SensitivityLevel currentSessionWatermark);
    ToolDescriptor? FindTool(string toolName);
    Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default);
}

/// <summary>
/// Default governed implementation of <see cref="IToolGatewayPort"/> enforcing R-2, R-7, R-12, and D-87.
/// </summary>
public sealed class DefaultToolGateway : IToolGatewayPort
{
    private readonly Dictionary<string, (ToolDescriptor Descriptor, IToolProvider Provider)> tools =
        new(StringComparer.Ordinal);
    private readonly object sync = new();

    public void RegisterProvider(IToolProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var descriptors = provider.DescribeTools();

        lock (sync)
        {
            foreach (var descriptor in descriptors)
            {
                ValidateDescriptor(descriptor);
                if (tools.ContainsKey(descriptor.Name))
                    throw new AgentCoreException("DUPLICATE_TOOL", $"工具名冲突：{descriptor.Name}。");
            }

            foreach (var descriptor in descriptors)
                tools[descriptor.Name] = (descriptor, provider);
        }
    }

    public IReadOnlyList<ToolDescriptor> ListTools(SensitivityLevel currentSessionWatermark)
    {
        lock (sync)
        {
            // R-7 / R-12: External personal MCP tools are withheld once session watermark exceeds Public.
            return tools.Values
                .Select(entry => entry.Descriptor)
                .Where(d => !(d.IsExternalPersonalMcp && currentSessionWatermark > SensitivityLevel.Public))
                .OrderBy(d => d.Name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public ToolDescriptor? FindTool(string toolName)
    {
        lock (sync)
            return tools.TryGetValue(toolName, out var entry) ? entry.Descriptor : null;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        (ToolDescriptor Descriptor, IToolProvider Provider) entry;
        string[] availableNames;
        lock (sync)
        {
            if (!tools.TryGetValue(request.ToolName, out entry))
            {
                availableNames = tools.Keys.Order(StringComparer.Ordinal).ToArray();
                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: $"错误：工具 {request.ToolName} 当前不可用。当前可用工具：{string.Join("、", availableNames)}。",
                    EffectiveSensitivity: request.CurrentSessionWatermark,
                    ObjectRefs: [],
                    ErrorCode: "UNKNOWN_TOOL",
                    SelfHealingEligible: true);
            }
        }

        var (descriptor, provider) = entry;

        // R-7 / R-12: Block external personal MCP when session has ingested sensitive data.
        if (descriptor.IsExternalPersonalMcp && request.CurrentSessionWatermark > SensitivityLevel.Public)
        {
            return new ToolExecutionResult(
                Succeeded: false,
                Output: "错误：当前会话已包含敏感数据，禁止向外部个人 MCP 外发（R-7）。",
                EffectiveSensitivity: request.CurrentSessionWatermark,
                ObjectRefs: [],
                ErrorCode: "TAINT_BLOCKED");
        }

        // D-87: Validate arguments form a JSON object; malformed JSON returns a structured self-healing message.
        string? extractedTargetRef = null;
        string? extractedExpectedVersion = request.ExpectedVersion;
        try
        {
            using var doc = JsonDocument.Parse(request.ArgumentsJson, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowDuplicateProperties = false
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return InvalidArgumentsResult(request.ToolName, "参数必须是 JSON 对象。", request.CurrentSessionWatermark);
            }

            if (doc.RootElement.TryGetProperty("targetRef", out var targetProp) &&
                targetProp.ValueKind == JsonValueKind.String)
                extractedTargetRef = targetProp.GetString();
            else if (doc.RootElement.TryGetProperty("targetId", out var targetIdProp) &&
                targetIdProp.ValueKind == JsonValueKind.String)
                extractedTargetRef = targetIdProp.GetString();

            if (string.IsNullOrEmpty(extractedExpectedVersion) &&
                doc.RootElement.TryGetProperty("expectedVersion", out var verProp) &&
                verProp.ValueKind == JsonValueKind.String)
                extractedExpectedVersion = verProp.GetString();
        }
        catch (JsonException ex)
        {
            return InvalidArgumentsResult(request.ToolName, ex.Message, request.CurrentSessionWatermark);
        }

        var payloadSha256 = CoreDigest.CanonicalJsonSha256(request.ArgumentsJson);
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey!
            : CoreDigest.ObjectSha256(
                new ToolIdempotencyPayload(request.SessionId, request.TaskId, request.ToolCallId, request.ToolName, payloadSha256),
                AgentCoreJsonContext.Strict.ToolIdempotencyPayload)[..32];

        // R-2: Write / side-effect tools must pause behind a confirmation card bound to version & payload SHA-256.
        if (descriptor.IsWriteOrSideEffect)
        {
            // R-2.4: A tool that declares RequiresExpectedVersion must never issue an unversioned card or execute
            // unversioned; a missing expectedVersion is fed back as a D-87 self-healing argument error.
            if (descriptor.WriteContract?.RequiresExpectedVersion == true && string.IsNullOrEmpty(extractedExpectedVersion))
            {
                return InvalidArgumentsResult(
                    request.ToolName,
                    "该写入工具要求提供 expectedVersion（目标对象当前版本）。",
                    request.CurrentSessionWatermark);
            }

            if (request.ApprovedConfirmation is null)
            {
                var card = BuildConfirmationCard(
                    request.SessionId,
                    request.TaskId,
                    request.ToolCallId,
                    descriptor.Name,
                    extractedTargetRef ?? descriptor.Name,
                    extractedExpectedVersion,
                    request.ArgumentsJson,
                    payloadSha256,
                    idempotencyKey);

                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: string.Empty,
                    EffectiveSensitivity: descriptor.DefaultSensitivity,
                    ObjectRefs: [],
                    ErrorCode: "CONFIRMATION_REQUIRED",
                    RequiresConfirmation: true,
                    ConfirmationCard: card);
            }

            var decision = request.ApprovedConfirmation;
            if (!decision.Approved)
            {
                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: "用户拒绝了本次写操作确认卡，未执行任何写入。",
                    EffectiveSensitivity: request.CurrentSessionWatermark,
                    ObjectRefs: [],
                    ErrorCode: "DECISION_REJECTED");
            }

            // R-2: The approved card must be the one bound to this exact session and tool.
            if (request.PendingCard is null ||
                !string.Equals(decision.CardId, request.PendingCard.CardId, StringComparison.Ordinal) ||
                !string.Equals(request.PendingCard.ToolName, request.ToolName, StringComparison.Ordinal) ||
                !string.Equals(request.PendingCard.SessionId, request.SessionId, StringComparison.Ordinal))
            {
                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: "确认卡标识不匹配或已失效，已拒绝执行。",
                    EffectiveSensitivity: request.CurrentSessionWatermark,
                    ObjectRefs: [],
                    ErrorCode: "CONFIRMATION_STALE");
            }

            // R-2: Payload SHA-256 tampering check — modified payload must never execute under an old approval.
            if (!string.Equals(decision.SubmittedPayloadSha256, payloadSha256, StringComparison.Ordinal) ||
                !string.Equals(request.PendingCard.PayloadSha256, payloadSha256, StringComparison.Ordinal))
            {
                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: "写操作载荷哈希与确认卡绑定哈希不一致，已拒绝执行（R-2）。",
                    EffectiveSensitivity: request.CurrentSessionWatermark,
                    ObjectRefs: [],
                    ErrorCode: "PAYLOAD_HASH_MISMATCH");
            }

            if (descriptor.WriteContract?.RequiresExpectedVersion == true &&
                !string.Equals(decision.ExpectedVersion ?? request.PendingCard.ExpectedVersion, request.PendingCard.ExpectedVersion, StringComparison.Ordinal))
            {
                return new ToolExecutionResult(
                    Succeeded: false,
                    Output: "期望对象版本与确认卡绑定版本不一致，已拒绝执行（R-2）。",
                    EffectiveSensitivity: request.CurrentSessionWatermark,
                    ObjectRefs: [],
                    ErrorCode: "VERSION_MISMATCH");
            }
        }

        var effectiveRequest = request with
        {
            ExpectedVersion = request.PendingCard?.ExpectedVersion ?? extractedExpectedVersion,
            IdempotencyKey = request.PendingCard?.IdempotencyKey ?? idempotencyKey
        };

        var raw = await provider.InvokeRawAsync(effectiveRequest, ct).ConfigureAwait(false);

        // R-7: Fail-closed sensitivity resolution — missing or invalid tag elevates to SensitivityLevel.Secret.
        var effectiveSensitivity = SensitivityPolicy.ParseFailClosed(raw.RawSensitivityTag, descriptor.DefaultSensitivity);
        var objectRefs = raw.ObjectRefs ?? [];

        // R-2.4: Enterprise version conflict invalidates the old card and re-issues a fresh confirmation card.
        if (raw.VersionConflict && descriptor.IsWriteOrSideEffect)
        {
            var freshIdempotency = CoreDigest.ObjectSha256(
                new ToolRetryIdempotencyPayload(
                    request.SessionId, request.TaskId, request.ToolCallId, request.ToolName,
                    payloadSha256, raw.LatestObjectVersion ?? "conflict-retry"),
                AgentCoreJsonContext.Strict.ToolRetryIdempotencyPayload)[..32];

            var freshCard = BuildConfirmationCard(
                request.SessionId,
                request.TaskId,
                request.ToolCallId,
                descriptor.Name,
                raw.TargetRef ?? request.PendingCard?.TargetRef ?? extractedTargetRef ?? descriptor.Name,
                raw.LatestObjectVersion,
                request.ArgumentsJson,
                payloadSha256,
                freshIdempotency);

            return new ToolExecutionResult(
                Succeeded: false,
                Output: raw.Output,
                EffectiveSensitivity: effectiveSensitivity,
                ObjectRefs: objectRefs,
                ErrorCode: "VERSION_CONFLICT",
                RequiresConfirmation: true,
                ConfirmationCard: freshCard,
                VersionConflict: true,
                LatestObjectVersion: raw.LatestObjectVersion);
        }

        var selfHeal = !raw.Succeeded && (raw.SelfHealingEligible ||
            raw.ErrorCode is "INVALID_TOOL_ARGUMENTS" or "BAD_INPUT" or "TOOL_VALIDATION_ERROR");

        return new ToolExecutionResult(
            Succeeded: raw.Succeeded,
            Output: raw.Output,
            EffectiveSensitivity: effectiveSensitivity,
            ObjectRefs: objectRefs,
            ErrorCode: raw.ErrorCode,
            RequiresConfirmation: false,
            ConfirmationCard: null,
            VersionConflict: raw.VersionConflict,
            LatestObjectVersion: raw.LatestObjectVersion,
            SelfHealingEligible: selfHeal);
    }

    public static void ValidateDescriptor(ToolDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Name) || descriptor.Name.Length > 128 || descriptor.Name.Any(char.IsControl))
            throw new AgentCoreException("INVALID_TOOL_NAME", "工具名不能为空或含控制字符。");
        if (!Enum.IsDefined(descriptor.DefaultSensitivity))
            throw new AgentCoreException("INVALID_TOOL_SENSITIVITY", $"工具 {descriptor.Name} 缺少合法默认密级（R-7）。");

        if (descriptor.IsWriteOrSideEffect)
        {
            // R-2.4: Write / side-effect tools must declare a write contract with mandatory idempotencyKey
            // and either expectedVersion or explicit versionless declaration.
            if (descriptor.WriteContract is null || !descriptor.WriteContract.RequiresIdempotencyKey)
            {
                throw new AgentCoreException(
                    "INVALID_WRITE_TOOL_CONTRACT",
                    $"写入类工具 {descriptor.Name} 必须声明 WriteContract 且 RequiresIdempotencyKey=true（R-2）。");
            }

            if (!descriptor.WriteContract.RequiresExpectedVersion && !descriptor.WriteContract.VersionlessExplicitlyDeclared)
            {
                throw new AgentCoreException(
                    "INVALID_WRITE_TOOL_CONTRACT",
                    $"写入类工具 {descriptor.Name} 必须声明 RequiresExpectedVersion=true 或显式标明无版本动作（R-2）。");
            }
        }
    }

    private static ToolExecutionResult InvalidArgumentsResult(string toolName, string detail, SensitivityLevel watermark) =>
        new(
            Succeeded: false,
            Output: $"错误：工具 {toolName} 参数无效：{detail} 请修正后重新调用。",
            EffectiveSensitivity: watermark,
            ObjectRefs: [],
            ErrorCode: "INVALID_TOOL_ARGUMENTS",
            SelfHealingEligible: true);

    private static ConfirmationCardProposal BuildConfirmationCard(
        string sessionId,
        string taskId,
        string toolCallId,
        string toolName,
        string targetRef,
        string? expectedVersion,
        string payloadJson,
        string payloadSha256,
        string idempotencyKey)
    {
        var cardId = CoreDigest.ObjectSha256(
            new CardIdPayload(sessionId, taskId, toolCallId, toolName, targetRef, expectedVersion, payloadSha256, idempotencyKey),
            AgentCoreJsonContext.Strict.CardIdPayload)[..32];

        return new ConfirmationCardProposal(
            CardId: cardId,
            SessionId: sessionId,
            ToolName: toolName,
            TargetRef: targetRef,
            ExpectedVersion: expectedVersion,
            PayloadJson: payloadJson,
            PayloadSha256: payloadSha256,
            IdempotencyKey: idempotencyKey);
    }
}
