using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.ControlPlane;

// F-3, D-88, R-4 §2, R-7 §1/§4, R-8 §1, S-9, A-10.
// Tenant-scoped model pool with per-actual-source egress trust, dynamic minimum alias aggregation
// (rejecting manual upward trust inflation), blind secret vault injection, failover re-check
// before EVERY outbound send, and immediate cancellation on provider disable / key rotation / egress tightening.

public sealed record UpsertModelProviderRequest(
    string TemplateId,
    string DisplayName,
    string EndpointUrl,
    string SecretSlot,
    bool Enabled = true);

public sealed record UpsertModelSourceRequest(
    string ProviderId,
    string ModelName,
    EgressTrustLevel EgressTrustLevel,
    int EffectiveMaxInputBytes,
    int Priority = 100,
    bool Enabled = true);

public sealed record UpsertModelAliasRequest(
    string DisplayName,
    IReadOnlyList<string> SourceIds,
    bool Enabled = true,
    EgressTrustLevel? RequestedEgressTrustLevel = null);

public sealed record ModelAliasAdminView(
    string AliasId,
    string DisplayName,
    bool Enabled,
    EgressTrustLevel EffectiveEgressTrust,
    SensitivityLevel EffectiveMaxSensitivity,
    int MinEffectiveMaxInputBytes,
    IReadOnlyList<string> SourceIds,
    DateTimeOffset UpdatedAtUtc);

public sealed record ModelAliasDataPlaneView(
    string AliasId,
    string DisplayName,
    EgressTrustLevel EffectiveEgressTrust,
    SensitivityLevel EffectiveMaxSensitivity,
    int EffectiveMaxInputBytes);

public sealed record ModelSourceExecutionInfo(
    string TenantId,
    string AliasId,
    string ProviderId,
    string SourceId,
    string ModelName,
    EgressTrustLevel EgressTrustLevel,
    bool SecretInjected);

/// <summary>
/// Ambient execution context exposing the selected concrete model source to transports/tests
/// without ever leaking upstream secrets or internal URLs to responses or session logs.
/// </summary>
public static class ModelSourceExecutionScope
{
    private static readonly AsyncLocal<ModelSourceExecutionInfo?> CurrentInfo = new();

    public static ModelSourceExecutionInfo? Current => CurrentInfo.Value;

    public static IDisposable Enter(ModelSourceExecutionInfo info)
    {
        var prior = CurrentInfo.Value;
        CurrentInfo.Value = info;
        return new ScopeGuard(prior);
    }

    private sealed class ScopeGuard(ModelSourceExecutionInfo? prior) : IDisposable
    {
        public void Dispose() => CurrentInfo.Value = prior;
    }
}

/// <summary>
/// Signals a transient upstream failure (e.g. HTTP 429 rate limit or 503) eligible for
/// smart-router failover to the next priority source — which MUST pass per-actual-source egress re-check!
/// </summary>
public sealed class ModelSourceTransientException(string code, string message, int statusCode = 429)
    : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed record RoutedModelCallRequest(
    string TenantId,
    string AccountId,
    string SessionId,
    string TaskId,
    string ModelAliasId,
    SensitivityLevel TurnWatermark,
    WorkerBoundaryPolicy AcceptedBoundary,
    string SystemPrompt,
    IReadOnlyList<CoreModelMessage> Messages,
    IReadOnlyList<ToolDescriptor> Tools,
    // R-4 §2: Sources and their trust at turn acceptance. Null means the call is accepted now (single-call callers).
    IReadOnlyDictionary<string, EgressTrustLevel>? AcceptedSources = null)
{
    internal Func<CancellationToken, Task<bool>>? AllowRetry { get; init; }
}

public sealed record RoutedModelCallResult(
    CoreModelResponse Response,
    string SelectedProviderId,
    string SelectedSourceId,
    string SelectedModelName,
    EgressTrustLevel SelectedEgressTrust,
    IReadOnlyList<string> SkippedSources);

