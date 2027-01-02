using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Lifecycle;
using Longe.Worker.Mcp;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Routines;

// F-5, D-88, R-1, R-2 §3, R-8 §2, R-9, R-11, S-12, A-13b, A-15, A-16.
// Scheduled personal routines, owned by (TenantId, ClientAppId, AccountId):
// - A draft becomes active only through its confirmation card, whose hash covers content, schedule, zone and first slot.
// - Missed slots collapse to the latest one; slots past the freshness window are skipped; (routineId, slotTimeUtc) runs once.
// - A busy target session queues the slot; an empty precheck result ends it without a model call.
// - Employment is verified before every run through the Lean-verified WorkerLifecyclePolicy.EvaluateRoutineCheck:
//   ConfirmedActive runs with a single-use Purpose=routine token, ConfirmedInactive disables, and an unknown answer
//   skips the run with zero reads and zero model calls, keeps all data, and is reported to the user and the admin.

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
    string? Timezone = null,
    RoutineSchedule? Schedule = null);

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
    RoutineSchedule Schedule,
    int JitterSeconds,
    DateTimeOffset NextRunUtc,
    string NextRunLocal,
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

/// <summary>F-5, R-11: deployment settings of the routine scheduler.</summary>
public sealed class RoutineSchedulerOptions
{
    public bool Enabled { get; set; } = true;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Runs in flight across all tenants. One tenant may use at most half of them.</summary>
    public int MaxConcurrentRuns { get; set; } = 16;

    /// <summary>Pause between employment-check retries of one slot inside its freshness window.</summary>
    public TimeSpan UnverifiedRetryDelay { get; set; } = TimeSpan.FromSeconds(60);
}

