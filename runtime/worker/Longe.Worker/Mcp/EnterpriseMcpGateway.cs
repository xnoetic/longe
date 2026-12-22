using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Mcp;

// F-4, D-88, R-2 §3–§4, R-4 §2, R-7 §2, R-8 §2, S-10, A-11, A-12.
// Enterprise controlled MCP gateway:
// - Registration enforces mandatory defaultSensitivity AND write (idempotencyKey + expectedVersion|noVersionApplicable) contract.
// - Calls standard MCP servers over Streamable HTTP (McpClientSession); what such a server must implement for writes,
//   sensitivity and version conflicts is the contract in docs/longe-worker.md 6.2.
// - Exchanges a fresh single-use enterprise token per invocation (never caches, never falls back to service account).
// - Propagates enterprise 403 verbatim and classifies missing/invalid sensitivity tags fail-closed to SensitivityLevel.Secret.

public sealed record RegisterEnterpriseMcpToolRequest(
    string ToolName,
    string EndpointUrl,
    string Description,
    bool IsWrite,
    SensitivityLevel? DefaultSensitivity,
    bool RequiresExpectedVersion = false,
    bool NoVersionApplicable = false,
    bool RequiresIdempotencyKey = false,
    bool Enabled = true,
    JsonElement? InputSchema = null);

public sealed record SetEnterpriseMcpToolEnabledRequest(bool Enabled);

public sealed record EnterpriseMcpHttpInvokeRequest(
    string EndpointUrl,
    string TenantId,
    string AccountId,
    long AuthGeneration,
    string SingleUseToken,
    string ToolName,
    string ArgumentsJson,
    EnterpriseWriteContract? Write = null);

/// <summary>R-2 §4: Sent beside the confirmed arguments of an approved write.</summary>
public sealed record EnterpriseWriteContract(
    string? TargetRef,
    string? ExpectedVersion,
    string IdempotencyKey,
    string DecisionId);

/// <summary>What an answer proves about the tool call.</summary>
public enum EnterpriseCallEffect
{
    /// <summary>Nothing: the call was sent and may or may not have run.</summary>
    Unknown,
    /// <summary>The call was never sent.</summary>
    NotSent,
    /// <summary>The server refused the call without running the tool.</summary>
    Rejected,
    /// <summary>The tool ran.</summary>
    Completed
}

public sealed record EnterpriseMcpHttpResponse(
    EnterpriseCallEffect Effect,
    int HttpStatusCode,
    string Output,
    string? RawSensitivityTag = null,
    IReadOnlyList<VerifiableObjectRef>? ObjectRefs = null,
    string? ErrorCode = null,
    bool HasToolOutput = false,
    bool RedirectBlocked = false,
    bool EnterpriseForbidden = false,
    bool VersionConflict = false,
    string? LatestObjectVersion = null,
    string? TargetRef = null)
{
    public const string SessionExpired = "ENTERPRISE_MCP_SESSION_EXPIRED";

    public bool Succeeded => Effect == EnterpriseCallEffect.Completed;
}

public interface IEnterpriseMcpHttpClient
{
    /// <summary>
    /// Runs one tool call in an MCP session of its own. <paramref name="beforeToolCall"/> runs after the handshake; when it
    /// returns false the call is not sent. For a write <paramref name="ct"/> cancels only the handshake: once sent, the
    /// answer is awaited (R-9 §3).
    /// </summary>
    Task<EnterpriseMcpHttpResponse> InvokeAsync(
        EnterpriseMcpHttpInvokeRequest request,
        Func<Task<bool>>? beforeToolCall = null,
        CancellationToken ct = default);
}

/// <summary>
/// R-8 §1–§2, S-10, A-11, A-12: Carries the Longe contract (docs/longe-worker.md 6.2) over a standard MCP session.
/// Never follows a redirect. Except for a 403 and the tool's own answer, texts written here name no host (R-8).
/// </summary>
public sealed class HttpEnterpriseMcpClient : IEnterpriseMcpHttpClient, IDisposable
{
    private const string WriteMetaKey = "io.github.xnoetic.longe/write";
    private const string ResultMetaKey = "io.github.xnoetic.longe/result";
    private static readonly McpClientLimits Limits = new(MaxResponseBytes: 4 * 1024 * 1024, RequestTimeout: TimeSpan.FromSeconds(30));

