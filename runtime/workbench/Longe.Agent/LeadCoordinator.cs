using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// Collaboration CR-30..CR-38 · #232 · #233.
// Pure decision core mirrored 1-to-1 by formal/Formal/LeadLegion.lean.
internal enum LeadTool
{
    Decompose,
    Dispatch,
    ReadChildStatus,
    FollowUp,
    Summarize,
    WriteFile,
    EditFile,
    RunCommand,
    GitPush
}

internal enum DispatchVerdictKind
{
    Allow,
    DenyNotLead,
    DenyEscalation,
    DenyDestination,
    DenyMissingBrief,
    DenyUnsafeParallelWrite
}

internal readonly record struct DispatchVerdict(DispatchVerdictKind Kind, AccessMode? EffectiveMode = null);

[JsonConverter(typeof(JsonStringEnumConverter<LeadChildState>))]
internal enum LeadChildState
{
    Starting,
    Working,
    NeedsYou,
    Done,
    Idle,
    Error,
    Stopped,
    Missing,
    CascadeCancelled,
    StaleUpstream
}

internal sealed class DependencyVerdictJson() : JsonStringEnumConverter<DependencyVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(DependencyVerdictJson))]
internal enum DependencyVerdict
{
    Allow,
    DenyMissingUpstream,
    DenyCycle,
    DenyUpstreamNotDone
}

internal sealed class LeadCascadeTriggerJson() : JsonStringEnumConverter<LeadCascadeTrigger>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(LeadCascadeTriggerJson))]
internal enum LeadCascadeTrigger
{
    LeadStop,
    BudgetExhausted,
    WatchdogHalt
}

internal sealed class LegionFormationJson() : JsonStringEnumConverter<LegionFormation>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(LegionFormationJson))]
internal enum LegionFormation
{
    Relay,
    Pincer,
    Race,
    Cover
}

internal enum RaceStartVerdictKind
{
    Allow,
    DenyUnconfirmedOrders,
    DenyInvalidLanes,
    DenyInsufficientBudget
}

internal readonly record struct RaceStartVerdict(RaceStartVerdictKind Kind, long ReservedBudget = 0);

internal sealed class GateVerifyVerdictJson() : JsonStringEnumConverter<GateVerifyVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(GateVerifyVerdictJson))]
internal enum GateVerifyVerdict
{
    ObjectivePass,
    ObjectiveFail,
    GateModifiedManualReview,
    StaleVersion
}

internal enum PushVerdict
{
    AllowLocal,
    AllowAfterAdoption,
    DenyRemotePush
}

internal sealed class LegionRoleJson() : JsonStringEnumConverter<LegionRole>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(LegionRoleJson))]
internal enum LegionRole
{
    Cmd,
    Eng,
    Rev,
    Sco,
    BlindTester
}

internal enum LegionArtifact
{
    CandidateCode,
    Diff,
    AcceptanceCriteria,
    ExecutorHistory,
    ExecutorJustification
}

internal static class LeadLegionDecisions
{
    internal static int TierRank(AccessMode mode) => mode switch
    {
        AccessMode.Plan => 0,
        AccessMode.Ask => 1,
        AccessMode.AcceptEdits => 2,
        AccessMode.Full => 3,
        _ => 0
    };

    internal static AccessMode MinTier(AccessMode a, AccessMode b) =>
        TierRank(a) <= TierRank(b) ? a : b;

    // CR-30 (#232): Formal.LeadLegion.leadToolAllowed
    internal static bool LeadToolAllowed(LeadTool tool) => tool is
        LeadTool.Decompose or LeadTool.Dispatch or LeadTool.ReadChildStatus or
        LeadTool.FollowUp or LeadTool.Summarize;

    // CR-32 (#232, #71, #230): Formal.LeadLegion.parallelWriteAllowed
    internal static bool ParallelWriteAllowed(long concurrentWriters, bool hasIsolatedWorktree, bool hasDisjointLease) =>
        concurrentWriters < 2 || hasIsolatedWorktree || hasDisjointLease;

    // CR-31, CR-32 (#232): Formal.LeadLegion.evaluateDispatch
    internal static DispatchVerdict EvaluateDispatch(
        bool isLead,
        AccessMode ceiling,
        AccessMode requested,
        bool destAuthorized,
        bool hasVisibleBrief,
        bool isWrite,
        long concurrentWriters,
        bool hasIsolatedWorktree,
        bool hasDisjointLease)
    {
        if (!isLead) return new(DispatchVerdictKind.DenyNotLead);
        if (!hasVisibleBrief) return new(DispatchVerdictKind.DenyMissingBrief);
        if (!destAuthorized) return new(DispatchVerdictKind.DenyDestination);
        if (TierRank(ceiling) < TierRank(requested)) return new(DispatchVerdictKind.DenyEscalation);
        if (isWrite && !ParallelWriteAllowed(concurrentWriters, hasIsolatedWorktree, hasDisjointLease))
            return new(DispatchVerdictKind.DenyUnsafeParallelWrite);
        return new(DispatchVerdictKind.Allow, MinTier(ceiling, requested));
    }

    internal static bool IsInFlight(LeadChildState state) => state is
        LeadChildState.Starting or LeadChildState.Working or LeadChildState.NeedsYou;

    // CR-31 (#232): Formal.LeadLegion.evaluateDependencyDispatch
    internal static DependencyVerdict EvaluateDependencyDispatch(
        bool hasDependencies, bool allUpstreamsExist, bool hasCycle, bool allUpstreamsDoneVerified)
    {
        if (!hasDependencies) return DependencyVerdict.Allow;
        if (!allUpstreamsExist) return DependencyVerdict.DenyMissingUpstream;
        if (hasCycle) return DependencyVerdict.DenyCycle;
        if (!allUpstreamsDoneVerified) return DependencyVerdict.DenyUpstreamNotDone;
        return DependencyVerdict.Allow;
    }