public sealed class WorkerModelPoolService(
    IWorkerStore store,
    IWorkerModelRegistry fallbackRegistry,
    ISecretVaultPort secretVault,
    ICoreModelClient globalModelClient,
    IRoutedModelClient routedModelClient,
    WorkerActiveCallRegistry activeCalls,
    ILogger<WorkerModelPoolService> logger,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IWorkerModelRegistry fallbackRegistry = fallbackRegistry ?? throw new ArgumentNullException(nameof(fallbackRegistry));
    private readonly ISecretVaultPort secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));
    private readonly ICoreModelClient globalModelClient = globalModelClient ?? throw new ArgumentNullException(nameof(globalModelClient));
    private readonly IRoutedModelClient routedModelClient = routedModelClient ?? throw new ArgumentNullException(nameof(routedModelClient));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly ILogger<WorkerModelPoolService> logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<ServiceOutcome<WorkerModelProviderRecord>> UpsertProviderAsync(
        string tenantId,
        string providerId,
        UpsertModelProviderRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(providerId))
            return ServiceOutcome<WorkerModelProviderRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_PROVIDER_ID", "提供方标识不能为空。");
        if (WorkerEndpointPolicy.Validate(request.EndpointUrl, out var endpointProblem) is null)
            return ServiceOutcome<WorkerModelProviderRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_ENDPOINT_URL", endpointProblem);

        var existing = await store.GetModelProviderAsync(tenantId, providerId.Trim(), ct).ConfigureAwait(false);
        var record = new WorkerModelProviderRecord(
            TenantId: tenantId,
            ProviderId: providerId.Trim(),
            TemplateId: string.IsNullOrWhiteSpace(request.TemplateId) ? "openai-compatible" : request.TemplateId.Trim(),
            DisplayName: string.IsNullOrWhiteSpace(request.DisplayName) ? providerId.Trim() : request.DisplayName.Trim(),
            EndpointUrl: request.EndpointUrl.Trim(),
            SecretSlot: (request.SecretSlot ?? string.Empty).Trim(),
            Enabled: request.Enabled,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertModelProviderAsync(record, ct).ConfigureAwait(false);

        // R-4 §2, R-8, A-10: Disabling a provider, or pointing it at another address or key, immediately cancels its calls.
        var cancelled = 0;
        if (!record.Enabled)
            cancelled = activeCalls.CancelByProvider(tenantId, record.ProviderId, "PROVIDER_DISABLED");
        else if (existing is not null && (existing.EndpointUrl != record.EndpointUrl || existing.SecretSlot != record.SecretSlot))
            cancelled = activeCalls.CancelByProvider(tenantId, record.ProviderId, "PROVIDER_CHANGED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "model_pool.provider.upsert",
            TargetRef: $"provider:{record.ProviderId}",
            Outcome: record.Enabled ? "enabled" : "disabled",
            // R-8 / A-10: Never log internal URLs or secrets in audit metadata.
            DetailsJson: JsonSerializer.Serialize(new { providerId = record.ProviderId, templateId = record.TemplateId, enabled = record.Enabled, cancelledActiveCalls = cancelled }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerModelProviderRecord>.Ok(record);
    }

    public async Task<ServiceOutcome<WorkerModelProviderRecord>> SetProviderEnabledAsync(
        string tenantId,
        string providerId,
        bool enabled,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var existing = await store.GetModelProviderAsync(tenantId, providerId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<WorkerModelProviderRecord>.Fail(StatusCodes.Status404NotFound, "PROVIDER_NOT_FOUND", "提供方不存在。");

        var updated = existing with { Enabled = enabled, UpdatedAtUtc = clock.GetUtcNow() };
        await store.UpsertModelProviderAsync(updated, ct).ConfigureAwait(false);

        var cancelled = 0;
        if (!enabled)
            cancelled = activeCalls.CancelByProvider(tenantId, providerId, "PROVIDER_DISABLED");

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: enabled ? "model_pool.provider.enable" : "model_pool.provider.disable",
            TargetRef: $"provider:{providerId}",
            Outcome: enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new { providerId, enabled, cancelledActiveCalls = cancelled }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerModelProviderRecord>.Ok(updated);
    }

    public Task<IReadOnlyList<WorkerModelProviderRecord>> ListProvidersAsync(string tenantId, CancellationToken ct = default) =>
        store.ListModelProvidersAsync(tenantId, ct);

    public async Task<ServiceOutcome<WorkerModelSourceRecord>> UpsertSourceAsync(
        string tenantId,
        string sourceId,
        UpsertModelSourceRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(sourceId))
            return ServiceOutcome<WorkerModelSourceRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_SOURCE_ID", "模型来源标识不能为空。");
        if (string.IsNullOrWhiteSpace(request.ModelName))
            return ServiceOutcome<WorkerModelSourceRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_MODEL_NAME", "上游模型名不能为空。");
        if (!Enum.IsDefined(request.EgressTrustLevel))
            return ServiceOutcome<WorkerModelSourceRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_EGRESS_TRUST", "出域信任级别非法。");
        if (request.EffectiveMaxInputBytes <= 0)
            return ServiceOutcome<WorkerModelSourceRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_INPUT_WINDOW", "有效输入窗口必须大于 0。");

        var provider = await store.GetModelProviderAsync(tenantId, request.ProviderId, ct).ConfigureAwait(false);
        if (provider is null)
            return ServiceOutcome<WorkerModelSourceRecord>.Fail(StatusCodes.Status400BadRequest, "PROVIDER_NOT_FOUND", $"所属提供方 {request.ProviderId} 不存在。");

        var existing = await store.GetModelSourceAsync(tenantId, sourceId.Trim(), ct).ConfigureAwait(false);
        var record = new WorkerModelSourceRecord(
            TenantId: tenantId,
            SourceId: sourceId.Trim(),
            ProviderId: provider.ProviderId,
            ModelName: request.ModelName.Trim(),
            EgressTrustLevel: request.EgressTrustLevel,
            EffectiveMaxInputBytes: request.EffectiveMaxInputBytes,
            Priority: request.Priority,
            Enabled: request.Enabled,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertModelSourceAsync(record, ct).ConfigureAwait(false);

        // R-4 §2, R-7, A-10: Tightening source egress trust or disabling immediately cancels affected active calls!
        if (!record.Enabled)
        {
            activeCalls.CancelBySource(tenantId, record.SourceId, "SOURCE_DISABLED");
        }
        else if (existing is not null && (int)record.EgressTrustLevel < (int)existing.EgressTrustLevel)
        {
            var newMaxSens = SensitivityPolicy.MaxAllowedSensitivityFor(record.EgressTrustLevel);
            activeCalls.CancelBySourceEgressTightened(tenantId, record.SourceId, newMaxSens, "SOURCE_EGRESS_TIGHTENED");
        }

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "model_pool.source.upsert",
            TargetRef: $"source:{record.SourceId}",
            Outcome: record.Enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new
            {
                sourceId = record.SourceId,
                providerId = record.ProviderId,
                egressTrustLevel = record.EgressTrustLevel.ToString(),
                effectiveMaxInputBytes = record.EffectiveMaxInputBytes,
                priority = record.Priority,
                enabled = record.Enabled
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerModelSourceRecord>.Ok(record);
    }

    public Task<IReadOnlyList<WorkerModelSourceRecord>> ListSourcesAsync(string tenantId, CancellationToken ct = default) =>
        store.ListModelSourcesAsync(tenantId, ct);

    /// <summary>
    /// R-7 §1, S-9, A-10: Upserts a logical model alias.
    /// Effective egress trust is ALWAYS computed dynamically via <see cref="WorkerTaintPolicy.ComputeAliasEffectiveLevel"/>
    /// (minimum across underlying sources). Any admin attempt to set a manual trust override above its weakest source is REJECTED!
    /// </summary>
    public async Task<ServiceOutcome<ModelAliasAdminView>> UpsertAliasAsync(
        string tenantId,
        string aliasId,
        UpsertModelAliasRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(aliasId))
            return ServiceOutcome<ModelAliasAdminView>.Fail(StatusCodes.Status400BadRequest, "INVALID_ALIAS_ID", "逻辑模型别名标识不能为空。");
        if (request.SourceIds is null || request.SourceIds.Count == 0)
            return ServiceOutcome<ModelAliasAdminView>.Fail(StatusCodes.Status400BadRequest, "EMPTY_ALIAS_SOURCES", "逻辑模型别名至少绑定一个底层实际来源。");

        var resolvedSources = new List<WorkerModelSourceRecord>(request.SourceIds.Count);
        var dedup = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sid in request.SourceIds)
        {
            if (string.IsNullOrWhiteSpace(sid) || !dedup.Add(sid.Trim()))
                continue;
            var src = await store.GetModelSourceAsync(tenantId, sid.Trim(), ct).ConfigureAwait(false);
            if (src is null)
                return ServiceOutcome<ModelAliasAdminView>.Fail(StatusCodes.Status400BadRequest, "SOURCE_NOT_FOUND", $"底层模型来源 {sid} 不存在。");
            resolvedSources.Add(src);
        }

        if (resolvedSources.Count == 0)
            return ServiceOutcome<ModelAliasAdminView>.Fail(StatusCodes.Status400BadRequest, "EMPTY_ALIAS_SOURCES", "逻辑模型别名至少绑定一个有效底层来源。");

        var computedSens = WorkerTaintPolicy.ComputeAliasEffectiveLevel(
            resolvedSources.Select(s => SensitivityPolicy.MaxAllowedSensitivityFor(s.EgressTrustLevel)).ToArray())
            ?? SensitivityLevel.Public;
        var computedTrust = resolvedSources.Min(s => s.EgressTrustLevel);

        // R-7 §1, A-10: Administrators CANNOT manually inflate a logical alias's egress trust level above its weakest source!
        if (request.RequestedEgressTrustLevel.HasValue)
        {
            if (!Enum.IsDefined(request.RequestedEgressTrustLevel.Value) ||
                (int)request.RequestedEgressTrustLevel.Value > (int)computedTrust)
            {
                return ServiceOutcome<ModelAliasAdminView>.Fail(
                    StatusCodes.Status400BadRequest,
                    "ALIAS_TRUST_CANNOT_BE_INFLATED",
                    $"逻辑别名 {aliasId} 的出域级别由底层全部来源的最低级别自动算出（当前最低为 {computedTrust}），禁止手填拔高为 {request.RequestedEgressTrustLevel.Value}（R-7）。");
            }
        }

        var record = new WorkerModelAliasRecord(
            TenantId: tenantId,
            AliasId: aliasId.Trim(),
            DisplayName: string.IsNullOrWhiteSpace(request.DisplayName) ? aliasId.Trim() : request.DisplayName.Trim(),
            SourceIds: resolvedSources.Select(s => s.SourceId).ToArray(),
            Enabled: request.Enabled,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertModelAliasAsync(record, ct).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "model_pool.alias.upsert",
            TargetRef: $"alias:{record.AliasId}",
            Outcome: record.Enabled ? "enabled" : "disabled",
            DetailsJson: JsonSerializer.Serialize(new
            {
                aliasId = record.AliasId,
                sourceIds = record.SourceIds,
                effectiveEgressTrust = computedTrust.ToString(),
                effectiveMaxSensitivity = computedSens.ToString()
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        var minWindow = resolvedSources.Min(s => s.EffectiveMaxInputBytes);
        return ServiceOutcome<ModelAliasAdminView>.Ok(new ModelAliasAdminView(
            AliasId: record.AliasId,
            DisplayName: record.DisplayName,
            Enabled: record.Enabled,
            EffectiveEgressTrust: computedTrust,
            EffectiveMaxSensitivity: computedSens,
            MinEffectiveMaxInputBytes: minWindow,
            SourceIds: record.SourceIds,
            UpdatedAtUtc: record.UpdatedAtUtc));
    }

    public async Task<IReadOnlyList<ModelAliasAdminView>> ListAliasesAdminAsync(string tenantId, CancellationToken ct = default)
    {
        var aliases = await store.ListModelAliasesAsync(tenantId, ct).ConfigureAwait(false);
        var sourcesById = (await store.ListModelSourcesAsync(tenantId, ct).ConfigureAwait(false))
            .ToDictionary(s => s.SourceId, StringComparer.Ordinal);
        var providersById = (await store.ListModelProvidersAsync(tenantId, ct).ConfigureAwait(false))
            .ToDictionary(p => p.ProviderId, StringComparer.Ordinal);

        var result = new List<ModelAliasAdminView>(aliases.Count);
        foreach (var alias in aliases)
        {
            var bound = alias.SourceIds
                .Where(sourcesById.ContainsKey)
                .Select(id => sourcesById[id])
                .Where(s => s.Enabled && providersById.TryGetValue(s.ProviderId, out var p) && p.Enabled)
                .ToArray();

            var sens = WorkerTaintPolicy.ComputeAliasEffectiveLevel(
                bound.Select(s => SensitivityPolicy.MaxAllowedSensitivityFor(s.EgressTrustLevel)).ToArray())
                ?? SensitivityLevel.Public;
            var trust = bound.Length == 0 ? EgressTrustLevel.ExternalByok : bound.Min(s => s.EgressTrustLevel);
            var minWindow = bound.Length == 0 ? 0 : bound.Min(s => s.EffectiveMaxInputBytes);

            result.Add(new ModelAliasAdminView(
                alias.AliasId, alias.DisplayName, alias.Enabled, trust, sens, minWindow, alias.SourceIds, alias.UpdatedAtUtc));
        }

        return result;
    }

    /// <summary>
    /// R-8, A-10: Data-plane visible logical model list — strictly omits upstream keys, secret slots,
    /// provider IDs, and internal endpoint URLs.
    /// </summary>
    public async Task<IReadOnlyList<ModelAliasDataPlaneView>> ListVisibleAliasesForDataPlaneAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        var adminList = await ListAliasesAdminAsync(tenantId, ct).ConfigureAwait(false);
        var byId = new Dictionary<string, ModelAliasDataPlaneView>(StringComparer.Ordinal);

        foreach (var def in await UsesGlobalEndpointAsync(tenantId, ct).ConfigureAwait(false) ? fallbackRegistry.ListAliases() : [])
        {
            var trust = def.Sources.Where(s => s.Enabled).Select(s => s.EgressTrust).DefaultIfEmpty(EgressTrustLevel.ExternalByok).Min();
            byId[def.AliasId] = new ModelAliasDataPlaneView(
                def.AliasId, def.DisplayName, trust, def.EffectiveMaxSensitivity, def.EffectiveMaxInputBytes);
        }

        foreach (var a in adminList)
        {
            if (!a.Enabled)
            {
                byId.Remove(a.AliasId);
                continue;
            }
            byId[a.AliasId] = new ModelAliasDataPlaneView(
                a.AliasId, a.DisplayName, a.EffectiveEgressTrust, a.EffectiveMaxSensitivity, a.MinEffectiveMaxInputBytes);
        }

        return byId.Values.OrderBy(v => v.AliasId, StringComparer.Ordinal).ToArray();
    }

    public async Task<ResolvedModelAlias?> ResolveAliasForTenantAsync(
        string tenantId,
        string aliasId,
        CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(aliasId) ? WorkerModelRegistry.DefaultInternalAlias : aliasId.Trim();
        var tenantAlias = await store.GetModelAliasAsync(tenantId, key, ct).ConfigureAwait(false);
        if (tenantAlias is not null)
        {
            if (!tenantAlias.Enabled)
                return null;

            var sourcesById = (await store.ListModelSourcesAsync(tenantId, ct).ConfigureAwait(false))
                .ToDictionary(s => s.SourceId, StringComparer.Ordinal);
            var providersById = (await store.ListModelProvidersAsync(tenantId, ct).ConfigureAwait(false))
                .ToDictionary(p => p.ProviderId, StringComparer.Ordinal);

            var concrete = tenantAlias.SourceIds
                .Where(sourcesById.ContainsKey)
                .Select(id => sourcesById[id])
                .OrderBy(s => s.Priority)
                .ThenBy(s => s.SourceId, StringComparer.Ordinal)
                .Select(s =>
                {
                    var provEnabled = providersById.TryGetValue(s.ProviderId, out var p) && p.Enabled;
                    return new ModelAliasSource(
                        ProviderId: s.ProviderId,
                        ModelId: s.ModelName,
                        EgressTrust: s.EgressTrustLevel,
                        EffectiveMaxInputBytes: s.EffectiveMaxInputBytes,
                        Enabled: s.Enabled && provEnabled);
                })
                .ToArray();

            var enabledSens = concrete
                .Where(s => s.Enabled)
                .Select(s => SensitivityPolicy.MaxAllowedSensitivityFor(s.EgressTrust))
                .ToArray();
            var effSens = WorkerTaintPolicy.ComputeAliasEffectiveLevel(enabledSens) ?? SensitivityLevel.Public;
            var minWindow = concrete.Where(s => s.Enabled).Select(s => s.EffectiveMaxInputBytes).DefaultIfEmpty(0).Min();

            return new ResolvedModelAlias(
                AliasId: tenantAlias.AliasId,
                DisplayName: tenantAlias.DisplayName,
                EffectiveMaxSensitivity: effSens,
                EffectiveMaxInputBytes: minWindow,
                Sources: concrete)
            {
                UsableSourceTrust = tenantAlias.SourceIds
                    .Distinct(StringComparer.Ordinal)
                    .Where(id => sourcesById.TryGetValue(id, out var s) && s.Enabled && providersById.TryGetValue(s.ProviderId, out var p) && p.Enabled)
                    .ToDictionary(id => id, id => sourcesById[id].EgressTrustLevel, StringComparer.Ordinal)
            };
        }

        return await UsesGlobalEndpointAsync(tenantId, ct).ConfigureAwait(false) ? fallbackRegistry.Resolve(key) : null;
    }

    /// <summary>
    /// R-7: The deployment-wide endpoint serves only tenants that have configured no source at all. From the first source
    /// on, every alias must be the tenant's own, so configured content can never fall back to an address nobody chose.
    /// </summary>
    private async Task<bool> UsesGlobalEndpointAsync(string tenantId, CancellationToken ct) =>
        (await store.ListModelSourcesAsync(tenantId, ct).ConfigureAwait(false)).Count == 0;

    /// <summary>
    /// Resolves a <see cref="LogicalModelAlias"/> for R-5 pre-publish fixed-header budget validation.
    /// </summary>
    public async Task<LogicalModelAlias?> ResolveLogicalAliasForPublishCheckAsync(
        string tenantId,
        string aliasId,
        CancellationToken ct = default)
    {
        var resolved = await ResolveAliasForTenantAsync(tenantId, aliasId, ct).ConfigureAwait(false);
        if (resolved is null)
            return null;

        var enabledSources = resolved.Sources.Where(s => s.Enabled).ToArray();
        return new LogicalModelAlias(
            resolved.AliasId,
            resolved.DisplayName,
            enabledSources.Length > 0 ? enabledSources : resolved.Sources);
    }

    public static bool HasAnyEligibleSourceForWatermark(ResolvedModelAlias alias, SensitivityLevel watermark)
    {
        ArgumentNullException.ThrowIfNull(alias);
        foreach (var src in alias.Sources)
        {
            if (!src.Enabled)
                continue;
            var maxSens = SensitivityPolicy.MaxAllowedSensitivityFor(src.EgressTrust);
            if (WorkerTaintPolicy.CanEgress(watermark, maxSens, isExternalPersonalMcp: false))
                return true;
        }
        return false;
    }

    /// <summary>
    /// R-4 §2, R-7 §4, R-8 §1, S-9, A-10:
    /// Routes and executes a model call with live per-actual-source egress re-checking BEFORE EVERY send
    /// (initial attempt, retries, and failover), sending to the source's own endpoint with its own model name and key, instant active-call cancellation
    /// on provider disable / key rotation / source egress tightening, and zero-leak error sanitization.
    /// </summary>
    public async Task<RoutedModelCallResult> CompleteWithRoutingAsync(
        RoutedModelCallRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onTextDelta);

        var tenantAlias = await store.GetModelAliasAsync(request.TenantId, request.ModelAliasId, ct).ConfigureAwait(false);
        if (tenantAlias is null)
            return await CompleteWithGlobalEndpointAsync(request, onTextDelta, ct).ConfigureAwait(false);

        var streamed = false;
        Task ForwardDelta(string piece, CancellationToken token)
        {
            streamed |= !string.IsNullOrEmpty(piece);
            return onTextDelta(piece, token);
        }

        if (!tenantAlias.Enabled)
            throw new AgentCoreException("MODEL_ALIAS_DISABLED", $"逻辑模型别名 {tenantAlias.AliasId} 已停用。");

        // Load candidate source ordering by priority.
        var initialSources = await store.ListModelSourcesAsync(request.TenantId, ct).ConfigureAwait(false);
        var orderedSourceIds = tenantAlias.SourceIds
            .Select(id => initialSources.FirstOrDefault(s => string.Equals(s.SourceId, id, StringComparison.Ordinal)))
            .Where(s => s is not null)
            .OrderBy(s => s!.Priority)
            .ThenBy(s => s!.SourceId, StringComparer.Ordinal)
            .Select(s => s!.SourceId)
            .ToArray();

        var skipped = new List<string>();
        var anyBlockedByWatermark = false;
        var anyDisabled = false;
        Exception? lastTransient = null;

        foreach (var sourceId in orderedSourceIds)
        {
            ct.ThrowIfCancellationRequested();

            // R-4 §2 & R-7 §4: Re-read LIVE source and LIVE provider state BEFORE EVERY actual send (including failover)!
            var liveSource = await store.GetModelSourceAsync(request.TenantId, sourceId, ct).ConfigureAwait(false);
            if (liveSource is null || !liveSource.Enabled)
            {
                anyDisabled = true;
                skipped.Add($"{sourceId}:source_disabled");
                continue;
            }

            var liveProvider = await store.GetModelProviderAsync(request.TenantId, liveSource.ProviderId, ct).ConfigureAwait(false);
            if (liveProvider is null || !liveProvider.Enabled)
            {
                anyDisabled = true;
                skipped.Add($"{sourceId}:provider_disabled");
                continue;
            }

            var route = WorkerEndpointPolicy.Validate(liveProvider.EndpointUrl, out _);
            if (route is null)
            {
                // A row stored before the endpoint rule existed: never send a key to it.
                anyDisabled = true;
                skipped.Add($"{sourceId}:endpoint_refused");
                continue;
            }

            // R-4 §2: A source added, re-enabled or trusted more after acceptance does not widen a running turn.
            var acceptedTrust = liveSource.EgressTrustLevel;
            if (request.AcceptedSources is not null && !request.AcceptedSources.TryGetValue(sourceId, out acceptedTrust))
            {
                anyDisabled = true;
                skipped.Add($"{sourceId}:not_accepted");
                continue;
            }

            var sourceMaxSens = SensitivityPolicy.MaxAllowedSensitivityFor(
                (EgressTrustLevel)Math.Min((int)acceptedTrust, (int)liveSource.EgressTrustLevel));
            var liveBoundary = new WorkerBoundaryPolicy(
                ToolAllowed: true,
                ProviderEnabled: liveProvider.Enabled && liveSource.Enabled,
                SourceEgressCap: (int)sourceMaxSens,
                CrossClientSessionRead: false,
                PersonalMcpEnabled: false);
            var effectiveBoundary = WorkerConfigPolicy.EffectiveBoundary(request.AcceptedBoundary, liveBoundary);

            if (!effectiveBoundary.ProviderEnabled)
            {
                anyDisabled = true;
                skipped.Add($"{sourceId}:boundary_provider_disabled");
                continue;
            }

            var cappedMaxSens = (SensitivityLevel)Math.Clamp(effectiveBoundary.SourceEgressCap, 0, (int)SensitivityLevel.Secret);
            if (!WorkerTaintPolicy.CanEgress(request.TurnWatermark, cappedMaxSens, isExternalPersonalMcp: false))
            {
                // R-7 §4 / A-10: Skip lower-trust source — send ZERO bytes!
                anyBlockedByWatermark = true;
                skipped.Add($"{sourceId}:egress_watermark_blocked");
                continue;
            }

            var hasSecretSlot = !string.IsNullOrWhiteSpace(liveProvider.SecretSlot);
            var callMeta = new ActiveCallMetadata(
                CallId: $"mcall_{Guid.NewGuid():N}",
                TenantId: request.TenantId,
                AccountId: request.AccountId,
                SessionId: request.SessionId,
                TaskId: request.TaskId,
                Kind: "model_call",
                ProviderId: liveProvider.ProviderId,
                SourceId: liveSource.SourceId,
                SecretSlot: hasSecretSlot ? liveProvider.SecretSlot : null,
                SecretOwnerAccountId: hasSecretSlot ? EnvelopeSecretVault.TenantSystemAccountId : null,
                CurrentWatermark: request.TurnWatermark);

            using var lease = activeCalls.Register(callMeta, ct);
            try
            {
                // A change landing before the registration above could not cancel this call, so look once more.
                if (liveProvider != await store.GetModelProviderAsync(request.TenantId, liveProvider.ProviderId, lease.Token).ConfigureAwait(false) ||
                    liveSource != await store.GetModelSourceAsync(request.TenantId, sourceId, lease.Token).ConfigureAwait(false))
                {
                    anyDisabled = true;
                    skipped.Add($"{sourceId}:changed_before_send");
                    continue;
                }

                var coreReq = new CoreModelRequest(
                    SessionId: request.SessionId,
                    TaskId: request.TaskId,
                    ModelAlias: tenantAlias.AliasId,
                    ModelMaxSensitivity: cappedMaxSens,
                    SystemPrompt: request.SystemPrompt,
                    Messages: request.Messages,
                    Tools: request.Tools);

                async Task<CoreModelResponse> SendAsync(string? credential)
                {
                    var callRoute = new ModelCallRoute(route, liveSource.ModelName, credential)
                    {
                        AllowRetry = async token =>
                        {
                            var aliasNow = await store.GetModelAliasAsync(request.TenantId, request.ModelAliasId, token).ConfigureAwait(false);
                            return aliasNow is { Enabled: true } && aliasNow.SourceIds.Contains(sourceId, StringComparer.Ordinal) &&
                                liveProvider == await store.GetModelProviderAsync(request.TenantId, liveProvider.ProviderId, token).ConfigureAwait(false) &&
                                liveSource == await store.GetModelSourceAsync(request.TenantId, sourceId, token).ConfigureAwait(false) &&
                                (request.AllowRetry is null || await request.AllowRetry(token).ConfigureAwait(false));
                        }
                    };
                    using var execScope = ModelSourceExecutionScope.Enter(new ModelSourceExecutionInfo(
                        request.TenantId,
                        tenantAlias.AliasId,
                        liveProvider.ProviderId,
                        liveSource.SourceId,
                        liveSource.ModelName,
                        liveSource.EgressTrustLevel,
                        SecretInjected: callRoute.HasCredential));
                    return await routedModelClient.CompleteRoutedAsync(coreReq, callRoute, ForwardDelta, lease.Token).ConfigureAwait(false);
                }

                // R-8 §1: The provider secret exists in clear text only inside the vault callback and the request header.
                var resp = hasSecretSlot
                    ? await secretVault.UseSecretAsync(
                        new SecretScope(request.TenantId, EnvelopeSecretVault.TenantSystemAccountId, liveProvider.SecretSlot),
                        SendAsync,
                        lease.Token).ConfigureAwait(false)
                    : await SendAsync(null).ConfigureAwait(false);

                return new RoutedModelCallResult(
                    Response: resp,
                    SelectedProviderId: liveProvider.ProviderId,
                    SelectedSourceId: liveSource.SourceId,
                    SelectedModelName: liveSource.ModelName,
                    SelectedEgressTrust: liveSource.EgressTrustLevel,
                    SkippedSources: skipped);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
            {
                // R-4 §2 / R-8 / A-10: Active call cancelled immediately by provider disable, secret rotation, or egress tightening!
                throw new AgentCoreException(
                    lease.CancellationReason,
                    $"在途模型调用已因实时策略变更（{lease.CancellationReason}）立即中止（R-4、R-8）。");
            }
            catch (AgentCoreException ex) when (ex.Code == "SECRET_NOT_FOUND")
            {
                throw new AgentCoreException("MODEL_CREDENTIAL_MISSING", "模型来源的凭据尚未配置，请联系管理员。");
            }
            catch (ModelSourceTransientException) when (streamed)
            {
                // R-7 §4: The employee already saw part of this answer; another source must not continue it.
                throw new AgentCoreException("MODEL_STREAM_INTERRUPTED", "模型回复中途断开，请重试。");
            }
            catch (ModelSourceTransientException transientEx)
            {
                // Failover to next priority source — next iteration WILL re-run full live egress check!
                lastTransient = transientEx;
                skipped.Add($"{sourceId}:transient_{transientEx.StatusCode}");
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not AgentCoreException)
            {
                // R-8 / A-10: Exception text can carry upstream bodies or internal addresses; employees see neither.
                logger.LogWarning("Model source {SourceId} failed with {ErrorType}.", sourceId, ex.GetType().Name);
                throw new AgentCoreException("MODEL_CALL_FAILED", "模型调用失败，请稍后重试。");
            }
        }

        if (anyBlockedByWatermark)
        {
            throw new AgentCoreException(
                "EGRESS_WATERMARK_BLOCKED",
                $"当前会话敏感水位为 {request.TurnWatermark}，模型别名 {tenantAlias.AliasId} 无剩余满足出域信任级别的可用来源，已拒发（零字节外发，R-7）。");
        }

        if (anyDisabled && lastTransient is null)
        {
            throw new AgentCoreException(
                "PROVIDER_DISABLED",
                $"模型别名 {tenantAlias.AliasId} 的底层提供方或来源均已停用（R-4）。");
        }

        throw new AgentCoreException(
            "MODEL_POOL_EXHAUSTED",
            $"模型别名 {tenantAlias.AliasId} 全部可用来源均调用失败。");
    }

    /// <summary>Sends through the deployment-wide endpoint, for tenants without any model source (R-7).</summary>
    private async Task<RoutedModelCallResult> CompleteWithGlobalEndpointAsync(
        RoutedModelCallRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct)
    {
        var alias = await ResolveAliasForTenantAsync(request.TenantId, request.ModelAliasId, ct).ConfigureAwait(false)
            ?? throw new AgentCoreException("UNKNOWN_MODEL_ALIAS", $"未知逻辑模型别名：{request.ModelAliasId}。");

        var source = alias.Sources.FirstOrDefault(s =>
            s.Enabled &&
            (request.AcceptedSources is null || request.AcceptedSources.ContainsKey(s.ModelId)) &&
            WorkerTaintPolicy.CanEgress(
                request.TurnWatermark,
                SensitivityPolicy.MaxAllowedSensitivityFor(s.EgressTrust),
                isExternalPersonalMcp: false))
            ?? throw new AgentCoreException(
                "EGRESS_WATERMARK_BLOCKED",
                $"会话敏感水位为 {request.TurnWatermark}，模型别名 {alias.AliasId} 无任何满足出域级别的可用来源（R-7）。");

        using var lease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: $"mcall_{Guid.NewGuid():N}",
                TenantId: request.TenantId,
                AccountId: request.AccountId,
                SessionId: request.SessionId,
                TaskId: request.TaskId,
                Kind: "model_call",
                ProviderId: source.ProviderId,
                SourceId: source.ModelId,
                CurrentWatermark: request.TurnWatermark),
            ct);
        using var scope = ModelSourceExecutionScope.Enter(new ModelSourceExecutionInfo(
            request.TenantId, alias.AliasId, source.ProviderId, source.ModelId, source.ModelId, source.EgressTrust, SecretInjected: false));

        try
        {
            var coreRequest = new CoreModelRequest(request.SessionId, request.TaskId, alias.AliasId,
                alias.EffectiveMaxSensitivity, request.SystemPrompt, request.Messages, request.Tools);
            async Task<bool> StillGlobal(CancellationToken token) =>
                await store.GetModelAliasAsync(request.TenantId, request.ModelAliasId, token).ConfigureAwait(false) is null &&
                (request.AllowRetry is null || await request.AllowRetry(token).ConfigureAwait(false));
            var resp = globalModelClient is HttpCoreModelClient http
                ? await http.CompleteCheckedAsync(coreRequest, onTextDelta, StillGlobal, lease.Token).ConfigureAwait(false)
                : await globalModelClient.CompleteAsync(coreRequest, onTextDelta, lease.Token).ConfigureAwait(false);
            return new RoutedModelCallResult(resp, source.ProviderId, source.ModelId, source.ModelId, source.EgressTrust, []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            throw new AgentCoreException(lease.CancellationReason, $"在途模型调用已因实时策略变更（{lease.CancellationReason}）立即中止（R-4、R-8）。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not AgentCoreException)
        {
            logger.LogWarning("The deployment-wide model endpoint failed with {ErrorType}.", ex.GetType().Name);
            throw new AgentCoreException("MODEL_CALL_FAILED", "模型调用失败，请稍后重试。");
        }
    }
}