    private readonly HttpClient httpClient = new(WorkerEndpointPolicy.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<EnterpriseMcpHttpResponse> InvokeAsync(
        EnterpriseMcpHttpInvokeRequest request,
        Func<Task<bool>>? beforeToolCall = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        JsonElement arguments;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.ArgumentsJson) ? "{}" : request.ArgumentsJson);
            arguments = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            arguments = default;
        }
        if (arguments.ValueKind != JsonValueKind.Object)
            return new(EnterpriseCallEffect.Rejected, StatusCodes.Status400BadRequest, "错误：工具参数必须是 JSON 对象，未发出调用。", ErrorCode: "INVALID_TOOL_ARGUMENTS");

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {request.SingleUseToken}",
            ["X-Longe-Tenant-Id"] = request.TenantId,
            ["X-Longe-Account-Id"] = request.AccountId,
            ["X-Longe-Auth-Gen"] = request.AuthGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var sent = false;
        try
        {
            await using var session = await McpClientSession.ConnectAsync(httpClient, request.EndpointUrl, headers, Limits, ct).ConfigureAwait(false);
            if (beforeToolCall is not null && !await beforeToolCall().ConfigureAwait(false))
                return new(EnterpriseCallEffect.NotSent, StatusCodes.Status403Forbidden, "调用在发出前被取消。", ErrorCode: "TOOL_CALL_WITHHELD");

            sent = true;
            var result = await session.CallToolAsync(
                request.ToolName,
                arguments,
                request.Write is null ? null : new Dictionary<string, object> { [WriteMetaKey] = request.Write },
                isWrite: request.Write is not null,
                request.Write is null ? ct : CancellationToken.None).ConfigureAwait(false);
            return FromResult(result);
        }
        catch (McpException ex)
        {
            return FromFailure(ex, sent);
        }
        catch (InvalidOperationException)
        {
            // A string in the result that is not valid Unicode.
            return FromFailure(new McpException(McpFailure.InvalidResponse), sent);
        }
    }

    private static EnterpriseMcpHttpResponse FromResult(McpToolResult result)
    {
        var meta = result.Meta is { } all && all.TryGetProperty(ResultMetaKey, out var own) && own.ValueKind == JsonValueKind.Object ? own : default;
        var response = new EnterpriseMcpHttpResponse(
            EnterpriseCallEffect.Completed,
            StatusCodes.Status200OK,
            result.Text,
            RawSensitivityTag: Text(meta, "sensitivity"),
            ObjectRefs: ReadObjectRefs(meta),
            HasToolOutput: true,
            LatestObjectVersion: Text(meta, "currentVersion"),
            TargetRef: Text(meta, "targetRef"));
        if (!result.IsError)
            return response;

        // The tool says it failed, not whether it wrote. Only the contract's own statements prove that it did not.
        var errorCode = Text(meta, "errorCode");
        bool? executed = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("executed", out var e)
            ? e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;
        var conflict = errorCode == "VERSION_CONFLICT" && executed != true;
        var forbidden = errorCode == "FORBIDDEN" && executed != true;
        return response with
        {
            Effect = conflict || forbidden || executed == false ? EnterpriseCallEffect.Rejected : EnterpriseCallEffect.Unknown,
            HttpStatusCode = conflict ? StatusCodes.Status409Conflict : forbidden ? StatusCodes.Status403Forbidden : StatusCodes.Status422UnprocessableEntity,
            ErrorCode = forbidden ? "ENTERPRISE_FORBIDDEN" : errorCode ?? "ENTERPRISE_TOOL_ERROR",
            VersionConflict = conflict,
            EnterpriseForbidden = forbidden
        };
    }

    private static EnterpriseMcpHttpResponse FromFailure(McpException ex, bool sent)
    {
        const int badGateway = StatusCodes.Status502BadGateway;
        var noAnswer = sent ? EnterpriseCallEffect.Unknown : EnterpriseCallEffect.NotSent;
        switch (ex.Failure)
        {
            // A-12 / R-8 §2: The enterprise's own refusal, verbatim. Never retried, never replaced by a service account.
            case McpFailure.HttpStatus when ex.HttpStatus == StatusCodes.Status403Forbidden:
                return new(
                    EnterpriseCallEffect.Rejected,
                    StatusCodes.Status403Forbidden,
                    string.IsNullOrWhiteSpace(ex.ServerText) ? "企业侧拒绝该员工访问权限（403）。" : ex.ServerText,
                    ErrorCode: ex.ServerErrorCode ?? "ENTERPRISE_FORBIDDEN",
                    EnterpriseForbidden: true);

            // A 4xx refuses the request, except that a 408 leaves open how far it got.
            case McpFailure.HttpStatus:
                return new(
                    sent && ex.HttpStatus is >= 400 and < 500 and not StatusCodes.Status408RequestTimeout ? EnterpriseCallEffect.Rejected : noAnswer,
                    ex.HttpStatus ?? badGateway,
                    $"企业 MCP 返回错误状态 {ex.HttpStatus}。",
                    ErrorCode: $"ENTERPRISE_HTTP_{ex.HttpStatus}");

            // JSON-RPC 2.0: these four codes mean that the method never ran. Any other code proves nothing.
            case McpFailure.RpcError:
                return new(
                    sent && ex.RpcCode is -32700 or -32600 or -32601 or -32602 ? EnterpriseCallEffect.Rejected : noAnswer,
                    ex.RpcCode is -32602 ? StatusCodes.Status400BadRequest : badGateway,
                    ex.RpcCode is -32602 ? "企业 MCP 不接受这次调用的工具名或参数。" : $"企业 MCP 返回协议错误 {ex.RpcCode}。",
                    ErrorCode: "ENTERPRISE_MCP_RPC_ERROR");

            // R-8 / A-11: A redirect is refused, never followed. It does not say what the server did before answering.
            case McpFailure.Redirect:
                return new(noAnswer, badGateway, "企业 MCP 端点返回了禁止的 3xx 重定向，已拦截（R-8）。", ErrorCode: "REDIRECT_FORBIDDEN", RedirectBlocked: true);
            case McpFailure.SessionExpired:
                return new(noAnswer, badGateway, "企业 MCP 会话已失效。", ErrorCode: EnterpriseMcpHttpResponse.SessionExpired);
            case McpFailure.UnsupportedVersion:
                return new(noAnswer, badGateway, "企业 MCP 端点的协议版本不受支持。", ErrorCode: "ENTERPRISE_MCP_VERSION_UNSUPPORTED");
            case McpFailure.NoTools or McpFailure.InvalidResponse:
                return new(noAnswer, badGateway, "企业 MCP 端点的响应不符合 MCP 协议。", ErrorCode: "ENTERPRISE_MCP_INVALID_RESPONSE");
            case McpFailure.TooLarge:
                return new(noAnswer, badGateway, "企业 MCP 端点的响应超过上限，已丢弃。", ErrorCode: "ENTERPRISE_MCP_RESPONSE_TOO_LARGE");
            default:
                return new(noAnswer, badGateway, "企业 MCP 端点调用失败：连接中断或超时，未收到结果。", ErrorCode: "ENTERPRISE_MCP_TRANSPORT_ERROR");
        }
    }

    private static VerifiableObjectRef[] ReadObjectRefs(JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty("objectRefs", out var refs) || refs.ValueKind != JsonValueKind.Array)
            return [];
        try
        {
            return refs.Deserialize<VerifiableObjectRef[]>(CoreDigest.Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose() => httpClient.Dispose();
}

public sealed record EnterpriseReadInvocationResult(
    bool Succeeded,
    string Output,
    SensitivityLevel EffectiveSensitivity,
    IReadOnlyList<VerifiableObjectRef> ObjectRefs,
    string? ErrorCode = null,
    bool ReauthRequired = false,
    bool EnterpriseForbidden = false,
    bool RedirectBlocked = false);

public sealed class EnterpriseMcpGateway(
    IWorkerStore store,
    ITokenExchangeClient tokenExchangeClient,
    IEnterpriseMcpHttpClient httpClient,
    WorkerActiveCallRegistry activeCalls,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
    private readonly IEnterpriseMcpHttpClient httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// R-2 §4, R-7 §2, S-10, A-11: Registers or updates an enterprise controlled MCP tool.
    /// Rejects missing/invalid DefaultSensitivity and rejects write tools missing idempotencyKey
    /// or (expectedVersion | explicit noVersionApplicable) contract!
    /// </summary>
    public async Task<ServiceOutcome<WorkerEnterpriseMcpToolRecord>> RegisterOrUpdateToolAsync(
        string tenantId,
        RegisterEnterpriseMcpToolRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ToolName) || request.ToolName.Length > 128 || request.ToolName.Any(char.IsControl))
            return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_TOOL_NAME", "企业工具名称不能为空或含控制字符。");

        if (WorkerEndpointPolicy.Validate(request.EndpointUrl, out var endpointProblem) is null)
            return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_ENDPOINT_URL", endpointProblem);

        // R-7 §2, A-11: Every enterprise tool MUST declare a valid default sensitivity!
        if (!request.DefaultSensitivity.HasValue || !Enum.IsDefined(request.DefaultSensitivity.Value))
        {
            return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "DEFAULT_SENSITIVITY_REQUIRED",
                $"注册企业 MCP 工具 {request.ToolName} 必须显式声明合法默认密级 defaultSensitivity（R-7）。");
        }

        // R-2 §4, S-10, A-11: Every write tool MUST declare idempotencyKey AND (expectedVersion OR explicit noVersionApplicable)!
        if (request.IsWrite)
        {
            if (!request.RequiresIdempotencyKey)
            {
                return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(
                    StatusCodes.Status400BadRequest,
                    "WRITE_CONTRACT_REQUIRED",
                    $"写入类企业 MCP 工具 {request.ToolName} 必须声明 requiresIdempotencyKey=true（R-2）。");
            }

            if (!request.RequiresExpectedVersion && !request.NoVersionApplicable)
            {
                return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(
                    StatusCodes.Status400BadRequest,
                    "WRITE_CONTRACT_REQUIRED",
                    $"写入类企业 MCP 工具 {request.ToolName} 必须声明 requiresExpectedVersion=true 或显式声明 noVersionApplicable=true（R-2）。");
            }
        }

        // S-10: Optional parameter schema. It is what the model is told, not a check of the arguments.
        string? inputSchemaJson = null;
        if (request.InputSchema is { ValueKind: not JsonValueKind.Null } schema)
        {
            var valid = McpToolSchema.TryValidate(schema, out var problem);
            if (valid && request.IsWrite && request.RequiresExpectedVersion && !McpToolSchema.DeclaresExpectedVersion(schema))
                (valid, problem) = (false, "要求期望版本的写工具须在 properties 中声明字符串 expectedVersion（R-2）");
            if (!valid)
                return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_INPUT_SCHEMA", $"参数定义 inputSchema 不可用：{problem}。");
            inputSchemaJson = request.IsWrite && request.RequiresExpectedVersion ? McpToolSchema.RequireExpectedVersion(schema.GetRawText()) : schema.GetRawText();
        }

        var record = new WorkerEnterpriseMcpToolRecord(
            TenantId: tenantId,
            ToolName: request.ToolName.Trim(),
            EndpointUrl: request.EndpointUrl.Trim(),
            Description: string.IsNullOrWhiteSpace(request.Description) ? request.ToolName.Trim() : request.Description.Trim(),
            IsWrite: request.IsWrite,
            DefaultSensitivity: request.DefaultSensitivity.Value,
            RequiresExpectedVersion: request.RequiresExpectedVersion,
            NoVersionApplicable: request.NoVersionApplicable,
            RequiresIdempotencyKey: request.RequiresIdempotencyKey,
            Enabled: request.Enabled,
            UpdatedAtUtc: clock.GetUtcNow(),
            InputSchemaJson: inputSchemaJson);

        await store.UpsertEnterpriseMcpToolAsync(record, ct).ConfigureAwait(false);

        if (!record.Enabled)
            activeCalls.CancelByTool(tenantId, record.ToolName, "TOOL_DISABLED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "enterprise_mcp.tool.register",
            TargetRef: $"mcp_tool:{record.ToolName}",
            Outcome: record.Enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new
            {
                toolName = record.ToolName,
                isWrite = record.IsWrite,
                defaultSensitivity = record.DefaultSensitivity.ToString(),
                requiresExpectedVersion = record.RequiresExpectedVersion,
                noVersionApplicable = record.NoVersionApplicable,
                requiresIdempotencyKey = record.RequiresIdempotencyKey
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Ok(record);
    }

    public async Task<ServiceOutcome<WorkerEnterpriseMcpToolRecord>> SetToolEnabledAsync(
        string tenantId,
        string toolName,
        bool enabled,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var existing = await store.GetEnterpriseMcpToolAsync(tenantId, toolName, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Fail(StatusCodes.Status404NotFound, "TOOL_NOT_FOUND", $"企业工具 {toolName} 不存在。");

        var updated = existing with { Enabled = enabled, UpdatedAtUtc = clock.GetUtcNow() };
        await store.UpsertEnterpriseMcpToolAsync(updated, ct).ConfigureAwait(false);

        var cancelled = 0;
        if (!enabled)
            cancelled = activeCalls.CancelByTool(tenantId, toolName, "TOOL_DISABLED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: enabled ? "enterprise_mcp.tool.enable" : "enterprise_mcp.tool.disable",
            TargetRef: $"mcp_tool:{toolName}",
            Outcome: enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new { toolName, enabled, cancelledActiveCalls = cancelled }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerEnterpriseMcpToolRecord>.Ok(updated);
    }

    public Task<IReadOnlyList<WorkerEnterpriseMcpToolRecord>> ListToolsAsync(string tenantId, CancellationToken ct = default) =>
        store.ListEnterpriseMcpToolsAsync(tenantId, ct);

    public async Task<WorkerEnterpriseMcpToolRecord?> GetToolAsync(string tenantId, string toolName, CancellationToken ct = default) =>
        DisableIfEndpointRefused(await store.GetEnterpriseMcpToolAsync(tenantId, toolName, ct).ConfigureAwait(false));

    // R-8: A row stored before the endpoint rule existed counts as disabled; no token is ever sent to it.
    private static WorkerEnterpriseMcpToolRecord? DisableIfEndpointRefused(WorkerEnterpriseMcpToolRecord? tool) =>
        tool is { Enabled: true } && WorkerEndpointPolicy.Validate(tool.EndpointUrl, out _) is null ? tool with { Enabled = false } : tool;

    public static ToolDescriptor ToToolDescriptor(WorkerEnterpriseMcpToolRecord tool) =>
        new(
            Name: tool.ToolName,
            Description: tool.Description,
            IsWriteOrSideEffect: tool.IsWrite,
            DefaultSensitivity: tool.DefaultSensitivity,
            WriteContract: tool.IsWrite
                ? new ToolWriteContract(tool.RequiresExpectedVersion, tool.RequiresIdempotencyKey, tool.NoVersionApplicable)
                : null,
            IsExternalPersonalMcp: false,
            ParametersSchemaJson: tool.InputSchemaJson ?? (tool.IsWrite ? WriteParametersSchema(tool.RequiresExpectedVersion) : null));

    // R-2 §4: The arguments a confirmation card binds, for a write registered without an inputSchema.
    private static string WriteParametersSchema(bool requiresExpectedVersion) => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new Dictionary<string, object>
        {
            ["targetRef"] = new { type = "string" },
            ["expectedVersion"] = new { type = "string" }
        },
        required = requiresExpectedVersion ? new[] { "expectedVersion" } : []
    }, CoreDigest.Json);

    /// <summary>
    /// R-7 §2, R-8 §2, R-9, S-10, A-11, A-12: Invokes a read-only enterprise MCP tool via real-time
    /// single-use token exchange, fail-closed sensitivity classification, and strict 3xx/403 handling.
    /// </summary>
    public async Task<EnterpriseReadInvocationResult> InvokeReadAsync(
        WorkerPrincipal principal,
        WorkerEnterpriseMcpToolRecord tool,
        string argumentsJson,
        string sessionId,
        string taskId,
        SensitivityLevel currentWatermark,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(tool);

        EnterpriseReadInvocationResult Refused(string errorCode, string message, bool reauthRequired = false) =>
            new(Succeeded: false, Output: message, EffectiveSensitivity: currentWatermark, ObjectRefs: [], ErrorCode: errorCode, ReauthRequired: reauthRequired);

        // R-9, R-4 §2: The live account and tool.
        async Task<(WorkerEnterpriseMcpToolRecord? Tool, EnterpriseReadInvocationResult? Refusal)> CheckBoundaryAsync(CancellationToken checkCt)
        {
            var liveAccount = await store.GetAccountAsync(principal.TenantId, principal.AccountId, checkCt).ConfigureAwait(false);
            if (liveAccount is null ||
                !WorkerLifecyclePolicy.CanDispatch(
                    new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained),
                    principal.AuthGeneration,
                    WorkerRuntimeOp.ToolRead))
            {
                return (null, Refused("ACCOUNT_INACTIVE", "账号已被停用或代次已失效，拒绝调用企业工具（R-9）。"));
            }

            return await GetToolAsync(tool.TenantId, tool.ToolName, checkCt).ConfigureAwait(false) is { Enabled: true } live
                ? (live, null)
                : (null, Refused("TOOL_DISABLED", $"企业工具 {tool.ToolName} 已停用（R-4）。"));
        }

        WorkerEnterpriseMcpToolRecord liveTool;
        EnterpriseMcpHttpResponse resp;
        for (var attempt = 1; ; attempt++)
        {
            var boundary = await CheckBoundaryAsync(ct).ConfigureAwait(false);
            if (boundary.Refusal is not null)
                return boundary.Refusal;
            liveTool = boundary.Tool!;

            // R-8 §2: Real-time single-use enterprise token exchange on EVERY call!
            var exchange = await tokenExchangeClient.ExchangeAsync(
                new TokenExchangeRequest(
                    TenantId: principal.TenantId,
                    AccountId: principal.AccountId,
                    AuthGeneration: principal.AuthGeneration,
                    TargetTool: liveTool.ToolName,
                    Purpose: TokenExchangePurpose.Interactive,
                    RoutineId: null),
                ct).ConfigureAwait(false);

            if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
            {
                return Refused(
                    exchange.ErrorCode ?? "REAUTH_REQUIRED",
                    exchange.ErrorMessage ?? "需重新登录后继续",
                    exchange.ReauthRequired || exchange.ErrorCode == "REAUTH_REQUIRED");
            }

            using var lease = activeCalls.Register(
                new ActiveCallMetadata(
                    CallId: $"mcp_{Guid.NewGuid():N}",
                    TenantId: principal.TenantId,
                    AccountId: principal.AccountId,
                    SessionId: sessionId,
                    TaskId: taskId,
                    Kind: "enterprise_mcp_read",
                    ToolName: liveTool.ToolName,
                    CurrentWatermark: currentWatermark),
                ct);

            EnterpriseReadInvocationResult? refusal = null;
            try
            {
                resp = await httpClient.InvokeAsync(
                    new EnterpriseMcpHttpInvokeRequest(
                        EndpointUrl: liveTool.EndpointUrl,
                        TenantId: principal.TenantId,
                        AccountId: principal.AccountId,
                        AuthGeneration: principal.AuthGeneration,
                        SingleUseToken: exchange.SingleUseToken,
                        ToolName: liveTool.ToolName,
                        ArgumentsJson: argumentsJson),
                    async () => (refusal = (await CheckBoundaryAsync(lease.Token).ConfigureAwait(false)).Refusal) is null,
                    lease.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
            {
                return Refused(lease.CancellationReason, $"企业工具 {liveTool.ToolName} 调用已因实时策略收紧（{lease.CancellationReason}）立即中止（R-4）。");
            }
            if (refusal is not null)
                return refusal;

            // MCP: a lost session is replaced by a new one. Only a read may be sent again, once, with a token of its own.
            if (resp.ErrorCode != EnterpriseMcpHttpResponse.SessionExpired || attempt == 2)
                break;
        }

        // R-7 §2, A-11: Missing or unrecognized sensitivity tag fails closed to SensitivityLevel.Secret!
        // An error text written by the tool is tool output too.
        var effectiveSensitivity = resp.HasToolOutput
            ? WorkerTaintPolicy.ClassifyRawToolOutputTag(liveTool.DefaultSensitivity, resp.RawSensitivityTag)
            : currentWatermark;

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: principal.TenantId,
            ActorKind: "account",
            ActorId: principal.AccountId,
            Action: "enterprise_mcp.read",
            TargetRef: $"mcp_tool:{liveTool.ToolName}",
            Outcome: resp.Succeeded ? "ok" : (resp.ErrorCode ?? "error"),
            // R-10: Sanitized metadata only (zero raw business output).
            DetailsJson: JsonSerializer.Serialize(new
            {
                toolName = liveTool.ToolName,
                httpStatus = resp.HttpStatusCode,
                effectiveSensitivity = effectiveSensitivity.ToString(),
                objectRefCount = resp.ObjectRefs?.Count ?? 0,
                errorCode = resp.ErrorCode
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

        return new EnterpriseReadInvocationResult(
            Succeeded: resp.Succeeded,
            Output: resp.Output,
            EffectiveSensitivity: effectiveSensitivity,
            ObjectRefs: resp.ObjectRefs ?? [],
            ErrorCode: resp.ErrorCode,
            EnterpriseForbidden: resp.EnterpriseForbidden,
            RedirectBlocked: resp.RedirectBlocked);
    }

    /// <summary>
    /// R-2 §3, R-8 §2, R-11: Reads for a scheduled routine with its Purpose=routine single-use token.
    /// A write tool is refused here too, because no confirmation card backs this call.
    /// </summary>
    internal async Task<EnterpriseMcpHttpResponse> DispatchRoutineReadAsync(
        WorkerEnterpriseMcpToolRecord tool,
        AccountRecord account,
        string singleUseToken,
        CancellationToken ct)
    {
        if (tool.IsWrite)
            return new EnterpriseMcpHttpResponse(EnterpriseCallEffect.NotSent, StatusCodes.Status403Forbidden, "写入类工具不能由例行直接调用（R-2）。", ErrorCode: "PRECHECK_TOOL_IS_WRITE");

        var callId = $"mcp_{Guid.NewGuid():N}";
        using var lease = activeCalls.Register(
            new ActiveCallMetadata(callId, account.TenantId, account.AccountId, SessionId: callId, TaskId: callId, Kind: "enterprise_mcp_read", ToolName: tool.ToolName),
            ct);
        EnterpriseMcpHttpResponse response;
        try
        {
            response = await httpClient.InvokeAsync(
                new EnterpriseMcpHttpInvokeRequest(
                    EndpointUrl: tool.EndpointUrl,
                    TenantId: account.TenantId,
                    AccountId: account.AccountId,
                    AuthGeneration: account.AuthGeneration,
                    SingleUseToken: singleUseToken,
                    ToolName: tool.ToolName,
                    ArgumentsJson: "{}"),
                ct: lease.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is { } reason)
        {
            // R-4 §2: The tool was disabled or the account suspended meanwhile.
            response = new(EnterpriseCallEffect.Unknown, StatusCodes.Status403Forbidden, "调用已因实时策略收紧立即中止（R-4）。", ErrorCode: reason);
        }

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: account.TenantId,
            ActorKind: "account",
            ActorId: account.AccountId,
            Action: "enterprise_mcp.read",
            TargetRef: $"mcp_tool:{tool.ToolName}",
            Outcome: response.Succeeded ? "ok" : (response.ErrorCode ?? "error"),
            // R-10: Sanitized metadata only (zero raw business output).
            DetailsJson: JsonSerializer.Serialize(new
            {
                toolName = tool.ToolName,
                purpose = "routine",
                httpStatus = response.HttpStatusCode,
                errorCode = response.ErrorCode
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// Sends an approved write once: the confirmed payload as the tool's arguments, the write contract beside it.
    /// </summary>
    internal Task<EnterpriseMcpHttpResponse> DispatchApprovedWriteAsync(
        WorkerEnterpriseMcpToolRecord tool,
        WorkerDecisionRecord decision,
        string singleUseToken,
        Func<Task<bool>> beforeToolCall,
        CancellationToken handshakeCt) =>
        httpClient.InvokeAsync(
            new EnterpriseMcpHttpInvokeRequest(
                EndpointUrl: tool.EndpointUrl,
                TenantId: decision.TenantId,
                AccountId: decision.AccountId,
                AuthGeneration: decision.AuthGeneration,
                SingleUseToken: singleUseToken,
                ToolName: tool.ToolName,
                ArgumentsJson: decision.PayloadJson,
                Write: new EnterpriseWriteContract(decision.TargetRef, decision.ExpectedVersion, decision.IdempotencyKey, decision.DecisionId)),
            beforeToolCall,
            handshakeCt);
}