    // CR-32 (#232): Formal.LeadLegion.invalidateDownstream
    internal static LeadChildState InvalidateDownstream(bool dependsOnReworkedUpstream, LeadChildState current) =>
        dependsOnReworkedUpstream && current == LeadChildState.Done ? LeadChildState.StaleUpstream : current;

    // CR-34 (#232, #231, #71, #72): Formal.LeadLegion.cascadeChild
    internal static (LeadChildState State, bool HasPendingNeedsYou) CascadeChild(
        LeadCascadeTrigger trigger, LeadChildState state, bool hasPendingNeedsYou)
    {
        _ = trigger;
        return IsInFlight(state)
            ? (LeadChildState.CascadeCancelled, false)
            : (state, false);
    }

    // CR-36 (#233, #71): Formal.LeadLegion.evaluateRaceStart
    internal static RaceStartVerdict EvaluateRaceStart(
        LegionFormation formation, long lanes, long perLaneBudget, long availableBudget, bool confirmedOrders)
    {
        if (!confirmedOrders) return new(RaceStartVerdictKind.DenyUnconfirmedOrders);
        if (formation == LegionFormation.Race)
        {
            if (lanes < 2 || perLaneBudget <= 0) return new(RaceStartVerdictKind.DenyInvalidLanes);
            if (lanes > long.MaxValue / perLaneBudget || lanes * perLaneBudget > availableBudget)
                return new(RaceStartVerdictKind.DenyInsufficientBudget);
            return new(RaceStartVerdictKind.Allow, lanes * perLaneBudget);
        }
        if (lanes <= 0 || perLaneBudget <= 0) return new(RaceStartVerdictKind.DenyInvalidLanes);
        if (perLaneBudget > availableBudget) return new(RaceStartVerdictKind.DenyInsufficientBudget);
        return new(RaceStartVerdictKind.Allow, perLaneBudget);
    }

    // CR-37 (#233, #67, #68, D-89): Formal.LeadLegion.evaluateGateDiff
    internal static GateVerifyVerdict EvaluateGateDiff(
        bool touchedGateScript, bool touchedTestExpectation, bool touchedStandingOrders,
        bool hostExitZero, bool modelClaimedPass)
    {
        _ = modelClaimedPass;
        if (touchedGateScript || touchedTestExpectation || touchedStandingOrders)
            return GateVerifyVerdict.GateModifiedManualReview;
        return hostExitZero ? GateVerifyVerdict.ObjectivePass : GateVerifyVerdict.ObjectiveFail;
    }

    // CR-37 (#233): Formal.LeadLegion.evaluateVersionBoundVerify
    internal static GateVerifyVerdict EvaluateVersionBoundVerify(
        bool touchedGateScript, bool touchedTestExpectation, bool touchedStandingOrders,
        bool candidateShaMatches, bool upstreamVersionsMatch, bool hostExitZero, bool modelClaimedPass)
    {
        _ = modelClaimedPass;
        if (touchedGateScript || touchedTestExpectation || touchedStandingOrders)
            return GateVerifyVerdict.GateModifiedManualReview;
        if (!candidateShaMatches || !upstreamVersionsMatch)
            return GateVerifyVerdict.StaleVersion;
        return hostExitZero ? GateVerifyVerdict.ObjectivePass : GateVerifyVerdict.ObjectiveFail;
    }

    // CR-38 (#233): Formal.LeadLegion.evaluateRemotePush
    internal static PushVerdict EvaluateRemotePush(bool autoExecActive, bool isRemoteTarget, bool targetIsProtected)
    {
        if (!isRemoteTarget) return PushVerdict.AllowLocal;
        if (autoExecActive) return PushVerdict.DenyRemotePush;
        if (targetIsProtected) return PushVerdict.DenyRemotePush;
        return PushVerdict.AllowAfterAdoption;
    }

    // CR-35 (#233, #68, D-85, D-98): Formal.LeadLegion.legionRoleCanRead
    internal static bool LegionRoleCanRead(LegionRole role, LegionArtifact artifact) => (role, artifact) switch
    {
        (LegionRole.Cmd, LegionArtifact.AcceptanceCriteria) => true,
        (LegionRole.Cmd, _) => false,
        (LegionRole.Eng, _) => true,
        (LegionRole.Rev, LegionArtifact.CandidateCode or LegionArtifact.Diff or LegionArtifact.AcceptanceCriteria) => true,
        (LegionRole.Rev, _) => false,
        (LegionRole.Sco, LegionArtifact.CandidateCode or LegionArtifact.AcceptanceCriteria) => true,
        (LegionRole.Sco, _) => false,
        (LegionRole.BlindTester, LegionArtifact.AcceptanceCriteria) => true,
        (LegionRole.BlindTester, _) => false,
        _ => false
    };
}

// ===== Lead Coordinator Runtime (#232) =====

internal static class LeadToolCatalog
{
    // CR-30 (#232): Physically stripped catalog — ZERO write/edit/shell/push tools.
    internal static readonly string[] AllowedNames =
        ["decompose", "dispatch", "read_child_status", "follow_up", "summarize"];

    internal static readonly LeadTool[] AllowedTools =
        [LeadTool.Decompose, LeadTool.Dispatch, LeadTool.ReadChildStatus, LeadTool.FollowUp, LeadTool.Summarize];

    internal static bool IsAllowedName(string name) =>
        AllowedNames.Contains(name, StringComparer.Ordinal);
}

internal sealed record LeadPreGrant(
    AccessMode MaxChildAccessMode,
    string[] AllowedDestinations,
    int MaxBudgetRequests,
    long MaxBudgetTokens,
    bool ConfirmedByOwner,
    DateTimeOffset GrantedAt,
    bool AllowParallelWorktrees = true,
    bool AllowDisjointLeases = true);

