using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
// - Remote Streamable HTTP client uses SocketsHttpHandler { AllowAutoRedirect = false } strictly blocking 3xx redirects.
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
    bool Enabled = true);

public sealed record SetEnterpriseMcpToolEnabledRequest(bool Enabled);

public sealed record EnterpriseMcpHttpInvokeRequest(
    string EndpointUrl,
    string TenantId,
    string AccountId,
    long AuthGeneration,
    string SingleUseToken,
    string ToolName,
    string ArgumentsJson,
    string? TargetRef = null,
    string? ExpectedVersion = null,
    string? IdempotencyKey = null,
    string? DecisionId = null);

public sealed record EnterpriseMcpHttpResponse(
    bool Succeeded,
    int HttpStatusCode,
    string Output,
    string? RawSensitivityTag = null,
    IReadOnlyList<VerifiableObjectRef>? ObjectRefs = null,
    string? ErrorCode = null,
    bool RedirectBlocked = false,
    bool EnterpriseForbidden = false,
    bool VersionConflict = false,
    string? LatestObjectVersion = null,
    string? TargetRef = null)
{
    /// <summary>
    /// The request was attempted but no answer arrived. For a write this proves nothing about whether it happened.
    /// The text names no host: it can reach the employee and the model (R-8).
    /// </summary>
    public static EnterpriseMcpHttpResponse TransportFailure() =>
        new(Succeeded: false,
            HttpStatusCode: StatusCodes.Status502BadGateway,
            Output: "企业 MCP 端点调用失败：连接中断或超时，未收到结果。",
            ErrorCode: "ENTERPRISE_MCP_TRANSPORT_ERROR");
}

