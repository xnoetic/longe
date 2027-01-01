using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Storage;

// D-20, D-88, R-1..R-10.
// Backend-agnostic persistence abstraction implemented by SqliteWorkerStore (local zero-container verification)
// and PostgresWorkerStoreAdapter (production PostgreSQL contract).

public interface IWorkerStore
{
    WorkerDatabaseProvider Provider { get; }
    IMemoryStorePort UnifiedMemories { get; }

    Task InitializeAsync(CancellationToken ct = default);

    // Tenants & R-4 boundary switches
    Task<TenantRecord?> GetTenantAsync(string tenantId, CancellationToken ct = default);
    Task<TenantRecord> EnsureTenantAsync(string tenantId, bool defaultCrossClientSessionRead = false, CancellationToken ct = default);
    Task<TenantRecord> SetCrossClientSessionReadAsync(string tenantId, bool enabled, CancellationToken ct = default);
    Task<TenantRecord> SetPersonalMcpEnabledAsync(string tenantId, bool enabled, CancellationToken ct = default);

    // Accounts & auth generations (R-1, R-3, R-9)
    Task<AccountRecord?> GetAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    /// <summary>
    /// R-9: Atomically creates an account (active, generation 1) or updates only the auto-save preference of an existing
    /// one. Status and generation of an existing account never change here; an offboarded account is left untouched.
    /// </summary>
    Task<AccountProvisionResult> ProvisionAccountAsync(
        string tenantId,
        string accountId,
        bool? autoSaveMemory = null,
        CancellationToken ct = default);
    Task<AccountRecord> SetAccountAutoSaveMemoryAsync(string tenantId, string accountId, bool autoSaveEnabled, CancellationToken ct = default);
    /// <summary>R-9 §2: Atomic lifecycle step from the state found in the same transaction; null for an unknown account.</summary>
    Task<WorkerAccountTransition?> TransitionAccountAsync(
        string tenantId,
        string accountId,
        WorkerLifecycleAction action,
        CancellationToken ct = default);
    /// <summary>R-9: suspended accounts, and offboarded ones whose purge never finished.</summary>
    Task<IReadOnlyList<AccountRecord>> ListAccountsWithUnfinishedTransitionAsync(CancellationToken ct = default);