internal sealed record LeadBrief(
    string Goal,
    string[] AcceptanceCriteria,
    string[] ForbiddenPaths,
    int BudgetCapRequests,
    long BudgetCapTokens,
    string[] SeamInvariants,
    string Destination,
    AccessMode RequestedAccessMode,
    bool IsWrite,
    string? WorktreePath = null,
    string[]? LeasePaths = null,
    string[]? DependsOnChildIds = null,
    string? Instruction = null)
{
    internal bool IsComplete =>
        !string.IsNullOrWhiteSpace(Goal) &&
        AcceptanceCriteria is { Length: > 0 } && AcceptanceCriteria.All(c => !string.IsNullOrWhiteSpace(c)) &&
        ForbiddenPaths != null &&
        BudgetCapRequests > 0 && BudgetCapTokens > 0 &&
        SeamInvariants is { Length: > 0 } && SeamInvariants.All(s => !string.IsNullOrWhiteSpace(s)) &&
        !string.IsNullOrWhiteSpace(Destination);
}

internal sealed record LeadChildRef(
    string ChildSessionId,
    string PointerUri,
    LeadChildState Status,
    string LastReplySummary,
    AccessMode EffectiveMode,
    LeadBrief Brief,
    bool EvidenceVerified = false,
    bool EvidenceMissing = false,
    string? EvidenceCommand = null,
    string? EvidenceObservation = null,
    string? WorktreePath = null,
    string[]? LeasePaths = null,
    string? NeedsYouApprovalId = null,
    string? TerminalReason = null,
    bool ProcessReaped = false,
    string? ArtifactDigest = null,
    Dictionary<string, string>? ConsumedUpstreamDigests = null,
    int Revision = 0,
    string[]? TaskIds = null,
    bool BudgetReleased = false);

internal sealed record LeadFollowUpResult(
    bool Accepted,
    string Code,
    LeadChildRef? Child = null,
    string[]? InvalidatedChildIds = null);

internal sealed record LeadGroupedSummary(
    LeadChildRef[] NeedsYou,
    LeadChildRef[] Completed,
    LeadChildRef[] InProgress,
    LeadChildRef[] CascadeCancelled,
    LeadChildRef[] Unverified);

internal sealed record LeadDispatchResult(
    bool Accepted,
    string Code,
    LeadChildRef? Child = null,
    AccessMode? EffectiveMode = null);

internal sealed record LeadEvidenceResult(
    bool Verified,
    string Code,
    LeadChildRef Child);

internal sealed record LeadCascadeReceipt(
    LeadCascadeTrigger Trigger,
    string Reason,
    string[] CompletedWithReceipt,
    string[] CascadeCancelled,
    string[] RetractedApprovalIds,
    int[] ReapedProcessIds,
    DateTimeOffset At);

// Compact journal payload attached to existing Journal entries (CR-33: no second log).
internal sealed record LeadJournalEvent(
    string Action,
    string? ChildSessionId = null,
    string? PointerUri = null,
    string? Status = null,
    string? Summary = null,
    AccessMode? CeilingMode = null,
    AccessMode? EffectiveMode = null,
    string[]? AllowedDestinations = null,
    int MaxBudgetRequests = 0,
    long MaxBudgetTokens = 0,
    bool AllowParallelWorktrees = true,
    bool AllowDisjointLeases = true,
    LeadBrief? Brief = null,
    string? VerificationCode = null,
    string? Trigger = null,
    string[]? CompletedWithReceipt = null,
    string[]? CascadeCancelled = null,
    string[]? RetractedApprovalIds = null,
    int ReapedProcessCount = 0,
    string? ArtifactDigest = null,
    string[]? InvalidatedChildIds = null,
    string? FollowUpInstruction = null,
    string? EvidenceCommand = null,
    int? EvidenceExitCode = null,
    LeadChildRef? Child = null);

internal static class LeadSummaryClip
{
    internal const int MaxChars = 600;

    internal static string Clip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= MaxChars) return text;
        var cut = MaxChars;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }
}

