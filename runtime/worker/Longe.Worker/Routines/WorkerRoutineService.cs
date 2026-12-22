using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Lifecycle;
using Longe.Worker.Mcp;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Routines;

// F-5, D-88, R-8 §2, R-9, R-11, S-12, A-13b, A-15, A-16.
// Server-side scheduled personal routines service:
// - Draft -> Confirm lifecycle (drafts NEVER execute!).
// - Tenant timezone scheduling & deterministic peak-load jitter.
// - Downtime recovery-storm protection: multiple missed slots collapse to ONLY the single most recent slot `tn`.
// - Freshness window guard (`skipped_stale`, 0 enterprise reads, 0 model calls).
// - Deterministic `(routineId, slotTimeUtc)` UNIQUE idempotency key preventing duplicate runs.
// - Busy target session guard (`queued_busy`, never interrupts active turns).
// - Empty-todo precheck short-circuit (`skipped_empty`, 0 model calls).
// - Three-state enterprise employment verification via Lean-verified WorkerLifecyclePolicy.EvaluateRoutineCheck:
//   * ConfirmedActive -> Purpose=routine single-use token exchange (never service account!) + personal memory injection.
//   * ConfirmedInactive -> immediate disable (`disabled_inactive`) + suspend per R-9 (0 reads, 0 model calls).
//   * UnreachableOrError -> fail-closed (`skipped_unverified`, 0 reads, 0 model calls), preserves all credentials/memories,
//     retries inside freshness window, emits user notice "未能核实" + admin alert after window, NEVER increments consecutive_failures!

public sealed record SetTenantRoutinePolicyRequest(
    int MaxActivePerAccount = 10,
    int MinIntervalSeconds = 300,
    int MaxConsecutiveFailures = 3,
    int MaxConcurrentRuns = 4,
    string Timezone = "UTC");

public sealed record DraftRoutineRequest(
    string Name,
    string PromptText,
    string? NaturalLanguageSchedule = null,
    int? CronOrIntervalSeconds = null,
    string? TargetSessionId = null,
    string? PrecheckToolName = null,
    int FreshnessWindowSeconds = 3600,
    int? JitterSeconds = null,
    string? Timezone = null);

public sealed record RoutineConfirmationCardView(
    string RoutineId,
    string Name,
    string PromptText,
    string ScheduleSummary,
    int CronOrIntervalSeconds,
    string Timezone,
    int FreshnessWindowSeconds,
    string? PrecheckToolName,
    string? TargetSessionId,
    string PayloadSha256);

public sealed record DraftRoutineResponse(
    WorkerRoutineRecord Routine,
    RoutineConfirmationCardView ConfirmationCard);

public sealed record ConfirmRoutineRequest(
    string? PayloadSha256 = null,
    DateTimeOffset? FirstSlotUtc = null);

public sealed record RoutineSlotExecutionSummary(
    string RoutineId,
    DateTimeOffset SlotTimeUtc,
    string Status,
    int ModelCalls,
    int EnterpriseReads,
    bool WasIdempotentDuplicate,
    string Detail);

