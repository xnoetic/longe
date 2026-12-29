using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.ControlPlane;

// F-3, D-88, R-4 §1–§2, R-5, S-7, A-7.
// Tenant-scoped Agent Profile & Layered System Prompt service:
// - Immutable Layer 0 safety base (rejects clearing/override with LAYER0_IMMUTABLE).
// - Pre-publish fixed-header capacity trial across EVERY allowed model alias (<= 64 KiB and >= 40% remaining window)
//   naming exact offending alias and overflow bytes.
// - Diff preview, immutable monotonic revisions, one-click rollback, and immediate tool-tightening cancellation.

public sealed record ProfileProposalRequest(
    string? Layer1Prompt = null,
    IReadOnlyDictionary<string, string>? WhiteLabelVariables = null,
    IReadOnlyList<string>? AlwaysOnSkillIds = null,
    IReadOnlyList<string>? AllowedModelAliases = null,
    IReadOnlyList<string>? EnabledToolNames = null,
    string? Layer0SafetyBaseOverride = null,
    bool ClearLayer0 = false,
    PhishingDefenseMode? PhishingDefenseMode = null,
    bool? ExternalZeroPermission = null);

public sealed record RollbackProfileRequest(long? TargetRevision = null);

public sealed record AliasOverflowDetail(
    string AliasId,
    int EffectiveMaxInputBytes,
    int TotalFixedBytes,
    int MaxFixedBytes,
    int MaxAllowedForWindowBytes,
    int OverflowBytes,
    bool Fits,
    string? FailureReason = null);

public sealed record ProfilePreviewResponse(
    string ProfileId,
    long CurrentRevision,
    long NextRevision,
    string UnifiedDiff,
    bool CapacityFitsAllAliases,
    IReadOnlyList<AliasOverflowDetail> AliasBudgetChecks);

public sealed record ProfilePublishResponse(
    WorkerAgentProfileRecord Profile,
    IReadOnlyList<AliasOverflowDetail> AliasBudgetChecks);

public sealed class WorkerProfileService
{
    private readonly IWorkerStore store;
    private readonly IPromptAssemblerPort promptAssembler;
    private readonly WorkerSkillCatalogService skillCatalog;
    private readonly WorkerModelPoolService modelPool;
    private readonly WorkerActiveCallRegistry activeCalls;
    private readonly TimeProvider clock;

    public WorkerProfileService(
        IWorkerStore store,
        IPromptAssemblerPort promptAssembler,
        WorkerSkillCatalogService skillCatalog,
        WorkerModelPoolService modelPool,
        WorkerActiveCallRegistry activeCalls,
        TimeProvider? timeProvider = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.promptAssembler = promptAssembler ?? throw new ArgumentNullException(nameof(promptAssembler));
        this.skillCatalog = skillCatalog ?? throw new ArgumentNullException(nameof(skillCatalog));
        this.modelPool = modelPool ?? throw new ArgumentNullException(nameof(modelPool));
        this.activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
        clock = timeProvider ?? TimeProvider.System;

        // Wire always-on skill updates back into Profile fixed-header budget validation (R-5, A-7, A-8).
        this.skillCatalog.SetCapacityValidator(ValidateAlwaysOnSkillImpactAsync);
    }

    public const string DefaultProfileId = "default";

    /// <summary>
    /// R-4: The published profile, or the implicit `default` one before anything was published.
    /// Any other unknown id returns null; callers refuse it instead of guessing a profile.
    /// </summary>
    public async Task<WorkerAgentProfileRecord?> FindEffectiveProfileAsync(
        string tenantId,
        string? profileId,
        CancellationToken ct = default)
    {
        var id = NormalizeId(profileId);
        return await store.GetAgentProfileAsync(tenantId, id, ct).ConfigureAwait(false)
            ?? (id == DefaultProfileId ? await BuildUnpublishedProfileAsync(tenantId, id, ct).ConfigureAwait(false) : null);
    }

    private static string NormalizeId(string? profileId) =>
        string.IsNullOrWhiteSpace(profileId) ? DefaultProfileId : profileId.Trim();