internal static class LeadPathOverlap
{
    internal static string NormalizeRel(string path)
    {
        var norm = (path ?? "").Replace('\\', '/').Trim();
        while (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm[2..];
        norm = norm.Trim('/');
        if (norm.Length == 0 || norm.Split('/').Any(s => s is "" or "." or ".."))
            throw new DeskError("BAD_PATH");
        return norm;
    }

    internal static bool Overlaps(string a, string b)
    {
        var na = NormalizeRel(a);
        var nb = NormalizeRel(b);
        return string.Equals(na, nb, StringComparison.Ordinal) ||
               na.StartsWith(nb + "/", StringComparison.Ordinal) ||
               nb.StartsWith(na + "/", StringComparison.Ordinal);
    }

    internal static bool AnyOverlap(IReadOnlyCollection<string> existing, IReadOnlyCollection<string> candidate)
    {
        foreach (var e in existing)
        foreach (var c in candidate)
            if (Overlaps(e, c)) return true;
        return false;
    }

    internal static string ScopeKey(string workItemId, string relPath) =>
        Wire.Hash(Wire.Utf8.GetBytes($"lead-lease:{workItemId}:{NormalizeRel(relPath)}"));
}

internal sealed class LeadCoordinatorService(
    string leadSessionId,
    string workItemId,
    TimeProvider clock,
    WorkItemOwnership? ownership = null,
    RoundWatchdog? watchdog = null)
{
    private readonly object sync = new();
    private readonly Dictionary<string, LeadChildRef> children = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Process> attachedProcesses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action> attachedCancelHooks = new(StringComparer.Ordinal);
    private LeadPreGrant? preGrant;
    private bool stopped;
    // CR-31. Budget already promised to children under the current grant.
    private long promisedRequests, promisedTokens;

    internal string LeadSessionId => leadSessionId;
    internal LeadPreGrant? PreGrant { get { lock (sync) return preGrant; } }
    internal bool IsStopped { get { lock (sync) return stopped; } }

    // CR-31 (#232): Only trusted owner surface may grant child permission ceilings and destinations.
    internal LeadPreGrant ConfigurePreGrant(LeadPreGrant grant, bool fromTrustedSurface)
    {
        if (!fromTrustedSurface || !grant.ConfirmedByOwner)
            throw new DeskError("DENIED");
        if (grant.AllowedDestinations is not { Length: > 0 } ||
            grant.AllowedDestinations.Any(string.IsNullOrWhiteSpace) ||
            grant.MaxBudgetRequests <= 0 || grant.MaxBudgetTokens <= 0)
            throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            preGrant = grant with
            {
                AllowedDestinations = grant.AllowedDestinations
                    .Select(d => d.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
            };
            // A fresh owner grant opens a new budget and lets a stopped Lead dispatch again.
            promisedRequests = promisedTokens = 0;
            stopped = false;
            return preGrant;
        }
    }

    // CR-30, CR-31, CR-32, CR-33 (#232, #228, #230, #71).
    internal LeadDispatchResult Dispatch(
        string childSessionId,
        LeadBrief brief,
        bool callerIsLead = true,
        bool requireManagedWorktree = false,
        IReadOnlySet<string>? registeredWorktreePaths = null)
    {
        if (!Wire.ValidId(childSessionId) || childSessionId == leadSessionId)
            return new(false, "INVALID_CHILD_SESSION");
        var pointerUri = $"longe://session/{childSessionId}";
        if (!ReferenceParser.ParseUri(pointerUri).Ok)
            return new(false, "INVALID_POINTER_URI");

        lock (sync)
        {
            if (stopped) return new(false, "LEAD_STOPPED");
            if (children.ContainsKey(childSessionId)) return new(false, "INVALID_CHILD_SESSION");
            if (preGrant == null || !preGrant.ConfirmedByOwner)
                return new(false, "PREGRANT_REQUIRED");

            var destOk = preGrant.AllowedDestinations.Contains(brief.Destination, StringComparer.Ordinal);
            var activeWriters = children.Values
                .Where(c => c.Brief.IsWrite && LeadLegionDecisions.IsInFlight(c.Status))
                .ToArray();
            var concurrentWriters = brief.IsWrite ? activeWriters.Length + 1 : activeWriters.Length;

            // Validate isolated worktree path uniqueness (when supplied).
            var hasIsolatedWorktree = false;
            string? normWt = null;
            if (!string.IsNullOrWhiteSpace(brief.WorktreePath))
            {
                normWt = WorktreeAutoCleanup.Normalize(brief.WorktreePath);
                var registeredOk = registeredWorktreePaths == null || registeredWorktreePaths.Contains(normWt);
                var distinctFromActive = activeWriters.All(w =>
                    !string.IsNullOrWhiteSpace(w.WorktreePath) &&
                    !string.Equals(WorktreeAutoCleanup.Normalize(w.WorktreePath), normWt, StringComparison.Ordinal));
                hasIsolatedWorktree = preGrant.AllowParallelWorktrees && registeredOk && distinctFromActive;
            }
            else if (requireManagedWorktree && brief.IsWrite && concurrentWriters >= 2)
            {
                hasIsolatedWorktree = false;
            }

            // Validate non-overlapping #71 path leases (when supplied).
            var hasDisjointLease = false;
            string[]? normLeases = null;
            if (brief.LeasePaths is { Length: > 0 } rawLeases && preGrant.AllowDisjointLeases)
            {
                try
                {
                    normLeases = rawLeases.Select(LeadPathOverlap.NormalizeRel).Distinct(StringComparer.Ordinal).ToArray();
                }
                catch (DeskError)
                {
                    return new(false, "INVALID_LEASE_PATH");
                }
                var activeSameDirLeases = activeWriters
                    .Where(w => string.IsNullOrWhiteSpace(w.WorktreePath))
                    .SelectMany(w => w.LeasePaths ?? [])
                    .ToArray();
                hasDisjointLease = ownership != null && normWt == null &&
                    activeWriters.All(w => w.WorktreePath != null || w.LeasePaths is { Length: > 0 }) &&
                    !LeadPathOverlap.AnyOverlap(activeSameDirLeases, normLeases);
            }

            var verdict = LeadLegionDecisions.EvaluateDispatch(
                isLead: callerIsLead,
                ceiling: preGrant.MaxChildAccessMode,
                requested: brief.RequestedAccessMode,
                destAuthorized: destOk,
                hasVisibleBrief: brief.IsComplete,
                isWrite: brief.IsWrite,
                concurrentWriters: concurrentWriters,
                hasIsolatedWorktree: hasIsolatedWorktree,
                hasDisjointLease: hasDisjointLease);

            if (verdict.Kind != DispatchVerdictKind.Allow)
            {
                return new(false, verdict.Kind switch
                {
                    DispatchVerdictKind.DenyNotLead => "NOT_LEAD",
                    DispatchVerdictKind.DenyMissingBrief => "MISSING_VISIBLE_BRIEF",
                    DispatchVerdictKind.DenyDestination => "DESTINATION_NOT_PREAUTHORIZED",
                    DispatchVerdictKind.DenyEscalation => "PERMISSION_ESCALATION_DENIED",
                    DispatchVerdictKind.DenyUnsafeParallelWrite => "PARALLEL_WRITE_UNISOLATED",
                    _ => "DENIED"
                });
            }

            // CR-32. What the brief calls read-only runs read-only, whatever mode it asked for.
            var effectiveMode = brief.IsWrite ? verdict.EffectiveMode!.Value : AccessMode.Plan;

            // CR-31 (#232): Validate explicit upstream dependency contract & block speculative dispatch.
            string[]? normDeps = null;
            Dictionary<string, string>? consumedUpstreams = null;
            if (brief.DependsOnChildIds is { Length: > 0 } rawDeps)
            {
                normDeps = rawDeps.Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => d.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
            if (normDeps is { Length: > 0 })
            {
                var hasSelfCycle = normDeps.Contains(childSessionId, StringComparer.Ordinal);
                var allExist = !hasSelfCycle && normDeps.All(children.ContainsKey);
                var hasCycle = hasSelfCycle || (allExist && IntroducesCycleLocked(childSessionId, normDeps));
                var allDoneVerified = allExist && !hasCycle && normDeps.All(d =>
                    children[d] is { Status: LeadChildState.Done, EvidenceVerified: true } up &&
                    !string.IsNullOrWhiteSpace(up.ArtifactDigest));

                var depVerdict = LeadLegionDecisions.EvaluateDependencyDispatch(
                    hasDependencies: true,
                    allUpstreamsExist: hasSelfCycle ? true : allExist,
                    hasCycle: hasCycle,
                    allUpstreamsDoneVerified: allDoneVerified);
                if (depVerdict != DependencyVerdict.Allow)
                {
                    return new(false, depVerdict switch
                    {
                        DependencyVerdict.DenyMissingUpstream => "INVALID_DEPENDENCY",
                        DependencyVerdict.DenyCycle => "DEPENDENCY_CYCLE",
                        DependencyVerdict.DenyUpstreamNotDone => "UPSTREAM_NOT_DONE",
                        _ => "DENIED"
                    });
                }
                consumedUpstreams = normDeps.ToDictionary(d => d, d => children[d].ArtifactDigest!, StringComparer.Ordinal);
            }

            // The owner grants a total, so children share it.
            if (brief.BudgetCapRequests > preGrant.MaxBudgetRequests - promisedRequests ||
                brief.BudgetCapTokens > preGrant.MaxBudgetTokens - promisedTokens)
                return new(false, "BRIEF_EXCEEDS_BUDGET_CEILING");

            // Acquire real #71 scope leases when parallel writing uses disjoint path leases.
            if (brief.IsWrite && !hasIsolatedWorktree && hasDisjointLease && normLeases != null && ownership != null)
            {
                if (!ClaimLeasesLocked(childSessionId, normLeases)) return new(false, "LEASE_CONFLICT");
            }

            var storedBrief = normDeps is { Length: > 0 } ? brief with { DependsOnChildIds = normDeps } : brief;
            var child = new LeadChildRef(
                childSessionId,
                pointerUri,
                LeadChildState.Starting,
                "",
                effectiveMode,
                storedBrief,
                WorktreePath: normWt,
                LeasePaths: normLeases,
                ConsumedUpstreamDigests: consumedUpstreams);
            children[childSessionId] = child;
            promisedRequests += brief.BudgetCapRequests;
            promisedTokens += brief.BudgetCapTokens;
            return new(true, "OK", child, effectiveMode);
        }
    }

    private bool IntroducesCycleLocked(string newChildId, IReadOnlyList<string> upstreamIds)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(upstreamIds);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (string.Equals(cur, newChildId, StringComparison.Ordinal)) return true;
            if (!visited.Add(cur)) continue;
            if (children.TryGetValue(cur, out var node) && node.Brief.DependsOnChildIds is { Length: > 0 } parents)
            {
                foreach (var p in parents) stack.Push(p);
            }
        }
        return false;
    }

