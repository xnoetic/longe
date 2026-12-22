using Longe.Agent.Core.Ports;

namespace Longe.Worker.Storage;

// D-20, D-88, R-1, R-2, R-3, R-4, R-7, R-9, R-10.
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

    // Confirmation decisions (R-1, R-2, A-3)
    Task<WorkerDecisionRecord> SaveDecisionAsync(WorkerDecisionRecord decision, CancellationToken ct = default);
    Task<WorkerDecisionRecord?> GetDecisionByIdAsync(string decisionId, CancellationToken ct = default);
    /// <summary>
    /// Atomic compare-and-set of a decision's status (R-2: a confirmation card is consumed at most once).
    /// Returns true only when the row was still in <paramref name="expectedStatus"/> and is now <paramref name="status"/>.
    /// </summary>
    Task<bool> UpdateDecisionStatusAsync(string decisionId, string expectedStatus, string status, CancellationToken ct = default);

    // Sanitized tenant-scoped audit logs (R-1, R-10)
    Task AppendAuditLogAsync(WorkerAuditLogRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<WorkerAuditLogRecord>> ListAuditLogsAsync(
        string tenantId,
        int limit = 100,
        CancellationToken ct = default);

    // Provider settings persistence backing Port 1d (PR 4 Control Plane ready)
    Task<(long Revision, string? SettingsJson)> GetProviderSettingsAsync(string tenantId, CancellationToken ct = default);
    Task<long> SaveProviderSettingsAsync(string tenantId, long expectedRevision, string settingsJson, CancellationToken ct = default);
}