    Task<AccountPurgeSummary> PurgeAccountDataAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default);

    // Sessions (R-1, R-2, R-7)
    Task<WorkerSessionRecord> CreateSessionAsync(WorkerSessionRecord session, CancellationToken ct = default);
    Task<WorkerSessionRecord?> GetSessionByIdAsync(string sessionId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerSessionRecord>> ListSessionsForAccountAsync(
        string tenantId,
        string accountId,
        string? originClientAppId = null,
        CancellationToken ct = default);
    Task<IReadOnlyList<WorkerSessionRecord>> SearchSessionsForAccountAsync(
        string tenantId,
        string accountId,
        string query,
        string? originClientAppId = null,
        CancellationToken ct = default);
    Task<WorkerSessionRecord> SaveDraftAsync(
        string sessionId,
        long? expectedDraftVersion,
        string draftText,
        IReadOnlyList<string>? attachmentIds = null,
        CancellationToken ct = default);
    Task<WorkerSessionRecord> ArchiveSessionAsync(string sessionId, CancellationToken ct = default);
    Task<WorkerSessionRecord> RaiseSessionWatermarkAsync(string sessionId, SensitivityLevel minimumLevel, CancellationToken ct = default);
    Task<WorkerSessionRecord> ForkSessionAsync(
        string sourceSessionId,
        string targetSessionId,
        string? title,
        long? throughSeq,
        CancellationToken ct = default);

    // #235: Partitioned Active Work sidecar snapshot (skipped for Incognito, purged on R-9 offboarding).
    Task<string?> GetSessionActiveWorkAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        string sessionId,
        CancellationToken ct = default);
    // A durable summary and its optional cache are committed under the same account and head.
    Task<WorkerTurnCommitResult> CommitCompactionAsync(
        WorkerSessionRecord expected,
        long throughSeq,
        long authGeneration,
        WorkerEntryDraft summary,
        SensitivityLevel watermark,
        string snapshotJson,
        CancellationToken ct = default);

    // Hash-chained session entries (R-2, R-3, R-7)
    Task<IReadOnlyList<WorkerSessionEntryRecord>> GetEntriesAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken ct = default);
    async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkerSessionEntryRecord>>> GetEntriesForSessionsAsync(
        IReadOnlyList<string> sessionIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, IReadOnlyList<WorkerSessionEntryRecord>>(StringComparer.Ordinal);
        if (sessionIds is null || sessionIds.Count == 0)
            return result;
        foreach (var sid in sessionIds.Distinct(StringComparer.Ordinal))
            result[sid] = await GetEntriesAsync(sid, afterSeq: 0, ct).ConfigureAwait(false);
        return result;
    }
    Task<WorkerSessionEntryRecord?> GetEntryBySeqAsync(
        string sessionId,
        long seq,
        CancellationToken ct = default);
    Task<WorkerEntryAppendResult> AppendEntryAsync(
        string sessionId,
        long? expectedRevision,
        string role,
        string kind,
        string content,
        string payloadJson,
        string? requestId = null,
        string? requestFingerprint = null,
        string? taskId = null,
        string? metadataJson = null,
        SensitivityLevel? raiseWatermark = null,
        CancellationToken ct = default);
    /// <summary>
    /// R-2 §1: Appends <paramref name="entries"/> and stores the turn's receipt, built from the committed entries, in one
    /// transaction. With <paramref name="newReceipt"/> an existing receipt for the same request makes the whole commit fail.
    /// </summary>
    Task<WorkerTurnCommitResult> CommitTurnAsync(
        string sessionId,
        long? expectedRevision,
        IReadOnlyList<WorkerEntryDraft> entries,
        SensitivityLevel? raiseWatermark,
        Func<IReadOnlyList<WorkerSessionEntryRecord>, WorkerRequestReceiptRecord> receipt,
        bool newReceipt,
        CancellationToken ct = default);
    Task VerifySessionHashChainAsync(string sessionId, CancellationToken ct = default);

    // Idempotent request receipts (R-2)
    Task<WorkerRequestReceiptRecord?> LookupRequestReceiptAsync(
        string sessionId,
        string requestId,
        CancellationToken ct = default);
    Task<WorkerRequestReceiptRecord> UpsertRequestReceiptAsync(
        WorkerRequestReceiptRecord receipt,
        CancellationToken ct = default);
    /// <summary>R-2 §1: Every receipt still `running`, across tenants; used only while the process starts.</summary>
    Task<IReadOnlyList<WorkerRequestReceiptRecord>> ListRunningRequestReceiptsAsync(CancellationToken ct = default);

    // M17 (#402, R-17): Atomic single-consumption `ask_user` interview interrupt persistence
    Task SaveAgUiInterruptAsync(WorkerAgUiInterruptRecord record, CancellationToken ct = default);
    Task<WorkerAgUiInterruptRecord?> GetAgUiInterruptAsync(string sessionId, string interruptId, CancellationToken ct = default);
    Task<WorkerAgUiInterruptRecord?> GetLatestAgUiInterruptAsync(string sessionId, CancellationToken ct = default);
    Task<bool> TryClaimAgUiInterruptAsync(
        string sessionId,
        string interruptId,
        string newStatus,
        string? resumeRunId,
        string? resumeFingerprint,
        string? internalRequestId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);
    Task<bool> MarkAgUiInterruptExpiredAsync(
        string sessionId,
        string interruptId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default);

    // Attachments (R-1, R-7)
    Task<WorkerAttachmentRecord> PutAttachmentAsync(WorkerAttachmentRecord attachment, CancellationToken ct = default);
    Task<WorkerAttachmentRecord?> GetAttachmentByIdAsync(string attachmentId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerAttachmentRecord>> ListAttachmentsAsync(string sessionId, CancellationToken ct = default);
    Task<bool> EraseAttachmentAsync(string attachmentId, CancellationToken ct = default);

    // Personal memory (F-2, R-1, R-3, R-7)
    Task<WorkerMemoryRecord> CreateMemoryAsync(WorkerMemoryRecord memory, CancellationToken ct = default);
    Task<WorkerMemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerMemoryRecord>> ListMemoriesAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        CancellationToken ct = default);
    Task<WorkerMemoryRecord?> UpdateMemoryAsync(
        string memoryId,
        string newContent,
        CancellationToken ct = default);
    Task<bool> DeleteMemoryAsync(string memoryId, CancellationToken ct = default);

    // Confirmation decisions & Unknown write reconciliation (R-1, R-2, R-9, A-3, A-11, A-13a)
    Task<WorkerDecisionRecord> SaveDecisionAsync(WorkerDecisionRecord decision, CancellationToken ct = default);
    Task<WorkerDecisionRecord?> GetDecisionByIdAsync(string decisionId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default);
    Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForSessionAsync(
        string sessionId,
        CancellationToken ct = default);
    Task<bool> UpdateDecisionStatusAsync(
        string decisionId,
        string status,
        CancellationToken ct = default);
    Task<bool> UpdateDecisionOutcomeAsync(
        string decisionId,
        string status,
        string? lateResultJson,
        CancellationToken ct = default);
    Task<int> VoidPendingDecisionsForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default);
    Task<IReadOnlyList<WorkerDecisionRecord>> MarkExecutingDecisionsUnknownForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default);
    /// <summary>
    /// 04-protocol restart rule: turns every decision still `executing` into `unknown` and returns the changed rows.
    /// Only valid while no write is in flight, i.e. before the service accepts requests.
    /// </summary>
    Task<IReadOnlyList<WorkerDecisionRecord>> MarkLeftoverExecutingDecisionsUnknownAsync(CancellationToken ct = default);
    /// <summary>
    /// R-2 §3, R-9 §3: Atomic compare-and-set of a decision's status. Returns true only for the single caller
    /// whose expected status still matched (concurrent approvals/rejections race on this claim).
    /// </summary>
    Task<bool> TryTransitionDecisionStatusAsync(
        string decisionId,
        IReadOnlyCollection<string> expectedStatuses,
        string newStatus,
        CancellationToken ct = default);

    // Sanitized tenant-scoped audit logs (R-1, R-10)
    Task AppendAuditLogAsync(WorkerAuditLogRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerAuditLogRecord>> ListAuditLogsAsync(
        string tenantId,
        int limit = 100,
        CancellationToken ct = default);

    // Provider settings persistence backing Port 1d
    Task<(long Revision, string? SettingsJson)> GetProviderSettingsAsync(string tenantId, CancellationToken ct = default);
    Task<long> SaveProviderSettingsAsync(string tenantId, long expectedRevision, string settingsJson, CancellationToken ct = default);

    // Envelope-encrypted blind secret vault (F-3, R-8, R-9)
    Task UpsertEncryptedSecretAsync(EncryptedSecretRecord record, CancellationToken ct = default);
    Task<EncryptedSecretRecord?> GetEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default);
    Task<bool> HasEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default);
    Task<bool> DeleteEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default);
    Task<int> DeleteEncryptedSecretsForScopeAsync(string tenantId, string accountId, CancellationToken ct = default);

    // Unified Skills Catalog (F-3, R-4, R-6, A-8, A-9)
    Task<IReadOnlyList<WorkerSkillPackageRecord>> ListSkillPackagesAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerSkillPackageRecord?> GetSkillPackageAsync(string tenantId, string skillId, CancellationToken ct = default);
    Task<WorkerSkillCatalogRevisionRecord?> GetLatestSkillCatalogRevisionAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerSkillCatalogRevisionRecord?> GetSkillCatalogRevisionAsync(string tenantId, long revision, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerSkillCatalogRevisionRecord>> ListSkillCatalogRevisionsAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerSkillCatalogRevisionRecord> ReplaceSkillsAndRecordRevisionAsync(
        string tenantId,
        IReadOnlyList<WorkerSkillPackageRecord> nextSkills,
        long nextRevision,
        string digest,
        string snapshotJson,
        CancellationToken ct = default);

    // Layered System Prompt & Agent Profiles (F-3, R-4, R-5, A-7)
    Task<WorkerAgentProfileRecord?> GetAgentProfileAsync(string tenantId, string profileId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerAgentProfileRecord>> ListAgentProfilesAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerProfileRevisionRecord?> GetProfileRevisionAsync(string tenantId, string profileId, long revision, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerProfileRevisionRecord>> ListProfileRevisionsAsync(string tenantId, string profileId, CancellationToken ct = default);
    Task<WorkerAgentProfileRecord> PublishAgentProfileRevisionAsync(
        WorkerAgentProfileRecord profile,
        WorkerProfileRevisionRecord revisionRecord,
        CancellationToken ct = default);

    // Unified Model Pool (F-3, R-7, R-8, A-10)
    Task<WorkerModelProviderRecord> UpsertModelProviderAsync(WorkerModelProviderRecord provider, CancellationToken ct = default);
    Task<WorkerModelProviderRecord?> GetModelProviderAsync(string tenantId, string providerId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerModelProviderRecord>> ListModelProvidersAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerModelSourceRecord> UpsertModelSourceAsync(WorkerModelSourceRecord source, CancellationToken ct = default);
    Task<WorkerModelSourceRecord?> GetModelSourceAsync(string tenantId, string sourceId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerModelSourceRecord>> ListModelSourcesAsync(string tenantId, CancellationToken ct = default);
    Task<WorkerModelAliasRecord> UpsertModelAliasAsync(WorkerModelAliasRecord alias, CancellationToken ct = default);
    Task<WorkerModelAliasRecord?> GetModelAliasAsync(string tenantId, string aliasId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerModelAliasRecord>> ListModelAliasesAsync(string tenantId, CancellationToken ct = default);

    // Enterprise Controlled MCP Tools (F-4, R-2, R-7, R-8, A-11, A-12)
    Task<WorkerEnterpriseMcpToolRecord> UpsertEnterpriseMcpToolAsync(WorkerEnterpriseMcpToolRecord tool, CancellationToken ct = default);
    Task<WorkerEnterpriseMcpToolRecord?> GetEnterpriseMcpToolAsync(string tenantId, string toolName, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerEnterpriseMcpToolRecord>> ListEnterpriseMcpToolsAsync(string tenantId, CancellationToken ct = default);

    // Phase 2: Scheduled Routines (F-5, R-11, S-12, A-15, A-16, A-13b)
    Task<TenantRoutinePolicyRecord> GetOrDefaultTenantRoutinePolicyAsync(string tenantId, CancellationToken ct = default);
    Task<TenantRoutinePolicyRecord> UpsertTenantRoutinePolicyAsync(TenantRoutinePolicyRecord policy, CancellationToken ct = default);
    Task<WorkerRoutineRecord> CreateRoutineAsync(WorkerRoutineRecord routine, CancellationToken ct = default);
    Task<WorkerRoutineRecord?> GetRoutineByIdAsync(string routineId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerRoutineRecord>> ListRoutinesForAccountAsync(string tenantId, string clientAppId, string accountId, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerRoutineRecord>> ListDueActiveRoutinesAsync(DateTimeOffset nowUtc, CancellationToken ct = default);
    Task<RoutineActivationResult> TryActivateRoutineAsync(string routineId, IReadOnlyCollection<string> fromStatuses, DateTimeOffset nextSlotUtc, CancellationToken ct = default);
    Task<bool> TryPauseRoutineAsync(string routineId, CancellationToken ct = default);
    Task DisableRoutineAsync(string routineId, DateTimeOffset slotTimeUtc, CancellationToken ct = default);
    Task<WorkerRoutineRecord?> RecordRoutineSlotAsync(string routineId, DateTimeOffset slotTimeUtc, DateTimeOffset nextSlotUtc, RoutineFailureEffect failures, int maxConsecutiveFailures, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRetryableRoutineRunsBeforeAsync(string routineId, DateTimeOffset beforeSlotUtc, CancellationToken ct = default);
    Task<int> CloseAbandonedRoutineRunsAsync(string detail, CancellationToken ct = default);
    Task<bool> DeleteRoutineAsync(string routineId, CancellationToken ct = default);
    Task<int> PauseActiveRoutinesForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<int> DisableAndDeleteRoutinesForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<RoutineSlotClaimResult> TryClaimRoutineSlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        string runId,
        bool allowRetryOfNonTerminal,
        CancellationToken ct = default);
    Task<WorkerRoutineRunRecord> CompleteRoutineRunAsync(WorkerRoutineRunRecord run, CancellationToken ct = default);
    Task<WorkerRoutineRunRecord?> GetRoutineRunBySlotAsync(string routineId, DateTimeOffset slotTimeUtc, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRoutineRunsAsync(string routineId, int limit = 50, CancellationToken ct = default);

    // Phase 2: Employee Self-Service Personal MCP Governance (F-5, R-12, D-90 Q5 A, S-13, A-17, A-13b)
    Task<PersonalMcpServerRecord> UpsertPersonalMcpServerAsync(PersonalMcpServerRecord server, CancellationToken ct = default);
    Task<PersonalMcpServerRecord?> GetPersonalMcpServerByIdAsync(string serverId, CancellationToken ct = default);
    Task<IReadOnlyList<PersonalMcpServerRecord>> ListPersonalMcpServersForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<bool> DeletePersonalMcpServerAsync(string serverId, CancellationToken ct = default);
    Task<int> DeletePersonalMcpServersForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<PersonalMcpExceptionRecord> AddPersonalMcpExceptionAsync(PersonalMcpExceptionRecord exception, CancellationToken ct = default);
    Task<IReadOnlyList<PersonalMcpExceptionRecord>> ListPersonalMcpExceptionsAsync(string tenantId, CancellationToken ct = default);
    Task<bool> DeletePersonalMcpExceptionAsync(string tenantId, string exceptionId, CancellationToken ct = default);

    // Phase 2: Optional Employee BYOK (F-5, R-12, S-13, A-17, A-13b)
    Task<TenantByokPolicyRecord> GetOrDefaultTenantByokPolicyAsync(string tenantId, CancellationToken ct = default);
    Task<TenantByokPolicyRecord> UpsertTenantByokPolicyAsync(TenantByokPolicyRecord policy, CancellationToken ct = default);
    Task<PersonalByokModelRecord> CreatePersonalByokModelAsync(PersonalByokModelRecord model, CancellationToken ct = default);
    Task<PersonalByokModelRecord?> GetPersonalByokModelByIdAsync(string keyId, CancellationToken ct = default);
    Task<IReadOnlyList<PersonalByokModelRecord>> ListPersonalByokModelsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<bool> DeletePersonalByokModelAsync(string keyId, CancellationToken ct = default);
    Task<int> DeletePersonalByokModelsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default);

    // Phase 2: Embeddable Web UI Cross-Site Origins & Atomic One-Time Ticket Consumption (F-5, S-14, A-18)
    Task<IReadOnlyList<string>> ListEmbedOriginsAsync(string tenantId, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ReplaceEmbedOriginsAsync(string tenantId, IReadOnlyList<string> origins, CancellationToken ct = default);
    Task<bool> TryConsumeEmbedTicketJtiAsync(string jti, string tenantId, string accountId, DateTimeOffset expiresAtUtc, CancellationToken ct = default);
}