    internal void AttachExecutionHandle(string childSessionId, Process? process = null, Action? cancelHook = null)
    {
        lock (sync)
        {
            if (process != null) attachedProcesses[childSessionId] = process;
            if (cancelHook != null) attachedCancelHooks[childSessionId] = cancelHook;
        }
    }

    internal LeadChildRef UpdateStatus(
        string childSessionId,
        LeadChildState status,
        string? lastReply = null,
        string? needsYouApprovalId = null,
        string? terminalReason = null)
    {
        lock (sync)
        {
            if (!children.TryGetValue(childSessionId, out var existing))
                throw new DeskError("NO_SESSION");
            // Never overwrite a cascade-cancelled or done terminal state with late progress.
            if (existing.Status is LeadChildState.CascadeCancelled or LeadChildState.Done &&
                LeadLegionDecisions.IsInFlight(status))
                return existing;
            var updated = existing with
            {
                Status = status,
                LastReplySummary = lastReply == null ? existing.LastReplySummary : LeadSummaryClip.Clip(lastReply),
                NeedsYouApprovalId = status == LeadChildState.NeedsYou ? needsYouApprovalId : null,
                TerminalReason = terminalReason ?? existing.TerminalReason
            };
            children[childSessionId] = updated;
            // CR-32. Only running work holds a path. A stopped or failed child must not block the next one.
            if (!LeadLegionDecisions.IsInFlight(status)) ReleaseChildLeasesLocked(childSessionId);
            return updated;
        }
    }

