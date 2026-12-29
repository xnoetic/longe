using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11, D-102 (1A, 2A, 3A), §2.1, #210.
// Shared memory ports residing in Longe.Agent.Core with zero dependency on Longe.LocalStorage or DB drivers.

public sealed record MemoryQueryFilter(
    MemoryPartition OwnerPartition,
    bool IncludeArchived = false,
    bool IncludeAllDesktopScopes = false,
    MemoryCategory? Category = null,
    bool? PinnedOnly = null);

public sealed record ConsolidationSourceExpectation(
    string MemoryId,
    string ExpectedContentSha256)
{
    // Internal, in-memory CAS snapshot. Normalized text alone cannot detect
    // a concurrent sensitivity, category, scope or formatting change.
    internal MemoryRecord? Original { get; init; }
}

public sealed record ConsolidationBatchCommit(
    string BatchId,
    MemoryRecord MergedRecord,
    IReadOnlyList<string> SupersededMemoryIds,
    DateTimeOffset ArchivedAtUtc,
    IReadOnlyList<ConsolidationSourceExpectation>? ExpectedSources = null);

public sealed record ConsolidationRestoreCommit(
    string BatchId,
    string MergedMemoryId,
    DateTimeOffset? ExpectedMergedUpdatedAtUtc,
    IReadOnlyList<string> RestoreSourceMemoryIds,
    DateTimeOffset RestoredAtUtc);

public sealed record MemoryPurgeReceipt(
    string TenantId,
    string? ClientAppId,
    string AccountId,
    int DeletedMemories,
    int DeletedCandidates,
    int DeletedArchived,
    int DeletedVectors,
    DateTimeOffset PurgedAtUtc);

/// <summary>
/// Port M1: Atomic persistence for active memories, pending candidates, 30-day soft archive, and optional vectors.
/// </summary>
public interface IMemoryStorePort
{
    Task<IReadOnlyList<MemoryRecord>> ListMemoriesAsync(MemoryQueryFilter filter, CancellationToken ct = default);
    Task<MemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, MemoryRecord>> GetMemoriesByIdsAsync(IReadOnlyList<string> memoryIds, CancellationToken ct = default);
    Task CreateMemoryAsync(MemoryRecord record, CancellationToken ct = default);
    Task<MemoryRecord?> UpdateMemoryAsync(MemoryRecord record, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null);
    /// <summary>True physical deletion: removes the memory record, its vectors, and cascades to superseded soft-archive rows (R-7 §3, D-107 #4).</summary>
    Task<bool> DeleteMemoryPermanentlyAsync(string memoryId, CancellationToken ct = default);
    /// <summary>IDs physically removed by the same transaction, including all transitive sources. Empty if absent.</summary>
    Task<IReadOnlySet<string>> DeleteMemoryCascadeAsync(string memoryId, CancellationToken ct = default);

    Task<IReadOnlyList<MemoryCandidateRecord>> ListCandidatesAsync(MemoryPartition ownerPartition, bool includeAllDesktopScopes = false, CancellationToken ct = default);
    Task<int> CountCandidatesAsync(MemoryPartition ownerPartition, CancellationToken ct = default);
    Task<MemoryCandidateRecord?> GetCandidateByIdAsync(string candidateId, CancellationToken ct = default);
    Task CreateCandidateAsync(MemoryCandidateRecord candidate, CancellationToken ct = default);
    /// <summary>Atomically inserts a pending candidate iff current partition queue count is strictly below maxPerPartition (R-2 §2).</summary>
    Task<bool> CreateCandidateAtomicAsync(MemoryCandidateRecord candidate, int maxPerPartition, CancellationToken ct = default);
    /// <summary>True physical deletion of a pending candidate (user ignore or promotion cleanup).</summary>
    Task<bool> DeleteCandidatePermanentlyAsync(string candidateId, CancellationToken ct = default);
    /// <summary>Atomically promotes a pending candidate into an active memory and deletes the candidate row; returns null if already consumed concurrently.</summary>
    Task<MemoryRecord?> PromoteCandidateAtomicallyAsync(string candidateId, MemoryRecord promotedMemory, CancellationToken ct = default);

