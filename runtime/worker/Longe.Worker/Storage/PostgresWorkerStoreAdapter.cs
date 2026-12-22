using System.Data.Common;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Storage;

// D-20, D-88, #186. PostgreSQL connection factory port and canonical schema contract.
// Production enterprise deployments supply an Npgsql-backed IPostgresConnectionFactory;
// local macOS arm64 / Linux verification runs against SqliteWorkerStore with zero containers (D-20).

public interface IPostgresConnectionFactory
{
    ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct = default);
}

public static class PostgresWorkerStoreSchema
{
    public const string CanonicalDdl = """
        CREATE TABLE IF NOT EXISTS tenants (
            tenant_id TEXT PRIMARY KEY,
            cross_client_session_read BOOLEAN NOT NULL DEFAULT FALSE,
            config_revision BIGINT NOT NULL DEFAULT 1,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS accounts (
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'active',
            auth_generation BIGINT NOT NULL DEFAULT 1,
            auto_save_memory BOOLEAN NOT NULL DEFAULT TRUE,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, account_id)
        );

        CREATE TABLE IF NOT EXISTS sessions (
            session_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            origin_client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            profile_id TEXT NOT NULL DEFAULT 'default',
            title TEXT NOT NULL DEFAULT '',
            watermark_level INT NOT NULL DEFAULT 0,
            incognito BOOLEAN NOT NULL DEFAULT FALSE,
            revision BIGINT NOT NULL DEFAULT 1,
            archived BOOLEAN NOT NULL DEFAULT FALSE,
            draft_text TEXT NOT NULL DEFAULT '',
            draft_version BIGINT NOT NULL DEFAULT 0,
            draft_attachments_json TEXT NOT NULL DEFAULT '[]',
            parent_session_id TEXT NULL,
            forked_through_seq BIGINT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_sessions_tenant_account
            ON sessions (tenant_id, account_id, updated_at_utc DESC);

        CREATE TABLE IF NOT EXISTS session_entries (
            session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            seq BIGINT NOT NULL,
            role TEXT NOT NULL,
            kind TEXT NOT NULL,
            content TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            request_id TEXT NULL,
            request_fingerprint TEXT NULL,
            task_id TEXT NULL,
            prev_hash TEXT NOT NULL,
            entry_hash TEXT NOT NULL,
            metadata_json TEXT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (session_id, seq)
        );

        CREATE TABLE IF NOT EXISTS session_requests (
            session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            request_id TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            task_id TEXT NOT NULL,
            accepted_seq BIGINT NOT NULL,
            status TEXT NOT NULL,
            result_json TEXT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (session_id, request_id)
        );

        CREATE TABLE IF NOT EXISTS attachments (
            attachment_id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            tenant_id TEXT NOT NULL,
            origin_client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            file_name TEXT NOT NULL,
            content_type TEXT NOT NULL,
            content_bytes BYTEA NOT NULL,
            sha256 TEXT NOT NULL,
            sensitivity_level INT NOT NULL DEFAULT 1,
            erased BOOLEAN NOT NULL DEFAULT FALSE,
            created_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS memories (
            memory_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            content TEXT NOT NULL,
            source_session_id TEXT NULL,
            source_seq BIGINT NULL,
            sensitivity_level INT NOT NULL DEFAULT 0,
            auto_saved BOOLEAN NOT NULL DEFAULT FALSE,
            undone BOOLEAN NOT NULL DEFAULT FALSE,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_memories_partition
            ON memories (tenant_id, client_app_id, account_id, created_at_utc ASC);

        CREATE TABLE IF NOT EXISTS decisions (
            decision_id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
            tenant_id TEXT NOT NULL,
            origin_client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            tool_name TEXT NOT NULL,
            target_ref TEXT NOT NULL,
            expected_version TEXT NULL,
            payload_json TEXT NOT NULL,
            payload_sha256 TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending',
            created_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS audit_logs (
            audit_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            actor_kind TEXT NOT NULL,
            actor_id TEXT NOT NULL,
            action TEXT NOT NULL,
            target_ref TEXT NOT NULL,
            outcome TEXT NOT NULL,
            details_json TEXT NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_audit_logs_tenant
            ON audit_logs (tenant_id, created_at_utc DESC);

        CREATE TABLE IF NOT EXISTS provider_settings (
            tenant_id TEXT PRIMARY KEY,
            revision BIGINT NOT NULL DEFAULT 1,
            settings_json TEXT NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );
        """;
}