    // CR-33 (#232): Oral completion claims lacking real command + observed output are marked unverified/rejected.
    internal LeadEvidenceResult VerifyCompletionReport(
        string childSessionId,
        string? commandExecuted,
        string? observation,
        int? exitCode,
        string? lastReply = null,
        string? artifactDigest = null)
    {
        lock (sync)
        {
            if (!children.TryGetValue(childSessionId, out var existing))
                throw new DeskError("NO_SESSION");
            if (existing.Status == LeadChildState.CascadeCancelled)
                return new(false, "ALREADY_CASCADE_CANCELLED", existing);

            var hasEvidence = !string.IsNullOrWhiteSpace(commandExecuted) &&
                              !string.IsNullOrWhiteSpace(observation) &&
                              exitCode.HasValue;
            if (!hasEvidence)
            {
                var unverified = existing with
                {
                    Status = LeadChildState.Idle,
                    EvidenceVerified = false,
                    EvidenceMissing = true,
                    ArtifactDigest = null,
                    LastReplySummary = LeadSummaryClip.Clip(lastReply ?? "缺少验证命令或观测结果，已打回重验/标未核实"),
                    TerminalReason = "MISSING_VERIFICATION_EVIDENCE"
                };
                children[childSessionId] = unverified;
                ReleaseChildLeasesLocked(childSessionId);
                return new(false, "MISSING_VERIFICATION_EVIDENCE", unverified);
            }

            var trimmedCmd = commandExecuted!.Trim();
            var trimmedObs = observation!.Trim();
            var computedDigest = exitCode == 0
                ? (!string.IsNullOrWhiteSpace(artifactDigest)
                    ? artifactDigest.Trim()
                    : Wire.Hash(Wire.Utf8.GetBytes($"lead-evidence:{childSessionId}:{existing.Revision}:{trimmedCmd}:{trimmedObs}:0")))
                : null;
            var verified = existing with
            {
                // Real evidence of a failing command is still a failure.
                Status = exitCode == 0 ? LeadChildState.Done : LeadChildState.Error,
                EvidenceVerified = true,
                EvidenceMissing = false,
                EvidenceCommand = trimmedCmd,
                EvidenceObservation = LeadSummaryClip.Clip(trimmedObs),
                LastReplySummary = LeadSummaryClip.Clip(lastReply ?? trimmedObs),
                NeedsYouApprovalId = null,
                TerminalReason = exitCode == 0 ? "VERIFIED_EXIT_0" : $"VERIFIED_EXIT_{exitCode}",
                ArtifactDigest = computedDigest
            };
            ReleaseChildLeasesLocked(childSessionId);
            // CR-32. The result only stands on the upstream output it was given.
            if (verified.Status == LeadChildState.Done && !UpstreamsCurrentLocked(verified))
            {
                var stale = verified with
                {
                    Status = LeadChildState.StaleUpstream, EvidenceVerified = false, ArtifactDigest = null,
                    TerminalReason = "UPSTREAM_CHANGED"
                };
                children[childSessionId] = stale;
                return new(false, "UPSTREAM_CHANGED", stale);
            }
            children[childSessionId] = verified;
            if (existing.ArtifactDigest != computedDigest) InvalidateDownstreamLocked(childSessionId, computedDigest);
            return new(true, "EVIDENCE_VERIFIED", verified);
        }
    }

    // CR-32 (#232): Return-path follow-up & incremental invalidation.
    // Reworking a child increments its revision, clears prior verified evidence, and transitively degrades
    // ONLY dependent `Done` children to `StaleUpstream`, keeping unrelated `Done` siblings intact.
    internal LeadFollowUpResult FollowUp(string childSessionId, string instruction, bool invalidateOutput = true)
    {
        lock (sync)
        {
            if (stopped) return new(false, "LEAD_STOPPED");
            if (!children.TryGetValue(childSessionId, out var existing))
                return new(false, "NO_SESSION");
            if (existing.Status == LeadChildState.CascadeCancelled)
                return new(false, "ALREADY_CASCADE_CANCELLED", existing);
            if (string.IsNullOrWhiteSpace(instruction))
                return new(false, "BAD_INPUT", existing);
            if (LeadLegionDecisions.IsInFlight(existing.Status))
                return new(false, "CHILD_BUSY", existing);
            // A rework is a new run: the dispatch conditions hold again, on the upstream output of now.
            Dictionary<string, string>? consumed = null;
            if (existing.Brief.DependsOnChildIds is { Length: > 0 } deps)
            {
                if (!deps.All(d => children.TryGetValue(d, out var up) &&
                        up is { Status: LeadChildState.Done, EvidenceVerified: true, ArtifactDigest.Length: > 0 }))
                    return new(false, "UPSTREAM_NOT_DONE", existing);
                consumed = deps.ToDictionary(d => d, d => children[d].ArtifactDigest!, StringComparer.Ordinal);
            }
            if (existing.BudgetReleased)
            {
                if (preGrant == null || !preGrant.ConfirmedByOwner)
                    return new(false, "PREGRANT_REQUIRED", existing);
                if (existing.Brief.BudgetCapRequests > preGrant.MaxBudgetRequests - promisedRequests ||
                    existing.Brief.BudgetCapTokens > preGrant.MaxBudgetTokens - promisedTokens)
                    return new(false, "BRIEF_EXCEEDS_BUDGET_CEILING", existing);
            }

            if (existing.Brief.IsWrite)
            {
                var writers = children.Values.Where(c => c.ChildSessionId != childSessionId && c.Brief.IsWrite &&
                    LeadLegionDecisions.IsInFlight(c.Status)).ToArray();
                var isolated = existing.WorktreePath != null && writers.All(w => w.WorktreePath != null &&
                    !string.Equals(w.WorktreePath, existing.WorktreePath, StringComparison.Ordinal));
                var leased = !isolated && ownership != null && existing is { WorktreePath: null, LeasePaths.Length: > 0 } &&
                    writers.All(w => w.WorktreePath != null || w.LeasePaths is { Length: > 0 }) &&
                    !LeadPathOverlap.AnyOverlap(writers.Where(w => w.WorktreePath == null)
                        .SelectMany(w => w.LeasePaths ?? []).ToArray(), existing.LeasePaths);
                if (!LeadLegionDecisions.ParallelWriteAllowed(writers.Length + 1, isolated, leased))
                    return new(false, "PARALLEL_WRITE_UNISOLATED", existing);
                if (leased && !ClaimLeasesLocked(childSessionId, existing.LeasePaths!))
                    return new(false, "LEASE_CONFLICT", existing);
            }

            if (existing.BudgetReleased)
            {
                promisedRequests += existing.Brief.BudgetCapRequests;
                promisedTokens += existing.Brief.BudgetCapTokens;
            }

            var trimmed = instruction.Trim();
            var updated = existing with
            {
                Status = LeadChildState.Working,
                Revision = existing.Revision + 1,
                LastReplySummary = LeadSummaryClip.Clip("追问重做：" + trimmed),
                NeedsYouApprovalId = null,
                TerminalReason = null,
                EvidenceVerified = invalidateOutput ? false : existing.EvidenceVerified,
                EvidenceMissing = false,
                ArtifactDigest = invalidateOutput ? null : existing.ArtifactDigest,
                ConsumedUpstreamDigests = consumed,
                BudgetReleased = false
            };
            children[childSessionId] = updated;

            var invalidated = invalidateOutput ? InvalidateDownstreamLocked(childSessionId, null) : [];
            return new(true, "OK", updated, [.. invalidated.Order(StringComparer.Ordinal)]);
        }
    }