    /// <summary>
    /// Revision 0: what a tenant has before its first publish. It offers every model alias the tenant can see and does not
    /// restrict tools or resident skills. For other ids it only serves as the base a first publish is merged onto.
    /// </summary>
    private async Task<WorkerAgentProfileRecord> BuildUnpublishedProfileAsync(string tenantId, string id, CancellationToken ct)
    {
        var defaultAliases = (await modelPool.ListVisibleAliasesForDataPlaneAsync(tenantId, ct).ConfigureAwait(false))
            .Select(a => a.AliasId)
            .ToArray();
        var digest = ComputeProfileDigest(string.Empty, new Dictionary<string, string>(), null, defaultAliases, null, PhishingDefenseMode.Off, false);
        return new WorkerAgentProfileRecord(
            TenantId: tenantId,
            ProfileId: id,
            CurrentRevision: 0,
            Layer1Prompt: string.Empty,
            WhiteLabelVariables: new Dictionary<string, string>(StringComparer.Ordinal),
            AlwaysOnSkillIds: null,
            AllowedModelAliases: defaultAliases,
            EnabledToolNames: null,
            ContentDigest: digest,
            UpdatedAtUtc: clock.GetUtcNow(),
            PhishingDefenseMode: PhishingDefenseMode.Off,
            ExternalZeroPermission: false);
    }

    private async Task<WorkerAgentProfileRecord> GetPublishBaseAsync(string tenantId, string profileId, CancellationToken ct) =>
        await store.GetAgentProfileAsync(tenantId, profileId, ct).ConfigureAwait(false)
        ?? await BuildUnpublishedProfileAsync(tenantId, profileId, ct).ConfigureAwait(false);

    public Task<IReadOnlyList<WorkerAgentProfileRecord>> ListProfilesAsync(string tenantId, CancellationToken ct = default) =>
        store.ListAgentProfilesAsync(tenantId, ct);

    public Task<IReadOnlyList<WorkerProfileRevisionRecord>> ListRevisionsAsync(
        string tenantId,
        string profileId,
        CancellationToken ct = default) =>
        store.ListProfileRevisionsAsync(tenantId, profileId, ct);

    public async Task<ServiceOutcome<ProfilePreviewResponse>> PreviewDiffAsync(
        string tenantId,
        string profileId,
        ProfileProposalRequest proposal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var layer0Check = ValidateLayer0Immutability(proposal);
        if (!layer0Check.Succeeded)
            return ServiceOutcome<ProfilePreviewResponse>.Fail(layer0Check.StatusCode, layer0Check.ErrorCode!, layer0Check.ErrorMessage!);

        var current = await GetPublishBaseAsync(tenantId, NormalizeId(profileId), ct).ConfigureAwait(false);
        var merged = MergeProposal(current, proposal);
        var phishingCheck = ValidatePhishingDefensePolicy(merged);
        if (!phishingCheck.Succeeded)
            return ServiceOutcome<ProfilePreviewResponse>.Fail(phishingCheck.StatusCode, phishingCheck.ErrorCode!, phishingCheck.ErrorMessage!);

        var capacity = await EvaluateCapacityAsync(
            tenantId,
            merged.Layer1Prompt,
            merged.WhiteLabelVariables,
            merged.AlwaysOnSkillIds,
            merged.AllowedModelAliases,
            overrideSkills: null,
            ct).ConfigureAwait(false);

        if (!capacity.Succeeded)
            return ServiceOutcome<ProfilePreviewResponse>.Fail(capacity.StatusCode, capacity.ErrorCode!, capacity.ErrorMessage!);

        var diff = BuildUnifiedDiff(current, merged);
        var checks = capacity.Value.Checks;
        return ServiceOutcome<ProfilePreviewResponse>.Ok(new ProfilePreviewResponse(
            ProfileId: current.ProfileId,
            CurrentRevision: current.CurrentRevision,
            NextRevision: current.CurrentRevision + 1,
            UnifiedDiff: diff,
            CapacityFitsAllAliases: capacity.Value.AllFit,
            AliasBudgetChecks: checks));
    }

