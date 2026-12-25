using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11, D-102, Memory R-1, R-2, R-4, R-7 (#209, #210).
// Pure deterministic policy decisions aligned 1:1 with `formal/Formal/MemoryPolicy.lean`
// and replayed exhaustively against all 1065 Lean vectors in `memory-policy-vectors.json`.

public static class MemoryPolicyDecisions
{
    public const int DefaultTurnProposalLimit = 3;
    public const int DefaultPartitionCandidateQueueLimit = 50;
    public const string ErrorCandidateQueueFull = "CANDIDATE_QUEUE_FULL";

    public const int PinnedCoreMaxBytes = 2 * 1024;
    public const int DefaultRecallTopK = 8;

    public const int PastSessionDefaultLimit = 5;
    public const int PastSessionMaxLimit = 10;
    public const int PastSessionExcerptMaxBytes = 1024;
    public const int PastSessionTotalMaxBytes = 8 * 1024;

    public const int SoftArchiveRetentionDays = 30;
    public const string ExternalOriginWarningText = "来自外部/工具输出，非你原话";

    // ========================================================================
    // Group 1 (R-1): Partition & Desktop Project Hard Isolation
    // ========================================================================

    private static bool DesktopScopeMatches(MemoryPartition actor, MemoryPartition target)
    {
        if (target.ScopeKind == MemoryScopeKind.Global)
            return true;

        return actor.ScopeKind == MemoryScopeKind.Project &&
               string.Equals(actor.NormalizedScopeId, target.NormalizedScopeId, StringComparison.Ordinal);
    }

    /// <summary>R-1: Mirrors `Formal.MemoryPolicy.canAccessPartition`.</summary>
    public static bool CanAccessPartition(
        MemoryPartition actor,
        MemoryPartition target,
        MemoryOp op,
        bool incognito,
        bool crossClientSessionRead,
        bool allowCrossProjectArchiveSearch)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(target);

        if (incognito) return false;
        if (actor.HostKind != target.HostKind) return false;
        if (!string.Equals(actor.TenantId, target.TenantId, StringComparison.Ordinal)) return false;
        if (!string.Equals(actor.AccountId, target.AccountId, StringComparison.Ordinal)) return false;

        if (actor.HostKind == MemoryHostKind.Server)
        {
            if (string.Equals(actor.ClientAppId, target.ClientAppId, StringComparison.Ordinal))
                return true;

            return op == MemoryOp.ArchiveSearch && crossClientSessionRead;
        }

        if (!string.Equals(actor.ClientAppId, target.ClientAppId, StringComparison.Ordinal))
            return false;

        if (op == MemoryOp.Consolidate)
            return actor.HasExactScopeMatch(target);

        if (op == MemoryOp.ArchiveSearch)
            return allowCrossProjectArchiveSearch || DesktopScopeMatches(actor, target);

        return DesktopScopeMatches(actor, target);
    }

    // ========================================================================
    // Group 2 (R-2): Dual-Track Write, Pending/Archive Exclusion & Promotion Floor
    // ========================================================================

    /// <summary>R-2 §1, §4: Mirrors `Formal.MemoryPolicy.canDirectSave`.</summary>
    public static bool CanDirectSave(
        MemoryWriteSourceKind source,
        bool verbatimMatch,
        bool incognito,
        bool autoSaveEnabled) =>
        !incognito && autoSaveEnabled && source == MemoryWriteSourceKind.UserTyped && verbatimMatch;

    /// <summary>R-2 §2, §4: Mirrors `Formal.MemoryPolicy.canProposeCandidate`.</summary>
    public static bool CanProposeCandidate(
        bool incognito,
        bool autoSaveEnabled,
        int turnProposals,
        int turnLimit,
        int partitionQueueCount,
        int queueLimit) =>
        !incognito && autoSaveEnabled && turnProposals < turnLimit && partitionQueueCount < queueLimit;

    /// <summary>R-2 §3: Mirrors `Formal.MemoryPolicy.isStatusInjectable`.</summary>
    public static bool IsStatusInjectable(MemoryLifecycleStatus status) =>
        status == MemoryLifecycleStatus.Active;

    /// <summary>R-2 §3: Mirrors `Formal.MemoryPolicy.canPromoteCandidate`.</summary>
    public static bool CanPromoteCandidate(MemoryPromoteActor actor, MemoryLifecycleStatus status) =>
        actor == MemoryPromoteActor.UserExplicit && status == MemoryLifecycleStatus.PendingCandidate;

    /// <summary>R-2 §3: Mirrors `Formal.MemoryPolicy.promotedSensitivityLevel`.</summary>
    public static SensitivityLevel PromotedSensitivityLevel(
        SensitivityLevel candidateLevel,
        SensitivityLevel requestedLevel) =>
        SensitivityPolicy.Raise(candidateLevel, requestedLevel);

    // ========================================================================
    // Group 3 (R-4): Unified Pinned/Recall Eviction Gate, Cold Stripping & Egress
    // ========================================================================

    /// <summary>R-4 §2–§4: Mirrors `Formal.MemoryPolicy.canReplaySnapshotItem`.</summary>
    public static bool CanReplaySnapshotItem(MemoryInjectionMode mode, MemorySnapshotReplayCheck item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return mode == MemoryInjectionMode.NormalTurn &&
               !item.Incognito &&
               item.PartitionAllowed &&
               item.ExistsLive &&
               IsStatusInjectable(item.LiveStatus) &&
               item.HashMatches &&
               (item.Kind == MemorySnapshotKind.Recall || item.LivePinned) &&
               SensitivityPolicy.AllowsEgress(item.LiveLevel, item.TargetModelMaxLevel);
    }

    /// <summary>R-4 §3–§4: Mirrors `Formal.MemoryPolicy.replaySnapshotList`.</summary>
    public static IReadOnlyList<MemorySnapshotReplayCheck> ReplaySnapshotList(
        MemoryInjectionMode mode,
        IReadOnlyList<MemorySnapshotReplayCheck> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (mode != MemoryInjectionMode.NormalTurn || items.Count == 0)
            return [];

        var kept = new List<MemorySnapshotReplayCheck>(items.Count);
        foreach (var item in items)
        {
            if (CanReplaySnapshotItem(mode, item))
                kept.Add(item);
        }
        return kept;
    }

    /// <summary>R-4 / R-5 §2: Mirrors `Formal.MemoryPolicy.embeddingQueryLevel`.</summary>
    public static SensitivityLevel EmbeddingQueryLevel(
        SensitivityLevel sessionLevel,
        SensitivityLevel userInputLevel,
        SensitivityLevel maxAttachmentLevel) =>
        SensitivityPolicy.Raise(sessionLevel, SensitivityPolicy.Raise(userInputLevel, maxAttachmentLevel));

    /// <summary>R-4 / R-5 §2: Mirrors `Formal.MemoryPolicy.canEgressEmbeddingWrite`.</summary>
    public static bool CanEgressEmbeddingWrite(
        MemoryLifecycleStatus memoryStatus,
        SensitivityLevel memoryLevel,
        SensitivityLevel embeddingMaxLevel) =>
        IsStatusInjectable(memoryStatus) && SensitivityPolicy.AllowsEgress(memoryLevel, embeddingMaxLevel);

    /// <summary>R-4 / R-5 §2: Mirrors `Formal.MemoryPolicy.canEgressEmbeddingQuery`.</summary>
    public static bool CanEgressEmbeddingQuery(
        SensitivityLevel sessionLevel,
        SensitivityLevel userInputLevel,
        SensitivityLevel maxAttachmentLevel,
        SensitivityLevel embeddingMaxLevel) =>
        SensitivityPolicy.AllowsEgress(
            EmbeddingQueryLevel(sessionLevel, userInputLevel, maxAttachmentLevel),
            embeddingMaxLevel);

    /// <summary>R-4 / R-6: Mirrors `Formal.MemoryPolicy.canReturnPastSession`.</summary>
    public static bool CanReturnPastSession(
        bool targetIncognito,
        bool partitionAllowed,
        SensitivityLevel sessionWatermark,
        SensitivityLevel targetModelMaxLevel) =>
        !targetIncognito &&
        partitionAllowed &&
        SensitivityPolicy.AllowsEgress(sessionWatermark, targetModelMaxLevel);

    // ========================================================================
    // Group 4 (R-7): Conservative Consolidation, Monotonic Sensitivity & Restore
    // ========================================================================

    /// <summary>R-7 §1: Mirrors `Formal.MemoryPolicy.isConsolidationEligible`.</summary>
    public static bool IsConsolidationEligible(MemoryLifecycleStatus status, bool pinned) =>
        status == MemoryLifecycleStatus.Active && !pinned;

    /// <summary>R-7 §2: Mirrors `Formal.MemoryPolicy.clusterMaxSensitivity`.</summary>
    public static SensitivityLevel? ClusterMaxSensitivity(IReadOnlyList<SensitivityLevel> sourceLevels)
    {
        ArgumentNullException.ThrowIfNull(sourceLevels);
        if (sourceLevels.Count == 0) return null;
        var max = sourceLevels[0];
        for (var i = 1; i < sourceLevels.Count; i++)
            max = SensitivityPolicy.Raise(max, sourceLevels[i]);
        return max;
    }

    /// <summary>R-7 §1–§2: Mirrors `Formal.MemoryPolicy.canConsolidateCluster`.</summary>
    public static bool CanConsolidateCluster(
        bool samePartitionAndScope,
        bool allEligible,
        IReadOnlyList<SensitivityLevel> clusterLevels,
        bool usesModel,
        SensitivityLevel modelMaxLevel)
    {
        if (!samePartitionAndScope || !allEligible) return false;
        var max = ClusterMaxSensitivity(clusterLevels);
        if (!max.HasValue) return false;
        return !usesModel || SensitivityPolicy.AllowsEgress(max.Value, modelMaxLevel);
    }

    /// <summary>R-7 §3: Mirrors `Formal.MemoryPolicy.canRestoreBatch`.</summary>
    public static bool CanRestoreBatch(
        MemoryLifecycleStatus mergedStatus,
        bool mergedManuallyModifiedOrDeleted,
        bool userConfirmedDiff)
    {
        if (mergedStatus == MemoryLifecycleStatus.ArchivedSuperseded)
            return false;

        if (mergedManuallyModifiedOrDeleted && !userConfirmedDiff)
            return false;

        return true;
    }
}
