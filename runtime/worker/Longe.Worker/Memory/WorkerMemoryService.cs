using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Memory;

// M11 (#216), F-1..F-5, D-88, D-90 Q2/Q4, D-102 (1A, 2A, 3A), Memory R-1..R-8, Worker R-1, R-3, R-7, R-9.
// Server-side personal memory service strictly partitioned by (TenantId, ClientAppId, AccountId) —
// NEVER crosses clients even when crossClientSessionRead == true — delegating core logic to shared
// `Longe.Agent.Core.Memory` (MemoryProvenanceGate, LexicalMemoryRetriever, MemoryPromptProjector,
// SessionArchiveSearchService, MemoryConsolidator) with optional sensitivity-gated semantic vector enhancement.

public sealed record MemoryMutationResult(
    bool Succeeded,
    int StatusCode,
    WorkerMemoryRecord? Memory = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record CandidateMutationResult(
    bool Succeeded,
    int StatusCode,
    MemoryCandidateRecord? Candidate = null,
    WorkerMemoryRecord? PromotedMemory = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record MemoryArchiveBatchView(
    string BatchId,
    DateTimeOffset ArchivedAtUtc,
    string? SupersededBy,
    int Count,
    IReadOnlyList<WorkerMemoryRecord> Items);

public sealed record MemoryInjectionSelection(
    IReadOnlyList<MemoryReferenceItem> IncludedMemories,
    int SkippedHighSensitivityCount,
    int SkippedBudgetCount,
    int BytesUsed,
    int BudgetBytes,
    SensitivityLevel MaxInjectedLevel);

public sealed record MemoryExportPackage(
    string TenantId,
    string ClientAppId,
    string AccountId,
    bool AutoSaveEnabled,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<WorkerMemoryRecord> Items,
    IReadOnlyList<MemoryCandidateRecord>? Candidates = null,
    IReadOnlyList<MemoryArchiveBatchView>? ArchivedBatches = null,
    int PinnedBytesUsed = 0,
    int PinnedBytesLimit = MemoryPolicyDecisions.PinnedCoreMaxBytes);

public sealed class WorkerMemoryService
{
    private readonly IWorkerStore store;
    private readonly IMemoryStorePort memoryStore;
    private readonly WorkerEventBus eventBus;
    private readonly TimeProvider clock;
    private readonly MemoryProvenanceGate provenanceGate;
    private readonly LexicalMemoryRetriever retriever;
    private readonly MemoryPromptProjector projector;
    private readonly SessionArchiveSearchService archiveSearch;
    private readonly MemoryConsolidator consolidator;
    private readonly WorkerEmbeddingIndexService embeddingIndex;

    public WorkerMemoryService(
        IWorkerStore store,
        WorkerEventBus eventBus,
        IEmbeddingProviderPort? embeddingProvider = null,
        TimeProvider? timeProvider = null,
        WorkerMemoryVectorOptions? vectorOptions = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        memoryStore = store.UnifiedMemories;
        this.eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        clock = timeProvider ?? TimeProvider.System;

        var activeEmbed = embeddingProvider is HttpEmbeddingProvider http
            ? (http.IsEnabled ? embeddingProvider : null)
            : embeddingProvider;
        _ = vectorOptions;
        provenanceGate = new MemoryProvenanceGate(memoryStore, clock);
        retriever = new LexicalMemoryRetriever(memoryStore, activeEmbed, clock);
        projector = new MemoryPromptProjector(memoryStore, retriever, clock);
        archiveSearch = new SessionArchiveSearchService(new WorkerSessionArchiveSource(store));
        consolidator = new MemoryConsolidator(memoryStore, clusterMerger: null, timeProvider: clock);
        embeddingIndex = new WorkerEmbeddingIndexService(memoryStore, activeEmbed, clock);
    }

    public static MemoryPartition PartitionOf(AuthenticatedDataPrincipal principal) =>
        MemoryPartition.ForServer(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId);

    /// <summary>
    /// M11 R-4 / A-3..A-6: Projects pinned core + dynamic recall + replayed snapshots with unified live eviction gate.
    /// </summary>
    public Task<MemoryProjectionResult> ProjectTurnAsync(
        AuthenticatedDataPrincipal principal,
        bool sessionIncognito,
        string currentTurnQuery,
        SensitivityLevel targetModelMaxLevel,
        int effectiveMaxInputBytes,
        IReadOnlyList<MemorySnapshotRecord> priorSnapshots,
        long? lastCompactionSummarySeq,
        SensitivityLevel sessionWatermark,
        SensitivityLevel currentTurnUserInputSensitivity = SensitivityLevel.Public,
        SensitivityLevel currentTurnMaxAttachmentSensitivity = SensitivityLevel.Public,
        MemoryInjectionMode mode = MemoryInjectionMode.NormalTurn,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return projector.ProjectTurnAsync(new MemoryProjectionRequest(
            ActorPartition: PartitionOf(principal),
            Mode: mode,
            SessionIncognito: sessionIncognito,
            CurrentTurnQuery: currentTurnQuery,
            EffectiveMaxInputBytes: effectiveMaxInputBytes,
            TargetModelMaxLevel: targetModelMaxLevel,
            PriorSnapshots: priorSnapshots,
            LastCompactionSummarySeq: lastCompactionSummarySeq,
            AsOfUtc: clock.GetUtcNow(),
            CurrentTurnUserInputSensitivity: currentTurnUserInputSensitivity,
            CurrentTurnMaxAttachmentSensitivity: currentTurnMaxAttachmentSensitivity,
            SessionWatermark: sessionWatermark), ct);
    }

    /// <summary>
    /// Track 1 (`save_memory`, D-90 Q4 B, M11 R-2 §1, A-4, A-6, A-7):
    /// Programmatically verifies verbatim user-typed message provenance via shared `MemoryProvenanceGate`,
    /// anchors relative dates in explicit timezone, optionally indexes vector (sensitivity-gated),
    /// and publishes `memorySaved` SSE strictly to (T, C, A).
    /// </summary>
    public async Task<MemoryMutationResult> AutoSaveFromModelAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        long sourceSeq,
        string proposedContent,
        CancellationToken ct = default) =>
        await AutoSaveFromModelAsync(principal, sessionId, sourceSeq, proposedContent, MemoryCategory.Preference, "UTC", ct).ConfigureAwait(false);

    public async Task<MemoryMutationResult> AutoSaveFromModelAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        long sourceSeq,
        string proposedContent,
        MemoryCategory category,
        string? timeZoneId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
            return new(false, StatusCodes.Status404NotFound, null, "NO_SESSION", "会话不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        var accountActive = liveAccount is not null && liveAccount.Status == WorkerAccountStatus.Active;
        var currentGen = liveAccount?.AuthGeneration ?? -1;

        var access = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
            WorkerDataOp.MemoryWrite,
            accountActive,
            currentGen,
            tenant.CrossClientSessionRead);

        if (access != WorkerDataAccessResult.Allow)
            return new(false, StatusCodes.Status403Forbidden, null, "MEMORY_ACCESS_DENIED", "个人记忆仅允许在归属客户端与账户内写入（R-1、R-3）。");

        var sourceEntry = await store.GetEntryBySeqAsync(sessionId, sourceSeq, ct).ConfigureAwait(false);
        MemorySourceMessageFact? sourceFact = sourceEntry is null
            ? null
            : new MemorySourceMessageFact(
                SessionId: sourceEntry.SessionId,
                Seq: sourceEntry.Seq,
                Role: sourceEntry.Role,
                IsTypedByUser: WorkerEntryKinds.IsTypedByUser(sourceEntry.Kind),
                SourceKind: MapSourceKind(sourceEntry),
                Content: sourceEntry.Content);

        var partition = PartitionOf(principal);
        var outcome = await provenanceGate.DirectSaveAsync(new DirectSaveMemoryRequest(
            ActorPartition: partition,
            TargetPartition: partition,
            SessionId: sessionId,
            SourceSeq: sourceSeq,
            CommittedSourceMessage: sourceFact,
            ProposedContent: proposedContent,
            Category: category,
            SessionIncognito: session.Incognito,
            AutoSaveEnabled: liveAccount?.AutoSaveMemory ?? false,
            SessionWatermark: WorkerTaintPolicy.SavedMemoryLevel(session.WatermarkLevel),
            TimeZoneId: string.IsNullOrWhiteSpace(timeZoneId) ? "UTC" : timeZoneId), ct).ConfigureAwait(false);

        if (!outcome.Succeeded || outcome.Memory is null)
        {
            if (outcome.StatusCode == StatusCodes.Status422UnprocessableEntity)
            {
                await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                    AuditId: $"aud_{Guid.NewGuid():N}",
                    TenantId: principal.Principal.TenantId,
                    ActorKind: "account",
                    ActorId: principal.Principal.AccountId,
                    Action: "memory.auto_save_rejected",
                    TargetRef: $"session:{sessionId}#seq:{sourceSeq}",
                    Outcome: outcome.ErrorCode ?? MemoryProvenanceVerifier.ErrorVerificationFailed,
                    DetailsJson: JsonSerializer.Serialize(new { sessionId, sourceSeq, code = outcome.ErrorCode }, CoreDigest.Json),
                    CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);
            }

            return new(false, outcome.StatusCode, null, outcome.ErrorCode, outcome.ErrorMessage);
        }

        await embeddingIndex.TryIndexActiveMemoryAsync(outcome.Memory, ct).ConfigureAwait(false);
        var workerRec = ToWorkerRecord(outcome.Memory);

        var eventPayload = JsonSerializer.Serialize(new
        {
            memoryId = workerRec.MemoryId,
            sourceSessionId = workerRec.SourceSessionId,
            sourceSeq = workerRec.SourceSeq,
            content = workerRec.Content,
            category = workerRec.Category.ToString().ToLowerInvariant(),
            sensitivityLevel = workerRec.SensitivityLevel.ToString(),
            autoSaved = true,
            undoEndpoint = $"/v1/memories/{workerRec.MemoryId}/undo"
        }, CoreDigest.Json);

        eventBus.Publish(sessionId, "memorySaved", eventPayload, new WorkerEventAudience(
            principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));

        return new(true, StatusCodes.Status201Created, workerRec);
    }

    /// <summary>
    /// Track 2 (`propose_memory`, D-102 2A, M11 R-2 §2, A-7, A-8):
    /// Writes candidate strictly into `memory_candidates` (NEVER auto-injected), caps 3/turn & 50/partition
    /// without silent eviction, and publishes `memoryProposed` SSE scoped to (T, C, A).
    /// </summary>
    public async Task<CandidateMutationResult> ProposeFromModelAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string proposedContent,
        MemoryCategory category,
        string reason,
        MemorySourceOriginKind sourceOriginKind,
        IReadOnlyList<long> sourceSeqs,
        int currentTurnProposalCount,
        string? timeZoneId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
            return new(false, StatusCodes.Status404NotFound, ErrorCode: "NO_SESSION", ErrorMessage: "会话不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        var accountActive = liveAccount is not null && liveAccount.Status == WorkerAccountStatus.Active;
        var currentGen = liveAccount?.AuthGeneration ?? -1;

        var access = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
            WorkerDataOp.MemoryWrite,
            accountActive,
            currentGen,
            tenant.CrossClientSessionRead);

        if (access != WorkerDataAccessResult.Allow)
            return new(false, StatusCodes.Status403Forbidden, ErrorCode: "MEMORY_ACCESS_DENIED", ErrorMessage: "无权在该分区提交建议记住。");

        var partition = PartitionOf(principal);
        var outcome = await provenanceGate.ProposeAsync(new ProposeMemoryRequest(
            ActorPartition: partition,
            TargetPartition: partition,
            SessionId: sessionId,
            ProposedContent: proposedContent,
            Category: category,
            Reason: reason,
            SourceOriginKind: sourceOriginKind,
            SourceSeqs: sourceSeqs,
            SessionIncognito: session.Incognito,
            AutoSaveEnabled: liveAccount?.AutoSaveMemory ?? false,
            CurrentTurnProposalCount: currentTurnProposalCount,
            SessionWatermark: WorkerTaintPolicy.SavedMemoryLevel(session.WatermarkLevel),
            TimeZoneId: string.IsNullOrWhiteSpace(timeZoneId) ? "UTC" : timeZoneId), ct).ConfigureAwait(false);

        if (!outcome.Succeeded || outcome.Candidate is null)
            return new(false, outcome.StatusCode, ErrorCode: outcome.ErrorCode, ErrorMessage: outcome.ErrorMessage);

        var cand = outcome.Candidate;
        var payload = JsonSerializer.Serialize(new
        {
            candidateId = cand.CandidateId,
            sourceSessionId = cand.SourceSessionId,
            category = cand.Category.ToString().ToLowerInvariant(),
            content = cand.Content,
            reason = cand.Reason,
            sourceOriginKind = cand.SourceOriginKind.ToString(),
            requiresExternalOriginWarning = cand.RequiresExternalOriginWarning,
            externalOriginWarningText = cand.RequiresExternalOriginWarning ? MemoryPolicyDecisions.ExternalOriginWarningText : null,
            sensitivityLevel = cand.SensitivityLevel.ToString(),
            proposedAtUtc = cand.ProposedAtUtc,
            promoteEndpoint = $"/v1/memories/candidates/{cand.CandidateId}/promote",
            ignoreEndpoint = $"/v1/memories/candidates/{cand.CandidateId}"
        }, CoreDigest.Json);

        eventBus.Publish(sessionId, "memoryProposed", payload, new WorkerEventAudience(
            principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));

        return new(true, StatusCodes.Status201Created, Candidate: cand);
    }

    public Task<IReadOnlyList<MemoryCandidateRecord>> ListCandidatesAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return memoryStore.ListCandidatesAsync(PartitionOf(principal), includeAllDesktopScopes: false, ct);
    }

    /// <summary>
    /// R-2 §3 / A-7 / A-8: User-only explicit promotion of a PendingCandidate into Active memory,
    /// enforcing monotonic sensitivity floor (`confirmed.level >= candidate.level`).
    /// </summary>
    public async Task<CandidateMutationResult> PromoteCandidateAsync(
        AuthenticatedDataPrincipal principal,
        string candidateId,
        string? editedContent = null,
        MemoryCategory? editedCategory = null,
        bool? pinned = null,
        SensitivityLevel? requestedSensitivityLevel = null,
        string? timeZoneId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var partition = PartitionOf(principal);

        if (pinned == true)
        {
            var existingCand = await memoryStore.GetCandidateByIdAsync(candidateId, ct).ConfigureAwait(false);
            if (existingCand is not null)
            {
                var candidateText = string.IsNullOrWhiteSpace(editedContent) ? existingCand.Content : editedContent.Trim();
                var probe = new MemoryRecord(
                    "probe", partition.TenantId, partition.ClientAppId, partition.AccountId,
                    MemoryScopeKind.Global, string.Empty, editedCategory ?? existingCand.Category,
                    candidateText, MemoryContentDigest.ComputeSha256(candidateText), true, 0,
                    null, null, requestedSensitivityLevel ?? existingCand.SensitivityLevel, false,
                    existingCand.TimeZoneId, existingCand.OriginAnchorsJson, MemoryLifecycleStatus.Active,
                    null, null, null, string.Empty, clock.GetUtcNow(), clock.GetUtcNow());
                if (await WouldExceedPinnedBudgetAsync(partition, probe, ct).ConfigureAwait(false))
                    return new(false, StatusCodes.Status400BadRequest, ErrorCode: "PINNED_BUDGET_EXCEEDED",
                        ErrorMessage: "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容。");
            }
        }

        var outcome = await provenanceGate.PromoteCandidateAsync(new PromoteCandidateRequest(
            ActorPartition: partition,
            CandidateId: candidateId,
            Actor: MemoryPromoteActor.UserExplicit,
            EditedContent: editedContent,
            EditedCategory: editedCategory,
            Pinned: pinned,
            RequestedSensitivityLevel: requestedSensitivityLevel,
            TimeZoneId: timeZoneId), ct).ConfigureAwait(false);

        if (!outcome.Succeeded || outcome.Memory is null)
            return new(false, outcome.StatusCode, ErrorCode: outcome.ErrorCode, ErrorMessage: outcome.ErrorMessage);

        await embeddingIndex.TryIndexActiveMemoryAsync(outcome.Memory, ct).ConfigureAwait(false);
        return new(true, StatusCodes.Status200OK, PromotedMemory: ToWorkerRecord(outcome.Memory));
    }

    public async Task<CandidateMutationResult> IgnoreCandidateAsync(
        AuthenticatedDataPrincipal principal,
        string candidateId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var outcome = await provenanceGate.IgnoreCandidateAsync(PartitionOf(principal), candidateId, ct).ConfigureAwait(false);
        return outcome.Succeeded
            ? new(true, StatusCodes.Status200OK)
            : new(false, outcome.StatusCode, ErrorCode: outcome.ErrorCode, ErrorMessage: outcome.ErrorMessage);
    }

    public async Task<ConsolidationResult> ConsolidateAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var partition = PartitionOf(principal);
        return await consolidator.ConsolidateAsync(new ConsolidationRequest(
            ActorPartition: partition,
            TargetPartition: partition,
            SessionIncognito: false,
            AllowModelAssistedMerge: false,
            AsOfUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MemoryArchiveBatchView>> ListArchivedBatchesAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var all = await memoryStore.ListMemoriesAsync(new MemoryQueryFilter(
            PartitionOf(principal), IncludeArchived: true), ct).ConfigureAwait(false);

        return all
            .Where(m => m.Status == MemoryLifecycleStatus.ArchivedSuperseded && !string.IsNullOrWhiteSpace(m.ConsolidationBatchId))
            .GroupBy(m => m.ConsolidationBatchId!, StringComparer.Ordinal)
            .Select(g => new MemoryArchiveBatchView(
                BatchId: g.Key,
                ArchivedAtUtc: g.Max(x => x.ArchivedAtUtc ?? x.UpdatedAtUtc),
                SupersededBy: g.First().SupersededBy,
                Count: g.Count(),
                Items: g.Select(ToWorkerRecord).ToArray()))
            .OrderByDescending(b => b.ArchivedAtUtc)
            .ToArray();
    }

    public async Task<ConsolidationRestoreResult> RestoreBatchAsync(
        AuthenticatedDataPrincipal principal,
        string batchId,
        bool confirmModifiedDiff = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var partition = PartitionOf(principal);
        var result = await consolidator.RestoreBatchAsync(new ConsolidationRestoreRequest(
            ActorPartition: partition,
            BatchId: batchId,
            UserConfirmedModifiedProductDiff: confirmModifiedDiff), ct).ConfigureAwait(false);

        if (result.Succeeded)
        {
            // Rebuild vectors lazily for any restored active memories (R-7 §3).
            var active = await memoryStore.ListMemoriesAsync(new MemoryQueryFilter(partition, IncludeArchived: false), ct).ConfigureAwait(false);
            foreach (var rec in active)
                await embeddingIndex.TryIndexActiveMemoryAsync(rec, ct).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<PastSessionSearchResult> SearchPastSessionsAsync(
        AuthenticatedDataPrincipal principal,
        string query,
        int? limit,
        bool currentSessionIncognito,
        SensitivityLevel targetModelMaxLevel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        return await archiveSearch.SearchAsync(new PastSessionSearchRequest(
            ActorPartition: PartitionOf(principal),
            Query: query,
            Limit: limit,
            CurrentSessionIncognito: currentSessionIncognito,
            TargetModelMaxLevel: targetModelMaxLevel,
            CrossClientSessionRead: tenant.CrossClientSessionRead,
            AllowCrossProjectFromHostPolicy: false), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkerMemoryRecord>> ListAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        // R-1 §4 / A-2 / A-5: Strictly scoped to (TenantId, ClientAppId, AccountId) regardless of crossClientSessionRead.
        return await store.ListMemoriesAsync(
            principal.Principal.TenantId,
            principal.Principal.ClientAppId,
            principal.Principal.AccountId,
            ct).ConfigureAwait(false);
    }

    public async Task<MemoryMutationResult> CreateManualAsync(
        AuthenticatedDataPrincipal principal,
        string content,
        SensitivityLevel? sensitivityLevel = null,
        string? sourceSessionId = null,
        CancellationToken ct = default) =>
        await CreateManualAsync(principal, content, sensitivityLevel, sourceSessionId, MemoryCategory.Context, false, "UTC", ct).ConfigureAwait(false);

    public async Task<MemoryMutationResult> CreateManualAsync(
        AuthenticatedDataPrincipal principal,
        string content,
        SensitivityLevel? sensitivityLevel,
        string? sourceSessionId,
        MemoryCategory? category,
        bool pinned,
        string? timeZoneId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var trimmed = (content ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return new(false, StatusCodes.Status400BadRequest, null, "EMPTY_CONTENT", "个人记忆正文不能为空。");

        var effectiveLevel = sensitivityLevel ?? SensitivityLevel.Public;
        if (!string.IsNullOrWhiteSpace(sourceSessionId))
        {
            var session = await store.GetSessionByIdAsync(sourceSessionId, ct).ConfigureAwait(false);
            if (session is null)
                return new(false, StatusCodes.Status404NotFound, null, "NO_SESSION", "关联来源会话不存在。");

            var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
            var access = WorkerIsolationPolicy.CheckDataAccess(
                principal.Principal,
                new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
                WorkerDataOp.MemoryWrite,
                principal.Account.Status == WorkerAccountStatus.Active,
                principal.Account.AuthGeneration,
                tenant.CrossClientSessionRead);

            if (access != WorkerDataAccessResult.Allow)
                return new(false, StatusCodes.Status404NotFound, null, "NO_SESSION", "关联来源会话不存在或无权访问。");

            if (session.Incognito)
                return new(false, StatusCodes.Status403Forbidden, null, "INCOGNITO_MEMORY_DISABLED", "无痕会话禁止关联保存个人记忆（R-3）。");

            effectiveLevel = WorkerTaintPolicy.MaxLevel(effectiveLevel, WorkerTaintPolicy.SavedMemoryLevel(session.WatermarkLevel));
        }

        var now = clock.GetUtcNow();
        var tz = string.IsNullOrWhiteSpace(timeZoneId) ? "UTC" : timeZoneId;
        var anchors = MemoryTimeAnchorParser.Parse(trimmed, now, tz);
        var partition = PartitionOf(principal);

        var unified = new MemoryRecord(
            MemoryId: $"mem_{Guid.NewGuid():N}",
            TenantId: partition.TenantId,
            ClientAppId: partition.ClientAppId,
            AccountId: partition.AccountId,
            ScopeKind: MemoryScopeKind.Global,
            ScopeId: string.Empty,
            Category: category ?? MemoryCategory.Context,
            Content: trimmed,
            ContentSha256: MemoryContentDigest.ComputeSha256(trimmed),
            Pinned: pinned,
            PinOrder: 0,
            SourceSessionId: sourceSessionId,
            SourceSeq: null,
            SensitivityLevel: effectiveLevel,
            AutoSaved: false,
            TimeZoneId: anchors.TimeZoneId,
            OriginAnchorsJson: anchors.ToJson(),
            Status: MemoryLifecycleStatus.Active,
            SupersededBy: null,
            ConsolidationBatchId: null,
            ArchivedAtUtc: null,
            TokensText: MemoryTokenizer.BuildTokensText(trimmed),
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        if (pinned && await WouldExceedPinnedBudgetAsync(partition, unified, ct).ConfigureAwait(false))
            return new(false, StatusCodes.Status400BadRequest, null, "PINNED_BUDGET_EXCEEDED", "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容。");

        var workerRec = ToWorkerRecord(unified);
        await store.CreateMemoryAsync(workerRec, ct).ConfigureAwait(false);
        await embeddingIndex.TryIndexActiveMemoryAsync(unified, ct).ConfigureAwait(false);
        return new(true, StatusCodes.Status201Created, workerRec);
    }

    public async Task<MemoryMutationResult> UpdateAsync(
        AuthenticatedDataPrincipal principal,
        string memoryId,
        string newContent,
        CancellationToken ct = default) =>
        await UpdateAsync(principal, memoryId, newContent, null, null, null, null, ct).ConfigureAwait(false);

    public async Task<MemoryMutationResult> UpdateAsync(
        AuthenticatedDataPrincipal principal,
        string memoryId,
        string? newContent,
        MemoryCategory? category,
        bool? pinned,
        SensitivityLevel? sensitivityLevel,
        string? timeZoneId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (newContent is not null && string.IsNullOrWhiteSpace(newContent))
            return new(false, StatusCodes.Status400BadRequest, null, "EMPTY_CONTENT", "个人记忆正文不能为空。");

        var existing = await memoryStore.GetMemoryByIdAsync(memoryId, ct).ConfigureAwait(false);
        if (existing is null)
            return new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var access = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(existing.TenantId, existing.ClientAppId, existing.AccountId),
            WorkerDataOp.MemoryWrite,
            principal.Account.Status == WorkerAccountStatus.Active,
            principal.Account.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (access != WorkerDataAccessResult.Allow)
            return new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");

        var now = clock.GetUtcNow();
        var nextContent = newContent is not null ? newContent.Trim() : existing.Content;
        var nextTz = existing.TimeZoneId;
        var nextAnchors = existing.OriginAnchorsJson;
        if (!string.Equals(nextContent, existing.Content, StringComparison.Ordinal) &&
            MemoryTimeAnchorParser.RelativePhrasesChanged(existing.Content, nextContent))
        {
            var recomputed = MemoryTimeAnchorParser.Parse(nextContent, now, timeZoneId ?? existing.TimeZoneId);
            nextTz = recomputed.TimeZoneId;
            nextAnchors = recomputed.ToJson();
        }

        var updated = existing with
        {
            Content = nextContent,
            ContentSha256 = MemoryContentDigest.ComputeSha256(nextContent),
            Category = category ?? existing.Category,
            Pinned = pinned ?? existing.Pinned,
            SensitivityLevel = sensitivityLevel ?? existing.SensitivityLevel,
            TimeZoneId = nextTz,
            OriginAnchorsJson = nextAnchors,
            TokensText = MemoryTokenizer.BuildTokensText(nextContent),
            UpdatedAtUtc = now
        };

        var partition = PartitionOf(principal);
        if (updated.Pinned && await WouldExceedPinnedBudgetAsync(partition, updated, ct).ConfigureAwait(false))
            return new(false, StatusCodes.Status400BadRequest, null, "PINNED_BUDGET_EXCEEDED", "置顶核心记忆超出 2 KiB 上限，请取消其他置顶或精简内容。");

        var saved = await memoryStore.UpdateMemoryAsync(updated, ct).ConfigureAwait(false);
        if (saved is null)
            return new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");

        await memoryStore.DeleteVectorsForMemoryAsync(saved.MemoryId, ct).ConfigureAwait(false);
        await embeddingIndex.TryIndexActiveMemoryAsync(saved, ct).ConfigureAwait(false);
        return new(true, StatusCodes.Status200OK, ToWorkerRecord(saved));
    }

    public async Task<MemoryMutationResult> UndoOrDeleteAsync(
        AuthenticatedDataPrincipal principal,
        string memoryId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var existing = await memoryStore.GetMemoryByIdAsync(memoryId, ct).ConfigureAwait(false);
        if (existing is null)
            return new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var access = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(existing.TenantId, existing.ClientAppId, existing.AccountId),
            WorkerDataOp.MemoryWrite,
            principal.Account.Status == WorkerAccountStatus.Active,
            principal.Account.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (access != WorkerDataAccessResult.Allow)
            return new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");

        var deleted = await memoryStore.DeleteMemoryPermanentlyAsync(memoryId, ct).ConfigureAwait(false);
        return deleted
            ? new(true, StatusCodes.Status200OK, ToWorkerRecord(existing))
            : new(false, StatusCodes.Status404NotFound, null, "MEMORY_NOT_FOUND", "个人记忆不存在。");
    }

    public async Task<MemoryExportPackage> ExportAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var partition = PartitionOf(principal);
        var items = await ListAsync(principal, ct).ConfigureAwait(false);
        var candidates = await ListCandidatesAsync(principal, ct).ConfigureAwait(false);
        var archivedBatches = await ListArchivedBatchesAsync(principal, ct).ConfigureAwait(false);
        var account = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);

        var pinnedActive = (await memoryStore.ListMemoriesAsync(new MemoryQueryFilter(partition, IncludeArchived: false, PinnedOnly: true), ct).ConfigureAwait(false))
            .Where(m => m.Status == MemoryLifecycleStatus.Active && m.Pinned)
            .ToArray();
        var pinnedBytes = pinnedActive.Length == 0
            ? 0
            : CoreDigest.Utf8ByteCount(projector.RenderFenceBlock(MemorySnapshotKind.Pinned, pinnedActive));

        return new MemoryExportPackage(
            TenantId: principal.Principal.TenantId,
            ClientAppId: principal.Principal.ClientAppId,
            AccountId: principal.Principal.AccountId,
            AutoSaveEnabled: account?.AutoSaveMemory ?? principal.Account.AutoSaveMemory,
            ExportedAtUtc: clock.GetUtcNow(),
            Items: items,
            Candidates: candidates,
            ArchivedBatches: archivedBatches,
            PinnedBytesUsed: pinnedBytes,
            PinnedBytesLimit: MemoryPolicyDecisions.PinnedCoreMaxBytes);
    }

    public Task<AccountRecord> SetAutoSavePreferenceAsync(
        AuthenticatedDataPrincipal principal,
        bool autoSaveEnabled,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return store.SetAccountAutoSaveMemoryAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            autoSaveEnabled,
            ct);
    }

    /// <summary>
    /// Backward-compatible M10 helper kept for any direct callers.
    /// </summary>
    public async Task<MemoryInjectionSelection> SelectForInjectionAsync(
        AuthenticatedDataPrincipal principal,
        bool sessionIncognito,
        SensitivityLevel targetModelMaxLevel,
        int effectiveMaxInputBytes,
        CancellationToken ct = default)
    {
        var proj = await ProjectTurnAsync(
            principal: principal,
            sessionIncognito: sessionIncognito,
            currentTurnQuery: string.Empty,
            targetModelMaxLevel: targetModelMaxLevel,
            effectiveMaxInputBytes: effectiveMaxInputBytes,
            priorSnapshots: [],
            lastCompactionSummarySeq: null,
            sessionWatermark: SensitivityLevel.Public,
            ct: ct).ConfigureAwait(false);

        var ids = proj.NewPinnedSnapshotRefs.Concat(proj.NewRecallSnapshotRefs).Select(r => r.MemoryId).Distinct(StringComparer.Ordinal).ToArray();
        var map = await memoryStore.GetMemoriesByIdsAsync(ids, ct).ConfigureAwait(false);
        var refs = ids
            .Where(map.ContainsKey)
            .Select(id =>
            {
                var m = map[id];
                return new MemoryReferenceItem(m.MemoryId, m.Content, m.SensitivityLevel, m.SourceSessionId, m.SourceSeq);
            })
            .ToArray();

        return new MemoryInjectionSelection(
            IncludedMemories: refs,
            SkippedHighSensitivityCount: proj.SkippedHighSensitivityCount,
            SkippedBudgetCount: proj.SkippedBudgetCount,
            BytesUsed: proj.TotalMemoryBytesUsed,
            BudgetBytes: proj.TotalMemoryBudgetBytes,
            MaxInjectedLevel: proj.HighestInjectedSensitivity);
    }

    private async Task<bool> WouldExceedPinnedBudgetAsync(MemoryPartition partition, MemoryRecord candidate, CancellationToken ct)
    {
        var all = await memoryStore.ListMemoriesAsync(new MemoryQueryFilter(partition, IncludeArchived: false, PinnedOnly: true), ct).ConfigureAwait(false);
        var pinned = all
            .Where(m => m.Status == MemoryLifecycleStatus.Active && m.Pinned && !string.Equals(m.MemoryId, candidate.MemoryId, StringComparison.Ordinal))
            .Append(candidate)
            .OrderBy(m => m.PinOrder)
            .ThenByDescending(m => m.UpdatedAtUtc)
            .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
            .ToArray();
        var rendered = projector.RenderFenceBlock(MemorySnapshotKind.Pinned, pinned);
        return CoreDigest.Utf8ByteCount(rendered) > MemoryPolicyDecisions.PinnedCoreMaxBytes;
    }

    private static MemoryWriteSourceKind MapSourceKind(WorkerSessionEntryRecord entry)
    {
        if (WorkerEntryKinds.IsTypedByUser(entry.Kind))
            return MemoryWriteSourceKind.UserTyped;
        if (entry.Kind == WorkerEntryKinds.InterviewAnswer)
            return MemoryWriteSourceKind.InterviewOption;
        if (entry.Role == "tool" || entry.Kind == "tool_result")
            return MemoryWriteSourceKind.ToolOutput;
        if (entry.Role == "assistant")
            return MemoryWriteSourceKind.AssistantReply;
        return MemoryWriteSourceKind.ToolOutput;
    }

    private static WorkerMemoryRecord ToWorkerRecord(MemoryRecord r) =>
        new(
            MemoryId: r.MemoryId,
            TenantId: r.TenantId,
            ClientAppId: r.ClientAppId,
            AccountId: r.AccountId,
            Content: r.Content,
            SourceSessionId: r.SourceSessionId,
            SourceSeq: r.SourceSeq,
            SensitivityLevel: r.SensitivityLevel,
            AutoSaved: r.AutoSaved,
            Undone: false,
            CreatedAtUtc: r.CreatedAtUtc,
            UpdatedAtUtc: r.UpdatedAtUtc,
            Category: r.Category,
            Pinned: r.Pinned,
            PinOrder: r.PinOrder,
            TimeZoneId: r.TimeZoneId,
            OriginAnchorsJson: r.OriginAnchorsJson,
            Status: r.Status,
            SupersededBy: r.SupersededBy,
            ConsolidationBatchId: r.ConsolidationBatchId,
            ArchivedAtUtc: r.ArchivedAtUtc);
}
