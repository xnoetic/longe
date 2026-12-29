using System.Globalization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11 (#214), D-102, D-107, Memory R-7, S-8, S-9, A-11.
// Conservative same-partition consolidation engine with:
// - Strict exclusion of PendingCandidate, ArchivedSuperseded, and user-Pinned memories;
// - Structured `MemoryPolicyDecisions.CanConsolidateCluster` verification (no hardcoded booleans);
// - Flattened in-memory Phase 1 (dedup) + Phase 2 (model-assisted conflict resolution) planning so
//   a single batch NEVER creates self-locking intermediate `ArchivedSuperseded` products (Probe P4);
// - Timestamp & relative-anchor preservation across dedup and model merge (Probes P5 & P6);
// - Single-transaction atomic batch commit with optimistic source concurrency checks (`CONSOLIDATION_STALE`);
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

// R-7 (#284). A host with revocable authority can interlock *starting* a
// concrete send or transaction with its lease. Never await the model inside it.
internal interface IConsolidationBoundary
{
    Task<T> StartAsync<T>(IReadOnlyList<MemoryRecord> sources, bool modelRequest,
        Func<Task<T>> begin, CancellationToken ct);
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
    public const string ErrorConsolidationStale = "CONSOLIDATION_STALE";
    internal const string StaleMessage = "整理期间有记忆被修改、置顶或删除，本次整理已取消。请刷新后重试。";
    public const double ClusterSimilarityThreshold = 0.40;

    internal IConsolidationBoundary? Boundary { get; init; }
    private readonly IMemoryStorePort store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IConsolidationClusterMerger? clusterMerger = clusterMerger;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    // Phase one preserves category-dependent retention, decay and rendering.
    internal static (MemoryCategory Category, string Content) DedupKey(MemoryCategory category, string content) =>
        (category, MemoryContentDigest.NormalizeWhitespace(content));

    private sealed record PlannedUnit(
        MemoryRecord Representative,
        List<MemoryRecord> OriginalSources,
        bool WasDeduped);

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
        var unitsAfterDedup = new List<PlannedUnit>(eligible.Count);

        // ====================================================================
        // Phase 1 (0 model calls, planned in memory): Deterministic dedup
        // Preserves latest UpdatedAtUtc/CreatedAtUtc/OriginAnchors (Probe P6).
        // ====================================================================
        var duplicateGroups = eligible
            .GroupBy(m => DedupKey(m.Category, m.Content))
            .ToArray();

        foreach (var group in duplicateGroups)
        {
            var members = group
                .OrderByDescending(m => m.UpdatedAtUtc)
                .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                .ToArray();

            if (members.Length == 1)
            {
                unitsAfterDedup.Add(new PlannedUnit(members[0], [members[0]], WasDeduped: false));
                continue;
            }

            var clusterMembers = members
                .Select(m => new ConsolidationClusterMember(
                    m.ToPartition(request.TargetPartition.HostKind),
                    m.Status,
                    m.Pinned,
                    m.SensitivityLevel))
                .ToArray();

            if (!MemoryPolicyDecisions.CanConsolidateCluster(
                    request.ActorPartition,
                    request.TargetPartition,
                    request.SessionIncognito,
                    clusterMembers,
                    usesModel: false,
                    modelMaxLevel: SensitivityLevel.Public))
            {
                foreach (var m in members)
                    unitsAfterDedup.Add(new PlannedUnit(m, [m], WasDeduped: false));
                continue;
            }

            var latest = members[0];
            var earliestCreated = members.Min(m => m.CreatedAtUtc);
            var mergedLevel = MemoryPolicyDecisions.ClusterMaxSensitivity(members.Select(m => m.SensitivityLevel).ToArray())!.Value;

            // Probe P6: Preserve original latest timestamps and anchors so decay & expired status detection stay intact!
            var dedupRep = new MemoryRecord(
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
                CreatedAtUtc: earliestCreated,
                UpdatedAtUtc: latest.UpdatedAtUtc);

            deduplicatedCount += members.Length - 1;
            unitsAfterDedup.Add(new PlannedUnit(dedupRep, [..members], WasDeduped: true));
        }

        // ====================================================================
        // Phase 2 (Optional model-assisted conflict/overlap merge, egress-gated)
        // Flattens Phase-1 sources directly into Phase-2 commits -> ZERO self-lock (Probe P4).
        // ====================================================================
        var unitByRepId = unitsAfterDedup.ToDictionary(u => u.Representative.MemoryId, StringComparer.Ordinal);
        var consumedRepIds = new HashSet<string>(StringComparer.Ordinal);
        var commits = new List<ConsolidationBatchCommit>();
        var finalActiveViews = new List<MemoryRecord>();

        if (request.AllowModelAssistedMerge && clusterMerger is not null && unitsAfterDedup.Count >= 2)
        {
            var clusters = BuildSameCategoryOverlapClusters(unitsAfterDedup.Select(u => u.Representative).ToList());
            foreach (var cluster in clusters)
            {
                if (cluster.Count < 2) continue;

                var flattenedSources = cluster
                    .SelectMany(rep => unitByRepId[rep.MemoryId].OriginalSources)
                    .ToList();

                var clusterMembers = flattenedSources
                    .Select(m => new ConsolidationClusterMember(
                        m.ToPartition(request.TargetPartition.HostKind),
                        m.Status,
                        m.Pinned,
                        m.SensitivityLevel))
                    .ToArray();

                // R-7 §1–§2: Structured cluster gate checks partition, eligibility, AND model egress ceiling.
                if (!MemoryPolicyDecisions.CanConsolidateCluster(
                        request.ActorPartition,
                        request.TargetPartition,
                        request.SessionIncognito,
                        clusterMembers,
                        usesModel: true,
                        modelMaxLevel: request.ConsolidatorModelMaxSensitivity))
                {
                    skippedHighSensClusters++;
                    continue;
                }

                var mergedLevel = MemoryPolicyDecisions.ClusterMaxSensitivity(flattenedSources.Select(m => m.SensitivityLevel).ToArray())!.Value;
                string? mergedContent;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    Task<string?> Begin() => clusterMerger.MergeClusterAsync(cluster, mergedLevel, ct);
                    mergedContent = await (Boundary is null ? Begin() :
                        Boundary.StartAsync(flattenedSources, true, Begin, ct)).ConfigureAwait(false);
                }
                catch (Exception error) when (Boundary is null && !ct.IsCancellationRequested &&
                    error is not (OperationCanceledException or OutOfMemoryException))
                {
                    // Skip failed cluster cleanly; Phase 1 dedups and other clusters remain intact.
                    continue;
                }

                if (string.IsNullOrWhiteSpace(mergedContent))
                    continue;

                var trimmedMerged = mergedContent.Trim();
                if (MemoryProvenanceGate.ExceedsContentLimit(trimmedMerged))
                    continue;

                var newest = flattenedSources
                    .OrderByDescending(m => m.UpdatedAtUtc)
                    .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                    .First();
                var earliestCreated = flattenedSources.Min(m => m.CreatedAtUtc);

                // Probe P5: Preserve original anchored dates across all cluster sources so expired deadlines do NOT resurrect!
                var newestMeta = OriginAnchorMetadata.TryParseJson(newest.OriginAnchorsJson);
                var allPriorAnchors = flattenedSources
                    .SelectMany(s => OriginAnchorMetadata.TryParseJson(s.OriginAnchorsJson)?.Anchors ?? [])
                    .ToArray();
                var anchorMeta = MemoryTimeAnchorParser.MergeAnchorsPreservingUnchanged(
                    newestMeta,
                    allPriorAnchors,
                    trimmedMerged,
                    newest.UpdatedAtUtc,
                    newest.TimeZoneId);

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
                    CreatedAtUtc: earliestCreated,
                    UpdatedAtUtc: newest.UpdatedAtUtc);

                commits.Add(new ConsolidationBatchCommit(
                    BatchId: batchId,
                    MergedRecord: mergedRecord,
                    SupersededMemoryIds: flattenedSources.Select(m => m.MemoryId).ToArray(),
                    ArchivedAtUtc: nowUtc,
                    ExpectedSources: flattenedSources
                        .Select(m => new ConsolidationSourceExpectation(m.MemoryId, m.ContentSha256) { Original = m })
                        .ToArray()));

                foreach (var rep in cluster)
                    consumedRepIds.Add(rep.MemoryId);
                finalActiveViews.Add(mergedRecord);
                mergedClusterCount++;
            }
        }

        // Emit commits for Phase-1 dedup groups that were NOT absorbed into a Phase-2 merge.
        foreach (var unit in unitsAfterDedup)
        {
            if (consumedRepIds.Contains(unit.Representative.MemoryId))
                continue;

            if (unit.WasDeduped)
            {
                commits.Add(new ConsolidationBatchCommit(
                    BatchId: batchId,
                    MergedRecord: unit.Representative,
                    SupersededMemoryIds: unit.OriginalSources.Select(m => m.MemoryId).ToArray(),
                    ArchivedAtUtc: nowUtc,
                    ExpectedSources: unit.OriginalSources
                        .Select(m => new ConsolidationSourceExpectation(m.MemoryId, m.ContentSha256) { Original = m })
                        .ToArray()));
            }

            finalActiveViews.Add(unit.Representative);
        }

        // Commit ALL planned dedups and merges in ONE atomic transaction with optimistic concurrency checks.
        if (commits.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            Task<bool> Commit() => store.CommitConsolidationBatchesAsync(commits, ct);
            var committed = await (Boundary is null ? Commit() : Boundary.StartAsync(
                commits.SelectMany(c => c.ExpectedSources!).Select(e => e.Original!).ToArray(),
                false, Commit, ct)).ConfigureAwait(false);
            if (!committed)
            {
                return new ConsolidationResult(
                    Succeeded: false,
                    BatchId: null,
                    DeduplicatedCount: 0,
                    MergedClusterCount: 0,
                    ExpiredStatusReminderCount: 0,
                    ExpiredStatusMemoryIds: [],
                    SkippedHighSensitivityClusterCount: skippedHighSensClusters,
                    ErrorCode: ErrorConsolidationStale,
                    ErrorMessage: StaleMessage);
            }
        }

        // Phase 1b: Identify expired `status` memories for user review reminder (using real preserved timestamps & anchors).
        var expiredStatusIds = new List<string>();
        foreach (var mem in finalActiveViews.Where(m => m.Category == MemoryCategory.Status))
        {
            if (IsExpiredStatusMemory(mem, nowUtc))
                expiredStatusIds.Add(mem.MemoryId);
        }

        var producedBatch = commits.Count > 0 ? batchId : null;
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

        // #214 item 4: Enforce partition authorization before restoring.
        if (!MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                request.ActorPartition,
                MemoryOp.Consolidate,
                incognito: false,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new ConsolidationRestoreResult(
                Succeeded: false,
                RestoredCount: 0,
                ErrorCode: ErrorPartitionDenied,
                ErrorMessage: "当前分区无还原整理批次的权限（R-1、R-7）。");
        }

        var archivedSources = await store.ListArchivedByBatchAsync(
            request.ActorPartition,
            request.BatchId,
            ct).ConfigureAwait(false);

        // Defense-in-depth: keep only archived records matching ActorPartition exactly.
        archivedSources = archivedSources
            .Where(s => MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                s.ToPartition(request.ActorPartition.HostKind),
                MemoryOp.Consolidate,
                incognito: false,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
            .ToArray();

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
        // 2. Manual edit check: if M was manually updated after archival (`UpdatedAtUtc > archivedAt`), require explicit confirmation.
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

            // Note: Merged products preserve latest source UpdatedAtUtc (<= archivedAt).
            // A manual edit after consolidation sets UpdatedAtUtc > archivedAt.
            var manuallyModifiedOrDeleted = !hasLive || liveMerged!.UpdatedAtUtc > archivedAt;
            if (!MemoryPolicyDecisions.CanRestoreBatch(
                    mergedStatus,
                    manuallyModifiedOrDeleted,
                    request.UserConfirmedModifiedProductDiff))
            {
                var summary = !hasLive
                    ? $"合并产物 {mergedId} 已被删除，确认后将恢复原 {groupSources.Length} 条记忆。"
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

        // All preconditions satisfied -> atomically restore all groups in ONE transaction.
        var nowUtc = clock.GetUtcNow();
        var restores = new List<ConsolidationRestoreCommit>(mergedIds.Length);
        var totalRestored = 0;
        foreach (var mergedId in mergedIds)
        {
            var sourceIds = archivedSources
                .Where(s => string.Equals(s.SupersededBy, mergedId, StringComparison.Ordinal))
                .Select(s => s.MemoryId)
                .ToArray();

            restores.Add(new ConsolidationRestoreCommit(
                BatchId: request.BatchId,
                MergedMemoryId: mergedId,
                ExpectedMergedUpdatedAtUtc: liveMergedMap.GetValueOrDefault(mergedId)?.UpdatedAtUtc,
                RestoreSourceMemoryIds: sourceIds,
                RestoredAtUtc: nowUtc));
            totalRestored += sourceIds.Length;
        }

        if (!await store.CommitConsolidationRestoresAsync(restores, ct).ConfigureAwait(false))
            return new ConsolidationRestoreResult(Succeeded: false, RestoredCount: 0,
                ErrorCode: ErrorConsolidationStale, ErrorMessage: "记忆已更改，本次未还原。请刷新后重新核对。");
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