    /// <summary>
    /// Atomically inserts/updates the merged record, transitions source memories to ArchivedSuperseded,
    /// and immediately deletes vector rows for superseded entries (R-7 §3).
    /// </summary>
    Task CommitConsolidationBatchAsync(ConsolidationBatchCommit commit, CancellationToken ct = default);
    /// <summary>
    /// Atomically commits all consolidation groups of a batch in one transaction, checking optimistic
    /// source expectations (`Active && !Pinned && content_sha256 == expected`). Returns false if stale.
    /// </summary>
    Task<bool> CommitConsolidationBatchesAsync(IReadOnlyList<ConsolidationBatchCommit> commits, CancellationToken ct = default);
    Task<IReadOnlyList<MemoryRecord>> ListArchivedByBatchAsync(MemoryPartition ownerPartition, string batchId, CancellationToken ct = default);
    /// <summary>
    /// Atomically restores superseded source memories to Active and removes/reverts the merged product (R-7 §3).
    /// </summary>
    Task<bool> CommitConsolidationRestoreAsync(ConsolidationRestoreCommit restore, CancellationToken ct = default);
    /// <summary>R-7 §3. Return false and roll back all groups if a product or source changed
    /// after preflight. A null expected version requires an absent product.</summary>
    Task<bool> CommitConsolidationRestoresAsync(IReadOnlyList<ConsolidationRestoreCommit> restores, CancellationToken ct = default);
    /// <summary>Physically purges soft-archived records whose archived_at_utc is older than cutoffUtc (30-day retention).</summary>
    Task<int> PurgeExpiredArchivesAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default);

    Task UpsertVectorAsync(MemoryVectorRecord vector, CancellationToken ct = default, DateTimeOffset? expectedUpdatedAt = null);
    Task DeleteVectorsForMemoryAsync(string memoryId, CancellationToken ct = default);
    /// <summary>
    /// Lists vectors ONLY for Active memories matching the exact (provider, modelId, vectorDim) triple (R-5 §2).
    /// </summary>
    Task<IReadOnlyList<MemoryVectorRecord>> ListActiveVectorsAsync(
        MemoryPartition ownerPartition,
        string embeddingProvider,
        string embeddingModelId,
        int vectorDim,
        CancellationToken ct = default);

    /// <summary>
    /// Physical purge of all memories, candidates, soft archives, and vectors for an account (Worker R-9 / R-7 §3).
    /// When <paramref name="clientAppId"/> is null, purges across all client apps of the account within the tenant.
    /// </summary>
    Task<MemoryPurgeReceipt> PurgePartitionDataAsync(
        string tenantId,
        string? clientAppId,
        string accountId,
        CancellationToken ct = default);
}

/// <summary>Committed session message fact supplied to the provenance gate for verbatim verification (R-2 §1).</summary>
public sealed record MemorySourceMessageFact(
    string SessionId,
    long Seq,
    string Role,
    bool IsTypedByUser,
    MemoryWriteSourceKind SourceKind,
    string Content);

public sealed record MemoryProvenanceVerificationResult(
    bool Verified,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? MatchedOriginal = null);

public sealed record DirectSaveMemoryRequest(
    MemoryPartition ActorPartition,
    MemoryPartition TargetPartition,
    string SessionId,
    long SourceSeq,
    MemorySourceMessageFact? CommittedSourceMessage,
    string ProposedContent,
    MemoryCategory Category,
    bool SessionIncognito,
    bool AutoSaveEnabled,
    SensitivityLevel SessionWatermark,
    string? TimeZoneId,
    bool Pinned = false);

public sealed record ProposeMemoryRequest(
    MemoryPartition ActorPartition,
    MemoryPartition TargetPartition,
    string SessionId,
    string ProposedContent,
    MemoryCategory Category,
    string Reason,
    MemorySourceOriginKind SourceOriginKind,
    IReadOnlyList<long> SourceSeqs,
    bool SessionIncognito,
    bool AutoSaveEnabled,
    int CurrentTurnProposalCount,
    SensitivityLevel SessionWatermark,
    string? TimeZoneId,
    IReadOnlyList<MemorySourceMessageFact>? SourceMessages = null,
    bool SessionHadExternalOrToolOutput = false);

public sealed record PromoteCandidateRequest(
    MemoryPartition ActorPartition,
    string CandidateId,
    MemoryPromoteActor Actor,
    string? EditedContent = null,
    MemoryCategory? EditedCategory = null,
    bool? Pinned = null,
    SensitivityLevel? RequestedSensitivityLevel = null,
    string? TimeZoneId = null);

