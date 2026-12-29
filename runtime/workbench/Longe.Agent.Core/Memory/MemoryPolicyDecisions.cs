using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11, D-102, D-107, Memory R-1, R-2, R-4, R-6, R-7 (#209, #210).
// Pure deterministic policy decisions aligned 1:1 with `formal/Formal/MemoryPolicy.lean`
// and replayed exhaustively against all 1107 Lean vectors in `memory-policy-vectors.json`.

public static class MemoryPolicyDecisions
{
    public const int DefaultTurnProposalLimit = 3;
    public const int DefaultPartitionCandidateQueueLimit = 50;
    public const int MaxMemoryContentChars = 8000;
    public const int MaxMemoryContentBytes = 16 * 1024;

    public const string ErrorCandidateQueueFull = "CANDIDATE_QUEUE_FULL";
    public const string ErrorCandidateAlreadyConsumed = "CANDIDATE_ALREADY_CONSUMED";
    public const string ErrorContentTooLong = "CONTENT_TOO_LONG";
    public const string ErrorSensitivityDowngradeDenied = "SENSITIVITY_DOWNGRADE_DENIED";
    public const string ErrorIgnoreActorDenied = "IGNORE_ACTOR_DENIED";
    public const string ErrorSourceSeqMismatch = "SOURCE_SEQ_MISMATCH";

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
    // Group 2 (R-2): Dual-Track Write, Pending/Archive Exclusion & Sensitivity Floor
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

    /// <summary>R-2 §3: Mirrors `Formal.MemoryPolicy.canIgnoreCandidate`.</summary>
    public static bool CanIgnoreCandidate(MemoryPromoteActor actor) =>
        actor == MemoryPromoteActor.UserExplicit;

    /// <summary>R-2 §3: Mirrors `Formal.MemoryPolicy.promotedSensitivityLevel`.</summary>
    public static SensitivityLevel PromotedSensitivityLevel(
        SensitivityLevel candidateLevel,
        SensitivityLevel requestedLevel) =>
        SensitivityPolicy.Raise(candidateLevel, requestedLevel);

    /// <summary>R-2 §3, D-107 #3: Mirrors `Formal.MemoryPolicy.canEditSensitivity`.</summary>
    public static bool CanEditSensitivity(
        SensitivityLevel existingLevel,
        SensitivityLevel requestedLevel) =>
        requestedLevel >= existingLevel;

    /// <summary>R-2 §3, D-107 #3: Mirrors `Formal.MemoryPolicy.editedSensitivityLevel`.</summary>
    public static SensitivityLevel EditedSensitivityLevel(
        SensitivityLevel existingLevel,
        SensitivityLevel requestedLevel) =>
        SensitivityPolicy.Raise(existingLevel, requestedLevel);

    // ========================================================================
    // Group 3 (R-4 & R-6): Unified Pinned/Recall Eviction Gate, Cold Stripping & Egress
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

    /// <summary>R-4 §2–§4: Mirrors `Formal.MemoryPolicy.canReplaySnapshotEntry`.</summary>
    public static bool CanReplaySnapshotEntry(
        MemoryInjectionMode mode,
        MemoryPartition actor,
        MemoryPartition target,
        MemorySnapshotKind kind,
        bool incognito,
        bool existsLive,
        MemoryLifecycleStatus liveStatus,
        bool livePinned,
        string snapshotHash,
        string liveHash,
        SensitivityLevel liveLevel,
        SensitivityLevel targetModelMaxLevel)
    {
        var partOk = CanAccessPartition(actor, target, MemoryOp.Read, incognito, false, false);
        var hashOk = string.Equals(snapshotHash, liveHash, StringComparison.Ordinal);
        return CanReplaySnapshotItem(mode, new MemorySnapshotReplayCheck(
            kind, incognito, partOk, existsLive, liveStatus, livePinned, hashOk, liveLevel, targetModelMaxLevel));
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

    /// <summary>R-4 §4: Mirrors `Formal.MemoryPolicy.projectPayloadMemoryCount`.</summary>
    public static int ProjectPayloadMemoryCount(
        MemoryInjectionMode mode,
        int replayedValidCount,
        int newPinnedActiveCount,
        int newRecallActiveCount,
        int pendingCandidateCount)
    {
        _ = pendingCandidateCount;
        if (mode != MemoryInjectionMode.NormalTurn)
            return 0;
        return replayedValidCount + newPinnedActiveCount + newRecallActiveCount;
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

    /// <summary>R-4 / R-6: Mirrors `Formal.MemoryPolicy.canReturnPastSessionEntry`.</summary>
    public static bool CanReturnPastSessionEntry(
        MemoryPartition actor,
        MemoryPartition target,
        bool actorIncognito,
        bool targetIncognito,
        bool crossClientSessionRead,
        bool allowCrossProject,
        SensitivityLevel sessionWatermark,
        SensitivityLevel targetModelMaxLevel)
    {
        var partOk = CanAccessPartition(actor, target, MemoryOp.ArchiveSearch, actorIncognito, crossClientSessionRead, allowCrossProject);
        return CanReturnPastSession(targetIncognito, partOk, sessionWatermark, targetModelMaxLevel);
    }

    /// <summary>R-6 §4, D-107 #1: Mirrors `Formal.MemoryPolicy.pastSessionSearchWatermark`.</summary>
    public static SensitivityLevel PastSessionSearchWatermark(
        SensitivityLevel currentWatermark,
        IReadOnlyList<SensitivityLevel> matchedLevels)
    {
        ArgumentNullException.ThrowIfNull(matchedLevels);
        var result = currentWatermark;
        foreach (var level in matchedLevels)
            result = SensitivityPolicy.Raise(result, level);
        return result;
    }

    // ========================================================================
    // Group 4 (R-7): Conservative Consolidation, Monotonic Sensitivity & Purge
    // ========================================================================

    /// <summary>R-7 §1: Mirrors `Formal.MemoryPolicy.isConsolidationEligible`.</summary>
    public static bool IsConsolidationEligible(MemoryLifecycleStatus status, bool pinned) =>
        status == MemoryLifecycleStatus.Active && !pinned;

    /// <summary>R-7 §1: Mirrors `Formal.MemoryPolicy.isClusterMemberEligible`.</summary>
    public static bool IsClusterMemberEligible(MemoryPartition target, ConsolidationClusterMember member)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(member);
        return member.Partition.HasSameOwnerPartition(target) &&
               member.Partition.HasExactScopeMatch(target) &&
               IsConsolidationEligible(member.Status, member.Pinned);
    }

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

    /// <summary>R-7 §1–§2: Mirrors structured `Formal.MemoryPolicy.canConsolidateCluster`.</summary>
    public static bool CanConsolidateCluster(
        MemoryPartition actor,
        MemoryPartition target,
        bool incognito,
        IReadOnlyList<ConsolidationClusterMember> members,
        bool usesModel,
        SensitivityLevel modelMaxLevel)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(members);

        if (!CanAccessPartition(actor, target, MemoryOp.Consolidate, incognito, false, false))
            return false;

        if (members.Count == 0)
            return false;

        var levels = new SensitivityLevel[members.Count];
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            if (!IsClusterMemberEligible(target, m))
                return false;
            levels[i] = m.Level;
        }

        var max = ClusterMaxSensitivity(levels);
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

    /// <summary>R-7 §3, D-107 #4: Mirrors `Formal.MemoryPolicy.purgeMemoryWithArchiveCascade`.</summary>
    public static PartitionedMemoryTables PurgeMemoryWithArchiveCascade(
        string targetId,
        PartitionedMemoryTables tables)
    {
        ArgumentNullException.ThrowIfNull(targetId);
        ArgumentNullException.ThrowIfNull(tables);

        // Follow the reverse supersession edges in this partition, even across
        // multiple consolidation batches. Each id enters the queue at most once.
        var sources = tables.Archive.Where(e => e.SupersededBy is not null)
            .ToLookup(e => e.SupersededBy!, e => e.Id, StringComparer.Ordinal);
        var cascadedIds = new HashSet<string>(StringComparer.Ordinal) { targetId };
        var frontier = new Queue<string>();
        frontier.Enqueue(targetId);
        while (frontier.TryDequeue(out var id))
        {
            foreach (var source in sources[id])
                if (cascadedIds.Add(source)) frontier.Enqueue(source);
        }

        return new PartitionedMemoryTables(
            Active: tables.Active.Where(e => !cascadedIds.Contains(e.Id)).ToArray(),
            Candidates: tables.Candidates.Where(e => !cascadedIds.Contains(e.Id)).ToArray(),
            Archive: tables.Archive.Where(e => !cascadedIds.Contains(e.Id)).ToArray(),
            Vectors: tables.Vectors.Where(e => !cascadedIds.Contains(e.Id)).ToArray());
    }

    /// <summary>R-7 §3, Worker R-9: Mirrors `Formal.MemoryPolicy.purgeAccountPartition`.</summary>
    public static PartitionedMemoryTables PurgeAccountPartition(
        string targetTenant,
        string targetAccount,
        PartitionedMemoryTables tables)
    {
        ArgumentNullException.ThrowIfNull(targetTenant);
        ArgumentNullException.ThrowIfNull(targetAccount);
        ArgumentNullException.ThrowIfNull(tables);

        bool Keep(TaggedMemoryEntry e) =>
            !(string.Equals(e.TenantId, targetTenant, StringComparison.Ordinal) &&
              string.Equals(e.AccountId, targetAccount, StringComparison.Ordinal));

        return new PartitionedMemoryTables(
            Active: tables.Active.Where(Keep).ToArray(),
            Candidates: tables.Candidates.Where(Keep).ToArray(),
            Archive: tables.Archive.Where(Keep).ToArray(),
            Vectors: tables.Vectors.Where(Keep).ToArray());
    }
}