/// <summary>
/// PostgreSQL <see cref="IWorkerStore"/> contract adapter wired to <see cref="IPostgresConnectionFactory"/>.
/// Documents the PostgreSQL storage boundary while keeping local zero-container verification on SQLite (D-20).
/// </summary>
public sealed class PostgresWorkerStoreAdapter(IPostgresConnectionFactory connectionFactory) : IWorkerStore
{
    public IPostgresConnectionFactory ConnectionFactory { get; } =
        connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));

    public WorkerDatabaseProvider Provider => WorkerDatabaseProvider.PostgreSql;

    public string SchemaSql => PostgresWorkerStoreSchema.CanonicalDdl;

    private static NotSupportedException NotConfigured() =>
        new("PostgreSQL runtime execution requires an Npgsql provider deployment; use SqliteWorkerStore for zero-container local verification (D-20).");

    public Task InitializeAsync(CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord?> GetTenantAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord> EnsureTenantAsync(string tenantId, bool defaultCrossClientSessionRead = false, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord> SetCrossClientSessionReadAsync(string tenantId, bool enabled, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord?> GetAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord> UpsertAccountAsync(string tenantId, string accountId, WorkerAccountStatus status = WorkerAccountStatus.Active, long authGeneration = 1, bool autoSaveMemory = true, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord> SetAccountAutoSaveMemoryAsync(string tenantId, string accountId, bool autoSaveEnabled, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord> UpdateAccountLifecycleAsync(string tenantId, string accountId, WorkerAccountStatus status, long authGeneration, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> CreateSessionAsync(WorkerSessionRecord session, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord?> GetSessionByIdAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionRecord>> ListSessionsForAccountAsync(string tenantId, string accountId, string? originClientAppId = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionRecord>> SearchSessionsForAccountAsync(string tenantId, string accountId, string query, string? originClientAppId = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> SaveDraftAsync(string sessionId, long? expectedDraftVersion, string draftText, IReadOnlyList<string>? attachmentIds = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> ArchiveSessionAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> RaiseSessionWatermarkAsync(string sessionId, SensitivityLevel minimumLevel, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> ForkSessionAsync(string sourceSessionId, string targetSessionId, string? title, long? throughSeq, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionEntryRecord>> GetEntriesAsync(string sessionId, long afterSeq = 0, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionEntryRecord?> GetEntryBySeqAsync(string sessionId, long seq, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerEntryAppendResult> AppendEntryAsync(string sessionId, long? expectedRevision, string role, string kind, string content, string payloadJson, string? requestId = null, string? requestFingerprint = null, string? taskId = null, string? metadataJson = null, SensitivityLevel? raiseWatermark = null, CancellationToken ct = default) => throw NotConfigured();
    public Task VerifySessionHashChainAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRequestReceiptRecord?> LookupRequestReceiptAsync(string sessionId, string requestId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRequestReceiptRecord> UpsertRequestReceiptAsync(WorkerRequestReceiptRecord receipt, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerAttachmentRecord> PutAttachmentAsync(WorkerAttachmentRecord attachment, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerAttachmentRecord?> GetAttachmentByIdAsync(string attachmentId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerAttachmentRecord>> ListAttachmentsAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> EraseAttachmentAsync(string attachmentId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerMemoryRecord> CreateMemoryAsync(WorkerMemoryRecord memory, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerMemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerMemoryRecord>> ListMemoriesAsync(string tenantId, string clientAppId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerMemoryRecord?> UpdateMemoryAsync(string memoryId, string newContent, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeleteMemoryAsync(string memoryId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerDecisionRecord> SaveDecisionAsync(WorkerDecisionRecord decision, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerDecisionRecord?> GetDecisionByIdAsync(string decisionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> UpdateDecisionStatusAsync(string decisionId, string expectedStatus, string status, CancellationToken ct = default) => throw NotConfigured();
    public Task AppendAuditLogAsync(WorkerAuditLogRecord audit, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerAuditLogRecord>> ListAuditLogsAsync(string tenantId, int limit = 100, CancellationToken ct = default) => throw NotConfigured();
    public Task<(long Revision, string? SettingsJson)> GetProviderSettingsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<long> SaveProviderSettingsAsync(string tenantId, long expectedRevision, string settingsJson, CancellationToken ct = default) => throw NotConfigured();
}
