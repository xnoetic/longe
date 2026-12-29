using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Byok;

// F-5, D-88, R-4 §2, R-7, R-8, R-12, S-13, A-17, A-13b.
// Optional Employee BYOK (Bring Your Own Key) service:
// - Governed by tenant_byok_policies (enabled + per-account sliding-window rate limit separate from enterprise quota).
// - Owner-only registration; API key stored strictly write-only in EnvelopeSecretVault with (TenantId, AccountId, "byok:" + keyId) AAD.
// - PERMANENTLY pinned to EgressTrustLevel.ExternalByok / SensitivityLevel.Public (NEVER elevatable!).
// - Deterministically blocked by WorkerTaintPolicy.CanEgress whenever session watermark > Public
//   (both mid-turn after ingesting enterprise sensitive data AND on any subsequent turn).
// - Calls go to the endpoint the deployment mapped to the chosen template, with the employee's own key and model name
//   (S-13). A template without a mapping is refused; the enterprise channel is never used as a substitute.

public sealed record SetByokPolicyRequest(
    bool Enabled,
    int MaxRequestsPerMinutePerAccount = 20);

public sealed record RegisterByokModelRequest(
    string ProviderTemplate,
    string ModelName,
    string ApiKey,
    EgressTrustLevel? RequestedEgressTrustLevel = null);

