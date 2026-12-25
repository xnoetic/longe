using System.Globalization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11 (#214), D-102, Memory R-7, S-8, S-9, A-11.
// Conservative same-partition consolidation engine with:
// - Strict exclusion of PendingCandidate, ArchivedSuperseded, and user-Pinned memories;
// - Phase 1 (0 model calls): exact normalized-content deduplication (mergedLevel = max(sources))
//   and expired `status` memory reminder detection;
// - Phase 2 (optional model-assisted merge/conflict resolution): lexical overlap clustering +
//   per-cluster egress watermark gate `canEgress(max(cluster), modelMax)` + monotonic `max(sources)`;
// - 30-day soft archive (`ArchivedSuperseded`) with immediate vector purge and LIFO + manual-edit
//   precondition verification on atomic restore.

/// <summary>
/// Optional callback used in Phase 2 consolidation to synthesize a merged/conflict-resolved memory
/// for a same-partition cluster that has already passed the cluster egress watermark gate (R-7 §2).
/// </summary>
public interface IConsolidationClusterMerger
{
    Task<string?> MergeClusterAsync(
        IReadOnlyList<MemoryRecord> cluster,
        SensitivityLevel clusterMaxSensitivity,
        CancellationToken ct = default);
}

public sealed class MemoryConsolidator(
    IMemoryStorePort store,
    IConsolidationClusterMerger? clusterMerger = null,
    TimeProvider? timeProvider = null) : IMemoryConsolidator
{
    public const string ErrorPartitionDenied = "CONSOLIDATION_PARTITION_DENIED";
    public const string ErrorBatchNotFound = "CONSOLIDATION_BATCH_NOT_FOUND";
    public const string ErrorRestoreLifoRequired = "RESTORE_LIFO_REQUIRED";
    public const string ErrorRestoreConfirmationRequired = "RESTORE_CONFIRMATION_REQUIRED";
    public const double ClusterSimilarityThreshold = 0.40;

    private readonly IMemoryStorePort store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IConsolidationClusterMerger? clusterMerger = clusterMerger;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<ConsolidationResult> ConsolidateAsync(
        ConsolidationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // R-1 & R-7 §1: Strict same-partition, same-scope, non-incognito consolidation boundary.
        if (!MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                request.TargetPartition,
                MemoryOp.Consolidate,
                incognito: request.SessionIncognito,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new ConsolidationResult(
                Succeeded: false,
                BatchId: null,
                DeduplicatedCount: 0,
                MergedClusterCount: 0,
                ExpiredStatusReminderCount: 0,
                ExpiredStatusMemoryIds: [],
                SkippedHighSensitivityClusterCount: 0,
                ErrorCode: ErrorPartitionDenied,
                ErrorMessage: "保守整理只能在同一个分区与同一个作用域内执行，禁止跨分区、跨项目或无痕整理（R-1、R-7）。");
        }

        var nowUtc = request.AsOfUtc ?? clock.GetUtcNow();
        var batchId = $"cons_{Guid.NewGuid():N}";

        var rawMemories = await store.ListMemoriesAsync(
            new MemoryQueryFilter(
                OwnerPartition: request.TargetPartition,
                IncludeArchived: false,
                IncludeAllDesktopScopes: false),
            ct).ConfigureAwait(false);

        // R-7 §1: Strictly filter to exact same scope AND `status == Active && !pinned`
        // (explicitly excludes all PendingCandidate, ArchivedSuperseded, and user-Pinned items).
        var eligible = rawMemories
            .Where(m =>
                m.ToPartition(request.TargetPartition.HostKind).HasSameOwnerPartition(request.TargetPartition) &&
                m.ToPartition(request.TargetPartition.HostKind).HasExactScopeMatch(request.TargetPartition) &&
                MemoryPolicyDecisions.IsConsolidationEligible(m.Status, m.Pinned))
            .OrderByDescending(m => m.UpdatedAtUtc)
            .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
            .ToList();

        var deduplicatedCount = 0;
        var mergedClusterCount = 0;
        var skippedHighSensClusters = 0;
        var remainingAfterDedup = new List<MemoryRecord>(eligible.Count);

        // ====================================================================
        // Phase 1 (0 model calls): Deterministic whitespace-normalized dedup
        // ====================================================================
        var duplicateGroups = eligible
            .GroupBy(m => MemoryContentDigest.NormalizeWhitespace(m.Content), StringComparer.Ordinal)
            .ToArray();

        foreach (var group in duplicateGroups)
        {
            var members = group
                .OrderByDescending(m => m.UpdatedAtUtc)
                .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                .ToArray();

            if (members.Length == 1)
            {
                remainingAfterDedup.Add(members[0]);
                continue;
            }

            var levels = members.Select(m => m.SensitivityLevel).ToArray();
            if (!MemoryPolicyDecisions.CanConsolidateCluster(
                    samePartitionAndScope: true,
                    allEligible: members.All(m => MemoryPolicyDecisions.IsConsolidationEligible(m.Status, m.Pinned)),
                    clusterLevels: levels,
                    usesModel: false,
                    modelMaxLevel: SensitivityLevel.Public))
            {
                remainingAfterDedup.AddRange(members);
                continue;
            }

            var latest = members[0];
            // R-7 §2: Merged sensitivity is monotonically max(sources) — never downgrades.
            var mergedLevel = MemoryPolicyDecisions.ClusterMaxSensitivity(levels)!.Value;
            var mergedRecord = new MemoryRecord(
                MemoryId: $"mem_{Guid.NewGuid():N}",
                TenantId: latest.TenantId,
                ClientAppId: latest.ClientAppId,
                AccountId: latest.AccountId,
                ScopeKind: latest.ScopeKind,
                ScopeId: latest.ScopeId,
                Category: latest.Category,
                Content: latest.Content,
                ContentSha256: latest.ContentSha256,
                Pinned: false,
                PinOrder: 0,
                SourceSessionId: latest.SourceSessionId,
                SourceSeq: latest.SourceSeq,
                SensitivityLevel: mergedLevel,
                AutoSaved: false,
                TimeZoneId: latest.TimeZoneId,
                OriginAnchorsJson: latest.OriginAnchorsJson,
                Status: MemoryLifecycleStatus.Active,
                SupersededBy: null,
                ConsolidationBatchId: null,
                ArchivedAtUtc: null,
                TokensText: latest.TokensText,
                CreatedAtUtc: nowUtc,
                UpdatedAtUtc: nowUtc);

            await store.CommitConsolidationBatchAsync(
                new ConsolidationBatchCommit(
                    BatchId: batchId,
                    MergedRecord: mergedRecord,
                    SupersededMemoryIds: members.Select(m => m.MemoryId).ToArray(),
                    ArchivedAtUtc: nowUtc),
                ct).ConfigureAwait(false);

            deduplicatedCount += members.Length - 1;
            remainingAfterDedup.Add(mergedRecord);
        }

        // Phase 1b: Identify expired `status` memories for user review reminder (do NOT silently delete).
        var expiredStatusIds = new List<string>();
        foreach (var mem in remainingAfterDedup.Where(m => m.Category == MemoryCategory.Status))
        {
            if (IsExpiredStatusMemory(mem, nowUtc))
                expiredStatusIds.Add(mem.MemoryId);
        }

        // ====================================================================
        // Phase 2 (Optional model-assisted conflict/overlap merge, egress-gated)
        // ====================================================================
        if (request.AllowModelAssistedMerge && clusterMerger is not null && remainingAfterDedup.Count >= 2)
        {
            var clusters = BuildSameCategoryOverlapClusters(remainingAfterDedup);
            foreach (var cluster in clusters)
            {
                if (cluster.Count < 2) continue;

                var levels = cluster.Select(m => m.SensitivityLevel).ToArray();
                var allEligible = cluster.All(m => MemoryPolicyDecisions.IsConsolidationEligible(m.Status, m.Pinned));

                // R-7 §2: Check cluster egress watermark BEFORE calling the consolidator model.
                if (!MemoryPolicyDecisions.CanConsolidateCluster(
                        samePartitionAndScope: true,
                        allEligible: allEligible,
                        clusterLevels: levels,
                        usesModel: true,
                        modelMaxLevel: request.ConsolidatorModelMaxSensitivity))
                {
                    skippedHighSensClusters++;
                    continue;
                }

                var mergedLevel = MemoryPolicyDecisions.ClusterMaxSensitivity(levels)!.Value;
                var mergedContent = await clusterMerger.MergeClusterAsync(cluster, mergedLevel, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(mergedContent))
                    continue;

                var trimmedMerged = mergedContent.Trim();
                var newest = cluster
                    .OrderByDescending(m => m.UpdatedAtUtc)
                    .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                    .First();
                var anchorMeta = MemoryTimeAnchorParser.Parse(trimmedMerged, nowUtc, newest.TimeZoneId);

                var mergedRecord = new MemoryRecord(
                    MemoryId: $"mem_{Guid.NewGuid():N}",
                    TenantId: newest.TenantId,
                    ClientAppId: newest.ClientAppId,
                    AccountId: newest.AccountId,
                    ScopeKind: newest.ScopeKind,
                    ScopeId: newest.ScopeId,
                    Category: newest.Category,
                    Content: trimmedMerged,
                    ContentSha256: MemoryContentDigest.ComputeSha256(trimmedMerged),
                    Pinned: false,
                    PinOrder: 0,
                    SourceSessionId: newest.SourceSessionId,
                    SourceSeq: null,
                    SensitivityLevel: mergedLevel,
                    AutoSaved: false,
                    TimeZoneId: anchorMeta.TimeZoneId,
                    OriginAnchorsJson: anchorMeta.ToJson(),
                    Status: MemoryLifecycleStatus.Active,
                    SupersededBy: null,
                    ConsolidationBatchId: null,
                    ArchivedAtUtc: null,
                    TokensText: MemoryTokenizer.BuildTokensText(trimmedMerged),
                    CreatedAtUtc: nowUtc,
                    UpdatedAtUtc: nowUtc);

                await store.CommitConsolidationBatchAsync(
                    new ConsolidationBatchCommit(
                        BatchId: batchId,
                        MergedRecord: mergedRecord,
                        SupersededMemoryIds: cluster.Select(m => m.MemoryId).ToArray(),
                        ArchivedAtUtc: nowUtc),
                    ct).ConfigureAwait(false);

                mergedClusterCount++;
            }
        }

        var producedBatch = (deduplicatedCount > 0 || mergedClusterCount > 0) ? batchId : null;
        return new ConsolidationResult(
            Succeeded: true,
            BatchId: producedBatch,
            DeduplicatedCount: deduplicatedCount,
            MergedClusterCount: mergedClusterCount,
            ExpiredStatusReminderCount: expiredStatusIds.Count,
            ExpiredStatusMemoryIds: expiredStatusIds,
            SkippedHighSensitivityClusterCount: skippedHighSensClusters);
    }

    public async Task<ConsolidationRestoreResult> RestoreBatchAsync(
        ConsolidationRestoreRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var archivedSources = await store.ListArchivedByBatchAsync(
            request.ActorPartition,
            request.BatchId,
            ct).ConfigureAwait(false);

        if (archivedSources.Count == 0)
        {
            return new ConsolidationRestoreResult(
                Succeeded: false,
                RestoredCount: 0,
                ErrorCode: ErrorBatchNotFound,
                ErrorMessage: "未找到该整理批次对应的可还原归档条目。");
        }

        // Group by SupersededBy (a batch may have merged one or more clusters).
        var mergedIds = archivedSources
            .Select(m => m.SupersededBy)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();

        if (mergedIds.Length == 0)
        {
            return new ConsolidationRestoreResult(
                Succeeded: false,
                RestoredCount: 0,
                ErrorCode: ErrorBatchNotFound,
                ErrorMessage: "归档条目缺少合并产物引用，无法安全还原。");
        }

        var liveMergedMap = await store.GetMemoriesByIdsAsync(mergedIds, ct).ConfigureAwait(false);

        // Precondition pass across every merged product in this batch:
        // 1. LIFO check: if any merged product M is already ArchivedSuperseded by a later batch B, refuse.
        // 2. Manual edit / delete check: if M was deleted or updated after archival, require explicit confirmation.
        foreach (var mergedId in mergedIds)
        {
            var groupSources = archivedSources
                .Where(s => string.Equals(s.SupersededBy, mergedId, StringComparison.Ordinal))
                .ToArray();
            var archivedAt = groupSources.Max(s => s.ArchivedAtUtc ?? DateTimeOffset.MinValue);

            var hasLive = liveMergedMap.TryGetValue(mergedId, out var liveMerged);
            var mergedStatus = hasLive ? liveMerged!.Status : MemoryLifecycleStatus.Active;

            if (hasLive && liveMerged!.Status == MemoryLifecycleStatus.ArchivedSuperseded)
            {
                // Mirrors Formal.MemoryPolicy.canRestoreBatch (.archivedSuperseded => false)
                _ = MemoryPolicyDecisions.CanRestoreBatch(
                    liveMerged.Status,
                    mergedManuallyModifiedOrDeleted: false,
                    userConfirmedDiff: request.UserConfirmedModifiedProductDiff);

                return new ConsolidationRestoreResult(
                    Succeeded: false,
                    RestoredCount: 0,
                    RequiresLifoPrecedingBatch: true,
                    BlockingLaterBatchId: liveMerged.ConsolidationBatchId,
                    ErrorCode: ErrorRestoreLifoRequired,
                    ErrorMessage: $"该批次合并产物已被更晚批次 {liveMerged.ConsolidationBatchId} 再次合并，请按逆序先还原更晚批次（R-7）。");
            }

            var manuallyModifiedOrDeleted = !hasLive || liveMerged!.UpdatedAtUtc > liveMerged.CreatedAtUtc || liveMerged.UpdatedAtUtc > archivedAt;
            if (!MemoryPolicyDecisions.CanRestoreBatch(
                    mergedStatus,
                    manuallyModifiedOrDeleted,
                    request.UserConfirmedModifiedProductDiff))
            {
                var summary = !hasLive
                    ? $"合并产物 {mergedId} 已被手动删除，确认后将恢复原 {groupSources.Length} 条记忆。"
                    : $"合并产物 {mergedId} 在整理后被手动编辑（当前正文：{liveMerged!.Content}），确认后将撤销当前产物并恢复原 {groupSources.Length} 条记忆。";

                return new ConsolidationRestoreResult(
                    Succeeded: false,
                    RestoredCount: 0,
                    RequiresManualDiffConfirmation: true,
                    ModifiedProductSummary: summary,
                    ErrorCode: ErrorRestoreConfirmationRequired,
                    ErrorMessage: summary);
            }
        }

        // All preconditions satisfied -> atomically restore each merged group.
        var nowUtc = clock.GetUtcNow();
        var totalRestored = 0;
        foreach (var mergedId in mergedIds)
        {
            var sourceIds = archivedSources
                .Where(s => string.Equals(s.SupersededBy, mergedId, StringComparison.Ordinal))
                .Select(s => s.MemoryId)
                .ToArray();

            var hasLive = liveMergedMap.ContainsKey(mergedId);
            await store.CommitConsolidationRestoreAsync(
                new ConsolidationRestoreCommit(
                    BatchId: request.BatchId,
                    MergedMemoryId: mergedId,
                    DeleteMergedProduct: hasLive,
                    RestoreSourceMemoryIds: sourceIds,
                    RestoredAtUtc: nowUtc),
                ct).ConfigureAwait(false);

            totalRestored += sourceIds.Length;
        }

        return new ConsolidationRestoreResult(Succeeded: true, RestoredCount: totalRestored);
    }

    /// <summary>R-7 §3: Physically removes archived memories older than 30 days.</summary>
    public Task<int> PurgeExpiredArchivesAsync(DateTimeOffset? asOfUtc = null, CancellationToken ct = default)
    {
        var cutoff = (asOfUtc ?? clock.GetUtcNow()).AddDays(-MemoryPolicyDecisions.SoftArchiveRetentionDays);
        return store.PurgeExpiredArchivesAsync(cutoff, ct);
    }

    private static bool IsExpiredStatusMemory(MemoryRecord memory, DateTimeOffset nowUtc)
    {
        var (todayLocal, _) = MemoryTimeAnchorParser.ToLocalDate(nowUtc, memory.TimeZoneId);
        var meta = OriginAnchorMetadata.TryParseJson(memory.OriginAnchorsJson);
        if (meta is not null && meta.Anchors.Count > 0)
        {
            var latestAnchoredDate = DateOnly.MinValue;
            var hasDate = false;
            foreach (var anchor in meta.Anchors)
            {
                if (DateOnly.TryParseExact(anchor.ResolvedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    hasDate = true;
                    if (d > latestAnchoredDate) latestAnchoredDate = d;
                }
            }
            if (hasDate && latestAnchoredDate < todayLocal)
                return true;
        }

        return (nowUtc - memory.UpdatedAtUtc).TotalDays > LexicalMemoryRetriever.StatusHalfLifeDays;
    }

    private static List<List<MemoryRecord>> BuildSameCategoryOverlapClusters(IReadOnlyList<MemoryRecord> items)
    {
        var clusters = new List<List<MemoryRecord>>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        // Precompute token sets (preferring CJK bigrams and non-single-CJK tokens for overlap precision).
        var tokenSets = items.ToDictionary(
            m => m.MemoryId,
            m => ExtractClusterFeatureTokens(m),
            StringComparer.Ordinal);

        foreach (var seed in items)
        {
            if (!visited.Add(seed.MemoryId)) continue;
            var seedTokens = tokenSets[seed.MemoryId];
            if (seedTokens.Count == 0) continue;

            var cluster = new List<MemoryRecord> { seed };
            foreach (var other in items)
            {
                if (visited.Contains(other.MemoryId)) continue;
                if (other.Category != seed.Category) continue;

                var otherTokens = tokenSets[other.MemoryId];
                if (otherTokens.Count == 0) continue;

                var overlap = ComputeOverlapCoefficient(seedTokens, otherTokens);
                if (overlap >= ClusterSimilarityThreshold)
                {
                    visited.Add(other.MemoryId);
                    cluster.Add(other);
                }
            }

            if (cluster.Count >= 2)
                clusters.Add(cluster);
        }

        return clusters;
    }

    private static HashSet<string> ExtractClusterFeatureTokens(MemoryRecord m)
    {
        var all = MemoryTokenizer.ParseOrTokenize(m.TokensText, m.Content);
        var features = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tok in all)
        {
            // Keep CJK bigrams and multi-char ASCII/identifier tokens for accurate overlap clustering.
            if (MemoryTokenizer.IsCjkBigram(tok) || (tok.Length >= 2 && !MemoryTokenizer.IsCjkChar(tok[0])))
                features.Add(tok);
        }
        return features;
    }

    private static double ComputeOverlapCoefficient(HashSet<string> a, HashSet<string> b)
    {
        var minCount = Math.Min(a.Count, b.Count);
        if (minCount == 0) return 0.0;
        var intersection = 0;
        foreach (var tok in a)
        {
            if (b.Contains(tok)) intersection++;
        }
        return (double)intersection / minCount;
    }
}