public interface IEnterpriseMcpHttpClient
{
    Task<EnterpriseMcpHttpResponse> InvokeAsync(
        EnterpriseMcpHttpInvokeRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// R-8 §1–§2, S-10, A-11, A-12: Remote Streamable HTTP client for enterprise MCP endpoints
/// with <see cref="SocketsHttpHandler.AllowAutoRedirect"/> strictly set to <c>false</c>.
/// </summary>
public sealed class HttpEnterpriseMcpClient : IEnterpriseMcpHttpClient, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public HttpEnterpriseMcpClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            ownsClient = false;
        }
        else
        {
            this.httpClient = new HttpClient(WorkerEndpointPolicy.CreateHandler())
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            ownsClient = true;
        }
    }

    public async Task<EnterpriseMcpHttpResponse> InvokeAsync(
        EnterpriseMcpHttpInvokeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var bodyJson = JsonSerializer.Serialize(new
        {
            toolName = request.ToolName,
            argumentsJson = request.ArgumentsJson,
            targetRef = request.TargetRef,
            expectedVersion = request.ExpectedVersion,
            idempotencyKey = request.IdempotencyKey,
            decisionId = request.DecisionId
        }, CoreDigest.Json);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, request.EndpointUrl)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.SingleUseToken);
        httpReq.Headers.TryAddWithoutValidation("X-Longe-Tenant-Id", request.TenantId);
        httpReq.Headers.TryAddWithoutValidation("X-Longe-Account-Id", request.AccountId);
        httpReq.Headers.TryAddWithoutValidation("X-Longe-Auth-Gen", request.AuthGeneration.ToString());

        HttpResponseMessage resp;
        try
        {
            resp = await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return EnterpriseMcpHttpResponse.TransportFailure();
        }

        using (resp)
        {
            var statusCode = (int)resp.StatusCode;

            // R-8 / A-11: Strictly reject 3xx redirects without ever following Location!
            if (statusCode is >= 300 and < 400)
            {
                return new EnterpriseMcpHttpResponse(
                    Succeeded: false,
                    HttpStatusCode: statusCode,
                    Output: "企业 MCP 端点返回了禁止的 3xx 重定向，已拦截（R-8）。",
                    ErrorCode: "REDIRECT_FORBIDDEN",
                    RedirectBlocked: true);
            }

            var rawBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // A-12 / R-8 §2: Propagate enterprise 403 Forbidden verbatim; NEVER retry or substitute service account!
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                var (errCode, errMsg) = ExtractErrorMessage(rawBody, "ENTERPRISE_FORBIDDEN", "企业侧拒绝该员工访问权限（403）。");
                return new EnterpriseMcpHttpResponse(
                    Succeeded: false,
                    HttpStatusCode: StatusCodes.Status403Forbidden,
                    Output: errMsg,
                    ErrorCode: errCode,
                    EnterpriseForbidden: true);
            }

            // A-11 / R-2 §4: Enterprise 409 VERSION_CONFLICT triggers voiding old card and re-issuing with currentVersion!
            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                var (errCode, errMsg, latestVersion, targetRef) = ExtractConflictDetails(rawBody);
                var isVersionConflict = string.Equals(errCode, "VERSION_CONFLICT", StringComparison.OrdinalIgnoreCase) ||
                                        !string.IsNullOrWhiteSpace(latestVersion);
                return new EnterpriseMcpHttpResponse(
                    Succeeded: false,
                    HttpStatusCode: StatusCodes.Status409Conflict,
                    Output: errMsg,
                    ErrorCode: isVersionConflict ? "VERSION_CONFLICT" : errCode,
                    VersionConflict: isVersionConflict,
                    LatestObjectVersion: latestVersion,
                    TargetRef: targetRef);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var (errCode, errMsg) = ExtractErrorMessage(rawBody, $"ENTERPRISE_HTTP_{statusCode}", $"企业 MCP 返回错误状态 {statusCode}。");
                return new EnterpriseMcpHttpResponse(
                    Succeeded: false,
                    HttpStatusCode: statusCode,
                    Output: errMsg,
                    ErrorCode: errCode);
            }

            return ParseSuccessBody(rawBody, statusCode);
        }
    }

    private static EnterpriseMcpHttpResponse ParseSuccessBody(string rawBody, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return new EnterpriseMcpHttpResponse(true, statusCode, string.Empty, RawSensitivityTag: null, ObjectRefs: []);

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new EnterpriseMcpHttpResponse(true, statusCode, rawBody, RawSensitivityTag: null, ObjectRefs: []);

            var root = doc.RootElement;
            var output = TryGetString(root, "output") ?? TryGetString(root, "result") ?? rawBody;
            var rawTag = TryGetString(root, "sensitivityTag") ?? TryGetString(root, "sensitivity");
            var targetRef = TryGetString(root, "targetRef");
            var currentVersion = TryGetString(root, "currentVersion") ?? TryGetString(root, "version");

            var objectRefs = new List<VerifiableObjectRef>();
            if (root.TryGetProperty("objectRefs", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array)
            {
                var deserialized = refsEl.Deserialize<VerifiableObjectRef[]>(CoreDigest.Json);
                if (deserialized is not null)
                    objectRefs.AddRange(deserialized);
            }

            return new EnterpriseMcpHttpResponse(
                Succeeded: true,
                HttpStatusCode: statusCode,
                Output: output,
                RawSensitivityTag: rawTag,
                ObjectRefs: objectRefs,
                LatestObjectVersion: currentVersion,
                TargetRef: targetRef);
        }
        catch (JsonException)
        {
            return new EnterpriseMcpHttpResponse(true, statusCode, rawBody, RawSensitivityTag: null, ObjectRefs: []);
        }
    }

    private static (string ErrorCode, string Message) ExtractErrorMessage(string rawBody, string fallbackCode, string fallbackMessage)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return (fallbackCode, fallbackMessage);

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var code = TryGetString(doc.RootElement, "errorCode") ?? TryGetString(doc.RootElement, "code") ?? fallbackCode;
                var msg = TryGetString(doc.RootElement, "message") ?? TryGetString(doc.RootElement, "error") ?? TryGetString(doc.RootElement, "output") ?? rawBody;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
            // Plain text response body
        }

        return (fallbackCode, rawBody);
    }

    private static (string ErrorCode, string Message, string? CurrentVersion, string? TargetRef) ExtractConflictDetails(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return ("VERSION_CONFLICT", "企业侧返回版本冲突（409）。", null, null);

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                var code = TryGetString(root, "errorCode") ?? "VERSION_CONFLICT";
                var msg = TryGetString(root, "message") ?? TryGetString(root, "output") ?? "目标对象版本已变更（VERSION_CONFLICT）。";
                var ver = TryGetString(root, "currentVersion") ?? TryGetString(root, "latestVersion") ?? TryGetString(root, "latestObjectVersion");
                var tref = TryGetString(root, "targetRef");
                return (code, msg, ver, tref);
            }
        }
        catch (JsonException)
        {
            // Ignore
        }

        return ("VERSION_CONFLICT", rawBody, null, null);
    }

    private static string? TryGetString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }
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
            UpdatedAtUtc: clock.GetUtcNow());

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
            ParametersSchemaJson: tool.IsWrite ? WriteParametersSchema(tool.RequiresExpectedVersion) : null);

    // R-2 §4: The arguments a confirmation card binds. Registration carries no further parameter schema.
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

        // R-9: Verify live account status & auth generation before dispatching read!
        var liveAccount = await store.GetAccountAsync(principal.TenantId, principal.AccountId, ct).ConfigureAwait(false);
        if (liveAccount is null ||
            !WorkerLifecyclePolicy.CanDispatch(
                new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained),
                principal.AuthGeneration,
                WorkerRuntimeOp.ToolRead))
        {
            return new EnterpriseReadInvocationResult(
                Succeeded: false,
                Output: "账号已被停用或代次已失效，拒绝调用企业工具（R-9）。",
                EffectiveSensitivity: currentWatermark,
                ObjectRefs: [],
                ErrorCode: "ACCOUNT_INACTIVE");
        }

        // Re-check live tool enabled state (R-4 §2).
        var liveTool = await GetToolAsync(tool.TenantId, tool.ToolName, ct).ConfigureAwait(false);
        if (liveTool is null || !liveTool.Enabled)
        {
            return new EnterpriseReadInvocationResult(
                Succeeded: false,
                Output: $"企业工具 {tool.ToolName} 已停用（R-4）。",
                EffectiveSensitivity: currentWatermark,
                ObjectRefs: [],
                ErrorCode: "TOOL_DISABLED");
        }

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
            return new EnterpriseReadInvocationResult(
                Succeeded: false,
                Output: exchange.ErrorMessage ?? "需重新登录后继续",
                EffectiveSensitivity: currentWatermark,
                ObjectRefs: [],
                ErrorCode: exchange.ErrorCode ?? "REAUTH_REQUIRED",
                ReauthRequired: exchange.ReauthRequired || exchange.ErrorCode == "REAUTH_REQUIRED");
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

        EnterpriseMcpHttpResponse resp;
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
                lease.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            return new EnterpriseReadInvocationResult(
                Succeeded: false,
                Output: $"企业工具 {liveTool.ToolName} 调用已因实时策略收紧（{lease.CancellationReason}）立即中止（R-4）。",
                EffectiveSensitivity: currentWatermark,
                ObjectRefs: [],
                ErrorCode: lease.CancellationReason);
        }

        // R-7 §2, A-11: Missing or unrecognized sensitivity tag fails closed to SensitivityLevel.Secret!
        var effectiveSensitivity = resp.Succeeded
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
            return new EnterpriseMcpHttpResponse(false, StatusCodes.Status403Forbidden, "写入类工具不能由例行直接调用（R-2）。", ErrorCode: "PRECHECK_TOOL_IS_WRITE");

        var response = await httpClient.InvokeAsync(
            new EnterpriseMcpHttpInvokeRequest(
                EndpointUrl: tool.EndpointUrl,
                TenantId: account.TenantId,
                AccountId: account.AccountId,
                AuthGeneration: account.AuthGeneration,
                SingleUseToken: singleUseToken,
                ToolName: tool.ToolName,
                ArgumentsJson: "{}"),
            ct).ConfigureAwait(false);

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
    /// Dispatches an approved enterprise MCP write HTTP request carrying expectedVersion, idempotencyKey, and decisionId.
    /// </summary>
    internal Task<EnterpriseMcpHttpResponse> DispatchApprovedWriteAsync(
        WorkerEnterpriseMcpToolRecord tool,
        WorkerDecisionRecord decision,
        string singleUseToken,
        CancellationToken ct) =>
        httpClient.InvokeAsync(
            new EnterpriseMcpHttpInvokeRequest(
                EndpointUrl: tool.EndpointUrl,
                TenantId: decision.TenantId,
                AccountId: decision.AccountId,
                AuthGeneration: decision.AuthGeneration,
                SingleUseToken: singleUseToken,
                ToolName: tool.ToolName,
                ArgumentsJson: decision.PayloadJson,
                TargetRef: decision.TargetRef,
                ExpectedVersion: decision.ExpectedVersion,
                IdempotencyKey: decision.IdempotencyKey,
                DecisionId: decision.DecisionId),
            ct);
}