public sealed record MemoryWriteOutcome(
    bool Succeeded,
    int StatusCode,
    MemoryRecord? Memory = null,
    MemoryCandidateRecord? Candidate = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Port M2: Dual-track write &amp; anti-poisoning provenance gate (R-2, D-102 2A).
/// </summary>
public interface IMemoryProvenanceGate
{
    MemoryProvenanceVerificationResult VerifyVerbatimUserProvenance(
        MemorySourceMessageFact? sourceMessage,
        string expectedSessionId,
        string? proposedContent);

    Task<MemoryWriteOutcome> DirectSaveAsync(DirectSaveMemoryRequest request, CancellationToken ct = default);
    Task<MemoryWriteOutcome> ProposeAsync(ProposeMemoryRequest request, CancellationToken ct = default);
    Task<MemoryWriteOutcome> PromoteCandidateAsync(PromoteCandidateRequest request, CancellationToken ct = default);
    Task<MemoryWriteOutcome> IgnoreCandidateAsync(MemoryPartition actorPartition, string candidateId, MemoryPromoteActor actor, CancellationToken ct = default);
    Task<MemoryWriteOutcome> UndoOrDeleteMemoryAsync(MemoryPartition actorPartition, string memoryId, CancellationToken ct = default);
}

public sealed record MemoryRetrievalRequest(
    MemoryPartition ActorPartition,
    string QueryText,
    SensitivityLevel TargetModelMaxLevel,
    bool SessionIncognito = false,
    int TopK = MemoryPolicyDecisions.DefaultRecallTopK,
    IReadOnlySet<string>? ExcludeMemoryIds = null,
    bool ExcludePinned = false,
    DateTimeOffset? AsOfUtc = null,
    SensitivityLevel CurrentTurnUserInputSensitivity = SensitivityLevel.Public,
    SensitivityLevel CurrentTurnMaxAttachmentSensitivity = SensitivityLevel.Public,
    SensitivityLevel SessionWatermark = SensitivityLevel.Public);

public sealed record ScoredMemoryHit(
    MemoryRecord Record,
    double Score,
    double LexicalScore,
    double? VectorScore = null);

public sealed record MemoryRetrievalResult(
    IReadOnlyList<ScoredMemoryHit> Hits,
    int SkippedHighSensitivityCount,
    bool UsedVectorEnhancement = false,
    bool VectorFallbackTriggered = false,
    IReadOnlyList<string>? SkippedHighSensitivityMemoryIds = null);

/// <summary>
/// Port M3: Zero-dependency lexical retriever with optional sensitivity-gated semantic vector fusion (R-5).
/// </summary>
public interface IMemoryRetrieverPort
{
    Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalRequest request, CancellationToken ct = default);
}

/// <summary>
/// Port M4 (Optional, disabled by default): Semantic embedding provider gated by EgressTrustLevel (R-5 §2, F-5).
/// </summary>
public interface IEmbeddingProviderPort
{
    string ProviderId { get; }
    string ModelId { get; }
    int VectorDim { get; }
    EgressTrustLevel EgressTrustLevel { get; }
    SensitivityLevel MaxSensitivity => SensitivityPolicy.MaxAllowedSensitivityFor(EgressTrustLevel);
    TimeSpan Timeout { get; }

    Task<float[]?> EmbedAsync(string text, CancellationToken ct = default);
}

public sealed record MemorySnapshotRecord(
    long SequenceNumber,
    MemorySnapshotKind Kind,
    IReadOnlyList<MemorySnapshotRef> Entries);

public sealed record MemoryProjectionRequest(
    MemoryPartition ActorPartition,
    MemoryInjectionMode Mode,
    bool SessionIncognito,
    string CurrentTurnQuery,
    int EffectiveMaxInputBytes,
    SensitivityLevel TargetModelMaxLevel,
    IReadOnlyList<MemorySnapshotRecord> PriorSnapshots,
    long? LastCompactionSummarySeq = null,
    int RecallTopK = MemoryPolicyDecisions.DefaultRecallTopK,
    DateTimeOffset? AsOfUtc = null,
    SensitivityLevel SessionWatermark = SensitivityLevel.Public,
    SensitivityLevel CurrentTurnUserInputSensitivity = SensitivityLevel.Public,
    SensitivityLevel CurrentTurnMaxAttachmentSensitivity = SensitivityLevel.Public,
    long? PlannedCompactionSummarySeq = null);

