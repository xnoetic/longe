using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Mcp;

// F-5, D-88, D-90 Q5 Option A, R-4 §2, R-7, R-8, R-12, S-13, A-17, A-13b.
// Employee Self-Service Personal MCP Gateway:
// - Strictly governed by tenant `personalMcpEnabled` switch; turning OFF immediately cancels active calls.
// - Rejects `stdio` / command / args (`STDIO_FORBIDDEN`) and non-http(s) schemes.
// - Stores credentials write-only in EnvelopeSecretVault with (TenantId, AccountId, "personal-mcp:" + serverId) AAD.
// - Enforces WorkerTaintPolicy.CanEgress(..., isExternalPersonalMcp: true) deterministically blocking any call
//   when session watermark > Public.
// - Uses SocketsHttpHandler { AllowAutoRedirect = false, ConnectCallback = ... } resolving DNS via IDnsResolver,
//   validating EVERY resolved IP with PersonalMcpIpPolicy.EvaluateResolvedIp AT ACTUAL CONNECT TIME,
//   and opening the TCP Socket directly to the validated IP (immune to DNS Rebinding!).

public sealed record SetPersonalMcpPolicyRequest(bool Enabled);

internal static class PersonalMcpResponseLimits
{
    // R-12: Cap untrusted personal MCP response bodies so a hostile endpoint cannot exhaust Worker memory.
    public const int MaxResponseBodyBytes = 1024 * 1024;
}

public sealed record AddPersonalMcpExceptionRequest(
    string Domain,
    int Port,
    string AllowedCidr);

public sealed record RegisterPersonalMcpServerRequest(
    string Name,
    string Transport,
    string EndpointUrl,
    string? Credential = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null);

public sealed record InvokePersonalMcpRequest(
    string ToolName,
    string? ArgumentsJson = null,
    string? SessionId = null);