public sealed record PersonalByokModelView(
    string KeyId,
    string AliasId,
    string TenantId,
    string AccountId,
    string ProviderTemplate,
    string ModelName,
    EgressTrustLevel EgressTrustLevel,
    SensitivityLevel MaxSensitivity,
    bool KeyConfigured,
    bool Enabled,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed class WorkerByokService(
    IWorkerStore store,
    EnvelopeSecretVault secretVault,
    IRoutedModelClient modelClient,
    WorkerModelOptions modelOptions,
    WorkerActiveCallRegistry activeCalls,
    TimeProvider? timeProvider = null)
{
    public const string AliasPrefix = "byok:";
    public const string SecretSlotPrefix = "byok:";
    public const string TemplateNotConfiguredCode = "BYOK_TEMPLATE_NOT_CONFIGURED";
    public const int DefaultByokEffectiveMaxInputBytes = 64 * 1024;

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly EnvelopeSecretVault secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));
    private readonly IRoutedModelClient modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
    private readonly WorkerModelOptions modelOptions = modelOptions ?? throw new ArgumentNullException(nameof(modelOptions));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> accountRateWindows = new(StringComparer.Ordinal);

    // --- Admin Policy ---

    public Task<TenantByokPolicyRecord> GetPolicyAsync(string tenantId, CancellationToken ct = default) =>
        store.GetOrDefaultTenantByokPolicyAsync(tenantId, ct);

    public async Task<ServiceOutcome<TenantByokPolicyRecord>> SetPolicyAsync(
        string tenantId,
        SetByokPolicyRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxRequestsPerMinutePerAccount <= 0)
        {
            return ServiceOutcome<TenantByokPolicyRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_BYOK_RATE_LIMIT",
                "每人每分钟 BYOK 限频必须大于 0。");
        }

        var record = new TenantByokPolicyRecord(
            TenantId: tenantId,
            Enabled: request.Enabled,
            MaxRequestsPerMinutePerAccount: request.MaxRequestsPerMinutePerAccount,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertTenantByokPolicyAsync(record, ct).ConfigureAwait(false);

        var cancelled = 0;
        if (!record.Enabled)
            cancelled = activeCalls.CancelByByok(tenantId, "BYOK_DISABLED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "policy.byok.set",
            TargetRef: $"tenant:{tenantId}",
            Outcome: record.Enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new
            {
                enabled = record.Enabled,
                maxRequestsPerMinutePerAccount = record.MaxRequestsPerMinutePerAccount,
                cancelledActiveCalls = cancelled
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<TenantByokPolicyRecord>.Ok(record);
    }

    // --- Owner CRUD (R-8, R-12, S-13, A-17) ---

    public async Task<ServiceOutcome<PersonalByokModelView>> RegisterAsync(
        AuthenticatedDataPrincipal principal,
        RegisterByokModelRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        var policy = await store.GetOrDefaultTenantByokPolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
        if (!policy.Enabled)
        {
            return ServiceOutcome<PersonalByokModelView>.Fail(
                StatusCodes.Status403Forbidden,
                "BYOK_DISABLED",
                "管理员未开启员工个人 BYOK 开关（R-12）。");
        }

        // R-7 / R-12: BYOK is PERMANENTLY pinned to ExternalByok / Public — cannot be elevated!
        if (request.RequestedEgressTrustLevel.HasValue && request.RequestedEgressTrustLevel.Value != EgressTrustLevel.ExternalByok)
        {
            return ServiceOutcome<PersonalByokModelView>.Fail(
                StatusCodes.Status400BadRequest,
                "BYOK_TRUST_PINNED_PUBLIC",
                "员工个人 BYOK 永久锁定为最低出域档位（ExternalByok / Public），禁止拔高（R-7、R-12）。");
        }

        if (string.IsNullOrWhiteSpace(request.ProviderTemplate) || request.ProviderTemplate.Length > 64)
            return ServiceOutcome<PersonalByokModelView>.Fail(StatusCodes.Status400BadRequest, "INVALID_PROVIDER_TEMPLATE", "提供方模板不能为空。");
        if (!modelOptions.ByokTemplates.ContainsKey(request.ProviderTemplate.Trim()))
            return ServiceOutcome<PersonalByokModelView>.Fail(StatusCodes.Status400BadRequest, TemplateNotConfiguredCode, "企业未开放该提供方，无法登记个人密钥。");
        if (string.IsNullOrWhiteSpace(request.ModelName) || request.ModelName.Length > 128)
            return ServiceOutcome<PersonalByokModelView>.Fail(StatusCodes.Status400BadRequest, "INVALID_MODEL_NAME", "模型名不能为空。");
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return ServiceOutcome<PersonalByokModelView>.Fail(StatusCodes.Status400BadRequest, "EMPTY_API_KEY", "BYOK API 密钥不能为空。");

        var keyId = $"byok_{Guid.NewGuid():N}"[..24];
        var secretSlot = $"{SecretSlotPrefix}{keyId}";
        var scope = new SecretScope(principal.Principal.TenantId, principal.Principal.AccountId, secretSlot);
        await secretVault.SetSecretAsync(scope, CoreDigest.Utf8.GetBytes(request.ApiKey), ct).ConfigureAwait(false);

        var now = clock.GetUtcNow();
        var record = new PersonalByokModelRecord(
            KeyId: keyId,
            TenantId: principal.Principal.TenantId,
            AccountId: principal.Principal.AccountId,
            ProviderTemplate: request.ProviderTemplate.Trim(),
            ModelName: request.ModelName.Trim(),
            SecretSlot: secretSlot,
            Enabled: true,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        await store.CreatePersonalByokModelAsync(record, ct).ConfigureAwait(false);
        return ServiceOutcome<PersonalByokModelView>.Ok(ToView(record), StatusCodes.Status201Created);
    }

    public async Task<IReadOnlyList<PersonalByokModelView>> ListForAccountAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var list = await store.ListPersonalByokModelsForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            ct).ConfigureAwait(false);
        return list.Select(ToView).ToArray();
    }

    public async Task<ServiceOutcome<object>> DeleteAsync(
        AuthenticatedDataPrincipal principal,
        string keyId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var existing = await store.GetPersonalByokModelByIdAsync(keyId, ct).ConfigureAwait(false);
        if (existing is null ||
            !string.Equals(existing.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(existing.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return ServiceOutcome<object>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "个人 BYOK 密钥不存在。");
        }

        await store.DeletePersonalByokModelAsync(existing.KeyId, ct).ConfigureAwait(false);
        await secretVault.DeleteSecretAsync(
            new SecretScope(existing.TenantId, existing.AccountId, existing.SecretSlot),
            ct).ConfigureAwait(false);

        return ServiceOutcome<object>.Ok(new { deleted = true, keyId = existing.KeyId });
    }

    // --- Runtime Resolution & Guarded Execution (R-7, R-8, R-12, A-17) ---

    public static bool IsByokAlias(string? modelAlias) =>
        !string.IsNullOrWhiteSpace(modelAlias) &&
        modelAlias.StartsWith(AliasPrefix, StringComparison.Ordinal);

    public async Task<ResolvedModelAlias?> ResolveByokAliasForAccountAsync(
        AuthenticatedDataPrincipal principal,
        string modelAlias,
        CancellationToken ct = default)
    {
        if (!IsByokAlias(modelAlias))
            return null;

        var policy = await store.GetOrDefaultTenantByokPolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
        if (!policy.Enabled)
            return null;

        var keyId = modelAlias[AliasPrefix.Length..];
        var record = await store.GetPersonalByokModelByIdAsync(keyId, ct).ConfigureAwait(false);
        if (record is null ||
            !record.Enabled ||
            !string.Equals(record.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(record.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return null;
        }

        // Permanently pinned to EgressTrustLevel.ExternalByok / SensitivityLevel.Public!
        var source = new ModelAliasSource(
            ProviderId: $"byok:{record.ProviderTemplate}",
            ModelId: record.ModelName,
            EgressTrust: EgressTrustLevel.ExternalByok,
            EffectiveMaxInputBytes: DefaultByokEffectiveMaxInputBytes,
            Enabled: true);

        return new ResolvedModelAlias(
            AliasId: $"{AliasPrefix}{record.KeyId}",
            DisplayName: $"BYOK · {record.ModelName}（仅公开）",
            EffectiveMaxSensitivity: SensitivityLevel.Public,
            EffectiveMaxInputBytes: DefaultByokEffectiveMaxInputBytes,
            Sources: [source])
        {
            UsableSourceTrust = new Dictionary<string, EgressTrustLevel>(StringComparer.Ordinal) { [record.KeyId] = EgressTrustLevel.ExternalByok }
        };
    }

    public async Task<RoutedModelCallResult> CompleteWithByokAsync(
        AuthenticatedDataPrincipal principal,
        string modelAlias,
        string sessionId,
        string taskId,
        SensitivityLevel turnWatermark,
        string systemPrompt,
        IReadOnlyList<CoreModelMessage> messages,
        IReadOnlyList<ToolDescriptor> tools,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default,
        Func<CancellationToken, Task<bool>>? allowRetry = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!IsByokAlias(modelAlias))
            throw new AgentCoreException("UNKNOWN_MODEL_ALIAS", $"无效的 BYOK 模型别名：{modelAlias}。");

        // Live account check (R-9)
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        if (liveAccount is null ||
            !WorkerLifecyclePolicy.CanDispatch(
                new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained),
                principal.Principal.AuthGeneration,
                WorkerRuntimeOp.ModelCall))
        {
            throw new AgentCoreException("ACCOUNT_INACTIVE", "账号已停用或离职，禁止调用 BYOK（R-9）。");
        }

        // Live BYOK policy check (R-4 §2, R-12)
        var policy = await store.GetOrDefaultTenantByokPolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
        if (!policy.Enabled)
            throw new AgentCoreException("BYOK_DISABLED", "管理员已关闭员工个人 BYOK 开关（R-4、R-12）。");

        var keyId = modelAlias[AliasPrefix.Length..];
        var record = await store.GetPersonalByokModelByIdAsync(keyId, ct).ConfigureAwait(false);
        if (record is null ||
            !record.Enabled ||
            !string.Equals(record.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(record.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            throw new AgentCoreException("BYOK_NOT_FOUND", "个人 BYOK 模型不存在或无权使用。");
        }

        // R-7 / R-12 / A-17: Permanently pinned to Public — deterministically block any sensitive watermark!
        if (!WorkerTaintPolicy.CanEgress(turnWatermark, SensitivityLevel.Public, isExternalPersonalMcp: false))
        {
            throw new AgentCoreException(
                "EGRESS_WATERMARK_BLOCKED",
                $"当前会话敏感水位为 {turnWatermark}，员工个人 BYOK 永久限定为 Public 级，已确定性阻断外发（R-7、R-12）。");
        }

        if (!modelOptions.ByokTemplates.TryGetValue(record.ProviderTemplate, out var endpoint))
            throw new AgentCoreException(TemplateNotConfiguredCode, "企业未开放该个人密钥的提供方，未发出请求。");

        // Per-account sliding-window rate limit (1 minute) separate from enterprise quota!
        if (!TryAcquireRateLimitToken(principal.Principal.TenantId, principal.Principal.AccountId, policy.MaxRequestsPerMinutePerAccount))
        {
            throw new AgentCoreException(
                "BYOK_RATE_LIMITED",
                $"员工个人 BYOK 触发每分钟限频上限（{policy.MaxRequestsPerMinutePerAccount} 次/分，与企业配额隔离）。");
        }

        using var lease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: $"byok_call_{Guid.NewGuid():N}",
                TenantId: principal.Principal.TenantId,
                AccountId: principal.Principal.AccountId,
                SessionId: sessionId,
                TaskId: taskId,
                Kind: "personal_byok",
                ProviderId: $"byok:{record.ProviderTemplate}",
                SourceId: record.KeyId,
                SecretSlot: record.SecretSlot,
                SecretOwnerAccountId: principal.Principal.AccountId,
                CurrentWatermark: turnWatermark),
            ct);

        // A switch-off landing before the registration above could not cancel this call, so look once more.
        if (!(await store.GetOrDefaultTenantByokPolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false)).Enabled)
            throw new AgentCoreException("BYOK_DISABLED", "管理员已关闭员工个人 BYOK 开关（R-4、R-12）。");

        var execInfo = new ModelSourceExecutionInfo(
            TenantId: principal.Principal.TenantId,
            AliasId: modelAlias,
            ProviderId: $"byok:{record.ProviderTemplate}",
            SourceId: record.KeyId,
            ModelName: record.ModelName,
            EgressTrustLevel: EgressTrustLevel.ExternalByok,
            SecretInjected: true);

        var coreReq = new CoreModelRequest(
            SessionId: sessionId,
            TaskId: taskId,
            ModelAlias: modelAlias,
            ModelMaxSensitivity: SensitivityLevel.Public,
            SystemPrompt: systemPrompt,
            Messages: messages,
            Tools: tools);

        try
        {
            var secretScope = new SecretScope(principal.Principal.TenantId, principal.Principal.AccountId, record.SecretSlot);
            var response = await secretVault.UseSecretWithCancellationAsync(
                secretScope,
                async (employeeKey, secretCt) =>
                {
                    using var scope = ModelSourceExecutionScope.Enter(execInfo);
                    return await modelClient.CompleteRoutedAsync(
                        coreReq,
                        new ModelCallRoute(endpoint, record.ModelName, employeeKey)
                        {
                            AllowRetry = async token =>
                            {
                                var now = await store.GetAccountAsync(record.TenantId, record.AccountId, token).ConfigureAwait(false);
                                return now is { Status: WorkerAccountStatus.Active } && now.AuthGeneration == liveAccount.AuthGeneration &&
                                    (await store.GetOrDefaultTenantByokPolicyAsync(record.TenantId, token).ConfigureAwait(false)).Enabled &&
                                    record == await store.GetPersonalByokModelByIdAsync(keyId, token).ConfigureAwait(false) &&
                                    (allowRetry is null || await allowRetry(token).ConfigureAwait(false));
                            }
                        },
                        onTextDelta,
                        secretCt).ConfigureAwait(false);
                },
                lease.Token).ConfigureAwait(false);

            return new RoutedModelCallResult(
                Response: response,
                SelectedProviderId: $"byok:{record.ProviderTemplate}",
                SelectedSourceId: record.KeyId,
                SelectedModelName: record.ModelName,
                SelectedEgressTrust: EgressTrustLevel.ExternalByok,
                SkippedSources: []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            throw new AgentCoreException(
                lease.CancellationReason,
                $"在途个人 BYOK 调用已因策略变更（{lease.CancellationReason}）立即中止（R-4、R-12）。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not AgentCoreException)
        {
            // R-8: One source only, so nothing to fail over to; never the enterprise channel, never the upstream's text.
            var status = ex is ModelSourceTransientException transient ? $"（HTTP {transient.StatusCode}）" : string.Empty;
            throw new AgentCoreException("BYOK_CALL_FAILED", $"个人模型服务暂不可用{status}，请稍后重试。");
        }
    }

    private bool TryAcquireRateLimitToken(string tenantId, string accountId, int maxPerMinute)
    {
        var key = $"{tenantId}\0{accountId}";
        var now = clock.GetUtcNow();
        var windowStart = now - TimeSpan.FromMinutes(1);
        var queue = accountRateWindows.GetOrAdd(key, _ => new Queue<DateTimeOffset>());

        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() <= windowStart)
                queue.Dequeue();

            if (queue.Count >= maxPerMinute)
                return false;

            queue.Enqueue(now);
            return true;
        }
    }

    private static PersonalByokModelView ToView(PersonalByokModelRecord r) =>
        new(
            KeyId: r.KeyId,
            AliasId: $"{AliasPrefix}{r.KeyId}",
            TenantId: r.TenantId,
            AccountId: r.AccountId,
            ProviderTemplate: r.ProviderTemplate,
            ModelName: r.ModelName,
            EgressTrustLevel: EgressTrustLevel.ExternalByok,
            MaxSensitivity: SensitivityLevel.Public,
            KeyConfigured: !string.IsNullOrWhiteSpace(r.SecretSlot),
            Enabled: r.Enabled,
            CreatedAtUtc: r.CreatedAtUtc,
            UpdatedAtUtc: r.UpdatedAtUtc);
}