public sealed class WorkerRoutineService(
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
    SessionOccupancy occupancy,
    WorkerEventBus eventBus,
    WorkerLifecycleService lifecycleService,
    TimeProvider? timeProvider = null,
    RoutineSchedulerOptions? schedulerOptions = null,
    ILogger<WorkerRoutineService>? logger = null)
{
    private const string UnverifiedNotice = "未能核实账号状态";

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
    private readonly SessionOccupancy occupancy = occupancy ?? throw new ArgumentNullException(nameof(occupancy));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly WorkerLifecycleService lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly RoutineSchedulerOptions scheduler = schedulerOptions ?? new RoutineSchedulerOptions();
    private readonly RoutineRunGate globalGate = new((schedulerOptions ?? new RoutineSchedulerOptions()).MaxConcurrentRuns);
    private readonly ConcurrentDictionary<string, RoutineRunGate> tenantGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> routinesInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Slot, DateTimeOffset NotBefore)> unverifiedRetries = new(StringComparer.Ordinal);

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

        if (!RoutineSchedule.TryFindTimeZone(request.Timezone, out var zone))
            return InvalidTimezone<TenantRoutinePolicyRecord>(request.Timezone);

        var record = new TenantRoutinePolicyRecord(
            TenantId: tenantId,
            MaxActivePerAccount: request.MaxActivePerAccount,
            MinIntervalSeconds: request.MinIntervalSeconds,
            MaxConsecutiveFailures: request.MaxConsecutiveFailures,
            MaxConcurrentRuns: request.MaxConcurrentRuns,
            Timezone: zone.Id,
            UpdatedAtUtc: clock.GetUtcNow());

        await store.UpsertTenantRoutinePolicyAsync(record, ct).ConfigureAwait(false);
        TenantGate(record);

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

        var parsed = ResolveSchedule(request, policy.Timezone);
        if (!parsed.Succeeded)
            return ServiceOutcome<DraftRoutineResponse>.Fail(parsed.StatusCode, parsed.ErrorCode!, parsed.ErrorMessage!);
        var schedule = parsed.Value!;
        var intervalSeconds = schedule.MinimumGapSeconds();
        if (intervalSeconds < policy.MinIntervalSeconds)
        {
            return ServiceOutcome<DraftRoutineResponse>.Fail(
                StatusCodes.Status400BadRequest,
                "ROUTINE_INTERVAL_TOO_SHORT",
                $"触发间隔 {intervalSeconds} 秒低于租户最小间隔策略 {policy.MinIntervalSeconds} 秒（R-11）。");
        }

        // R-2 §3: a write tool needs its own confirmation card, so it can never run as an unattended precheck.
        if (!string.IsNullOrWhiteSpace(request.PrecheckToolName))
        {
            var precheck = await ResolvePrecheckToolAsync(principal.Principal.TenantId, request.PrecheckToolName.Trim(), ct).ConfigureAwait(false);
            if (precheck.ErrorCode is not null)
                return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status400BadRequest, precheck.ErrorCode, precheck.ErrorMessage!);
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
            if (targetSession.AgUiReadOnly)
            {
                return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status403Forbidden, "AGUI_ROUTINE_FORBIDDEN", "AG-UI 专用只读会话禁止绑定例行任务（R-15）。");
            }
        }

        // Said now rather than by three failed runs and an automatic pause.
        var profile = await profileService.FindEffectiveProfileAsync(principal.Principal.TenantId, WorkerProfileService.DefaultProfileId, ct).ConfigureAwait(false);
        if (profile is null || await ResolveModelAsync(principal.Principal.TenantId, profile, ct).ConfigureAwait(false) is null)
            return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status409Conflict, "ROUTINE_NO_MODEL", NoModelMessage);

        // An early hint only; the binding check is made atomically when the routine is activated.
        var existingRoutines = await store.ListRoutinesForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.ClientAppId,
            principal.Principal.AccountId,
            ct).ConfigureAwait(false);
        if (existingRoutines.Count(r => r.Status == "active") >= policy.MaxActivePerAccount)
            return ActivationFailure<DraftRoutineResponse>(RoutineActivationResult.MaxActiveExceeded);

        var routineId = $"rtn_{Guid.NewGuid():N}"[..24];
        var freshness = Math.Clamp(request.FreshnessWindowSeconds, 60, 86400);
        var jitter = request.JitterSeconds.HasValue
            ? Math.Clamp(request.JitterSeconds.Value, 0, MaxJitterSeconds(intervalSeconds))
            : ComputeDeterministicJitterSeconds(routineId, intervalSeconds);

        var now = clock.GetUtcNow();
        var firstSlot = schedule.Kind == RoutineSchedule.Interval
            ? now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)).AddSeconds(intervalSeconds + jitter)
            : schedule.NextSlotAfter(now, now, jitter);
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
            Timezone: schedule.Timezone,
            FreshnessWindowSeconds: freshness,
            JitterSeconds: jitter,
            Status: "draft",
            ConsecutiveFailures: 0,
            NextSlotUtc: firstSlot,
            LastSlotUtc: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            Schedule: schedule);

        if (RoutineScreening.Outbound(record).IsBlocked && await RequiresProtectionAsync(record, ct).ConfigureAwait(false))
            return ServiceOutcome<DraftRoutineResponse>.Fail(StatusCodes.Status400BadRequest,
                "SECRET_SHAPE_BLOCKED", "疑似机密没有保存。请删除或脱敏后再设置例行。");
        await store.CreateRoutineAsync(record, ct).ConfigureAwait(false);
        return ServiceOutcome<DraftRoutineResponse>.Ok(new DraftRoutineResponse(record, BuildConfirmationCard(record)), StatusCodes.Status201Created);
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

        // R-2 §3: confirming means confirming exactly what the card showed.
        if (string.IsNullOrWhiteSpace(request?.PayloadSha256))
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "PAYLOAD_HASH_REQUIRED",
                "确认例行必须携带确认卡的 payloadSha256（R-2）。");
        }

        if (existing.Schedule is null || existing.NextSlotUtc is not { } firstSlot)
            return ScheduleMissing();

        if (!string.Equals(request.PayloadSha256, ComputeCardSha256(existing), StringComparison.Ordinal) ||
            (request.FirstSlotUtc is { } requested && requested != firstSlot))
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status409Conflict,
                "PAYLOAD_HASH_MISMATCH",
                "提交内容与例行确认卡不一致（R-2、R-11）。");
        }

        if (firstSlot <= clock.GetUtcNow())
        {
            return ServiceOutcome<WorkerRoutineRecord>.Fail(
                StatusCodes.Status409Conflict,
                "ROUTINE_CARD_EXPIRED",
                "确认卡上的首次运行时间已过，请重新起草后确认。");
        }

        if (existing.PrecheckToolName is not null)
        {
            var precheck = await ResolvePrecheckToolAsync(existing.TenantId, existing.PrecheckToolName, ct).ConfigureAwait(false);
            if (precheck.ErrorCode is not null)
                return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status409Conflict, precheck.ErrorCode, precheck.ErrorMessage!);
        }

        return await ActivateAsync(existing, ["draft"], firstSlot, ct).ConfigureAwait(false);
    }

    private async Task<ServiceOutcome<WorkerRoutineRecord>> ActivateAsync(
        WorkerRoutineRecord routine,
        string[] fromStatuses,
        DateTimeOffset nextSlotUtc,
        CancellationToken ct)
    {
        var result = await store.TryActivateRoutineAsync(routine.RoutineId, fromStatuses, nextSlotUtc, ct).ConfigureAwait(false);
        if (result != RoutineActivationResult.Activated)
            return ActivationFailure<WorkerRoutineRecord>(result);
        return await CurrentAsync(routine.RoutineId, ct).ConfigureAwait(false);
    }

    private async Task<ServiceOutcome<WorkerRoutineRecord>> CurrentAsync(string routineId, CancellationToken ct) =>
        await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false) is { } current
            ? ServiceOutcome<WorkerRoutineRecord>.Ok(current)
            : ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "定时例行不存在。");

    private static ServiceOutcome<T> ActivationFailure<T>(RoutineActivationResult result) => result switch
    {
        RoutineActivationResult.MaxActiveExceeded => ServiceOutcome<T>.Fail(
            StatusCodes.Status409Conflict, "ROUTINE_MAX_ACTIVE_EXCEEDED", "当前活跃例行数已达租户上限（R-11）。"),
        RoutineActivationResult.IntervalTooShort => ServiceOutcome<T>.Fail(
            StatusCodes.Status400BadRequest, "ROUTINE_INTERVAL_TOO_SHORT", "触发间隔低于当前租户最小间隔（R-11）。"),
        _ => ServiceOutcome<T>.Fail(
            StatusCodes.Status409Conflict, "ROUTINE_STATE_CHANGED", "例行状态已变化，请刷新后重试。")
    };

    private static ServiceOutcome<WorkerRoutineRecord> ScheduleMissing() =>
        ServiceOutcome<WorkerRoutineRecord>.Fail(
            StatusCodes.Status409Conflict, "ROUTINE_SCHEDULE_INVALID", "例行缺少可用的排程，请删除后重新起草并确认。");

    private static ServiceOutcome<T> InvalidTimezone<T>(string? timezone) =>
        ServiceOutcome<T>.Fail(StatusCodes.Status400BadRequest, "INVALID_TIMEZONE", $"无法识别时区 {timezone}。");

    private static ServiceOutcome<RoutineSchedule> ResolveSchedule(DraftRoutineRequest request, string tenantTimezone)
    {
        var text = request.NaturalLanguageSchedule;
        var sources = (request.Schedule is null ? 0 : 1) + (request.CronOrIntervalSeconds is null ? 0 : 1) + (string.IsNullOrWhiteSpace(text) ? 0 : 1);
        if (sources > 1)
        {
            return ServiceOutcome<RoutineSchedule>.Fail(
                StatusCodes.Status400BadRequest, "SCHEDULE_AMBIGUOUS", "排程文字、固定间隔和结构化排程只能提供一种。");
        }

        var timezone = request.Timezone ?? request.Schedule?.Timezone ?? tenantTimezone;
        if (!RoutineSchedule.TryFindTimeZone(timezone, out _) ||
            (request.Schedule?.Timezone is { } own && own != timezone))
        {
            return InvalidTimezone<RoutineSchedule>(timezone);
        }

        var schedule = request.Schedule is not null
            ? (request.Schedule with { Timezone = timezone }).Normalize()
            : request.CronOrIntervalSeconds is { } seconds
                ? new RoutineSchedule(RoutineSchedule.Interval, timezone, seconds).Normalize()
                : RoutineScheduleParser.TryParse(text, timezone);
        return schedule is not null
            ? ServiceOutcome<RoutineSchedule>.Ok(schedule)
            : ServiceOutcome<RoutineSchedule>.Fail(
                StatusCodes.Status400BadRequest,
                "SCHEDULE_NOT_UNDERSTOOD",
                "没有完全看懂排程。请写成「每天 8:30」「工作日早 8:30」「每周一、周三 14:00」或「每 2 小时」这样的形式。");
    }

    /// <summary>A-16: each routine carries its latest run, so skipped runs are visible without a target session.</summary>
    public async Task<IReadOnlyList<WorkerRoutineRecord>> ListAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var owner = principal.Principal;
        var routines = await store.ListRoutinesForAccountAsync(owner.TenantId, owner.ClientAppId, owner.AccountId, ct).ConfigureAwait(false);
        var result = new List<WorkerRoutineRecord>(routines.Count);
        foreach (var routine in routines)
        {
            var runs = await store.ListRoutineRunsAsync(routine.RoutineId, 1, ct).ConfigureAwait(false);
            result.Add(routine with
            {
                LastRun = runs.FirstOrDefault(),
                // R-2 §3: the same card as when it was drafted, so its owner can still confirm it after leaving the page.
                ConfirmationCard = routine is { Status: "draft", Schedule: not null, NextSlotUtc: not null } ? BuildConfirmationCard(routine) : null
            });
        }
        return result;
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
        // A paused draft could otherwise be resumed without ever being confirmed (R-11).
        if (string.Equals(existing.Status, "draft", StringComparison.Ordinal))
            return ServiceOutcome<WorkerRoutineRecord>.Fail(StatusCodes.Status409Conflict, "ROUTINE_NOT_CONFIRMED", "草稿例行尚未启用，无需暂停。");

        if (!await store.TryPauseRoutineAsync(routineId, ct).ConfigureAwait(false))
            return ActivationFailure<WorkerRoutineRecord>(RoutineActivationResult.StateChanged);
        return await CurrentAsync(routineId, ct).ConfigureAwait(false);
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

        if (string.Equals(existing.Status, "active", StringComparison.Ordinal))
            return ServiceOutcome<WorkerRoutineRecord>.Ok(existing);
        if (existing.Schedule is null)
            return ScheduleMissing();

        // Slots missed while paused are not made up: continue with the next one from now.
        var now = clock.GetUtcNow();
        var nextSlot = existing.Schedule.NextSlotAfter(now, existing.NextSlotUtc ?? now, existing.JitterSeconds);
        return await ActivateAsync(existing, ["paused", "auto_paused"], nextSlot, ct).ConfigureAwait(false);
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

    // --- Scheduler (R-11, S-12, A-15, A-16) ---

    private sealed class SlotRun(WorkerRoutineRecord routine, TenantRoutinePolicyRecord policy, string runId, DateTimeOffset slot, DateTimeOffset now)
    {
        public WorkerRoutineRecord Routine { get; } = routine;
        public TenantRoutinePolicyRecord Policy { get; } = policy;
        public string RunId { get; } = runId;
        public DateTimeOffset Slot { get; } = slot;
        public DateTimeOffset Now { get; } = now;
        public int Reads { get; set; }
        public int ModelCalls { get; set; }
        public bool Protected { get; set; }
    }

    /// <summary>Runs every slot due at <paramref name="nowUtc"/> and waits for all of them.</summary>
    public async Task<IReadOnlyList<RoutineSlotExecutionSummary>> ExecuteDueSlotsAsync(
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var results = await Task.WhenAll(await StartDueSlotsAsync(nowUtc, nowUtc, ct).ConfigureAwait(false)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return results.OfType<RoutineSlotExecutionSummary>().ToArray();
    }

    /// <summary>
    /// Starts every due routine that is not already in flight and returns without waiting, so a slow run never delays
    /// the next poll. The returned tasks do not fault: one routine's error is logged and stays with that routine.
    /// </summary>
    internal async Task<IReadOnlyList<Task<RoutineSlotExecutionSummary?>>> StartDueSlotsAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset? executionTimeUtc,
        CancellationToken ct)
    {
        var due = await store.ListDueActiveRoutinesAsync(nowUtc, ct).ConfigureAwait(false);
        var started = new List<Task<RoutineSlotExecutionSummary?>>(due.Count);
        foreach (var routine in due)
        {
            if (routinesInFlight.TryAdd(routine.RoutineId, 0))
                started.Add(Task.Run(() => RunDueRoutineAsync(routine, nowUtc.ToUniversalTime(), executionTimeUtc, ct), CancellationToken.None));
        }
        return started;
    }

    private async Task<RoutineSlotExecutionSummary?> RunDueRoutineAsync(
        WorkerRoutineRecord routine,
        DateTimeOffset nowUtc,
        DateTimeOffset? executionTimeUtc,
        CancellationToken ct)
    {
        try
        {
            if (routine.Schedule is null || routine.NextSlotUtc is not { } pending)
            {
                await store.TryPauseRoutineAsync(routine.RoutineId, ct).ConfigureAwait(false);
                return null;
            }

            // Downtime across several slots leaves only the most recent one to run (A-15).
            var slot = routine.Schedule.LatestSlotAtOrBefore(nowUtc, pending, routine.JitterSeconds);
            await CloseSupersededSlotsAsync(routine, slot, nowUtc, ct).ConfigureAwait(false);

            if (unverifiedRetries.TryGetValue(routine.RoutineId, out var retry) && retry.Slot == slot && nowUtc < retry.NotBefore &&
                nowUtc - slot <= TimeSpan.FromSeconds(routine.FreshnessWindowSeconds))
            {
                return null;
            }
            return await ExecuteSlotAsync(routine.RoutineId, slot, executionTimeUtc, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Routine {RoutineId} failed to dispatch.", routine.RoutineId);
            return null;
        }
        finally
        {
            routinesInFlight.TryRemove(routine.RoutineId, out _);
        }
    }

    // A slot still waiting for a retry ends when a newer slot takes over, and its outcome is reported like any other.
    private async Task CloseSupersededSlotsAsync(WorkerRoutineRecord routine, DateTimeOffset currentSlot, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var waiting = await store.ListRetryableRoutineRunsBeforeAsync(routine.RoutineId, currentSlot, ct).ConfigureAwait(false);
        if (waiting.Count == 0)
            return;

        var policy = await store.GetOrDefaultTenantRoutinePolicyAsync(routine.TenantId, ct).ConfigureAwait(false);
        foreach (var old in waiting)
        {
            var run = new SlotRun(routine, policy, old.RunId, old.SlotTimeUtc, nowUtc);
            if (old.Status == "skipped_unverified")
                await CloseUnverifiedAsync(run, advance: false).ConfigureAwait(false);
            else
                await FinishAsync(run, "skipped_stale", "等待期间已到下一次运行时间，本次跳过（0 读取、0 模型调用）", null).ConfigureAwait(false);
        }
    }

    private RoutineRunGate TenantGate(TenantRoutinePolicyRecord policy)
    {
        // Half of the global capacity at most, so one slow tenant cannot hold back the others.
        var limit = Math.Min(policy.MaxConcurrentRuns, Math.Max(1, scheduler.MaxConcurrentRuns / 2));
        var gate = tenantGates.GetOrAdd(policy.TenantId, static (_, initial) => new RoutineRunGate(initial), limit);
        gate.SetLimit(limit);
        return gate;
    }

    /// <summary>Executes one `(routineId, slotTimeUtc)` slot at most once.</summary>
    public async Task<RoutineSlotExecutionSummary> ExecuteSlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        DateTimeOffset? nowUtcOverride = null,
        CancellationToken ct = default)
    {
        var slot = slotTimeUtc.ToUniversalTime();
        var routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is not { Status: "active", Schedule: not null })
            return Inactive(routineId, slot);

        // Tenant first: runs queued behind their own tenant's limit must not occupy global capacity.
        var policy = await store.GetOrDefaultTenantRoutinePolicyAsync(routine.TenantId, ct).ConfigureAwait(false);
        using var tenantPermit = await TenantGate(policy).EnterAsync(ct).ConfigureAwait(false);
        using var globalPermit = await globalGate.EnterAsync(ct).ConfigureAwait(false);

        // The user may have paused or deleted it while it waited.
        var nowUtc = (nowUtcOverride ?? clock.GetUtcNow()).ToUniversalTime();
        routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is not { Status: "active", Schedule: not null })
            return Inactive(routineId, slot);

        var age = nowUtc - slot;
        var expired = age > TimeSpan.FromSeconds(routine.FreshnessWindowSeconds);
        if (expired &&
            await store.GetRoutineRunBySlotAsync(routineId, slot, ct).ConfigureAwait(false) is { Status: "skipped_unverified", UserNotice: null } unverified)
        {
            return await CloseUnverifiedAsync(new SlotRun(routine, policy, unverified.RunId, slot, nowUtc), advance: true).ConfigureAwait(false);
        }

        // Atomic claim keyed by UNIQUE(routine_id, slot_time_utc) (R-11, A-15).
        var claim = await store.TryClaimRoutineSlotAsync(
            routineId, slot, $"run_{Guid.NewGuid():N}"[..24], allowRetryOfNonTerminal: true, ct).ConfigureAwait(false);
        if (!claim.Acquired)
        {
            var prior = claim.ExistingRun!;
            // Finished before, but the routine was not moved on (for example the Worker crashed in between).
            if (prior.Status != "running")
                await AdvanceAsync(routine, policy, slot, nowUtc, RoutineFailureEffect.Unchanged).ConfigureAwait(false);
            return new RoutineSlotExecutionSummary(routineId, slot, prior.Status, 0, 0, WasIdempotentDuplicate: true, prior.Detail);
        }

        var run = new SlotRun(routine, policy, claim.ClaimedRun!.RunId, slot, nowUtc);
        if (expired)
        {
            return await FinishAsync(
                run, "skipped_stale",
                $"槽位延迟 {Math.Round(age.TotalSeconds)}s 超出新鲜度窗口 {routine.FreshnessWindowSeconds}s，已跳过（0 读取、0 模型调用）",
                RoutineFailureEffect.Unchanged).ConfigureAwait(false);
        }

        // One run per session at a time: a user turn or another routine keeps this slot queued, never interrupted (A-15).
        var sessionId = routine.TargetSessionId;
        using var place = sessionId is null ? null : occupancy.TryEnter(sessionId, SessionOccupant.Routine);
        if (sessionId is not null && place is null)
            return await QueueBusyAsync(run).ConfigureAwait(false);
        try
        {
            return await ExecuteClaimedSlotAsync(run, claim.ExistingRun?.Status == "skipped_unverified", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Nothing was delivered yet, so the slot may run again after a restart while it is still fresh.
            await FinishAsync(run, "interrupted", "服务停止，本次未完成；恢复后若仍在新鲜度窗口内会重试", null).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Routine {RoutineId} run {RunId} failed.", routineId, run.RunId);
            // R-8, A-10: raw exception text may name internal hosts, so only curated messages reach the user.
            var detail = ex is AgentCoreException ? ex.Message : $"例行执行失败（{ex.GetType().Name}）";
            return await FinishAsync(run, "failed", detail, RoutineFailureEffect.Increment).ConfigureAwait(false);
        }
    }

    private async Task<RoutineSlotExecutionSummary> ExecuteClaimedSlotAsync(SlotRun run, bool retryOfUnverified, CancellationToken ct)
    {
        var routine = run.Routine;

        // R-11, A-16: verify employment immediately before every run.
        var account = await store.GetAccountAsync(routine.TenantId, routine.AccountId, ct).ConfigureAwait(false);
        var employment = account is not { Status: WorkerAccountStatus.Active }
            ? new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.ConfirmedInactive, "本地账号已停用或离职")
            : await CheckEmploymentAsync(routine, account, ct).ConfigureAwait(false);

        switch (WorkerLifecyclePolicy.EvaluateRoutineCheck(employment.Status))
        {
            case WorkerRoutineDecision.DisableAndStop:
                // R-9 §1, §2: a suspension keeps the routine so it can be resumed after a restore; only leaving for good ends it.
                if (account is null or { Status: WorkerAccountStatus.Offboarded })
                    await store.DisableRoutineAsync(routine.RoutineId, run.Slot, CancellationToken.None).ConfigureAwait(false);
                else
                    await store.TryPauseRoutineAsync(routine.RoutineId, CancellationToken.None).ConfigureAwait(false);
                var disabled = await FinishAsync(
                    run, "disabled_inactive", "已确认账号停用或离职，立即停跑例行（0 读取、0 模型调用）", null).ConfigureAwait(false);
                if (account is { Status: WorkerAccountStatus.Active })
                {
                    var system = new AuthenticatedAdminPrincipal(WorkerAdminKind.PlatformOps, "routine-scheduler", routine.TenantId);
                    await lifecycleService.SuspendAccountAsync(routine.TenantId, routine.AccountId, system, CancellationToken.None).ConfigureAwait(false);
                }
                return disabled;

            case WorkerRoutineDecision.Run:
                break;

            default:
                unverifiedRetries[routine.RoutineId] = (run.Slot, run.Now + scheduler.UnverifiedRetryDelay);
                if (!retryOfUnverified)
                    await AuditAsync(run, "routine.employment_check_unreachable", "skipped_unverified", new { detail = employment.Detail }).ConfigureAwait(false);
                return await FinishAsync(
                    run, "skipped_unverified", $"{UnverifiedNotice}，本次暂未执行（0 读取、0 模型调用），将在新鲜度窗口内重试", null).ConfigureAwait(false);
        }
        unverifiedRetries.TryRemove(routine.RoutineId, out _);

        PrecheckTool? precheck = null;
        if (!string.IsNullOrWhiteSpace(routine.PrecheckToolName))
        {
            // R-2 §3: re-checked on every run, because an administrator may have re-registered the tool as a write.
            precheck = await ResolvePrecheckToolAsync(routine.TenantId, routine.PrecheckToolName, ct).ConfigureAwait(false);
            if (precheck.ErrorCode is not null)
                return await FinishAsync(run, "failed", precheck.ErrorMessage!, RoutineFailureEffect.Increment).ConfigureAwait(false);
        }

        using var lease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: $"rtn_call_{run.RunId}",
                TenantId: routine.TenantId,
                AccountId: routine.AccountId,
                SessionId: routine.TargetSessionId ?? routine.RoutineId,
                TaskId: run.RunId,
                Kind: "routine",
                ToolName: routine.PrecheckToolName),
            ct);
        try
        {
            // R-9: a suspension that landed before the lease existed could not cancel it.
            var live = await store.GetAccountAsync(routine.TenantId, routine.AccountId, lease.Token).ConfigureAwait(false);
            if (live is not { Status: WorkerAccountStatus.Active } || live.AuthGeneration != account!.AuthGeneration)
                return await FinishAsync(run, "skipped_inactive", "账号状态已变化，本次未执行（0 读取、0 模型调用）", RoutineFailureEffect.Unchanged).ConfigureAwait(false);

            return await RunVerifiedAsync(run, live, precheck, lease.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            return await FinishAsync(run, "failed", $"本次运行被中止（{lease.CancellationReason}）", RoutineFailureEffect.Unchanged).ConfigureAwait(false);
        }
    }

    private async Task<EmploymentStatusCheckResult> CheckEmploymentAsync(WorkerRoutineRecord routine, AccountRecord account, CancellationToken ct)
    {
        try
        {
            return await employmentStatusClient.CheckStatusAsync(
                routine.TenantId, routine.AccountId, checked((int)account.AuthGeneration), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmploymentStatusCheckResult(WorkerRoutineCheckStatus.UnreachableOrError, $"企业核验异常（{ex.GetType().Name}）");
        }
    }

    private async Task<bool> RequiresProtectionAsync(WorkerRoutineRecord routine, CancellationToken ct)
    {
        async Task<bool> Enabled(string profileId) =>
            (await profileService.FindEffectiveProfileAsync(routine.TenantId, profileId, ct).ConfigureAwait(false))
                ?.EffectivePhishingDefenseMode != PhishingDefenseMode.Off;
        if (await Enabled(WorkerProfileService.DefaultProfileId).ConfigureAwait(false)) return true;
        if (routine.TargetSessionId is null) return false;
        var target = await store.GetSessionByIdAsync(routine.TargetSessionId, ct).ConfigureAwait(false);
        if (target is null || target.TenantId != routine.TenantId || target.OriginClientAppId != routine.ClientAppId ||
            target.AccountId != routine.AccountId) return true;
        return target.ProfileId != WorkerProfileService.DefaultProfileId && await Enabled(target.ProfileId).ConfigureAwait(false);
    }

    private async Task<bool> ProtectAsync(SlotRun run, CancellationToken ct) =>
        run.Protected = run.Protected || await RequiresProtectionAsync(run.Routine, ct).ConfigureAwait(false);

    private Task AuditFindingAsync(SlotRun run, string source, ScreeningResult finding) =>
        AuditAsync(run, "phishing.routine_" + source, finding.IsBlocked ? "blocked" : "warning", new
        {
            ruleIds = finding.RuleIds, categories = finding.Categories, matchCount = finding.Matches.Count
        });

    private async Task<RoutineSlotExecutionSummary> RefuseAsync(
        SlotRun run, string source, ScreeningResult finding, string reason)
    {
        await AuditFindingAsync(run, source, finding).ConfigureAwait(false);
        return await FinishAsync(run, "failed", reason, RoutineFailureEffect.Unchanged, reason).ConfigureAwait(false);
    }

    private async Task<RoutineSlotExecutionSummary> RunVerifiedAsync(SlotRun run, AccountRecord account, PrecheckTool? precheck, CancellationToken ct)
    {
        var routine = run.Routine;

        var outbound = RoutineScreening.Outbound(routine);
        if (await ProtectAsync(run, ct).ConfigureAwait(false) && outbound.IsBlocked)
            return await RefuseAsync(run, "prompt", outbound, RoutineScreening.PromptBlocked).ConfigureAwait(false);

        // R-8 §2, R-11: single-use token for Purpose=routine; when it is refused the run is skipped, never moved to a service account.
        var exchange = await tokenExchangeClient.ExchangeAsync(
            new TokenExchangeRequest(
                TenantId: routine.TenantId,
                AccountId: routine.AccountId,
                AuthGeneration: account.AuthGeneration,
                TargetTool: routine.PrecheckToolName ?? "routine_context_read",
                Purpose: TokenExchangePurpose.Routine,
                RoutineId: routine.RoutineId),
            ct).ConfigureAwait(false);
        if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
        {
            return await FinishAsync(
                run, "skipped_exchange_denied",
                $"企业侧拒绝例行用途单次换票（{exchange.ErrorCode ?? "ROUTINE_PURPOSE_DENIED"}），已跳过本次且绝不使用服务账号",
                RoutineFailureEffect.Unchanged).ConfigureAwait(false);
        }

        var watermark = SensitivityLevel.Public;
        var userPrompt = routine.PromptText;
        var inputFinding = ScreeningResult.Clean;
        var warned = false;
        if (precheck is not null)
        {
            run.Reads++;
            var outcome = await ExecutePrecheckToolAsync(run, precheck, account, exchange.SingleUseToken, ct).ConfigureAwait(false);
            inputFinding = RoutineScreening.Inbound(outcome.Succeeded ? outcome.Output : outcome.ErrorMessage);
            if (await ProtectAsync(run, ct).ConfigureAwait(false))
            {
                if (outbound.IsBlocked)
                    return await RefuseAsync(run, "prompt", outbound, RoutineScreening.PromptBlocked).ConfigureAwait(false);
                if (inputFinding.IsBlocked)
                    return await RefuseAsync(run, "tool", inputFinding, CredentialPhishingScreener.InboundToolBlockReplacement).ConfigureAwait(false);
                if (inputFinding.HasWarning)
                {
                    warned = true;
                    await AuditFindingAsync(run, "tool", inputFinding).ConfigureAwait(false);
                }
            }
            if (!outcome.Succeeded)
                return await FinishAsync(run, "failed", warned ? CredentialPhishingScreener.InboundToolWarningPrefix : outcome.ErrorMessage!,
                    RoutineFailureEffect.Increment).ConfigureAwait(false);
            if (IsEmptyTodoPayload(outcome.Output))
                return await FinishAsync(run, "skipped_empty", "前置待办检查为空，静默短路跳过（0 模型调用）", RoutineFailureEffect.Reset).ConfigureAwait(false);

            watermark = WorkerTaintPolicy.SessionIngest(watermark, outcome.Sensitivity);
            userPrompt = $"{routine.PromptText}\n\n[前置企业待办数据]\n{outcome.Output}";
            if (warned) userPrompt = CredentialPhishingScreener.InboundToolWarningPrefix + "\n" + userPrompt;
        }

        if (await store.GetRoutineByIdAsync(routine.RoutineId, ct).ConfigureAwait(false) is null)
            return Deleted(run);

        // Personal memory comes from the routine owner's (TenantId, ClientAppId, AccountId) partition.
        var owner = new AuthenticatedDataPrincipal(
            new WorkerPrincipal(routine.TenantId, routine.ClientAppId, routine.AccountId, account.AuthGeneration),
            account);
        var profile = await profileService.FindEffectiveProfileAsync(routine.TenantId, WorkerProfileService.DefaultProfileId, ct).ConfigureAwait(false)
            ?? throw new AgentCoreException("PROFILE_NOT_FOUND", "配置不存在。");
        var model = await ResolveModelAsync(routine.TenantId, profile, ct).ConfigureAwait(false)
            ?? throw new AgentCoreException("ROUTINE_NO_MODEL", NoModelMessage);
        // R-3 §1 / M11 R-4: incognito sessions never read/write memory; routine turns also keep static System Prompt
        // decoupled from personal memory and inject bounded memory blocks into user-turn messages.
        var target = routine.TargetSessionId is null ? null : await store.GetSessionByIdAsync(routine.TargetSessionId, ct).ConfigureAwait(false);
        var memoryProjection = await memoryService.ProjectTurnAsync(
            owner,
            sessionIncognito: target?.Incognito ?? false,
            currentTurnQuery: userPrompt,
            targetModelMaxLevel: model.EffectiveMaxSensitivity,
            effectiveMaxInputBytes: model.EffectiveMaxInputBytes,
            priorSnapshots: [],
            lastCompactionSummarySeq: null,
            sessionWatermark: watermark,
            ct: ct).ConfigureAwait(false);
        watermark = WorkerTaintPolicy.TurnStartLevel(watermark, memoryProjection.HighestInjectedSensitivity, SensitivityLevel.Public);

        var assembled = promptAssembler is LayeredPromptAssembler layered
            ? layered.AssembleStaticPrefix(
                layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                layer1BusinessPrompt: profile.Layer1Prompt,
                whiteLabelVariables: profile.WhiteLabelVariables,
                activeSkills: [],
                effectiveMaxInputBytes: model.EffectiveMaxInputBytes)
            : promptAssembler.Assemble(new PromptAssemblyInput(
                Layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                Layer1BusinessPrompt: profile.Layer1Prompt,
                WhiteLabelVariables: profile.WhiteLabelVariables,
                ActiveSkills: [],
                PersonalMemoryItems: [],
                EffectiveMaxInputBytes: model.EffectiveMaxInputBytes,
                TargetModelMaxSensitivity: model.EffectiveMaxSensitivity));

        var routineMessages = new List<CoreModelMessage>(3);
        if (!string.IsNullOrEmpty(memoryProjection.NewPinnedBlock))
            routineMessages.Add(new CoreModelMessage("user", memoryProjection.NewPinnedBlock));
        if (!string.IsNullOrEmpty(memoryProjection.NewRecallBlock))
            routineMessages.Add(new CoreModelMessage("user", memoryProjection.NewRecallBlock));
        routineMessages.Add(new CoreModelMessage("user", userPrompt));

        var tenant = await store.EnsureTenantAsync(routine.TenantId, false, ct).ConfigureAwait(false);
        if (await ProtectAsync(run, ct).ConfigureAwait(false))
        {
            if (outbound.IsBlocked)
                return await RefuseAsync(run, "prompt", outbound, RoutineScreening.PromptBlocked).ConfigureAwait(false);
            if (inputFinding.IsBlocked)
                return await RefuseAsync(run, "tool", inputFinding, CredentialPhishingScreener.InboundToolBlockReplacement).ConfigureAwait(false);
            if (!warned && inputFinding.HasWarning)
            {
                await AuditFindingAsync(run, "tool", inputFinding).ConfigureAwait(false);
                routineMessages[^1] = new CoreModelMessage("user", CredentialPhishingScreener.InboundToolWarningPrefix + "\n" + userPrompt);
            }
        }
        var routed = await modelPool.CompleteWithRoutingAsync(
            new RoutedModelCallRequest(
                TenantId: routine.TenantId,
                AccountId: routine.AccountId,
                SessionId: routine.TargetSessionId ?? routine.RoutineId,
                TaskId: run.RunId,
                ModelAliasId: model.AliasId,
                TurnWatermark: watermark,
                AcceptedBoundary: new WorkerBoundaryPolicy(true, true, (int)SensitivityLevel.Secret, tenant.CrossClientSessionRead, tenant.PersonalMcpEnabled),
                SystemPrompt: assembled.SystemPrompt,
                Messages: routineMessages,
                Tools: []),
            static (_, _) => Task.CompletedTask,
            ct).ConfigureAwait(false);
        run.ModelCalls++;

        if (await store.GetRoutineByIdAsync(routine.RoutineId, CancellationToken.None).ConfigureAwait(false) is null)
            return Deleted(run);
        var reply = routed.Response.Text;
        if (await ProtectAsync(run, CancellationToken.None).ConfigureAwait(false))
        {
            var result = RoutineScreening.Inbound(reply);
            if (result.IsBlocked)
                return await RefuseAsync(run, "assistant", result, CredentialPhishingScreener.InboundAssistantBlockReplacement).ConfigureAwait(false);
            if (result.HasWarning)
            {
                await AuditFindingAsync(run, "assistant", result).ConfigureAwait(false);
                reply = CredentialPhishingScreener.InboundAssistantWarningBanner + "\n" + reply;
            }
        }
        await DeliverAsync(run, reply, watermark).ConfigureAwait(false);
        return await FinishAsync(run, "completed", reply, RoutineFailureEffect.Reset).ConfigureAwait(false);
    }

    private const string NoModelMessage = "没有可供例行使用的模型，请管理员检查模型别名与默认配置。";

    /// <summary>
    /// R-4, R-7: a routine follows the same default profile as a normal turn. It takes the built-in internal alias if the
    /// tenant has it, otherwise the allowed alias that may carry the most sensitive content.
    /// </summary>
    private async Task<ResolvedModelAlias?> ResolveModelAsync(string tenantId, WorkerAgentProfileRecord profile, CancellationToken ct)
    {
        var allowed = profile.CurrentRevision > 0 && profile.AllowedModelAliases.Count > 0 ? profile.AllowedModelAliases : null;
        var choice = (await modelPool.ListVisibleAliasesForDataPlaneAsync(tenantId, ct).ConfigureAwait(false))
            .Where(a => a.EffectiveMaxInputBytes > 0 && (allowed is null || allowed.Contains(a.AliasId, StringComparer.Ordinal)))
            .OrderByDescending(a => a.AliasId == WorkerModelRegistry.DefaultInternalAlias)
            .ThenByDescending(a => a.EffectiveMaxSensitivity)
            .ThenBy(a => a.AliasId, StringComparer.Ordinal)
            .FirstOrDefault();
        return choice is null ? null : await modelPool.ResolveAliasForTenantAsync(tenantId, choice.AliasId, ct).ConfigureAwait(false);
    }

    private async Task DeliverAsync(SlotRun run, string text, SensitivityLevel watermark)
    {
        var routine = run.Routine;
        if (routine.TargetSessionId is null)
            return;
        var session = await store.GetSessionByIdAsync(routine.TargetSessionId, CancellationToken.None).ConfigureAwait(false);
        // An archived session takes no new content; the result stays in the run record.
        if (session is null or { Archived: true } ||
            session.TenantId != routine.TenantId ||
            session.OriginClientAppId != routine.ClientAppId ||
            session.AccountId != routine.AccountId)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            routineId = routine.RoutineId,
            routineName = routine.Name,
            runId = run.RunId,
            slotTimeUtc = run.Slot,
            text
        }, CoreDigest.Json);
        var saved = await store.AppendEntryAsync(
            sessionId: session.SessionId,
            expectedRevision: null,
            role: "assistant",
            kind: "routine_result",
            content: text,
            payloadJson: payload,
            taskId: run.RunId,
            raiseWatermark: watermark,
            ct: CancellationToken.None).ConfigureAwait(false);
        eventBus.Publish(session.SessionId, "routine.completed", WorkerEntryCursor.WithFinalSeq(payload, saved.LastCommitted()));
    }

    private static RoutineSlotExecutionSummary Inactive(string routineId, DateTimeOffset slot) =>
        new(routineId, slot, "skipped_inactive", 0, 0, false, "例行不存在或未启用，不执行");

    private static RoutineSlotExecutionSummary Deleted(SlotRun run) =>
        new(run.Routine.RoutineId, run.Slot, "skipped_inactive", run.ModelCalls, run.Reads, false, "例行在运行期间已被删除，结果不投递");

    private Task<RoutineSlotExecutionSummary> QueueBusyAsync(SlotRun run) =>
        FinishAsync(run, "queued_busy", "目标会话正在运行，已排队等待，不打断", null);

    /// <summary>
    /// Records a run's outcome. With <paramref name="close"/> the routine moves on to its next slot; without it the slot
    /// stays open (or the caller has already settled the routine).
    /// </summary>
    private async Task<RoutineSlotExecutionSummary> FinishAsync(
        SlotRun run, string status, string detail, RoutineFailureEffect? close, string? userNotice = null)
    {
        var written = await store.CompleteRoutineRunAsync(
            new WorkerRoutineRunRecord(run.RunId, run.Routine.RoutineId, run.Slot, status, run.ModelCalls, run.Reads, detail, run.Now, userNotice),
            CancellationToken.None).ConfigureAwait(false);

        if (written.Status != status) close = RoutineFailureEffect.Unchanged;
        if (close is { } effect)
        {
            var after = await AdvanceAsync(run.Routine, run.Policy, run.Slot, run.Now, effect).ConfigureAwait(false);
            if (effect == RoutineFailureEffect.Increment && after?.Status == "auto_paused")
            {
                await AuditAsync(run, "routine.auto_paused", "auto_paused", new
                {
                    consecutiveFailures = after.ConsecutiveFailures,
                    threshold = run.Policy.MaxConsecutiveFailures
                }).ConfigureAwait(false);
            }
        }
        return new RoutineSlotExecutionSummary(run.Routine.RoutineId, run.Slot, written.Status, run.ModelCalls, run.Reads, false, written.Detail);
    }

    private Task<WorkerRoutineRecord?> AdvanceAsync(
        WorkerRoutineRecord routine, TenantRoutinePolicyRecord policy, DateTimeOffset slot, DateTimeOffset now, RoutineFailureEffect effect) =>
        store.RecordRoutineSlotAsync(
            routine.RoutineId,
            slot,
            routine.Schedule!.NextSlotAfter(slot > now ? slot : now, slot, routine.JitterSeconds),
            effect,
            policy.MaxConsecutiveFailures,
            CancellationToken.None);

    // R-11, A-16: retries are over. The notice is stored with the run, so the user sees it even without a target
    // session, and the administrator is alerted once per slot. It never counts as a routine failure.
    private async Task<RoutineSlotExecutionSummary> CloseUnverifiedAsync(SlotRun run, bool advance)
    {
        const string detail = $"{UnverifiedNotice}，本次未执行且不再重试（0 读取、0 模型调用）；已告警管理员，未计入连续失败自动暂停";
        var summary = await FinishAsync(
            run, "skipped_unverified", detail, advance ? RoutineFailureEffect.Unchanged : null, UnverifiedNotice).ConfigureAwait(false);
        unverifiedRetries.TryRemove(run.Routine.RoutineId, out _);

        if (run.Routine.TargetSessionId is { } sessionId)
        {
            eventBus.Publish(sessionId, "routine.unverifiedNotice", JsonSerializer.Serialize(new
            {
                routineId = run.Routine.RoutineId,
                routineName = run.Routine.Name,
                slotTimeUtc = run.Slot,
                notice = UnverifiedNotice,
                detail
            }, CoreDigest.Json));
        }

        await AuditAsync(run, "routine.employment_unverified_alert", "admin_alerted", new { userNotice = UnverifiedNotice }).ConfigureAwait(false);
        return summary;
    }

    private Task AuditAsync(SlotRun run, string action, string outcome, object details) =>
        store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: run.Routine.TenantId,
            ActorKind: "system",
            ActorId: "routine-scheduler",
            Action: action,
            TargetRef: $"routine:{run.Routine.RoutineId}",
            Outcome: outcome,
            DetailsJson: JsonSerializer.Serialize(new
            {
                routineId = run.Routine.RoutineId,
                accountId = run.Routine.AccountId,
                slotTimeUtc = run.Slot,
                details
            }, CoreDigest.Json),
            CreatedAtUtc: run.Now), CancellationToken.None);

    // --- Read-only precheck tool (R-2 §3, R-7, R-11) ---

    private sealed record PrecheckTool(WorkerEnterpriseMcpToolRecord? Enterprise, string? ErrorCode = null, string? ErrorMessage = null);

    private async Task<PrecheckTool> ResolvePrecheckToolAsync(string tenantId, string toolName, CancellationToken ct)
    {
        // The tenant's registered enterprise tool wins over an in-process tool of the same name.
        var enterprise = await enterpriseMcp.GetToolAsync(tenantId, toolName, ct).ConfigureAwait(false);
        var descriptor = enterprise is null ? toolGateway.FindTool(toolName) : null;
        if (enterprise is null ? descriptor is null : !enterprise.Enabled)
            return new PrecheckTool(null, "PRECHECK_TOOL_UNAVAILABLE", $"前置检查工具 {toolName} 不存在或已停用。");
        if (enterprise?.IsWrite ?? descriptor!.IsWriteOrSideEffect)
            return new PrecheckTool(null, "PRECHECK_TOOL_IS_WRITE", $"工具 {toolName} 会写入数据，不能用作例行的前置检查（R-2）。");
        // R-4, R-11: a run uses the default profile, so it may use only the tools that profile enables.
        var profile = await profileService.FindEffectiveProfileAsync(tenantId, WorkerProfileService.DefaultProfileId, ct).ConfigureAwait(false);
        if (profile is null || !profile.AllowsTool(toolName))
            return new PrecheckTool(null, "PRECHECK_TOOL_NOT_ALLOWED", $"默认配置没有启用工具 {toolName}，不能用作例行的前置检查（R-4）。");
        return new PrecheckTool(enterprise);
    }

    private async Task<(bool Succeeded, string Output, SensitivityLevel Sensitivity, string? ErrorMessage)> ExecutePrecheckToolAsync(
        SlotRun run,
        PrecheckTool tool,
        AccountRecord account,
        string singleUseRoutineToken,
        CancellationToken ct)
    {
        var routine = run.Routine;
        if (tool.Enterprise is { } enterprise)
        {
            var response = await enterpriseMcp.DispatchRoutineReadAsync(enterprise, account, singleUseRoutineToken, ct).ConfigureAwait(false);
            return response.Succeeded
                ? (true, response.Output, WorkerTaintPolicy.ClassifyRawToolOutputTag(enterprise.DefaultSensitivity, response.RawSensitivityTag), null)
                : (false, string.Empty, SensitivityLevel.Public, response.EnterpriseForbidden
                    ? response.Output
                    : $"前置检查工具 {enterprise.ToolName} 调用失败（{response.ErrorCode ?? "ENTERPRISE_ERROR"}）");
        }

        using var tokenScope = DelegatedToolTokenScope.Enter(singleUseRoutineToken);
        var result = await toolGateway.ExecuteAsync(new ToolExecutionRequest(
            Partition: new AgentPartitionKey(routine.TenantId, routine.ClientAppId, routine.AccountId),
            SessionId: routine.TargetSessionId ?? routine.RoutineId,
            TaskId: run.RunId,
            ToolCallId: $"pre_{run.RunId}",
            ToolName: routine.PrecheckToolName!,
            ArgumentsJson: "{}",
            CurrentSessionWatermark: SensitivityLevel.Public), ct).ConfigureAwait(false);
        return result.Succeeded
            ? (true, result.Output, result.EffectiveSensitivity, null)
            : (false, string.Empty, result.EffectiveSensitivity, $"前置检查工具 {routine.PrecheckToolName} 调用失败（{result.ErrorCode ?? "TOOL_ERROR"}）");
    }

    private async Task<WorkerRoutineRecord?> GetOwnedRoutineAsync(
        AuthenticatedDataPrincipal principal,
        string routineId,
        CancellationToken ct)
    {
        var routine = await store.GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is null ||
            !string.Equals(routine.TenantId, principal.Principal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(routine.ClientAppId, principal.Principal.ClientAppId, StringComparison.Ordinal) ||
            !string.Equals(routine.AccountId, principal.Principal.AccountId, StringComparison.Ordinal))
        {
            return null;
        }
        return routine;
    }

    private static int MaxJitterSeconds(int intervalSeconds) => Math.Min(300, Math.Max(1, intervalSeconds / 10));

    public static int ComputeDeterministicJitterSeconds(string routineId, int intervalSeconds)
    {
        var maxJitter = MaxJitterSeconds(intervalSeconds);
        var hash = SHA256.HashData(CoreDigest.Utf8.GetBytes(routineId));
        var raw = BinaryPrimitives.ReadUInt32BigEndian(hash);
        return (int)(raw % (uint)maxJitter);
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

    private static RoutineConfirmationCardView BuildConfirmationCard(WorkerRoutineRecord r) =>
        new(
            RoutineId: r.RoutineId,
            Name: r.Name,
            PromptText: r.PromptText,
            ScheduleSummary: r.Schedule!.Summary(),
            CronOrIntervalSeconds: r.CronOrIntervalSeconds,
            Timezone: r.Timezone,
            FreshnessWindowSeconds: r.FreshnessWindowSeconds,
            PrecheckToolName: r.PrecheckToolName,
            TargetSessionId: r.TargetSessionId,
            Schedule: r.Schedule,
            JitterSeconds: r.JitterSeconds,
            NextRunUtc: r.NextSlotUtc!.Value,
            NextRunLocal: RoutineSchedule.FormatLocal(r.NextSlotUtc.Value, r.Timezone),
            PayloadSha256: ComputeCardSha256(r));

    // Everything the card shows, including the normalized schedule and the first run (R-2 §3).
    private static string ComputeCardSha256(WorkerRoutineRecord r) =>
        CoreDigest.ObjectSha256(new
        {
            r.RoutineId,
            r.Name,
            r.PromptText,
            r.Schedule,
            r.Timezone,
            r.JitterSeconds,
            r.FreshnessWindowSeconds,
            r.PrecheckToolName,
            r.TargetSessionId,
            FirstSlotUtc = r.NextSlotUtc?.UtcTicks
        });
}