    public async Task<ServiceOutcome<ProfilePublishResponse>> PublishAsync(
        string tenantId,
        string profileId,
        ProfileProposalRequest proposal,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var layer0Check = ValidateLayer0Immutability(proposal);
        if (!layer0Check.Succeeded)
            return ServiceOutcome<ProfilePublishResponse>.Fail(layer0Check.StatusCode, layer0Check.ErrorCode!, layer0Check.ErrorMessage!);

        var id = NormalizeId(profileId);
        var current = await GetPublishBaseAsync(tenantId, id, ct).ConfigureAwait(false);
        var merged = MergeProposal(current, proposal);
        var phishingCheck = ValidatePhishingDefensePolicy(merged);
        if (!phishingCheck.Succeeded)
            return ServiceOutcome<ProfilePublishResponse>.Fail(phishingCheck.StatusCode, phishingCheck.ErrorCode!, phishingCheck.ErrorMessage!);

        var capacity = await EvaluateCapacityAsync(
            tenantId,
            merged.Layer1Prompt,
            merged.WhiteLabelVariables,
            merged.AlwaysOnSkillIds,
            merged.AllowedModelAliases,
            overrideSkills: null,
            ct).ConfigureAwait(false);

        if (!capacity.Succeeded)
            return ServiceOutcome<ProfilePublishResponse>.Fail(capacity.StatusCode, capacity.ErrorCode!, capacity.ErrorMessage!);

        if (!capacity.Value.AllFit)
        {
            var firstFail = capacity.Value.Checks.First(c => !c.Fits);
            var detail = $"Profile {id} 固定头体量 {firstFail.TotalFixedBytes} 字节无法放入模型别名 {firstFail.AliasId}" +
                         $"（窗口 {firstFail.EffectiveMaxInputBytes} 字节，超出 {firstFail.OverflowBytes} 字节，R-5）。";
            return ServiceOutcome<ProfilePublishResponse>.Fail(
                StatusCodes.Status400BadRequest,
                "FIXED_HEADER_BUDGET_EXCEEDED",
                detail);
        }

        var nextRev = current.CurrentRevision + 1;
        var now = clock.GetUtcNow();
        var digest = ComputeProfileDigest(
            merged.Layer1Prompt,
            merged.WhiteLabelVariables,
            merged.AlwaysOnSkillIds,
            merged.AllowedModelAliases,
            merged.EnabledToolNames,
            merged.PhishingDefenseMode,
            merged.ExternalZeroPermission);

        var profile = new WorkerAgentProfileRecord(
            TenantId: tenantId,
            ProfileId: id,
            CurrentRevision: nextRev,
            Layer1Prompt: merged.Layer1Prompt,
            WhiteLabelVariables: merged.WhiteLabelVariables,
            AlwaysOnSkillIds: merged.AlwaysOnSkillIds,
            AllowedModelAliases: merged.AllowedModelAliases,
            EnabledToolNames: merged.EnabledToolNames,
            ContentDigest: digest,
            UpdatedAtUtc: now,
            PhishingDefenseMode: merged.PhishingDefenseMode,
            ExternalZeroPermission: merged.ExternalZeroPermission);

        var revRecord = new WorkerProfileRevisionRecord(
            TenantId: tenantId,
            ProfileId: id,
            Revision: nextRev,
            Layer1Prompt: merged.Layer1Prompt,
            WhiteLabelVariables: merged.WhiteLabelVariables,
            AlwaysOnSkillIds: merged.AlwaysOnSkillIds,
            AllowedModelAliases: merged.AllowedModelAliases,
            EnabledToolNames: merged.EnabledToolNames,
            ContentDigest: digest,
            CreatedAtUtc: now,
            PhishingDefenseMode: merged.PhishingDefenseMode,
            ExternalZeroPermission: merged.ExternalZeroPermission);

        await store.PublishAgentProfileRevisionAsync(profile, revRecord, ct).ConfigureAwait(false);

        // R-4 §2, A-7: If enabled tools were tightened (tools removed), immediately cancel active calls for removed tools!
        await CancelRemovedToolCallsAsync(profile, ct).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "profile.publish",
            TargetRef: $"profile:{id}@rev:{nextRev}",
            Outcome: "published",
            DetailsJson: JsonSerializer.Serialize(new
            {
                profileId = id,
                revision = nextRev,
                digest,
                allowedModelAliases = merged.AllowedModelAliases,
                alwaysOnSkillCount = merged.AlwaysOnSkillIds.Count,
                phishingDefenseMode = merged.PhishingDefenseMode.ToString(),
                externalZeroPermission = merged.ExternalZeroPermission
            }, CoreDigest.Json),
            CreatedAtUtc: now), ct).ConfigureAwait(false);

        return ServiceOutcome<ProfilePublishResponse>.Ok(new ProfilePublishResponse(profile, capacity.Value.Checks));
    }

    public async Task<ServiceOutcome<ProfilePublishResponse>> RollbackAsync(
        string tenantId,
        string profileId,
        long? targetRevision,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var id = NormalizeId(profileId);
        var current = await store.GetAgentProfileAsync(tenantId, id, ct).ConfigureAwait(false);
        if (current is null)
            return ServiceOutcome<ProfilePublishResponse>.Fail(StatusCodes.Status404NotFound, "PROFILE_NOT_FOUND", $"Profile {id} 不存在。");

        var desiredRev = targetRevision ?? (current.CurrentRevision - 1);
        if (desiredRev <= 0)
            return ServiceOutcome<ProfilePublishResponse>.Fail(StatusCodes.Status400BadRequest, "NO_PREVIOUS_REVISION", "没有可回滚的历史修订。");

        var historical = await store.GetProfileRevisionAsync(tenantId, id, desiredRev, ct).ConfigureAwait(false);
        if (historical is null)
            return ServiceOutcome<ProfilePublishResponse>.Fail(StatusCodes.Status404NotFound, "REVISION_NOT_FOUND", $"Profile {id} 不存在修订 {desiredRev}。");

        var proposal = new ProfileProposalRequest(
            Layer1Prompt: historical.Layer1Prompt,
            WhiteLabelVariables: historical.WhiteLabelVariables,
            AlwaysOnSkillIds: historical.AlwaysOnSkillIds,
            AllowedModelAliases: historical.AllowedModelAliases,
            EnabledToolNames: historical.EnabledToolNames,
            PhishingDefenseMode: historical.PhishingDefenseMode,
            ExternalZeroPermission: historical.ExternalZeroPermission);

        // R-4 §4: Rollback publishes historical content as a NEW monotonic revision (never overwrites history).
        return await PublishAsync(tenantId, id, proposal, actor, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-5 / A-7 / A-8: Validates that updating a tenant's skill catalog will NOT cause any Agent Profile
    /// binding an `always_on` skill to overflow any of its allowed model aliases.
    /// </summary>
    internal async Task<ServiceOutcome<bool>> ValidateAlwaysOnSkillImpactAsync(
        string tenantId,
        IReadOnlyList<WorkerSkillPackageRecord> proposedSkills,
        CancellationToken ct)
    {
        // The implicit default profile binds every resident skill, so it counts until `default` is published.
        var profiles = (await store.ListAgentProfilesAsync(tenantId, ct).ConfigureAwait(false)).ToList();
        if (profiles.All(p => p.ProfileId != DefaultProfileId))
            profiles.Add(await BuildUnpublishedProfileAsync(tenantId, DefaultProfileId, ct).ConfigureAwait(false));

        foreach (var profile in profiles)
        {
            var boundAlwaysOn = proposedSkills
                .Where(s => s.Enabled && s.TriggerMode == SkillTriggerMode.AlwaysOn && profile.BindsResidentSkill(s.SkillId))
                .Select(WorkerSkillCatalogService.ToDescriptor)
                .ToArray();

            // A model pool without any usable alias has nothing to overflow yet; publishing checks again.
            if (boundAlwaysOn.Length == 0 || profile.AllowedModelAliases.Count == 0)
                continue;

            var eval = await EvaluateCapacityAsync(
                tenantId,
                profile.Layer1Prompt,
                profile.WhiteLabelVariables,
                boundAlwaysOn.Select(s => s.Id).ToArray(),
                profile.AllowedModelAliases,
                overrideSkills: boundAlwaysOn,
                ct).ConfigureAwait(false);

            if (!eval.Succeeded)
                return ServiceOutcome<bool>.Fail(eval.StatusCode, eval.ErrorCode!, eval.ErrorMessage!);

            if (!eval.Value.AllFit)
            {
                var firstFail = eval.Value.Checks.First(c => !c.Fits);
                return ServiceOutcome<bool>.Fail(
                    StatusCodes.Status400BadRequest,
                    "FIXED_HEADER_BUDGET_EXCEEDED",
                    $"更新常驻技能将导致 Profile {profile.ProfileId} 在模型别名 {firstFail.AliasId} 上固定头超限（总计 {firstFail.TotalFixedBytes} 字节，超出 {firstFail.OverflowBytes} 字节，R-5）。");
            }
        }

        return ServiceOutcome<bool>.Ok(true);
    }

    private ServiceOutcome<bool> ValidateLayer0Immutability(ProfileProposalRequest proposal)
    {
        if (proposal.ClearLayer0)
        {
            return ServiceOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest,
                "LAYER0_IMMUTABLE",
                "第 0 层不可改安全与协议底座禁止清空或删除（R-5）。");
        }

        if (proposal.Layer0SafetyBaseOverride is not null &&
            !string.Equals(proposal.Layer0SafetyBaseOverride, promptAssembler.ImmutableLayer0SafetyBase, StringComparison.Ordinal))
        {
            return ServiceOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest,
                "LAYER0_IMMUTABLE",
                "第 0 层不可改安全与协议底座不允许覆写、截断或削弱（R-5）。");
        }

        return ServiceOutcome<bool>.Ok(true);
    }

    private async Task<ServiceOutcome<(bool AllFit, IReadOnlyList<AliasOverflowDetail> Checks)>> EvaluateCapacityAsync(
        string tenantId,
        string layer1Prompt,
        IReadOnlyDictionary<string, string> whiteLabelVars,
        IReadOnlyList<string> alwaysOnSkillIds,
        IReadOnlyList<string> allowedModelAliasIds,
        IReadOnlyList<SkillPackageDescriptor>? overrideSkills,
        CancellationToken ct)
    {
        if (allowedModelAliasIds.Count == 0)
        {
            return ServiceOutcome<(bool, IReadOnlyList<AliasOverflowDetail>)>.Fail(
                StatusCodes.Status400BadRequest,
                "PROFILE_NO_ALLOWED_ALIASES",
                "Agent Profile 至少须配置一个允许的模型别名（R-5）。");
        }

        IReadOnlyList<SkillPackageDescriptor> alwaysOnSkills;
        if (overrideSkills is not null)
        {
            alwaysOnSkills = overrideSkills;
        }
        else
        {
            var snap = await skillCatalog.GetActiveCatalogSnapshotAsync(tenantId, ct).ConfigureAwait(false);
            if (alwaysOnSkillIds.Count == 0)
            {
                alwaysOnSkills = [];
            }
            else
            {
                var byId = snap.Skills.ToDictionary(s => s.Id, StringComparer.Ordinal);
                var list = new List<SkillPackageDescriptor>(alwaysOnSkillIds.Count);
                foreach (var sid in alwaysOnSkillIds)
                {
                    if (!byId.TryGetValue(sid, out var found))
                    {
                        return ServiceOutcome<(bool, IReadOnlyList<AliasOverflowDetail>)>.Fail(
                            StatusCodes.Status400BadRequest,
                            "SKILL_NOT_FOUND",
                            $"常驻技能 {sid} 不存在或已停用。");
                    }
                    list.Add(found with { TriggerMode = SkillTriggerMode.AlwaysOn });
                }
                alwaysOnSkills = list;
            }
        }

        var aliases = new List<LogicalModelAlias>(allowedModelAliasIds.Count);
        foreach (var aliasId in allowedModelAliasIds)
        {
            var resolved = await modelPool.ResolveLogicalAliasForPublishCheckAsync(tenantId, aliasId, ct).ConfigureAwait(false);
            if (resolved is null)
            {
                return ServiceOutcome<(bool, IReadOnlyList<AliasOverflowDetail>)>.Fail(
                    StatusCodes.Status400BadRequest,
                    "UNKNOWN_MODEL_ALIAS",
                    $"Profile 引用的模型别名 {aliasId} 不存在或已停用。");
            }
            aliases.Add(resolved);
        }

        IReadOnlyList<ModelAliasBudgetCheck> portChecks;
        try
        {
            portChecks = promptAssembler.ValidatePublishBudgetAcrossAliases(
                layer1Prompt,
                whiteLabelVars,
                alwaysOnSkills,
                aliases);
        }
        catch (AgentCoreException ex)
        {
            return ServiceOutcome<(bool, IReadOnlyList<AliasOverflowDetail>)>.Fail(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
        }

        // Cross-check with deterministic Lean-verified WorkerConfigPolicy.CheckProfilePublish!
        var fixedBytes = portChecks[0].Result.TotalFixedBytes;
        var windows = aliases.Select(a => (long)a.MinEffectiveMaxInputBytes).ToArray();
        var leanPublishAllowed = WorkerConfigPolicy.CheckProfilePublish(
            fixedBytes,
            WorkerConfigPolicy.DefaultMaxFixedHeaderBytes,
            windows);

        var details = new List<AliasOverflowDetail>(portChecks.Count);
        foreach (var check in portChecks)
        {
            var effectiveCap = Math.Min(check.Result.MaxFixedBytes, check.Result.MaxAllowedForWindowBytes);
            var overflow = Math.Max(0, check.Result.TotalFixedBytes - effectiveCap);
            var leanFits = WorkerConfigPolicy.CheckFixedHeaderBudget(
                check.Result.TotalFixedBytes, 0, 0,
                check.EffectiveMaxInputBytes,
                check.Result.MaxFixedBytes);
            var fits = check.Result.Fits && leanFits;

            details.Add(new AliasOverflowDetail(
                AliasId: check.ModelAliasId,
                EffectiveMaxInputBytes: check.EffectiveMaxInputBytes,
                TotalFixedBytes: check.Result.TotalFixedBytes,
                MaxFixedBytes: check.Result.MaxFixedBytes,
                MaxAllowedForWindowBytes: check.Result.MaxAllowedForWindowBytes,
                OverflowBytes: fits ? 0 : Math.Max(1, overflow),
                Fits: fits,
                FailureReason: fits ? null : check.Result.FailureReason));
        }

        var allFit = leanPublishAllowed && details.All(d => d.Fits);
        return ServiceOutcome<(bool, IReadOnlyList<AliasOverflowDetail>)>.Ok((allFit, details));
    }

    /// <summary>R-4 §2: Cancels in-flight calls of sessions on this profile whose tool it no longer allows.</summary>
    private async Task CancelRemovedToolCallsAsync(WorkerAgentProfileRecord published, CancellationToken ct)
    {
        foreach (var call in activeCalls.ListToolCalls(published.TenantId))
        {
            // Personal MCP has its own tenant switch (R-12) and is not part of the profile's tool list.
            if (call.Kind == "personal_mcp" || published.AllowsTool(call.ToolName!))
                continue;

            // Routines run on the default profile and may have no session.
            var session = await store.GetSessionByIdAsync(call.SessionId, ct).ConfigureAwait(false);
            if (string.Equals(session?.ProfileId ?? DefaultProfileId, published.ProfileId, StringComparison.Ordinal))
                activeCalls.CancelCall(call.CallId, "TOOL_DISABLED_IN_PROFILE");
        }
    }

    // R-14 §1: External/zero-permission profiles MUST explicitly enforce Block mode.
    private static ServiceOutcome<bool> ValidatePhishingDefensePolicy(MergedProfile merged)
    {
        if (!Enum.IsDefined(merged.PhishingDefenseMode))
        {
            return ServiceOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest,
                "INVALID_PHISHING_DEFENSE_MODE",
                "钓鱼防御策略取值非法，仅支持 off、warnConfirm 或 block（R-14）。");
        }

        if (merged.ExternalZeroPermission && merged.PhishingDefenseMode != PhishingDefenseMode.Block)
        {
            return ServiceOutcome<bool>.Fail(
                StatusCodes.Status400BadRequest,
                "PHISHING_BLOCK_REQUIRED",
                "对外或零权限 Profile 必须强制设置 phishingDefenseMode=block（R-14）。");
        }

        return ServiceOutcome<bool>.Ok(true);
    }

    // An omitted list keeps the previous revision's; the first publish starts from none, never from "unrestricted" (R-4).
    private static MergedProfile MergeProposal(WorkerAgentProfileRecord current, ProfileProposalRequest proposal) =>
        new(
            Layer1Prompt: proposal.Layer1Prompt ?? current.Layer1Prompt,
            WhiteLabelVariables: proposal.WhiteLabelVariables is not null
                ? new Dictionary<string, string>(proposal.WhiteLabelVariables, StringComparer.Ordinal)
                : new Dictionary<string, string>(current.WhiteLabelVariables, StringComparer.Ordinal),
            AlwaysOnSkillIds: proposal.AlwaysOnSkillIds is not null ? [..proposal.AlwaysOnSkillIds] : [..current.AlwaysOnSkillIds ?? []],
            AllowedModelAliases: proposal.AllowedModelAliases is not null ? [..proposal.AllowedModelAliases] : [..current.AllowedModelAliases],
            EnabledToolNames: proposal.EnabledToolNames is not null ? [..proposal.EnabledToolNames] : [..current.EnabledToolNames ?? []],
            PhishingDefenseMode: proposal.PhishingDefenseMode ?? current.PhishingDefenseMode,
            ExternalZeroPermission: proposal.ExternalZeroPermission ?? current.ExternalZeroPermission);

    private static string ComputeProfileDigest(
        string layer1Prompt,
        IReadOnlyDictionary<string, string> whiteLabelVars,
        IReadOnlyList<string>? alwaysOnSkills,
        IReadOnlyList<string> allowedAliases,
        IReadOnlyList<string>? enabledTools,
        PhishingDefenseMode phishingDefenseMode,
        bool externalZeroPermission) =>
        CoreDigest.ObjectSha256(new
        {
            layer1Prompt,
            whiteLabelVars = whiteLabelVars.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToArray(),
            alwaysOnSkills,
            allowedAliases,
            enabledTools,
            phishingDefenseMode,
            externalZeroPermission
        });

    private static string BuildUnifiedDiff(WorkerAgentProfileRecord before, MergedProfile after)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- profile/{before.ProfileId}@rev{before.CurrentRevision}");
        sb.AppendLine($"+++ profile/{before.ProfileId}@rev{before.CurrentRevision + 1}");

        var oldLines = (before.Layer1Prompt ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var newLines = (after.Layer1Prompt ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        foreach (var line in oldLines.Except(newLines, StringComparer.Ordinal))
            sb.Append("- ").AppendLine(line);
        foreach (var line in newLines.Except(oldLines, StringComparer.Ordinal))
            sb.Append("+ ").AppendLine(line);

        var oldVars = JsonSerializer.Serialize(before.WhiteLabelVariables, CoreDigest.Json);
        var newVars = JsonSerializer.Serialize(after.WhiteLabelVariables, CoreDigest.Json);
        if (!string.Equals(oldVars, newVars, StringComparison.Ordinal))
        {
            sb.Append("- whiteLabelVariables: ").AppendLine(oldVars);
            sb.Append("+ whiteLabelVariables: ").AppendLine(newVars);
        }

        AppendListDiff(sb, "alwaysOnSkillIds", before.AlwaysOnSkillIds, after.AlwaysOnSkillIds);
        AppendListDiff(sb, "allowedModelAliases", before.AllowedModelAliases, after.AllowedModelAliases);
        AppendListDiff(sb, "enabledToolNames", before.EnabledToolNames, after.EnabledToolNames);
        if (before.PhishingDefenseMode != after.PhishingDefenseMode)
        {
            sb.Append("- phishingDefenseMode: ").AppendLine(before.PhishingDefenseMode.ToString());
            sb.Append("+ phishingDefenseMode: ").AppendLine(after.PhishingDefenseMode.ToString());
        }
        if (before.ExternalZeroPermission != after.ExternalZeroPermission)
        {
            sb.Append("- externalZeroPermission: ").AppendLine(before.ExternalZeroPermission ? "true" : "false");
            sb.Append("+ externalZeroPermission: ").AppendLine(after.ExternalZeroPermission ? "true" : "false");
        }
        return sb.ToString().TrimEnd();
    }

    private static void AppendListDiff(StringBuilder sb, string name, IReadOnlyList<string>? before, IReadOnlyList<string> after)
    {
        if (before is not null && before.SequenceEqual(after, StringComparer.Ordinal))
            return;
        sb.Append("- ").Append(name).Append(": ").AppendLine(before is null ? "（未限制）" : JsonSerializer.Serialize(before, CoreDigest.Json));
        sb.Append("+ ").Append(name).Append(": ").AppendLine(JsonSerializer.Serialize(after, CoreDigest.Json));
    }

    private sealed record MergedProfile(
        string Layer1Prompt,
        Dictionary<string, string> WhiteLabelVariables,
        IReadOnlyList<string> AlwaysOnSkillIds,
        IReadOnlyList<string> AllowedModelAliases,
        IReadOnlyList<string> EnabledToolNames,
        PhishingDefenseMode PhishingDefenseMode,
        bool ExternalZeroPermission);
}