public sealed partial class WorkerRoutineService(
    IWorkerStore store,
    IEmploymentStatusClient employmentStatusClient,
    ITokenExchangeClient tokenExchangeClient,
    EnterpriseMcpGateway enterpriseMcp,
    IToolGatewayPort toolGateway,
    WorkerMemoryService memoryService,
    IPromptAssemblerPort promptAssembler,
    WorkerProfileService profileService,
    WorkerModelPoolService modelPool,
    WorkerActiveCallRegistry activeCalls,
    WorkerEventBus eventBus,
    WorkerLifecycleService lifecycleService,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IEmploymentStatusClient employmentStatusClient = employmentStatusClient ?? throw new ArgumentNullException(nameof(employmentStatusClient));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
    private readonly EnterpriseMcpGateway enterpriseMcp = enterpriseMcp ?? throw new ArgumentNullException(nameof(enterpriseMcp));
    private readonly IToolGatewayPort toolGateway = toolGateway ?? throw new ArgumentNullException(nameof(toolGateway));
    private readonly WorkerMemoryService memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));
    private readonly IPromptAssemblerPort promptAssembler = promptAssembler ?? throw new ArgumentNullException(nameof(promptAssembler));
    private readonly WorkerProfileService profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
    private readonly WorkerModelPoolService modelPool = modelPool ?? throw new ArgumentNullException(nameof(modelPool));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly WorkerLifecycleService lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> tenantRunGates = new(StringComparer.Ordinal);

    // --- Admin Policy ---

    public Task<TenantRoutinePolicyRecord> GetPolicyAsync(string tenantId, CancellationToken ct = default) =>
        store.GetOrDefaultTenantRoutinePolicyAsync(tenantId, ct);

    public async Task<ServiceOutcome<TenantRoutinePolicyRecord>> SetPolicyAsync(
        string tenantId,
        SetTenantRoutinePolicyRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxActivePerAccount <= 0 || request.MinIntervalSeconds <= 0 ||
            request.MaxConsecutiveFailures <= 0 || request.MaxConcurrentRuns <= 0)
        {
            return ServiceOutcome<TenantRoutinePolicyRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_ROUTINE_POLICY",
                "例行策略的上限、最小间隔、连续失败阈值和并发数均必须大于 0。");
        }

        var tz = NormalizeTimezoneId(request.Timezone);
        var record = new TenantRoutinePolicyRecord(
            TenantId: tenantId,
            MaxActivePerAccount: request.MaxActivePerAccount,
            MinIntervalSeconds: request.MinIntervalSeconds,
            MaxConsecutiveFailures: request.MaxConsecutiveFailures,
            MaxConcurrentRuns: request.MaxConcurrentRuns,
            Timezone: tz,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertTenantRoutinePolicyAsync(record, ct).ConfigureAwait(false);
        tenantRunGates[tenantId] = new SemaphoreSlim(record.MaxConcurrentRuns, record.MaxConcurrentRuns);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "policy.routines.set",
            TargetRef: $"tenant:{tenantId}",
            Outcome: "updated",
            DetailsJson: JsonSerializer.Serialize(record, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<TenantRoutinePolicyRecord>.Ok(record);
    }

    // --- Data-Plane Draft -> Confirm & Lifecycle CRUD (R-11, S-12, A-15) ---

    public async Task<ServiceOutcome<DraftRoutineResponse>> DraftAsync(
        AuthenticatedDataPrincipal principal,
        DraftRoutineRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128)
            return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status400BadRequest, "INVALID_ROUTINE_NAME", "例行名称不能为空且不超过 128 字符。");
        if (string.IsNullOrWhiteSpace(request.PromptText) || request.PromptText.Length > 8192)
            return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status400BadRequest, "INVALID_ROUTINE_PROMPT", "例行提示内容不能为空。");

        var policy = await store.GetOrDefaultTenantRoutinePolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);

        var (intervalSeconds, scheduleSummary) = ParseSchedule(request.NaturalLanguageSchedule, request.CronOrIntervalSeconds);
        if (intervalSeconds < policy.MinIntervalSeconds)
        {
            return ServiceOutcome<DraftRoutineResponse>.Fail(
                StatusCodes.Status400BadRequest,
                "ROUTINE_INTERVAL_TOO_SHORT",
                $"触发间隔 {intervalSeconds} 秒低于租户最小间隔策略 {policy.MinIntervalSeconds} 秒（R-11）。");
        }

        // Check target session ownership if provided (R-1).
        if (!string.IsNullOrWhiteSpace(request.TargetSessionId))
        {
            var targetSession = await store.GetSessionByIdAsync(request.TargetSessionId, ct).ConfigureAwait(false);
            if (targetSession is null ||
                !string.Equals(targetSession.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
                !string.Equals(targetSession.AccountId, principal.Principal.AccountId, StringComparison.Ordinal) ||
                !string.Equals(targetSession.OriginClientAppId, principal.Principal.ClientAppId, StringComparison.Ordinal))
            {
                return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status404NotFound, "TARGET_SESSION_NOT_FOUND", "目标会话不存在或不属于当前客户端与账户。");
            }
        }

        var existingRoutines = await store.ListRoutinesForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            ct).ConfigureAwait(false);
        var activeCount = existingRoutines.Count(r => string.Equals(r.Status, "active", StringComparison.Ordinal));
        if (activeCount >= policy.MaxActivePerAccount)
        {
            return ServiceOutcome<DraftRoutineResponse>.Fail(
                StatusCodes.Status409Conflict,
                "ROUTINE_MAX_ACTIVE_EXCEEDED",
                $"当前活跃例行数已达租户上限（{policy.MaxActivePerAccount}，R-11）。");
        }

        var routineId = $"rtn_{Guid.NewGuid():N}"[..24];
        var tz = NormalizeTimezoneId(string.IsNullOrWhiteSpace(request.Timezone) ? policy.Timezone : request.Timezone);
        var freshness = Math.Clamp(request.FreshnessWindowSeconds, 60, 86400);
        var jitter = request.JitterSeconds.HasValue
            ? Math.Max(0, request.JitterSeconds.Value)
            : ComputeDeterministicJitterSeconds(routineId, intervalSeconds);

        var now = clock.GetUtcNow();
        var record = new WorkerRoutineRecord(
            RoutineId: routineId,
            TenantId: principal.Principal.TenantId,
            ClientAppId: principal.Principal.ClientAppId,
            AccountId: principal.Principal.AccountId,
            TargetSessionId: string.IsNullOrWhiteSpace(request.TargetSessionId) ? null : request.TargetSessionId.Trim(),
            Name: request.Name.Trim(),
            PromptText: request.PromptText.Trim(),
            PrecheckToolName: string.IsNullOrWhiteSpace(request.PrecheckToolName) ? null : request.PrecheckToolName.Trim(),
            CronOrIntervalSeconds: intervalSeconds,
            Timezone: tz,
            FreshnessWindowSeconds: freshness,
            JitterSeconds: jitter,
            Status: "draft",
            ConsecutiveFailures: 0,
            NextSlotUtc: null,
            LastSlotUtc: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        await store.CreateRoutineAsync(record, ct).ConfigureAwait(false);
        var card = BuildConfirmationCard(record, scheduleSummary);
        return ServiceOutcome<DraftRoutineResponse>.Ok(new DraftRoutineResponse(record, card), StatusCodes.Status201Created);
    }

    public async Task<ServiceOutcome<WorkerRoutineRecord>> ConfirmAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        ConfirmRoutineRequest? request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var existing = await GetOwnedRoutineAsync(principal, routineId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");

        if (!string.Equals(existing.Status, "draft", StringComparison.Ordinal))
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status409Conflict,
                "ROUTINE_NOT_DRAFT",
                $"定时例行状态为 {existing.Status}，无需重复确认。");
        }

        if (!string.IsNullOrWhiteSpace(request?.PayloadSha256))
        {
            var expectedSha = ComputeCardSha256(existing);
            if (!string.Equals(request.PayloadSha256, expectedSha, StringComparison.Ordinal))
            {
                return ServiceOutcome<WorkerRoutineRecord>.Fail(
                    StatusCodes.Status409Conflict,
                    "PAYLOAD_HASH_MISMATCH",
                    "例行确认卡哈希不匹配（R-2、R-11）。");
            }
        }

        var policy = await store.GetOrDefaultTenantRoutinePolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
        if (existing.CronOrIntervalSeconds < policy.MinIntervalSeconds)
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "ROUTINE_INTERVAL_TOO_SHORT",
                $"触发间隔低于当前租户策略最小间隔 {policy.MinIntervalSeconds} 秒（R-11）。");
        }

        var accountRoutines = await store.ListRoutinesForAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        if (accountRoutines.Count(r => string.Equals(r.Status, "active", StringComparison.Ordinal)) >= policy.MaxActivePerAccount)
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status409Conflict,
                "ROUTINE_MAX_ACTIVE_EXCEEDED",
                $"当前活跃例行数已达租户上限（{policy.MaxActivePerAccount}，R-11）。");
        }

        var now = clock.GetUtcNow();
        var nextSlot = request?.FirstSlotUtc?.ToUniversalTime()
            ?? ComputeInitialNextSlotUtc(now, existing.CronOrIntervalSeconds, existing.Timezone, existing.JitterSeconds);

        var active = existing with
        {
            Status = "active",
            NextSlotUtc = nextSlot,
            ConsecutiveFailures = 0,
            UpdatedAtUtc = now
        };
        await store.UpdateRoutineAsync(active, ct).ConfigureAwait(false);
        return ServiceOutcome<WorkerRoutineRecord>.Ok(active);
    }

    public Task<IReadOnlyList<WorkerRoutineRecord>> ListAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return store.ListRoutinesForAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct);
    }

    public async Task<ServiceOutcome<WorkerRoutineRecord>> PauseAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct = default)
    {
        var existing = await GetOwnedRoutineAsync(principal, routineId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");
        if (string.Equals(existing.Status, "disabled", StringComparison.Ordinal))
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status409Conflict, "ROUTINE_DISABLED", "已永久停用的例行不可操作。");

        var updated = existing with { Status = "paused", UpdatedAtUtc = clock.GetUtcNow() };
        await store.UpdateRoutineAsync(updated, ct).ConfigureAwait(false);
        return ServiceOutcome<WorkerRoutineRecord>.Ok(updated);
    }

    public async Task<ServiceOutcome<WorkerRoutineRecord>> ResumeAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct = default)
    {
        var existing = await GetOwnedRoutineAsync(principal, routineId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");
        if (string.Equals(existing.Status, "draft", StringComparison.Ordinal))
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status409Conflict, "ROUTINE_NOT_CONFIRMED", "草稿例行须先经确认卡确认后才可启用（R-11）。");
        if (string.Equals(existing.Status, "disabled", StringComparison.Ordinal))
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status409Conflict, "ROUTINE_DISABLED", "已停用例行不可恢复。");

        var now = clock.GetUtcNow();
        var nextSlot = existing.NextSlotUtc.HasValue && existing.NextSlotUtc.Value > now
            ? existing.NextSlotUtc.Value
            : ComputeInitialNextSlotUtc(now, existing.CronOrIntervalSeconds, existing.Timezone, existing.JitterSeconds);

        var updated = existing with
        {
            Status = "active",
            ConsecutiveFailures = 0,
            NextSlotUtc = nextSlot,
            UpdatedAtUtc = now
        };
        await store.UpdateRoutineAsync(updated, ct).ConfigureAwait(false);
        return ServiceOutcome<WorkerRoutineRecord>.Ok(updated);
    }

    public async Task<ServiceOutcome<object>> DeleteAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct = default)
    {
        var existing = await GetOwnedRoutineAsync(principal, routineId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<object>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");

        await store.DeleteRoutineAsync(existing.RoutineId, ct).ConfigureAwait(false);
        return ServiceOutcome<object>.Ok(new { deleted = true, routineId = existing.RoutineId });
    }

    public async Task<ServiceOutcome<IReadOnlyList<WorkerRoutineRunRecord>>> ListRunsAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct = default)
    {
        var existing = await GetOwnedRoutineAsync(principal, routineId, ct).ConfigureAwait(false);
        if (existing is null)
            return ServiceOutcome<IReadOnlyList<WorkerRoutineRunRecord>>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");

        var runs = await store.ListRoutineRunsAsync(existing.RoutineId, 100, ct).ConfigureAwait(false);
        return ServiceOutcome<IReadOnlyList<WorkerRoutineRunRecord>>.Ok(runs);
    }

    // --- Scheduler & Recovery-Storm Guard (R-11, S-12, A-15, A-16) ---

    /// <summary>
    /// Dispatches all active routines due at or before <paramref name="nowUtc"/>.
    /// Downtime recovery-storm protection: when downtime skipped multiple slots [t1, t2, ..., tn] &lt;= nowUtc,
    /// collapses them to ONLY the single most-recent slot `tn`!
    /// </summary>
    public async Task<IReadOnlyList<RoutineSlotExecutionSummary>> ExecuteDueSlotsAsync(
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var dueRoutines = await store.ListDueActiveRoutinesAsync(nowUtc, ct).ConfigureAwait(false);
        var results = new List<RoutineSlotExecutionSummary>(dueRoutines.Count);

        foreach (var routine in dueRoutines)
        {
            if (!routine.NextSlotUtc.HasValue)
                continue;

            var latestSlot = CollapseMissedSlotsToLatest(
                routine.NextSlotUtc.Value,
                routine.CronOrIntervalSeconds,
                nowUtc);

            var summary = await ExecuteSlotAsync(routine.RoutineId, latestSlot, nowUtc, ct).ConfigureAwait(false);
            results.Add(summary);
        }

        return results;
    }

    /// <summary>
    /// Executes one deterministic `(routineId, slotTimeUtc)` slot with full idempotency, freshness guard,
    /// busy-session queueing, three-state employment verification, offline Purpose=routine single-use token
    /// exchange, empty-todo 0-model-call precheck, and consecutive-failure auto-pause!
    /// </summary>
    public async Task<RoutineSlotExecutionSummary> ExecuteSlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        DateTimeOffset? nowUtcOverride = null,
        CancellationToken ct = default)
    {
        var nowUtc = (nowUtcOverride ?? clock.GetUtcNow()).ToUniversalTime();
        var normalizedSlot = slotTimeUtc.ToUniversalTime();

        var routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is null || !string.Equals(routine.Status, "active", StringComparison.Ordinal))
        {
            return new RoutineSlotExecutionSummary(
                routineId, normalizedSlot, "skipped_inactive", 0, 0, false,
                routine is null ? "例行不存在（可能已随离职清理删除）" : $"例行处于 {routine.Status} 状态，不执行");
        }

        var policy = await store.GetOrDefaultTenantRoutinePolicyAsync(routine.TenantId, ct).ConfigureAwait(false);
        var tenantGate = tenantRunGates.GetOrAdd(
            routine.TenantId,
            _ => new SemaphoreSlim(Math.Max(1, policy.MaxConcurrentRuns), Math.Max(1, policy.MaxConcurrentRuns)));

        await tenantGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read routine inside concurrency gate.
            routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
            if (routine is null || !string.Equals(routine.Status, "active", StringComparison.Ordinal))
            {
                return new RoutineSlotExecutionSummary(
                    routineId, normalizedSlot, "skipped_inactive", 0, 0, false, "例行非活跃状态");
            }

            // Check whether slot exceeds freshness window BEFORE calling enterprise or model!
            var age = nowUtc - normalizedSlot;
            var exceedsFreshness = age > TimeSpan.FromSeconds(routine.FreshnessWindowSeconds);

            var existingRun = await store.GetRoutineRunBySlotAsync(routine.RoutineId, normalizedSlot, ct).ConfigureAwait(false);
            if (exceedsFreshness)
            {
                // If an earlier attempt in this slot was `skipped_unverified` and freshness window just elapsed:
                // emit post-window user notice ("未能核实账号状态") & admin alert, advance next_slot_utc,
                // and NEVER increment consecutive_failures! (R-11, A-16)
                if (existingRun is not null && string.Equals(existingRun.Status, "skipped_unverified", StringComparison.Ordinal))
                {
                    if (routine.LastSlotUtc.HasValue && routine.LastSlotUtc.Value >= normalizedSlot)
                    {
                        return new RoutineSlotExecutionSummary(
                            routine.RoutineId, normalizedSlot, existingRun.Status, 0, 0, true, existingRun.Detail);
                    }

                    const string expiredDetail = "未能核实账号状态（已超新鲜度窗口），已通知员工并告警管理员；未计入连续失败自动暂停";
                    var finalized = existingRun with { Detail = expiredDetail };
                    await store.CompleteRoutineRunAsync(finalized, ct).ConfigureAwait(false);

                    var nextSlotAfterUnverified = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds);
                    await store.UpdateRoutineAsync(routine with
                    {
                        LastSlotUtc = normalizedSlot,
                        NextSlotUtc = nextSlotAfterUnverified,
                        UpdatedAtUtc = nowUtc
                    }, ct).ConfigureAwait(false);

                    await EmitUnverifiedPostWindowNoticesAsync(routine, normalizedSlot, expiredDetail, nowUtc).ConfigureAwait(false);
                    return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "skipped_unverified", 0, 0, false, expiredDetail);
                }

                // Freshness exceeded on first sight -> claim slot & record `skipped_stale` (0 reads, 0 model calls)!
                var staleClaim = await store.TryClaimRoutineSlotAsync(
                    routine.RoutineId, normalizedSlot, $"run_{Guid.NewGuid():N}"[..24], allowRetryOfNonTerminal: false, ct).ConfigureAwait(false);

                if (!staleClaim.Acquired && staleClaim.ExistingRun is not null)
                {
                    return new RoutineSlotExecutionSummary(
                        routine.RoutineId, normalizedSlot, staleClaim.ExistingRun.Status, 0, 0, true, staleClaim.ExistingRun.Detail);
                }

                var staleRun = new WorkerRoutineRunRecord(
                    RunId: staleClaim.ClaimedRun?.RunId ?? $"run_{Guid.NewGuid():N}"[..24],
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "skipped_stale",
                    ModelCalls: 0,
                    EnterpriseReads: 0,
                    Detail: $"槽位延迟 {Math.Round(age.TotalSeconds)}s 超出新鲜度窗口 {routine.FreshnessWindowSeconds}s，已跳过（0 读取、0 模型调用）",
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(staleRun, ct).ConfigureAwait(false);

                await store.UpdateRoutineAsync(routine with
                {
                    LastSlotUtc = normalizedSlot,
                    NextSlotUtc = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds),
                    UpdatedAtUtc = nowUtc
                }, ct).ConfigureAwait(false);

                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "skipped_stale", 0, 0, false, staleRun.Detail);
            }

            // Atomic slot claim keyed by UNIQUE(routine_id, slot_time_utc) (R-11, A-15).
            var runId = $"run_{Guid.NewGuid():N}"[..24];
            var claim = await store.TryClaimRoutineSlotAsync(
                routine.RoutineId,
                normalizedSlot,
                runId,
                allowRetryOfNonTerminal: true,
                ct).ConfigureAwait(false);

            if (!claim.Acquired)
            {
                var prior = claim.ExistingRun;
                return new RoutineSlotExecutionSummary(
                    routine.RoutineId,
                    normalizedSlot,
                    prior?.Status ?? "completed",
                    0,
                    0,
                    WasIdempotentDuplicate: true,
                    Detail: prior?.Detail ?? "幂等键去重命中，跳过重复派发");
            }

            runId = claim.ClaimedRun!.RunId;

            // A-15: Busy target session guard -> queue without interrupting the active turn!
            if (!string.IsNullOrWhiteSpace(routine.TargetSessionId) &&
                activeCalls.HasActiveTurnForSession(routine.TargetSessionId))
            {
                var queuedRun = new WorkerRoutineRunRecord(
                    RunId: runId,
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "queued_busy",
                    ModelCalls: 0,
                    EnterpriseReads: 0,
                    Detail: $"目标会话 {routine.TargetSessionId} 正在运行中，已排队等待，不打断活跃回合",
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(queuedRun, ct).ConfigureAwait(false);
                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "queued_busy", 0, 0, false, queuedRun.Detail);
            }

            // R-11, A-16: Three-state enterprise employment status verification via Lean-verified WorkerLifecyclePolicy!
            var localAccount = await store.GetAccountAsync(routine.TenantId, routine.AccountId, ct).ConfigureAwait(false);
            EmploymentStatusCheckResult employmentCheck;
            if (localAccount is null || localAccount.Status != WorkerAccountStatus.Active)
            {
                employmentCheck = new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, "本地账号已停用或离职");
            }
            else
            {
                try
                {
                    employmentCheck = await employmentStatusClient.CheckStatusAsync(
                        routine.TenantId,
                        routine.AccountId,
                        checked((int)localAccount.AuthGeneration),
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    employmentCheck = new EmploymentStatusCheckResult(
                        WorkerRoutineCheckStatus.UnreachableOrError,
                        $"企业核验异常（{ex.GetType().Name}）");
                }
            }

            var lifecycleDecision = WorkerLifecyclePolicy.EvaluateRoutineCheck(employmentCheck.Status);

            if (lifecycleDecision == WorkerRoutineDecision.DisableAndStop)
            {
                // ConfirmedInactive -> immediately disable routine & suspend account if still local Active (R-9, R-11, A-16).
                await store.UpdateRoutineAsync(routine with
                {
                    Status = "disabled",
                    LastSlotUtc = normalizedSlot,
                    UpdatedAtUtc = nowUtc
                }, ct).ConfigureAwait(false);

                var disabledRun = new WorkerRoutineRunRecord(
                    RunId: runId,
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "disabled_inactive",
                    ModelCalls: 0,
                    EnterpriseReads: 0,
                    Detail: $"企业核验明确返回停用/离职（{employmentCheck.Detail}），已立即停跑例行（0 读取、0 模型调用）",
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(disabledRun, ct).ConfigureAwait(false);

                if (localAccount is not null && localAccount.Status == WorkerAccountStatus.Active)
                {
                    var sysActor = new AuthenticatedAdminPrincipal(WorkerAdminKind.PlatformOps, "routine-scheduler", routine.TenantId);
                    await lifecycleService.SuspendAccountAsync(routine.TenantId, routine.AccountId, sysActor, CancellationToken.None).ConfigureAwait(false);
                }

                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "disabled_inactive", 0, 0, false, disabledRun.Detail);
            }

            if (lifecycleDecision == WorkerRoutineDecision.SkipFailClosedPreserveData)
            {
                // R-11, A-16: UnreachableOrError -> FAIL-CLOSED!
                // 0 enterprise reads, 0 model calls, NEVER destroy credentials or memories,
                // NEVER increment consecutive_failures, keep slot retryable inside freshness window, alert admin!
                var unverifiedDetail = $"未能核实账号状态（{employmentCheck.Detail ?? "核验接口不可达"}），已 fail-closed 跳过本次并保留凭据与记忆，将在新鲜度窗口内重试";
                var unverifiedRun = new WorkerRoutineRunRecord(
                    RunId: runId,
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "skipped_unverified",
                    ModelCalls: 0,
                    EnterpriseReads: 0,
                    Detail: unverifiedDetail,
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(unverifiedRun, ct).ConfigureAwait(false);

                await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                    AuditId: $"aud_{Guid.NewGuid():N}",
                    TenantId: routine.TenantId,
                    ActorKind: "system",
                    ActorId: "routine-scheduler",
                    Action: "routine.employment_check_unreachable",
                    TargetRef: $"routine:{routine.RoutineId}",
                    Outcome: "skipped_unverified",
                    DetailsJson: JsonSerializer.Serialize(new
                    {
                        routineId = routine.RoutineId,
                        accountId = routine.AccountId,
                        slotTimeUtc = normalizedSlot,
                        detail = employmentCheck.Detail,
                        consecutiveFailuresUnchanged = routine.ConsecutiveFailures
                    }, CoreDigest.Json),
                    CreatedAtUtc: nowUtc), CancellationToken.None).ConfigureAwait(false);

                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "skipped_unverified", 0, 0, false, unverifiedDetail);
            }

            // --- ConfirmedActive: Offline single-use token exchange with Purpose = Routine (R-8 §2, R-11, A-16) ---
            var targetToolForExchange = string.IsNullOrWhiteSpace(routine.PrecheckToolName)
                ? "routine_context_read"
                : routine.PrecheckToolName;

            var exchange = await tokenExchangeClient.ExchangeAsync(
                new TokenExchangeRequest(
                    TenantId: routine.TenantId,
                    AccountId: routine.AccountId,
                    AuthGeneration: localAccount!.AuthGeneration,
                    TargetTool: targetToolForExchange,
                    Purpose: TokenExchangePurpose.Routine,
                    RoutineId: routine.RoutineId),
                ct).ConfigureAwait(false);

            if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
            {
                // Enterprise denied routine purpose -> skip cleanly without EVER falling back to a service account!
                var deniedDetail = $"企业侧拒绝例行用途单次换票（{exchange.ErrorCode ?? "ROUTINE_PURPOSE_DENIED"}），已跳过本次且绝不使用服务账号";
                var skippedRun = new WorkerRoutineRunRecord(
                    RunId: runId,
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "skipped_unverified",
                    ModelCalls: 0,
                    EnterpriseReads: 0,
                    Detail: deniedDetail,
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(skippedRun, ct).ConfigureAwait(false);

                await store.UpdateRoutineAsync(routine with
                {
                    LastSlotUtc = normalizedSlot,
                    NextSlotUtc = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds),
                    UpdatedAtUtc = nowUtc
                }, ct).ConfigureAwait(false);

                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "skipped_unverified", 0, 0, false, deniedDetail);
            }

            var enterpriseReads = 0;
            var modelCalls = 0;
            var precheckSummaryText = string.Empty;
            var watermark = SensitivityLevel.Public;

            using var routineLease = activeCalls.Register(
                new ActiveCallMetadata(
                    CallId: $"rtn_call_{runId}",
                    TenantId: routine.TenantId,
                    AccountId: routine.AccountId,
                    SessionId: routine.TargetSessionId ?? routine.RoutineId,
                    TaskId: runId,
                    Kind: "routine",
                    ToolName: routine.PrecheckToolName,
                    CurrentWatermark: watermark),
                ct);

            try
            {
                // Optional precheck tool with empty-todo silent short-circuit (0 model calls, R-11, A-15)!
                if (!string.IsNullOrWhiteSpace(routine.PrecheckToolName))
                {
                    var precheckOutcome = await ExecutePrecheckToolAsync(
                        routine,
                        localAccount,
                        exchange.SingleUseToken,
                        runId,
                        routineLease.Token).ConfigureAwait(false);
                    enterpriseReads++;

                    if (!precheckOutcome.Succeeded)
                    {
                        return await HandleExecutionFailureAsync(
                            routine, policy, runId, normalizedSlot, nowUtc, enterpriseReads, modelCalls,
                            precheckOutcome.ErrorMessage ?? "前置待办工具调用失败", ct).ConfigureAwait(false);
                    }

                    watermark = WorkerTaintPolicy.SessionIngest(watermark, precheckOutcome.Sensitivity);
                    if (IsEmptyTodoPayload(precheckOutcome.Output))
                    {
                        var emptyRun = new WorkerRoutineRunRecord(
                            RunId: runId,
                            RoutineId: routine.RoutineId,
                            SlotTimeUtc: normalizedSlot,
                            Status: "skipped_empty",
                            ModelCalls: 0,
                            EnterpriseReads: enterpriseReads,
                            Detail: "前置待办检查为空，静默短路跳过（0 模型调用）",
                            CreatedAtUtc: nowUtc);
                        await store.CompleteRoutineRunAsync(emptyRun, ct).ConfigureAwait(false);

                        await store.UpdateRoutineAsync(routine with
                        {
                            ConsecutiveFailures = 0,
                            LastSlotUtc = normalizedSlot,
                            NextSlotUtc = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds),
                            UpdatedAtUtc = nowUtc
                        }, ct).ConfigureAwait(false);

                        return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "skipped_empty", 0, enterpriseReads, false, emptyRun.Detail);
                    }

                    precheckSummaryText = precheckOutcome.Output;
                }

                // Execute routine turn using account's personal memory from (TenantId, ClientAppId, AccountId)!
                var dataPrincipal = new AuthenticatedDataPrincipal(
                    new WorkerPrincipal(routine.TenantId, routine.ClientAppId, routine.AccountId, localAccount.AuthGeneration),
                    localAccount);

                var resolvedModel = await modelPool.ResolveAliasForTenantAsync(
                    routine.TenantId, WorkerModelRegistry.DefaultInternalAlias, routineLease.Token).ConfigureAwait(false)
                    ?? throw new AgentCoreException("UNKNOWN_MODEL_ALIAS", "未找到默认内部模型别名。");

                var memSelection = await memoryService.SelectForInjectionAsync(
                    dataPrincipal,
                    sessionIncognito: false,
                    resolvedModel.EffectiveMaxSensitivity,
                    resolvedModel.EffectiveMaxInputBytes,
                    routineLease.Token).ConfigureAwait(false);

                watermark = WorkerTaintPolicy.TurnStartLevel(watermark, memSelection.MaxInjectedLevel, SensitivityLevel.Public);

                var profile = await profileService.FindEffectiveProfileAsync(routine.TenantId, WorkerProfileService.DefaultProfileId, routineLease.Token).ConfigureAwait(false)
                    ?? throw new AgentCoreException("PROFILE_NOT_FOUND", "配置不存在。");
                var assembled = promptAssembler.Assemble(new PromptAssemblyInput(
                    Layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                    Layer1BusinessPrompt: profile.Layer1Prompt,
                    WhiteLabelVariables: profile.WhiteLabelVariables,
                    ActiveSkills: [],
                    PersonalMemoryItems: memSelection.IncludedMemories,
                    EffectiveMaxInputBytes: resolvedModel.EffectiveMaxInputBytes,
                    TargetModelMaxSensitivity: resolvedModel.EffectiveMaxSensitivity));

                var userPrompt = string.IsNullOrWhiteSpace(precheckSummaryText)
                    ? routine.PromptText
                    : $"{routine.PromptText}\n\n[前置企业待办数据]\n{precheckSummaryText}";

                var tenant = await store.EnsureTenantAsync(routine.TenantId, false, routineLease.Token).ConfigureAwait(false);
                var acceptedBoundary = new WorkerBoundaryPolicy(true, true, (int)SensitivityLevel.Secret, tenant.CrossClientSessionRead, tenant.PersonalMcpEnabled);

                var routed = await modelPool.CompleteWithRoutingAsync(
                    new RoutedModelCallRequest(
                        TenantId: routine.TenantId,
                        AccountId: routine.AccountId,
                        SessionId: routine.TargetSessionId ?? routine.RoutineId,
                        TaskId: runId,
                        ModelAliasId: resolvedModel.AliasId,
                        TurnWatermark: watermark,
                        AcceptedBoundary: acceptedBoundary,
                        SystemPrompt: assembled.SystemPrompt,
                        Messages: [new CoreModelMessage("user", userPrompt)],
                        Tools: []),
                    static (_, _) => Task.CompletedTask,
                    routineLease.Token).ConfigureAwait(false);

                modelCalls++;

                // Deliver routine result to target session if linked and still owned/present.
                if (!string.IsNullOrWhiteSpace(routine.TargetSessionId))
                {
                    var targetSession = await store.GetSessionByIdAsync(routine.TargetSessionId, CancellationToken.None).ConfigureAwait(false);
                    if (targetSession is not null &&
                        string.Equals(targetSession.TenantId, routine.TenantId, StringComparison.Ordinal) &&
                        string.Equals(targetSession.AccountId, routine.AccountId, StringComparison.Ordinal))
                    {
                        var deliveryJson = JsonSerializer.Serialize(new
                        {
                            routineId = routine.RoutineId,
                            routineName = routine.Name,
                            runId,
                            slotTimeUtc = normalizedSlot,
                            text = routed.Response.Text
                        }, CoreDigest.Json);

                        await store.AppendEntryAsync(
                            sessionId: targetSession.SessionId,
                            expectedRevision: null,
                            role: "assistant",
                            kind: "routine_result",
                            content: routed.Response.Text,
                            payloadJson: deliveryJson,
                            taskId: runId,
                            raiseWatermark: watermark,
                            ct: CancellationToken.None).ConfigureAwait(false);

                        eventBus.Publish(targetSession.SessionId, "routine.completed", deliveryJson);
                    }
                }

                var completedRun = new WorkerRoutineRunRecord(
                    RunId: runId,
                    RoutineId: routine.RoutineId,
                    SlotTimeUtc: normalizedSlot,
                    Status: "completed",
                    ModelCalls: modelCalls,
                    EnterpriseReads: enterpriseReads,
                    Detail: routed.Response.Text,
                    CreatedAtUtc: nowUtc);
                await store.CompleteRoutineRunAsync(completedRun, CancellationToken.None).ConfigureAwait(false);

                await store.UpdateRoutineAsync(routine with
                {
                    ConsecutiveFailures = 0,
                    LastSlotUtc = normalizedSlot,
                    NextSlotUtc = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds),
                    UpdatedAtUtc = nowUtc
                }, CancellationToken.None).ConfigureAwait(false);

                return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "completed", modelCalls, enterpriseReads, false, completedRun.Detail);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return await HandleExecutionFailureAsync(
                    routine, policy, runId, normalizedSlot, nowUtc, enterpriseReads, modelCalls,
                    // R-8: Only our own messages are safe to show; others may quote upstream bodies or internal addresses.
                    ex is AgentCoreException ? ex.Message : "例行执行失败", CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            tenantGate.Release();
        }
    }

    private async Task<RoutineSlotExecutionSummary> HandleExecutionFailureAsync(
        WorkerRoutineRecord routine,
        TenantRoutinePolicyRecord policy,
        string runId,
        DateTimeOffset normalizedSlot,
        DateTimeOffset nowUtc,
        int enterpriseReads,
        int modelCalls,
        string errorMessage,
        CancellationToken ct)
    {
        var nextFailures = routine.ConsecutiveFailures + 1;
        var autoPaused = nextFailures >= policy.MaxConsecutiveFailures;
        var nextStatus = autoPaused ? "auto_paused" : routine.Status;

        var failedRun = new WorkerRoutineRunRecord(
            RunId: runId,
            RoutineId: routine.RoutineId,
            SlotTimeUtc: normalizedSlot,
            Status: "failed",
            ModelCalls: modelCalls,
            EnterpriseReads: enterpriseReads,
            Detail: errorMessage,
            CreatedAtUtc: nowUtc);
        await store.CompleteRoutineRunAsync(failedRun, ct).ConfigureAwait(false);

        await store.UpdateRoutineAsync(routine with
        {
            Status = nextStatus,
            ConsecutiveFailures = nextFailures,
            LastSlotUtc = normalizedSlot,
            NextSlotUtc = AdvanceNextSlot(normalizedSlot, nowUtc, routine.CronOrIntervalSeconds),
            UpdatedAtUtc = nowUtc
        }, ct).ConfigureAwait(false);

        if (autoPaused)
        {
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: routine.TenantId,
                ActorKind: "system",
                ActorId: "routine-scheduler",
                Action: "routine.auto_paused",
                TargetRef: $"routine:{routine.RoutineId}",
                Outcome: "auto_paused",
                DetailsJson: JsonSerializer.Serialize(new
                {
                    routineId = routine.RoutineId,
                    accountId = routine.AccountId,
                    consecutiveFailures = nextFailures,
                    threshold = policy.MaxConsecutiveFailures
                }, CoreDigest.Json),
                CreatedAtUtc: nowUtc), ct).ConfigureAwait(false);
        }

        return new RoutineSlotExecutionSummary(routine.RoutineId, normalizedSlot, "failed", modelCalls, enterpriseReads, false, errorMessage);
    }

    private async Task<(bool Succeeded, string Output, SensitivityLevel Sensitivity, string? ErrorMessage)> ExecutePrecheckToolAsync(
        WorkerRoutineRecord routine,
        AccountRecord account,
        string singleUseRoutineToken,
        string runId,
        CancellationToken ct)
    {
        var toolName = routine.PrecheckToolName!;

        // 1. Check tenant-registered Enterprise Controlled MCP HTTP tool first.
        var mcpTool = await enterpriseMcp.GetToolAsync(routine.TenantId, toolName, ct).ConfigureAwait(false);
        if (mcpTool is not null)
        {
            if (!mcpTool.Enabled)
                return (false, string.Empty, SensitivityLevel.Public, $"前置企业工具 {toolName} 已停用。");

            var dummyDecision = new WorkerDecisionRecord(
                DecisionId: $"rtn_pre_{runId}",
                SessionId: routine.TargetSessionId ?? routine.RoutineId,
                TenantId: routine.TenantId,
                OriginClientAppId: routine.ClientAppId,
                AccountId: routine.AccountId,
                ToolName: mcpTool.ToolName,
                TargetRef: $"routine:{routine.RoutineId}",
                ExpectedVersion: null,
                PayloadJson: "{}",
                PayloadSha256: CoreDigest.CanonicalJsonSha256("{}"),
                IdempotencyKey: runId,
                Status: "executing",
                CreatedAtUtc: clock.GetUtcNow(),
                AuthGeneration: account.AuthGeneration);

            var resp = await enterpriseMcp.DispatchApprovedWriteAsync(mcpTool, dummyDecision, singleUseRoutineToken, ct).ConfigureAwait(false);
            if (!resp.Succeeded)
                return (false, string.Empty, SensitivityLevel.Public, resp.Output);

            var sens = WorkerTaintPolicy.ClassifyRawToolOutputTag(mcpTool.DefaultSensitivity, resp.RawSensitivityTag);
            return (true, resp.Output, sens, null);
        }

        // 2. Fallback to in-process IToolGatewayPort provider with DelegatedToolTokenScope!
        var req = new ToolExecutionRequest(
            Partition: new AgentPartitionKey(routine.TenantId, routine.ClientAppId, routine.AccountId),
            SessionId: routine.TargetSessionId ?? routine.RoutineId,
            TaskId: runId,
            ToolCallId: $"pre_{runId}",
            ToolName: toolName,
            ArgumentsJson: "{}",
            CurrentSessionWatermark: SensitivityLevel.Public);

        using var tokenScope = DelegatedToolTokenScope.Enter(singleUseRoutineToken);
        var res = await toolGateway.ExecuteAsync(req, ct).ConfigureAwait(false);
        return res.Succeeded
            ? (true, res.Output, res.EffectiveSensitivity, null)
            : (false, string.Empty, res.EffectiveSensitivity, res.Output);
    }

    private async Task EmitUnverifiedPostWindowNoticesAsync(
        WorkerRoutineRecord routine,
        DateTimeOffset slotTimeUtc,
        string detail,
        DateTimeOffset nowUtc)
    {
        var noticePayload = JsonSerializer.Serialize(new
        {
            routineId = routine.RoutineId,
            routineName = routine.Name,
            slotTimeUtc,
            notice = "未能核实账号状态",
            detail
        }, CoreDigest.Json);

        if (!string.IsNullOrWhiteSpace(routine.TargetSessionId))
            eventBus.Publish(routine.TargetSessionId, "routine.unverifiedNotice", noticePayload);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: routine.TenantId,
            ActorKind: "system",
            ActorId: "routine-scheduler",
            Action: "routine.employment_unverified_alert",
            TargetRef: $"routine:{routine.RoutineId}",
            Outcome: "admin_alerted",
            DetailsJson: JsonSerializer.Serialize(new
            {
                routineId = routine.RoutineId,
                accountId = routine.AccountId,
                slotTimeUtc,
                userNotice = "未能核实账号状态",
                consecutiveFailuresUnchanged = routine.ConsecutiveFailures
            }, CoreDigest.Json),
            CreatedAtUtc: nowUtc), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<WorkerRoutineRecord?> GetOwnedRoutineAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct)
    {
        var routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is null ||
            !string.Equals(routine.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(routine.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return null;
        }
        return routine;
    }

    public static DateTimeOffset CollapseMissedSlotsToLatest(
        DateTimeOffset nextSlotUtc,
        int intervalSeconds,
        DateTimeOffset nowUtc)
    {
        var start = nextSlotUtc.ToUniversalTime();
        var now = nowUtc.ToUniversalTime();
        if (intervalSeconds <= 0 || start >= now)
            return start;

        var elapsedSeconds = (long)(now - start).TotalSeconds;
        var steps = elapsedSeconds / intervalSeconds;
        return start.AddSeconds(steps * intervalSeconds);
    }

    public static DateTimeOffset AdvanceNextSlot(
        DateTimeOffset slotTimeUtc,
        DateTimeOffset nowUtc,
        int intervalSeconds)
    {
        var step = Math.Max(1, intervalSeconds);
        var next = slotTimeUtc.ToUniversalTime().AddSeconds(step);
        if (next <= nowUtc.ToUniversalTime())
        {
            var behind = (long)(nowUtc.ToUniversalTime() - next).TotalSeconds;
            var jumps = (behind / step) + 1;
            next = next.AddSeconds(jumps * step);
        }
        return next;
    }

    public static int ComputeDeterministicJitterSeconds(string routineId, int intervalSeconds)
    {
        var maxJitter = Math.Min(300, Math.Max(1, intervalSeconds / 10));
        var hash = SHA256.HashData(CoreDigest.Utf8.GetBytes(routineId));
        var raw = BinaryPrimitives.ReadUInt32BigEndian(hash);
        return (int)(raw % (uint)maxJitter);
    }

    public static DateTimeOffset ComputeInitialNextSlotUtc(
        DateTimeOffset nowUtc,
        int intervalSeconds,
        string timezoneId,
        int jitterSeconds)
    {
        var tz = ResolveTimeZone(timezoneId);
        var localNow = TimeZoneInfo.ConvertTime(nowUtc.ToUniversalTime(), tz);
        var localNext = localNow.AddSeconds(intervalSeconds + Math.Max(0, jitterSeconds));
        return localNext.ToUniversalTime();
    }

    public static bool IsEmptyTodoPayload(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return true;

        var trimmed = output.Trim();
        if (trimmed is "[]" or "{}" or "null" or "0")
            return true;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return root.GetArrayLength() == 0;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("empty", out var emp) && emp.ValueKind == JsonValueKind.True)
                    return true;
                if (root.TryGetProperty("count", out var cnt) && cnt.ValueKind == JsonValueKind.Number && cnt.TryGetInt32(out var c) && c == 0)
                    return true;
                if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    return items.GetArrayLength() == 0;
                if (root.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
                    return todos.GetArrayLength() == 0;
            }
        }
        catch (JsonException)
        {
            // Non-JSON non-empty text means non-empty work.
        }

        return false;
    }

    public static (int IntervalSeconds, string Summary) ParseSchedule(string? naturalLanguage, int? explicitIntervalSeconds)
    {
        if (explicitIntervalSeconds.HasValue && explicitIntervalSeconds.Value > 0)
            return (explicitIntervalSeconds.Value, string.IsNullOrWhiteSpace(naturalLanguage) ? $"每 {explicitIntervalSeconds.Value} 秒" : naturalLanguage.Trim());

        var text = (naturalLanguage ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
            return (86400, "每日一次（默认）");

        var minMatch = MinutesRegex().Match(text);
        if (minMatch.Success && int.TryParse(minMatch.Groups[1].Value, out var mins) && mins > 0)
            return (mins * 60, text);

        var hourMatch = HoursRegex().Match(text);
        if (hourMatch.Success && int.TryParse(hourMatch.Groups[1].Value, out var hrs) && hrs > 0)
            return (hrs * 3600, text);

        if (text.Contains("每周", StringComparison.OrdinalIgnoreCase) || text.Contains("weekly", StringComparison.OrdinalIgnoreCase))
            return (7 * 86400, text);

        return (86400, text);
    }

    private static RoutineConfirmationCardView BuildConfirmationCard(WorkerRoutineRecord r, string scheduleSummary) =>
        new(
            RoutineId: r.RoutineId,
            Name: r.Name,
            PromptText: r.PromptText,
            ScheduleSummary: scheduleSummary,
            CronOrIntervalSeconds: r.CronOrIntervalSeconds,
            Timezone: r.Timezone,
            FreshnessWindowSeconds: r.FreshnessWindowSeconds,
            PrecheckToolName: r.PrecheckToolName,
            TargetSessionId: r.TargetSessionId,
            PayloadSha256: ComputeCardSha256(r));

    private static string ComputeCardSha256(WorkerRoutineRecord r) =>
        CoreDigest.ObjectSha256(new
        {
            r.RoutineId,
            r.Name,
            r.PromptText,
            r.CronOrIntervalSeconds,
            r.Timezone,
            r.FreshnessWindowSeconds,
            r.PrecheckToolName,
            r.TargetSessionId
        });

    private static string NormalizeTimezoneId(string? timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone))
            return "UTC";
        var tz = ResolveTimeZone(timezone.Trim());
        return tz.Id;
    }

    private static TimeZoneInfo ResolveTimeZone(string timezoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Utc;
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    [GeneratedRegex(@"(?:每|every)\s*(\d+)\s*(?:分钟|分|min|minutes?)", RegexOptions.IgnoreCase)]
    private static partial Regex MinutesRegex();

    [GeneratedRegex(@"(?:每|every)\s*(\d+)\s*(?:小时|时|hr|hours?)", RegexOptions.IgnoreCase)]
    private static partial Regex HoursRegex();
}
