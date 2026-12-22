using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Storage;

// D-20, D-88, R-1..R-10.
// Backend-agnostic persistence abstraction implemented by SqliteWorkerStore (local zero-container verification)
// and PostgresWorkerStoreAdapter (production PostgreSQL contract).

public interface IWorkerStore
{
    WorkerDatabaseProvider Provider { get; }

    Task InitializeAsync(CancellationToken ct = default);

    // Tenants & R-4 boundary switches
    Task<TenantRecord?> GetTenantAsync(string tenantId, CancellationToken ct = default);
    Task<TenantRecord> EnsureTenantAsync(string tenantId, bool defaultCrossClientSessionRead = false, CancellationToken ct = default);
    Task<TenantRecord> SetCrossClientSessionReadAsync(string tenantId, bool enabled, CancellationToken ct = default);
    Task<TenantRecord> SetPersonalMcpEnabledAsync(string tenantId, bool enabled, CancellationToken ct = default);

    // Accounts & auth generations (R-1, R-3, R-9)
    Task<AccountRecord?> GetAccountAsync(string tenantId, string accountId, CancellationToken ct = default);
    Task<AccountRecord> UpsertAccountAsync(
        string tenantId,
        string accountId,
        WorkerAccountStatus status = WorkerAccountStatus.Active,
        long authGeneration = 1,
        bool autoSaveMemory = true,
        CancellationToken ct = default);
    Task<AccountRecord> SetAccountAutoSaveMemoryAsync(string tenantId, string accountId, bool autoSaveEnabled, CancellationToken ct = default);
    Task<AccountRecord> UpdateAccountLifecycleAsync(
        string tenantId,
        string accountId,
        WorkerAccountStatus status,
        long authGeneration,
        bool? dataRetained = null,
        CancellationToken ct = default);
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

    // Hash-chained session entries (R-2, R-3, R-7)
    Task<IReadOnlyList<WorkerSessionEntryRecord>> GetEntriesAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken ct = default);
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
    Task VerifySessionHashChainAsync(string sessionId, CancellationToken ct = default);

    // Idempotent request receipts (R-2)
    Task<WorkerRequestReceiptRecord?> LookupRequestReceiptAsync(
        string sessionId,
        string requestId,
        CancellationToken ct = default);
    Task<WorkerRequestReceiptRecord> UpsertRequestReceiptAsync(
        WorkerRequestReceiptRecord receipt,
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
}