public sealed record ReplayedSnapshotBlock(
    long SequenceNumber,
    MemorySnapshotKind Kind,
    IReadOnlyList<MemoryRecord> SurvivingMemories,
    string RenderedBlock,
    int EvictedCount,
    int SkippedHighSensitivityCount);

public sealed record MemoryProjectionResult(
    IReadOnlyList<ReplayedSnapshotBlock> ReplayedSnapshots,
    IReadOnlyList<MemorySnapshotRef> NewPinnedSnapshotRefs,
    string? NewPinnedBlock,
    IReadOnlyList<MemorySnapshotRef> NewRecallSnapshotRefs,
    string? NewRecallBlock,
    int TotalMemoryBytesUsed,
    int TotalMemoryBudgetBytes,
    int PinnedBytesUsed,
    int SkippedHighSensitivityCount,
    int SkippedBudgetCount,
    SensitivityLevel HighestInjectedSensitivity);

/// <summary>
/// Port M5: KV-cache-friendly two-layer projector with reference-only hash-chain snapshots and unified
/// live eviction gate (R-4, #212).
/// </summary>
public interface IMemoryPromptProjector
{
    Task<MemoryProjectionResult> ProjectTurnAsync(MemoryProjectionRequest request, CancellationToken ct = default);
    string RenderFenceBlock(MemorySnapshotKind kind, IReadOnlyList<MemoryRecord> memories);
}

public sealed record PastSessionSearchRequest(
    MemoryPartition ActorPartition,
    string Query,
    int? Limit,
    bool CurrentSessionIncognito,
    SensitivityLevel TargetModelMaxLevel,
    bool CrossClientSessionRead = false,
    bool AllowCrossProjectFromHostPolicy = false,
    string? CurrentSessionId = null);

public sealed record PastSessionExcerpt(
    string SessionId,
    string Title,
    string OriginClientAppId,
    bool ReadOnly,
    string ScopeKind,
    string ScopeId,
    DateTimeOffset UpdatedAtUtc,
    string Excerpt);

public sealed record PastSessionSearchResult(
    IReadOnlyList<PastSessionExcerpt> Matches,
    int SkippedHighSensitivitySessions,
    string RenderedFenceOutput,
    int TotalOutputBytes,
    bool Truncated,
    SensitivityLevel MaxMatchedSensitivityLevel = SensitivityLevel.Public);

/// <summary>
/// Port M6: Read-only on-demand past-session search tool (`search_past_sessions`) (R-6, #213).
/// </summary>
public interface ISessionArchiveSearchPort
{
    Task<PastSessionSearchResult> SearchAsync(PastSessionSearchRequest request, CancellationToken ct = default);
}

public sealed record ConsolidationRequest(
    MemoryPartition ActorPartition,
    MemoryPartition TargetPartition,
    bool SessionIncognito = false,
    bool AllowModelAssistedMerge = false,
    SensitivityLevel ConsolidatorModelMaxSensitivity = SensitivityLevel.Public,
    DateTimeOffset? AsOfUtc = null);

public sealed record ConsolidationMergeProposal(
    IReadOnlyList<string> SourceMemoryIds,
    string MergedContent,
    MemoryCategory Category,
    SensitivityLevel MergedSensitivityLevel,
    string Reason);

public sealed record ConsolidationResult(
    bool Succeeded,
    string? BatchId,
    int DeduplicatedCount,
    int MergedClusterCount,
    int ExpiredStatusReminderCount,
    IReadOnlyList<string> ExpiredStatusMemoryIds,
    int SkippedHighSensitivityClusterCount,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record ConsolidationRestoreRequest(
    MemoryPartition ActorPartition,
    string BatchId,
    bool UserConfirmedModifiedProductDiff = false);

public sealed record ConsolidationRestoreResult(
    bool Succeeded,
    int RestoredCount,
    bool RequiresLifoPrecedingBatch = false,
    string? BlockingLaterBatchId = null,
    bool RequiresManualDiffConfirmation = false,
    string? ModifiedProductSummary = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Port M7: Conservative same-partition consolidation and 30-day soft-archive restore chain (R-7, #214).
/// </summary>
public interface IMemoryConsolidator
{
    Task<ConsolidationResult> ConsolidateAsync(ConsolidationRequest request, CancellationToken ct = default);
    Task<ConsolidationRestoreResult> RestoreBatchAsync(ConsolidationRestoreRequest request, CancellationToken ct = default);
}