    private bool UpstreamsCurrentLocked(LeadChildRef child) =>
        child.ConsumedUpstreamDigests is not { Count: > 0 } consumed ||
        consumed.All(kv => children.TryGetValue(kv.Key, out var up) && up.ArtifactDigest == kv.Value);

    // CR-32. Only finished work is degraded here. Work still running is compared when it finishes.
    private List<string> InvalidateDownstreamLocked(string rootId, string? currentDigest)
    {
        var invalidated = new List<string>();
        var affected = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var queue = new Queue<string>([rootId]);
        while (queue.TryDequeue(out var upstreamId))
        {
            foreach (var (depId, dep) in children.ToArray())
            {
                if (affected.Contains(depId) || dep.Brief.DependsOnChildIds is not { Length: > 0 } deps ||
                    !deps.Contains(upstreamId, StringComparer.Ordinal)) continue;
                if (upstreamId == rootId && currentDigest != null &&
                    dep.ConsumedUpstreamDigests?.GetValueOrDefault(rootId) == currentDigest) continue;
                affected.Add(depId);
                queue.Enqueue(depId);
                var nextState = LeadLegionDecisions.InvalidateDownstream(true, dep.Status);
                if (nextState == dep.Status) continue;
                children[depId] = dep with
                {
                    Status = nextState,
                    EvidenceVerified = false,
                    ArtifactDigest = null,
                    TerminalReason = $"UPSTREAM_REWORKED:{rootId}",
                    LastReplySummary = LeadSummaryClip.Clip($"上游 {rootId} 已追问改动，旧结论已失效待重验")
                };
                invalidated.Add(depId);
            }
        }
        return invalidated;
    }

    private bool ClaimLeasesLocked(string childSessionId, string[] paths)
    {
        var claimed = new List<(string ScopeKey, long Epoch)>();
        foreach (var rel in paths)
        {
            var key = LeadPathOverlap.ScopeKey(workItemId, rel);
            var (ok, lease) = ownership!.Claim(workItemId, key, childSessionId, true, TimeSpan.FromMinutes(30));
            if (!ok)
            {
                foreach (var (prevKey, prevEpoch) in claimed) ownership.Release(prevKey, childSessionId, prevEpoch);
                return false;
            }
            claimed.Add((key, lease.Epoch));
        }
        return true;
    }

    // The host names the turn it is about to start, so an older turn can never stand in for it.
    internal LeadChildRef BeginTask(string childSessionId, string taskId)
    {
        lock (sync)
        {
            var cur = children[childSessionId];
            return children[childSessionId] = cur with { TaskIds = [.. cur.TaskIds ?? [], taskId] };
        }
    }

    // A child that never started is an error the owner can see. A first dispatch gives its budget back.
    internal LeadChildRef FailLaunch(string childSessionId, string code)
    {
        lock (sync)
        {
            var cur = children[childSessionId];
            if (cur.Status == LeadChildState.CascadeCancelled) return cur;
            var released = cur.BudgetReleased;
            if (!released && cur.Revision == 0)
            {
                promisedRequests = Math.Max(0, promisedRequests - cur.Brief.BudgetCapRequests);
                promisedTokens = Math.Max(0, promisedTokens - cur.Brief.BudgetCapTokens);
                released = true;
            }
            ReleaseChildLeasesLocked(childSessionId);
            return children[childSessionId] = cur with
            {
                Status = LeadChildState.Error, EvidenceVerified = false, ArtifactDigest = null,
                TerminalReason = "LAUNCH_FAILED:" + code, LastReplySummary = "子线程没有启动：" + code,
                BudgetReleased = released
            };
        }
    }

    // A question that ran nothing and changed nothing leaves the verified output as it was.
    internal void KeepVerified(string childSessionId, string reply)
    {
        lock (sync)
        {
            var cur = children[childSessionId];
            ReleaseChildLeasesLocked(childSessionId);
            var current = UpstreamsCurrentLocked(cur);
            children[childSessionId] = cur with
            {
                Status = current ? LeadChildState.Done : LeadChildState.StaleUpstream,
                EvidenceVerified = current, LastReplySummary = LeadSummaryClip.Clip(reply),
                TerminalReason = current ? "VERIFIED_EXIT_0" : "UPSTREAM_CHANGED", NeedsYouApprovalId = null
            };
        }
    }