public sealed record PersonalMcpServerView(
    string ServerId,
    string TenantId,
    string AccountId,
    string Name,
    string Transport,
    string EndpointUrl,
    bool CredentialConfigured,
    bool Enabled,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record PersonalMcpInvokeResult(
    bool Succeeded,
    int HttpStatusCode,
    string ServerId,
    string ToolName,
    string Output,
    bool UntrustedExternalData,
    string? ErrorCode = null);

public sealed class PersonalMcpGateway(
    IWorkerStore store,
    EnvelopeSecretVault secretVault,
    WorkerActiveCallRegistry activeCalls,
    IDnsResolver dnsResolver,
    ITcpSocketConnector socketConnector,
    TimeProvider? timeProvider = null)
{
    public const string SecretSlotPrefix = "personal-mcp:";

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly EnvelopeSecretVault secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly IDnsResolver dnsResolver = dnsResolver ?? throw new ArgumentNullException(nameof(dnsResolver));
    private readonly ITcpSocketConnector socketConnector = socketConnector ?? throw new ArgumentNullException(nameof(socketConnector));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    // --- Admin Controls (R-4 §2, R-12, D-90 Q5 A, A-17) ---

    public async Task<object> GetPolicyAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = await store.EnsureTenantAsync(tenantId, false, ct).ConfigureAwait(false);
        return new
        {
            tenantId = tenant.TenantId,
            personalMcpEnabled = tenant.PersonalMcpEnabled,
            configRevision = tenant.ConfigRevision,
            updatedAtUtc = tenant.UpdatedAtUtc
        };
    }

    public async Task<object> SetPolicyAsync(
        string tenantId,
        bool enabled,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var tenant = await store.SetPersonalMcpEnabledAsync(tenantId, enabled, ct).ConfigureAwait(false);
        var cancelled = 0;
        if (!enabled)
            cancelled = activeCalls.CancelByPersonalMcp(tenantId, "PERSONAL_MCP_DISABLED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "policy.personal_mcp.set",
            TargetRef: $"tenant:{tenantId}",
            Outcome: enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new { enabled, cancelledActiveCalls = cancelled, configRevision = tenant.ConfigRevision }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return new
        {
            tenantId = tenant.TenantId,
            personalMcpEnabled = tenant.PersonalMcpEnabled,
            cancelledActiveCalls = cancelled,
            configRevision = tenant.ConfigRevision,
            updatedAtUtc = tenant.UpdatedAtUtc
        };
    }

    public Task<IReadOnlyList<PersonalMcpExceptionRecord>> ListExceptionsAsync(string tenantId, CancellationToken ct = default) =>
        store.ListPersonalMcpExceptionsAsync(tenantId, ct);

    public async Task<ServiceOutcome<PersonalMcpExceptionRecord>> AddExceptionAsync(
        string tenantId,
        AddPersonalMcpExceptionRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var check = PersonalMcpIpPolicy.ValidateAdminException(request.Domain, request.Port, request.AllowedCidr);
        if (!check.Valid)
        {
            return ServiceOutcome<PersonalMcpExceptionRecord>.Fail(
                StatusCodes.Status400BadRequest,
                check.ErrorCode ?? "FORBIDDEN_RESERVED_CIDR",
                check.ErrorMessage ?? "网段例外校验失败（R-12）。");
        }

        var record = new PersonalMcpExceptionRecord(
            ExceptionId: $"pmx_{Guid.NewGuid():N}"[..24],
            TenantId: tenantId,
            Domain: check.NormalizedDomain!,
            Port: request.Port,
            AllowedCidr: check.NormalizedCidr!,
            CreatedAtUtc: clock.GetUtcNow());

        await store.AddPersonalMcpExceptionAsync(record, ct).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "personal_mcp.exception.add",
            TargetRef: $"exception:{record.Domain}:{record.Port}",
            Outcome: "added",
            DetailsJson: JsonSerializer.Serialize(new { record.ExceptionId, record.Domain, record.Port, record.AllowedCidr }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<PersonalMcpExceptionRecord>.Ok(record, StatusCodes.Status201Created);
    }

    public async Task<ServiceOutcome<object>> DeleteExceptionAsync(
        string tenantId,
        string exceptionId,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var deleted = await store.DeletePersonalMcpExceptionAsync(tenantId, exceptionId, ct).ConfigureAwait(false);
        if (!deleted)
            return ServiceOutcome<object>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "网段例外不存在。");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "personal_mcp.exception.delete",
            TargetRef: $"exception:{exceptionId}",
            Outcome: "deleted",
            DetailsJson: JsonSerializer.Serialize(new { exceptionId }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<object>.Ok(new { deleted = true, exceptionId });
    }

    // --- Employee Owner CRUD (R-8, R-12, S-13, A-17) ---

    public async Task<ServiceOutcome<PersonalMcpServerView>> RegisterServerAsync(
        AuthenticatedDataPrincipal principal,
        RegisterPersonalMcpServerRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        if (!tenant.PersonalMcpEnabled)
        {
            return ServiceOutcome<PersonalMcpServerView>.Fail(
                StatusCodes.Status403Forbidden,
                "PERSONAL_MCP_DISABLED",
                "管理员未开启员工自配个人 MCP 总开关（R-12）。");
        }

        // R-12 / A-17: Strictly forbid stdio or any host command/args execution!
        var transport = (request.Transport ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(transport, "stdio", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(request.Command) ||
            (request.Args is { Count: > 0 }))
        {
            return ServiceOutcome<PersonalMcpServerView>.Fail(
                StatusCodes.Status400BadRequest,
                "STDIO_FORBIDDEN",
                "员工自配 MCP 严禁配置 stdio 或宿主机命令/参数，仅支持远程 streamable_http / sse（R-12）。");
        }

        if (transport is not ("streamable_http" or "sse"))
        {
            return ServiceOutcome<PersonalMcpServerView>.Fail(
                StatusCodes.Status400BadRequest,
                "UNSUPPORTED_TRANSPORT",
                "员工自配 MCP 仅允许 streamable_http 或 sse 传输协议（R-12）。");
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128)
            return ServiceOutcome<PersonalMcpServerView>.Fail(StatusCodes.Status400BadRequest, "INVALID_NAME", "服务名称不能为空且不超过 128 字符。");

        if (string.IsNullOrWhiteSpace(request.EndpointUrl) ||
            !Uri.TryCreate(request.EndpointUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ServiceOutcome<PersonalMcpServerView>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_SCHEME",
                "员工自配 MCP 仅允许 https 或 http 远程端点地址（R-12）。");
        }

        // R-12, D-90 Q5 A, A-17: Pre-validate host + DNS-resolved IPs at registration time too!
        var exceptions = await store.ListPersonalMcpExceptionsAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
        var preCheck = await ValidateHostAndResolvedIpsAsync(uri.Host, uri.Port, exceptions, ct).ConfigureAwait(false);
        if (!preCheck.Allowed)
        {
            return ServiceOutcome<PersonalMcpServerView>.Fail(
                preCheck.StatusCode,
                preCheck.ErrorCode!,
                preCheck.ErrorMessage!);
        }

        var serverId = $"pmcp_{Guid.NewGuid():N}"[..24];
        var secretSlot = string.Empty;
        if (!string.IsNullOrWhiteSpace(request.Credential))
        {
            secretSlot = $"{SecretSlotPrefix}{serverId}";
            var scope = new SecretScope(principal.Principal.TenantId, principal.Principal.AccountId, secretSlot);
            await secretVault.SetSecretAsync(scope, CoreDigest.Utf8.GetBytes(request.Credential), ct).ConfigureAwait(false);
        }

        var now = clock.GetUtcNow();
        var record = new PersonalMcpServerRecord(
            ServerId: serverId,
            TenantId: principal.Principal.TenantId,
            AccountId: principal.Principal.AccountId,
            Name: request.Name.Trim(),
            Transport: transport,
            EndpointUrl: uri.ToString(),
            SecretSlot: secretSlot,
            Enabled: true,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        await store.UpsertPersonalMcpServerAsync(record, ct).ConfigureAwait(false);
        return ServiceOutcome<PersonalMcpServerView>.Ok(ToView(record), StatusCodes.Status201Created);
    }

    public async Task<IReadOnlyList<PersonalMcpServerView>> ListServersAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var list = await store.ListPersonalMcpServersForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            ct).ConfigureAwait(false);
        return list.Select(ToView).ToArray();
    }

    public async Task<ServiceOutcome<object>> DeleteServerAsync(
        AuthenticatedDataPrincipal principal,
        string serverId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var existing = await store.GetPersonalMcpServerByIdAsync(serverId, ct).ConfigureAwait(false);
        if (existing is null ||
            !string.Equals(existing.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(existing.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return ServiceOutcome<object>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "个人 MCP 服务不存在。");
        }

        activeCalls.CancelByPersonalMcpServer(existing.TenantId, existing.AccountId, existing.ServerId, "PERSONAL_MCP_DELETED");
        await store.DeletePersonalMcpServerAsync(existing.ServerId, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(existing.SecretSlot))
        {
            await secretVault.DeleteSecretAsync(
                new SecretScope(existing.TenantId, existing.AccountId, existing.SecretSlot),
                ct).ConfigureAwait(false);
        }

        return ServiceOutcome<object>.Ok(new { deleted = true, serverId = existing.ServerId });
    }

    // --- Runtime Invocation with Connect-Time IP Verification & Taint Gate (R-7, R-8, R-12, A-17) ---

    public async Task<ServiceOutcome<PersonalMcpInvokeResult>> InvokeAsync(
        AuthenticatedDataPrincipal principal,
        string serverId,
        InvokePersonalMcpRequest request,
        SensitivityLevel? explicitWatermark = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        // R-9: Verify live account status & AuthGeneration.
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        if (liveAccount is null ||
            !WorkerLifecyclePolicy.CanDispatch(
                new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained),
                principal.Principal.AuthGeneration,
                WorkerRuntimeOp.ToolRead))
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(
                StatusCodes.Status401Unauthorized,
                "ACCOUNT_INACTIVE",
                "账号已停用或离职，禁止调用个人 MCP（R-9）。");
        }

        // R-4 §2 / R-12 / A-17: Live global personalMcpEnabled switch check!
        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        if (!tenant.PersonalMcpEnabled)
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(
                StatusCodes.Status403Forbidden,
                "PERSONAL_MCP_DISABLED",
                "管理员已关闭员工自配个人 MCP 总开关（R-4、R-12）。");
        }

        var server = await store.GetPersonalMcpServerByIdAsync(serverId, ct).ConfigureAwait(false);
        if (server is null ||
            !string.Equals(server.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(server.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "个人 MCP 服务不存在。");
        }

        if (!server.Enabled)
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(StatusCodes.Status403Forbidden, "PERSONAL_MCP_SERVER_DISABLED", "该个人 MCP 服务已停用。");
        }

        // R-7 / R-12 / A-17: Resolve session sensitivity watermark and enforce WorkerTaintPolicy.CanEgress!
        var effectiveWatermark = explicitWatermark ?? SensitivityLevel.Public;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            var session = await store.GetSessionByIdAsync(request.SessionId, ct).ConfigureAwait(false);
            if (session is null ||
                !string.Equals(session.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
                !string.Equals(session.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
            {
                return ServiceOutcome<PersonalMcpInvokeResult>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "关联会话不存在。");
            }

            effectiveWatermark = WorkerTaintPolicy.MaxLevel(effectiveWatermark, session.WatermarkLevel);
        }

        if (!WorkerTaintPolicy.CanEgress(effectiveWatermark, SensitivityLevel.Public, isExternalPersonalMcp: true))
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(
                StatusCodes.Status403Forbidden,
                "EGRESS_WATERMARK_BLOCKED",
                $"当前会话敏感水位为 {effectiveWatermark}，已确定性阻断向员工自配外部 MCP 外发（R-7、R-12）。");
        }

        if (string.IsNullOrWhiteSpace(request.ToolName))
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(StatusCodes.Status400BadRequest, "INVALID_TOOL_NAME", "工具名称不能为空。");

        using var lease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: $"pmcp_call_{Guid.NewGuid():N}",
                TenantId: principal.Principal.TenantId,
                AccountId: principal.Principal.AccountId,
                SessionId: request.SessionId ?? server.ServerId,
                TaskId: $"pmcp_{Guid.NewGuid():N}"[..16],
                Kind: "personal_mcp",
                ProviderId: server.ServerId,
                SecretSlot: string.IsNullOrWhiteSpace(server.SecretSlot) ? null : server.SecretSlot,
                SecretOwnerAccountId: string.IsNullOrWhiteSpace(server.SecretSlot) ? null : principal.Principal.AccountId,
                ToolName: request.ToolName,
                CurrentWatermark: effectiveWatermark),
            ct);

        try
        {
            PersonalMcpInvokeResult result;
            if (!string.IsNullOrWhiteSpace(server.SecretSlot))
            {
                var scope = new SecretScope(principal.Principal.TenantId, principal.Principal.AccountId, server.SecretSlot);
                result = await secretVault.UseSecretWithCancellationAsync(
                    scope,
                    (credential, secretCt) => ExecuteHttpCallAsync(server, request, credential, secretCt),
                    lease.Token).ConfigureAwait(false);
            }
            else
            {
                result = await ExecuteHttpCallAsync(server, request, credential: null, lease.Token).ConfigureAwait(false);
            }

            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: principal.Principal.TenantId,
                ActorKind: "account",
                ActorId: principal.Principal.AccountId,
                Action: "personal_mcp.invoke",
                TargetRef: $"personal_mcp:{server.ServerId}/{request.ToolName}",
                Outcome: result.Succeeded ? "ok" : (result.ErrorCode ?? "error"),
                DetailsJson: JsonSerializer.Serialize(new
                {
                    serverId = server.ServerId,
                    toolName = request.ToolName,
                    httpStatus = result.HttpStatusCode,
                    untrustedExternalData = result.UntrustedExternalData,
                    errorCode = result.ErrorCode
                }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                var status = result.ErrorCode switch
                {
                    "SSRF_RESERVED_ADDRESS_FORBIDDEN" or "SSRF_PRIVATE_ADDRESS_BLOCKED" or "PERSONAL_MCP_DISABLED" => StatusCodes.Status403Forbidden,
                    "REDIRECT_FORBIDDEN" => StatusCodes.Status502BadGateway,
                    _ => result.HttpStatusCode >= 400 ? result.HttpStatusCode : StatusCodes.Status502BadGateway
                };
                return ServiceOutcome<PersonalMcpInvokeResult>.Fail(status, result.ErrorCode ?? "PERSONAL_MCP_FAILED", result.Output);
            }

            return ServiceOutcome<PersonalMcpInvokeResult>.Ok(result);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(
                StatusCodes.Status403Forbidden,
                lease.CancellationReason,
                $"在途个人 MCP 调用已因策略变更（{lease.CancellationReason}）立即中止（R-4、R-12）。");
        }
        catch (AgentCoreException ex) when (ex.Code is "SSRF_RESERVED_ADDRESS_FORBIDDEN" or "SSRF_PRIVATE_ADDRESS_BLOCKED" or "SSRF_DNS_EMPTY")
        {
            return ServiceOutcome<PersonalMcpInvokeResult>.Fail(StatusCodes.Status403Forbidden, ex.Code, ex.Message);
        }
    }

    private async Task<PersonalMcpInvokeResult> ExecuteHttpCallAsync(
        PersonalMcpServerRecord server,
        InvokePersonalMcpRequest request,
        string? credential,
        CancellationToken ct)
    {
        // R-12, D-90 Q5 A, A-17: Build dedicated SocketsHttpHandler with AllowAutoRedirect = false
        // AND ConnectCallback validating EVERY DNS-resolved IP against LIVE exceptions AT CONNECT TIME!
        // UseProxy = false / Proxy = null: with a system proxy (HTTP(S)_PROXY or HttpClient.DefaultProxy) the
        // ConnectCallback would see the PROXY's host instead of the target, so the IP check would validate the
        // wrong address (public proxy -> SSRF bypass; loopback proxy -> feature broken). Personal MCP egress must
        // always dial the validated target IP directly (R-12, A-17).
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, connectCt) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                // Re-read LIVE tenant exceptions at connect time (R-4 §2, R-12)!
                var liveExceptions = await store.ListPersonalMcpExceptionsAsync(server.TenantId, connectCt).ConfigureAwait(false);
                var addresses = await dnsResolver.ResolveAsync(host, connectCt).ConfigureAwait(false);
                if (addresses is null || addresses.Length == 0)
                    throw new AgentCoreException("SSRF_DNS_EMPTY", $"无法解析目标主机 {host}。");

                // Validate EVERY resolved IP address — fail closed if ANY resolved IP violates policy!
                foreach (var addr in addresses)
                {
                    var decision = PersonalMcpIpPolicy.EvaluateResolvedIp(host, port, addr, liveExceptions);
                    if (decision == IpPolicyDecision.DeniedReserved)
                    {
                        throw new AgentCoreException(
                            "SSRF_RESERVED_ADDRESS_FORBIDDEN",
                            $"建连复核拦截：主机 {host}:{port} 解析至永久禁止地址 {addr}（回环/链路本地/云元数据，R-12、D-90 Q5）。");
                    }
                    if (decision == IpPolicyDecision.DeniedPrivateNoException)
                    {
                        throw new AgentCoreException(
                            "SSRF_PRIVATE_ADDRESS_BLOCKED",
                            $"建连复核拦截：主机 {host}:{port} 解析至未获管理员网段例外的内网地址 {addr}（R-12、D-90 Q5）。");
                    }
                }

                // Dial directly to the validated canonical IP — OS NEVER re-resolves DNS (DNS Rebinding immune!).
                var validatedIp = PersonalMcpIpPolicy.UnwrapAddress(addresses[0]);
                return await socketConnector.ConnectAsync(validatedIp, port, connectCt).ConfigureAwait(false);
            }
        };

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        var payload = JsonSerializer.Serialize(new
        {
            toolName = request.ToolName,
            argumentsJson = string.IsNullOrWhiteSpace(request.ArgumentsJson) ? "{}" : request.ArgumentsJson
        }, CoreDigest.Json);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(credential))
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);

        HttpResponseMessage resp;
        try
        {
            resp = await client.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AgentCoreException ace)
        {
            throw ace;
        }
        catch (AgentCoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PersonalMcpInvokeResult(
                Succeeded: false,
                HttpStatusCode: StatusCodes.Status502BadGateway,
                ServerId: server.ServerId,
                ToolName: request.ToolName,
                Output: $"个人 MCP 端点调用失败：{ex.Message}",
                UntrustedExternalData: true,
                ErrorCode: "PERSONAL_MCP_TRANSPORT_ERROR");
        }

        using (resp)
        {
            var statusCode = (int)resp.StatusCode;

            // R-12 / A-17: Strictly block 3xx redirects!
            if (statusCode is >= 300 and < 400)
            {
                return new PersonalMcpInvokeResult(
                    Succeeded: false,
                    HttpStatusCode: statusCode,
                    ServerId: server.ServerId,
                    ToolName: request.ToolName,
                    Output: "个人 MCP 端点返回禁止的 3xx 重定向，已拦截（R-12）。",
                    UntrustedExternalData: true,
                    ErrorCode: "REDIRECT_FORBIDDEN");
            }

            // R-12: Bounded read — never buffer more than MaxResponseBodyBytes of untrusted external data.
            var rawBody = await ReadBoundedBodyAsync(resp.Content, PersonalMcpResponseLimits.MaxResponseBodyBytes, ct).ConfigureAwait(false);
            if (rawBody is null)
            {
                return new PersonalMcpInvokeResult(
                    Succeeded: false,
                    HttpStatusCode: StatusCodes.Status502BadGateway,
                    ServerId: server.ServerId,
                    ToolName: request.ToolName,
                    Output: $"个人 MCP 响应超过 {PersonalMcpResponseLimits.MaxResponseBodyBytes} 字节上限，已丢弃（R-12）。",
                    UntrustedExternalData: true,
                    ErrorCode: "PERSONAL_MCP_RESPONSE_TOO_LARGE");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new PersonalMcpInvokeResult(
                    Succeeded: false,
                    HttpStatusCode: statusCode,
                    ServerId: server.ServerId,
                    ToolName: request.ToolName,
                    Output: string.IsNullOrWhiteSpace(rawBody)
                        ? $"个人 MCP 返回 HTTP {statusCode}"
                        : WrapUntrustedExternal(server.Name, request.ToolName, rawBody),
                    UntrustedExternalData: true,
                    ErrorCode: $"PERSONAL_MCP_HTTP_{statusCode}");
            }

            // R-12: Tag ALL external personal MCP outputs explicitly as untrusted external data!
            var taggedOutput = WrapUntrustedExternal(server.Name, request.ToolName, rawBody);
            return new PersonalMcpInvokeResult(
                Succeeded: true,
                HttpStatusCode: statusCode,
                ServerId: server.ServerId,
                ToolName: request.ToolName,
                Output: taggedOutput,
                UntrustedExternalData: true);
        }
    }

    // R-12: Untrusted wrapper. server name, tool name and body are carried as JSON string fields, serialized with
    // JavaScriptEncoder.Default so '<', '>' and '&' become \u003C / \u003E / \u0026: neither a hostile server name
    // nor a hostile response body can close </untrusted_external_mcp> and inject text outside the wrapper.
    private static readonly JsonSerializerOptions UntrustedWrapperJson = new()
    {
        Encoder = JavaScriptEncoder.Default
    };

    internal static string WrapUntrustedExternal(string? serverName, string? toolName, string body)
    {
        var inner = JsonSerializer.Serialize(new
        {
            server = serverName ?? string.Empty,
            tool = toolName ?? string.Empty,
            body
        }, UntrustedWrapperJson);
        return $"<untrusted_external_mcp>\n{inner}\n</untrusted_external_mcp>";
    }

    private static async Task<string?> ReadBoundedBodyAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private async Task<(bool Allowed, int StatusCode, string? ErrorCode, string? ErrorMessage)> ValidateHostAndResolvedIpsAsync(
        string host,
        int port,
        IReadOnlyList<PersonalMcpExceptionRecord> exceptions,
        CancellationToken ct)
    {
        if (PersonalMcpIpPolicy.IsForbiddenHostname(host))
        {
            return (false, StatusCodes.Status400BadRequest, "SSRF_RESERVED_ADDRESS_FORBIDDEN",
                $"禁止注册回环或云元数据地址：{host}（R-12、D-90 Q5）。");
        }

        System.Net.IPAddress[] addresses;
        try
        {
            addresses = await dnsResolver.ResolveAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (false, StatusCodes.Status400BadRequest, "SSRF_DNS_RESOLUTION_FAILED",
                $"域名 {host} 解析失败：{ex.Message}");
        }

        if (addresses.Length == 0)
        {
            return (false, StatusCodes.Status400BadRequest, "SSRF_DNS_EMPTY",
                $"域名 {host} 未解析到任何 IP 地址。");
        }

        foreach (var ip in addresses)
        {
            var eval = PersonalMcpIpPolicy.EvaluateResolvedIp(host, port, ip, exceptions);
            if (eval == IpPolicyDecision.DeniedReserved)
            {
                return (false, StatusCodes.Status400BadRequest, "SSRF_RESERVED_ADDRESS_FORBIDDEN",
                    $"禁止注册解析至回环、链路本地或云元数据地址的个人 MCP：{ip}（R-12、D-90 Q5）。");
            }
            if (eval == IpPolicyDecision.DeniedPrivateNoException)
            {
                return (false, StatusCodes.Status403Forbidden, "SSRF_PRIVATE_ADDRESS_BLOCKED",
                    $"内网地址 {ip} 默认阻断，须由管理员按 (域名={host}, 端口={port}, 网段) 开具例外（R-12、D-90 Q5）。");
            }
        }

        return (true, StatusCodes.Status200OK, null, null);
    }

    private static PersonalMcpServerView ToView(PersonalMcpServerRecord r) =>
        new(
            ServerId: r.ServerId,
            TenantId: r.TenantId,
            AccountId: r.AccountId,
            Name: r.Name,
            Transport: r.Transport,
            EndpointUrl: r.EndpointUrl,
            CredentialConfigured: !string.IsNullOrWhiteSpace(r.SecretSlot),
            Enabled: r.Enabled,
            CreatedAtUtc: r.CreatedAtUtc,
            UpdatedAtUtc: r.UpdatedAtUtc);
}