    // Reopen. The journal already holds the host's decision, so it is restored, not judged again.
    internal void Restore(LeadChildRef child, string[]? staleIds = null)
    {
        lock (sync)
        {
            if (!children.TryGetValue(child.ChildSessionId, out var prev) ||
                (prev.BudgetReleased && !child.BudgetReleased))
            {
                promisedRequests += child.Brief.BudgetCapRequests;
                promisedTokens += child.Brief.BudgetCapTokens;
            }
            children[child.ChildSessionId] = child;
            foreach (var id in staleIds ?? [])
                if (children.TryGetValue(id, out var dep))
                    children[id] = dep with
                    {
                        Status = LeadChildState.StaleUpstream, EvidenceVerified = false, ArtifactDigest = null,
                        TerminalReason = $"UPSTREAM_REWORKED:{child.ChildSessionId}"
                    };
        }
    }

    internal void RestoreCascade(string[] cancelledIds, string reason)
    {
        lock (sync)
        {
            stopped = true;
            foreach (var id in cancelledIds)
                if (children.TryGetValue(id, out var cur))
                    children[id] = cur with
                    {
                        Status = LeadChildState.CascadeCancelled, NeedsYouApprovalId = null, TerminalReason = "CASCADE:" + reason
                    };
        }
    }

    private void ReleaseChildLeasesLocked(string childSessionId)
    {
        if (ownership == null || !children.TryGetValue(childSessionId, out var child)) return;
        // Read from disk, so a lease taken before a restart is given back as well.
        foreach (var rel in child.LeasePaths ?? [])
        {
            try
            {
                var key = LeadPathOverlap.ScopeKey(workItemId, rel);
                var lease = ownership.InspectLease(key);
                if (lease.State == LeaseState.Held && lease.Holder == childSessionId)
                    ownership.Release(key, childSessionId, lease.Epoch);
            }
            catch { }
        }
    }

    // CR-34 (#232, #231, #71, #72): Atomic cascade cancellation of every in-flight child,
    // real entire-process-tree reaping, and retraction of all pending needs_you approvals.
    internal LeadCascadeReceipt CascadeCancel(LeadCascadeTrigger trigger, string reason)
    {
        var completed = new List<string>();
        var cancelled = new List<string>();
        var retracted = new List<string>();
        var reapedPids = new List<int>();
        List<(string Id, Process? Proc, Action? Hook)> toKill = [];

        lock (sync)
        {
            stopped = true;
            if (trigger == LeadCascadeTrigger.LeadStop)
                watchdog?.StopByHuman(reason);
            else
                watchdog?.PauseByHuman(reason);

            foreach (var key in children.Keys.ToArray())
            {
                var cur = children[key];
                if (!string.IsNullOrWhiteSpace(cur.NeedsYouApprovalId))
                    retracted.Add(cur.NeedsYouApprovalId);

                var (nextState, nextPending) = LeadLegionDecisions.CascadeChild(
                    trigger, cur.Status, cur.NeedsYouApprovalId != null);

                var wasInFlight = LeadLegionDecisions.IsInFlight(cur.Status);
                if (wasInFlight)
                {
                    cancelled.Add(key);
                    attachedProcesses.TryGetValue(key, out var proc);
                    attachedCancelHooks.TryGetValue(key, out var hook);
                    toKill.Add((key, proc, hook));
                    ReleaseChildLeasesLocked(key);
                }
                else if (cur.Status == LeadChildState.Done)
                {
                    completed.Add(key);
                }

                children[key] = cur with
                {
                    Status = nextState,
                    NeedsYouApprovalId = nextPending ? cur.NeedsYouApprovalId : null,
                    TerminalReason = wasInFlight ? $"CASCADE:{trigger}:{reason}" : cur.TerminalReason
                };
            }
            attachedProcesses.Clear();
            attachedCancelHooks.Clear();
        }

        // Reap process trees outside the lock so deadlocks cannot occur.
        foreach (var (id, proc, hook) in toKill)
        {
            try { hook?.Invoke(); } catch { }
            if (proc != null)
            {
                try
                {
                    var pid = proc.Id;
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        try { proc.WaitForExit(3000); } catch { }
                    }
                    reapedPids.Add(pid);
                    lock (sync)
                    {
                        if (children.TryGetValue(id, out var row))
                            children[id] = row with { ProcessReaped = true };
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                { }
            }
        }

        return new(
            trigger,
            reason,
            [.. completed.Order(StringComparer.Ordinal)],
            [.. cancelled.Order(StringComparer.Ordinal)],
            [.. retracted.Order(StringComparer.Ordinal)],
            [.. reapedPids],
            clock.GetUtcNow());
    }

    internal LeadChildRef? GetChild(string childSessionId)
    {
        lock (sync) return children.GetValueOrDefault(childSessionId);
    }

    internal LeadChildRef[] ListChildren()
    {
        lock (sync) return children.Values.OrderBy(c => c.ChildSessionId, StringComparer.Ordinal).ToArray();
    }

    // CR-33 (#232): Single live-updating grouped summary card.
    internal LeadGroupedSummary BuildGroupedSummary()
    {
        lock (sync)
        {
            var all = children.Values.OrderBy(c => c.ChildSessionId, StringComparer.Ordinal).ToArray();
            return new(
                NeedsYou: all.Where(c => c.Status is LeadChildState.NeedsYou or LeadChildState.Error or LeadChildState.Missing).ToArray(),
                Completed: all.Where(c => c.Status == LeadChildState.Done && c.EvidenceVerified).ToArray(),
                InProgress: all.Where(c => c.Status is LeadChildState.Starting or LeadChildState.Working).ToArray(),
                CascadeCancelled: all.Where(c => c.Status == LeadChildState.CascadeCancelled).ToArray(),
                Unverified: all.Where(c => c.EvidenceMissing ||
                    c.Status is LeadChildState.Idle or LeadChildState.Stopped or LeadChildState.StaleUpstream ||
                    (c.Status == LeadChildState.Done && !c.EvidenceVerified)).ToArray());
        }
    }
}
