using System.Data.Common;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Storage;

// D-20, D-88, #186, #188, #189. PostgreSQL connection factory port and canonical schema contract.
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
            personal_mcp_enabled BOOLEAN NOT NULL DEFAULT FALSE,
            config_revision BIGINT NOT NULL DEFAULT 1,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS accounts (
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'active',
            auth_generation BIGINT NOT NULL DEFAULT 1,
            auto_save_memory BOOLEAN NOT NULL DEFAULT TRUE,
            data_retained BOOLEAN NOT NULL DEFAULT TRUE,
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
            scope_kind TEXT NOT NULL DEFAULT 'global',
            scope_id TEXT NOT NULL DEFAULT '',
            category TEXT NOT NULL DEFAULT 'context',
            content TEXT NOT NULL,
            content_sha256 TEXT NOT NULL DEFAULT '',
            pinned BOOLEAN NOT NULL DEFAULT FALSE,
            pin_order INT NOT NULL DEFAULT 0,
            source_session_id TEXT NULL,
            source_seq BIGINT NULL,
            sensitivity_level INT NOT NULL DEFAULT 0,
            auto_saved BOOLEAN NOT NULL DEFAULT FALSE,
            undone BOOLEAN NOT NULL DEFAULT FALSE,
            time_zone_id TEXT NOT NULL DEFAULT 'UTC',
            origin_anchors_json TEXT NULL,
            status TEXT NOT NULL DEFAULT 'active',
            superseded_by TEXT NULL,
            consolidation_batch_id TEXT NULL,
            archived_at_utc TIMESTAMPTZ NULL,
            tokens_text TEXT NOT NULL DEFAULT '',
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        -- M11 (#216) idempotent forward migration for existing M10 PostgreSQL tables (R-8 §2):
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS scope_kind TEXT NOT NULL DEFAULT 'global';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS scope_id TEXT NOT NULL DEFAULT '';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS category TEXT NOT NULL DEFAULT 'context';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS content_sha256 TEXT NOT NULL DEFAULT '';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS pinned BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS pin_order INT NOT NULL DEFAULT 0;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS time_zone_id TEXT NOT NULL DEFAULT 'UTC';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS origin_anchors_json TEXT NULL;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS status TEXT NOT NULL DEFAULT 'active';
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS superseded_by TEXT NULL;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS consolidation_batch_id TEXT NULL;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS archived_at_utc TIMESTAMPTZ NULL;
        ALTER TABLE memories ADD COLUMN IF NOT EXISTS tokens_text TEXT NOT NULL DEFAULT '';

        CREATE INDEX IF NOT EXISTS ix_memories_partition
            ON memories (tenant_id, client_app_id, account_id, created_at_utc ASC);

        CREATE INDEX IF NOT EXISTS ix_memories_owner_status
            ON memories (tenant_id, client_app_id, account_id, status, scope_kind, scope_id);

        CREATE INDEX IF NOT EXISTS ix_memories_batch
            ON memories (tenant_id, client_app_id, account_id, consolidation_batch_id);

        CREATE TABLE IF NOT EXISTS memory_candidates (
            candidate_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            scope_kind TEXT NOT NULL DEFAULT 'global',
            scope_id TEXT NOT NULL DEFAULT '',
            category TEXT NOT NULL DEFAULT 'context',
            content TEXT NOT NULL,
            reason TEXT NOT NULL DEFAULT '',
            source_origin_kind TEXT NOT NULL DEFAULT 'user_multi_turn',
            source_session_id TEXT NULL,
            source_refs_json TEXT NULL,
            sensitivity_level INT NOT NULL DEFAULT 0,
            time_zone_id TEXT NOT NULL DEFAULT 'UTC',
            origin_anchors_json TEXT NULL,
            proposed_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_memory_candidates_owner
            ON memory_candidates (tenant_id, client_app_id, account_id, proposed_at_utc DESC);

        CREATE TABLE IF NOT EXISTS memory_vectors (
            memory_id TEXT NOT NULL,
            embedding_provider TEXT NOT NULL,
            embedding_model_id TEXT NOT NULL,
            vector_dim INT NOT NULL,
            vector_blob BYTEA NOT NULL,
            content_sha256 TEXT NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (memory_id, embedding_provider, embedding_model_id, vector_dim)
        );

        CREATE INDEX IF NOT EXISTS ix_memory_vectors_lookup
            ON memory_vectors (embedding_provider, embedding_model_id, vector_dim, memory_id);

        CREATE TABLE IF NOT EXISTS decisions (
            decision_id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL,
            tenant_id TEXT NOT NULL,
            origin_client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            auth_generation BIGINT NOT NULL DEFAULT 1,
            tool_name TEXT NOT NULL,
            target_ref TEXT NOT NULL,
            expected_version TEXT NULL,
            payload_json TEXT NOT NULL,
            payload_sha256 TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending',
            late_result_json TEXT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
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

        CREATE TABLE IF NOT EXISTS secrets (
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            slot TEXT NOT NULL,
            wrapped_dek BYTEA NOT NULL,
            dek_nonce BYTEA NOT NULL,
            dek_tag BYTEA NOT NULL,
            ciphertext BYTEA NOT NULL,
            payload_nonce BYTEA NOT NULL,
            payload_tag BYTEA NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, account_id, slot)
        );

        CREATE TABLE IF NOT EXISTS skill_packages (
            tenant_id TEXT NOT NULL,
            skill_id TEXT NOT NULL,
            name TEXT NOT NULL,
            version TEXT NOT NULL,
            description TEXT NOT NULL,
            trigger_mode TEXT NOT NULL,
            content TEXT NOT NULL,
            content_sha256 TEXT NOT NULL,
            byte_length INT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            revision BIGINT NOT NULL DEFAULT 1,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, skill_id)
        );

        CREATE TABLE IF NOT EXISTS skill_catalog_revisions (
            tenant_id TEXT NOT NULL,
            revision BIGINT NOT NULL,
            digest TEXT NOT NULL,
            snapshot_json TEXT NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, revision)
        );

        CREATE TABLE IF NOT EXISTS agent_profiles (
            tenant_id TEXT NOT NULL,
            profile_id TEXT NOT NULL,
            current_revision BIGINT NOT NULL DEFAULT 1,
            layer1_prompt TEXT NOT NULL DEFAULT '',
            white_label_vars_json TEXT NOT NULL DEFAULT '{}',
            always_on_skill_ids_json TEXT NOT NULL DEFAULT '[]',
            allowed_model_aliases_json TEXT NOT NULL DEFAULT '[]',
            enabled_tool_names_json TEXT NOT NULL DEFAULT '[]',
            content_digest TEXT NOT NULL DEFAULT '',
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, profile_id)
        );

        CREATE TABLE IF NOT EXISTS profile_revisions (
            tenant_id TEXT NOT NULL,
            profile_id TEXT NOT NULL,
            revision BIGINT NOT NULL,
            layer1_prompt TEXT NOT NULL DEFAULT '',
            white_label_vars_json TEXT NOT NULL DEFAULT '{}',
            always_on_skill_ids_json TEXT NOT NULL DEFAULT '[]',
            allowed_model_aliases_json TEXT NOT NULL DEFAULT '[]',
            enabled_tool_names_json TEXT NOT NULL DEFAULT '[]',
            content_digest TEXT NOT NULL DEFAULT '',
            created_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, profile_id, revision)
        );

        CREATE TABLE IF NOT EXISTS model_providers (
            tenant_id TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            template_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            endpoint_url TEXT NOT NULL,
            secret_slot TEXT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, provider_id)
        );

        CREATE TABLE IF NOT EXISTS model_sources (
            tenant_id TEXT NOT NULL,
            source_id TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            model_name TEXT NOT NULL,
            egress_trust_level INT NOT NULL,
            effective_max_input_bytes INT NOT NULL,
            priority INT NOT NULL DEFAULT 100,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, source_id)
        );

        CREATE TABLE IF NOT EXISTS model_aliases (
            tenant_id TEXT NOT NULL,
            alias_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            source_ids_json TEXT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, alias_id)
        );

        CREATE TABLE IF NOT EXISTS enterprise_mcp_tools (
            tenant_id TEXT NOT NULL,
            tool_name TEXT NOT NULL,
            endpoint_url TEXT NOT NULL,
            description TEXT NOT NULL,
            is_write BOOLEAN NOT NULL DEFAULT FALSE,
            default_sensitivity INT NOT NULL,
            requires_expected_version BOOLEAN NOT NULL DEFAULT FALSE,
            no_version_applicable BOOLEAN NOT NULL DEFAULT FALSE,
            requires_idempotency_key BOOLEAN NOT NULL DEFAULT FALSE,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            input_schema_json TEXT NULL,
            PRIMARY KEY (tenant_id, tool_name)
        );

        CREATE TABLE IF NOT EXISTS tenant_routine_policies (
            tenant_id TEXT PRIMARY KEY,
            max_active_per_account INT NOT NULL DEFAULT 10,
            min_interval_seconds INT NOT NULL DEFAULT 300,
            max_consecutive_failures INT NOT NULL DEFAULT 3,
            max_concurrent_runs INT NOT NULL DEFAULT 4,
            timezone TEXT NOT NULL DEFAULT 'UTC',
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS routines (
            routine_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            client_app_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            target_session_id TEXT NULL,
            name TEXT NOT NULL,
            prompt_text TEXT NOT NULL,
            precheck_tool_name TEXT NULL,
            cron_or_interval_seconds INT NOT NULL,
            timezone TEXT NOT NULL DEFAULT 'UTC',
            freshness_window_seconds INT NOT NULL DEFAULT 3600,
            jitter_seconds INT NOT NULL DEFAULT 0,
            status TEXT NOT NULL DEFAULT 'draft',
            consecutive_failures INT NOT NULL DEFAULT 0,
            next_slot_utc TIMESTAMPTZ NULL,
            last_slot_utc TIMESTAMPTZ NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL,
            schedule_json TEXT NOT NULL DEFAULT ''
        );

        CREATE INDEX IF NOT EXISTS ix_routines_account
            ON routines (tenant_id, account_id, status);

        CREATE INDEX IF NOT EXISTS ix_routines_due
            ON routines (status, next_slot_utc);

        CREATE TABLE IF NOT EXISTS routine_runs (
            run_id TEXT PRIMARY KEY,
            routine_id TEXT NOT NULL REFERENCES routines(routine_id) ON DELETE CASCADE,
            slot_time_utc TIMESTAMPTZ NOT NULL,
            status TEXT NOT NULL,
            model_calls INT NOT NULL DEFAULT 0,
            enterprise_reads INT NOT NULL DEFAULT 0,
            detail TEXT NOT NULL DEFAULT '',
            created_at_utc TIMESTAMPTZ NOT NULL,
            user_notice TEXT NULL,
            UNIQUE (routine_id, slot_time_utc)
        );

        CREATE TABLE IF NOT EXISTS personal_mcp_servers (
            server_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            name TEXT NOT NULL,
            transport TEXT NOT NULL,
            endpoint_url TEXT NOT NULL,
            secret_slot TEXT NOT NULL DEFAULT '',
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_personal_mcp_servers_account
            ON personal_mcp_servers (tenant_id, account_id);

        CREATE TABLE IF NOT EXISTS personal_mcp_exceptions (
            exception_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            domain TEXT NOT NULL,
            port INT NOT NULL,
            allowed_cidr TEXT NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            UNIQUE (tenant_id, domain, port, allowed_cidr)
        );

        CREATE TABLE IF NOT EXISTS tenant_byok_policies (
            tenant_id TEXT PRIMARY KEY,
            enabled BOOLEAN NOT NULL DEFAULT FALSE,
            max_requests_per_minute_per_account INT NOT NULL DEFAULT 20,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS personal_byok_models (
            key_id TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            provider_template TEXT NOT NULL,
            model_name TEXT NOT NULL,
            secret_slot TEXT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            created_at_utc TIMESTAMPTZ NOT NULL,
            updated_at_utc TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_personal_byok_models_account
            ON personal_byok_models (tenant_id, account_id);

        CREATE TABLE IF NOT EXISTS tenant_embed_origins (
            tenant_id TEXT NOT NULL,
            origin TEXT NOT NULL,
            created_at_utc TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant_id, origin)
        );

        CREATE TABLE IF NOT EXISTS embed_used_tickets (
            jti TEXT PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            expires_at_utc TIMESTAMPTZ NOT NULL,
            consumed_at_utc TIMESTAMPTZ NOT NULL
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
    public IMemoryStorePort UnifiedMemories => throw NotConfigured();

    public string SchemaSql => PostgresWorkerStoreSchema.CanonicalDdl;

    private static NotSupportedException NotConfigured() =>
        new("PostgreSQL runtime execution requires an Npgsql provider deployment; use SqliteWorkerStore for zero-container local verification (D-20).");

    public Task InitializeAsync(CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord?> GetTenantAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord> EnsureTenantAsync(string tenantId, bool defaultCrossClientSessionRead = false, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord> SetCrossClientSessionReadAsync(string tenantId, bool enabled, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRecord> SetPersonalMcpEnabledAsync(string tenantId, bool enabled, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord?> GetAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountProvisionResult> ProvisionAccountAsync(string tenantId, string accountId, bool? autoSaveMemory = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountRecord> SetAccountAutoSaveMemoryAsync(string tenantId, string accountId, bool autoSaveEnabled, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerAccountTransition?> TransitionAccountAsync(string tenantId, string accountId, WorkerLifecycleAction action, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<AccountRecord>> ListAccountsWithUnfinishedTransitionAsync(CancellationToken ct = default) => throw NotConfigured();
    public Task<AccountPurgeSummary> PurgeAccountDataAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> CreateSessionAsync(WorkerSessionRecord session, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord?> GetSessionByIdAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionRecord>> ListSessionsForAccountAsync(string tenantId, string accountId, string? originClientAppId = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionRecord>> SearchSessionsForAccountAsync(string tenantId, string accountId, string query, string? originClientAppId = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> SaveDraftAsync(string sessionId, long? expectedDraftVersion, string draftText, IReadOnlyList<string>? attachmentIds = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> ArchiveSessionAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> RaiseSessionWatermarkAsync(string sessionId, SensitivityLevel minimumLevel, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionRecord> ForkSessionAsync(string sourceSessionId, string targetSessionId, string? title, long? throughSeq, CancellationToken ct = default) => throw NotConfigured();
    public Task<string?> GetSessionActiveWorkAsync(string tenantId, string clientAppId, string accountId, string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task UpsertSessionActiveWorkAsync(string tenantId, string clientAppId, string accountId, string sessionId, long throughSeq, long redactedThroughSeq, SensitivityLevel watermarkLevel, string snapshotJson, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeleteSessionActiveWorkAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSessionEntryRecord>> GetEntriesAsync(string sessionId, long afterSeq = 0, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSessionEntryRecord?> GetEntryBySeqAsync(string sessionId, long seq, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerEntryAppendResult> AppendEntryAsync(string sessionId, long? expectedRevision, string role, string kind, string content, string payloadJson, string? requestId = null, string? requestFingerprint = null, string? taskId = null, string? metadataJson = null, SensitivityLevel? raiseWatermark = null, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerTurnCommitResult> CommitTurnAsync(string sessionId, long? expectedRevision, IReadOnlyList<WorkerEntryDraft> entries, SensitivityLevel? raiseWatermark, Func<IReadOnlyList<WorkerSessionEntryRecord>, WorkerRequestReceiptRecord> receipt, bool newReceipt, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerRequestReceiptRecord>> ListRunningRequestReceiptsAsync(CancellationToken ct = default) => throw NotConfigured();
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
    public Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForSessionAsync(string sessionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> UpdateDecisionStatusAsync(string decisionId, string status, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> TryTransitionDecisionStatusAsync(string decisionId, IReadOnlyCollection<string> expectedStatuses, string newStatus, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> UpdateDecisionOutcomeAsync(string decisionId, string status, string? lateResultJson, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> VoidPendingDecisionsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerDecisionRecord>> MarkExecutingDecisionsUnknownForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerDecisionRecord>> MarkLeftoverExecutingDecisionsUnknownAsync(CancellationToken ct = default) => throw NotConfigured();
    public Task AppendAuditLogAsync(WorkerAuditLogRecord audit, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerAuditLogRecord>> ListAuditLogsAsync(string tenantId, int limit = 100, CancellationToken ct = default) => throw NotConfigured();
    public Task<(long Revision, string? SettingsJson)> GetProviderSettingsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<long> SaveProviderSettingsAsync(string tenantId, long expectedRevision, string settingsJson, CancellationToken ct = default) => throw NotConfigured();
    public Task UpsertEncryptedSecretAsync(EncryptedSecretRecord record, CancellationToken ct = default) => throw NotConfigured();
    public Task<EncryptedSecretRecord?> GetEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> HasEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeleteEncryptedSecretAsync(string tenantId, string accountId, string slot, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> DeleteEncryptedSecretsForScopeAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSkillPackageRecord>> ListSkillPackagesAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSkillPackageRecord?> GetSkillPackageAsync(string tenantId, string skillId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSkillCatalogRevisionRecord?> GetLatestSkillCatalogRevisionAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSkillCatalogRevisionRecord?> GetSkillCatalogRevisionAsync(string tenantId, long revision, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerSkillCatalogRevisionRecord>> ListSkillCatalogRevisionsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerSkillCatalogRevisionRecord> ReplaceSkillsAndRecordRevisionAsync(string tenantId, IReadOnlyList<WorkerSkillPackageRecord> nextSkills, long nextRevision, string digest, string snapshotJson, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerAgentProfileRecord?> GetAgentProfileAsync(string tenantId, string profileId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerAgentProfileRecord>> ListAgentProfilesAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerProfileRevisionRecord?> GetProfileRevisionAsync(string tenantId, string profileId, long revision, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerProfileRevisionRecord>> ListProfileRevisionsAsync(string tenantId, string profileId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerAgentProfileRecord> PublishAgentProfileRevisionAsync(WorkerAgentProfileRecord profile, WorkerProfileRevisionRecord revisionRecord, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelProviderRecord> UpsertModelProviderAsync(WorkerModelProviderRecord provider, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelProviderRecord?> GetModelProviderAsync(string tenantId, string providerId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerModelProviderRecord>> ListModelProvidersAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelSourceRecord> UpsertModelSourceAsync(WorkerModelSourceRecord source, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelSourceRecord?> GetModelSourceAsync(string tenantId, string sourceId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerModelSourceRecord>> ListModelSourcesAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelAliasRecord> UpsertModelAliasAsync(WorkerModelAliasRecord alias, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerModelAliasRecord?> GetModelAliasAsync(string tenantId, string aliasId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerModelAliasRecord>> ListModelAliasesAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerEnterpriseMcpToolRecord> UpsertEnterpriseMcpToolAsync(WorkerEnterpriseMcpToolRecord tool, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerEnterpriseMcpToolRecord?> GetEnterpriseMcpToolAsync(string tenantId, string toolName, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerEnterpriseMcpToolRecord>> ListEnterpriseMcpToolsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRoutinePolicyRecord> GetOrDefaultTenantRoutinePolicyAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantRoutinePolicyRecord> UpsertTenantRoutinePolicyAsync(TenantRoutinePolicyRecord policy, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRoutineRecord> CreateRoutineAsync(WorkerRoutineRecord routine, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRoutineRecord?> GetRoutineByIdAsync(string routineId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerRoutineRecord>> ListRoutinesForAccountAsync(string tenantId, string clientAppId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerRoutineRecord>> ListDueActiveRoutinesAsync(DateTimeOffset nowUtc, CancellationToken ct = default) => throw NotConfigured();
    public Task<RoutineActivationResult> TryActivateRoutineAsync(string routineId, IReadOnlyCollection<string> fromStatuses, DateTimeOffset nextSlotUtc, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> TryPauseRoutineAsync(string routineId, CancellationToken ct = default) => throw NotConfigured();
    public Task DisableRoutineAsync(string routineId, DateTimeOffset slotTimeUtc, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRoutineRecord?> RecordRoutineSlotAsync(string routineId, DateTimeOffset slotTimeUtc, DateTimeOffset nextSlotUtc, RoutineFailureEffect failures, int maxConsecutiveFailures, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRetryableRoutineRunsBeforeAsync(string routineId, DateTimeOffset beforeSlotUtc, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> CloseAbandonedRoutineRunsAsync(string detail, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeleteRoutineAsync(string routineId, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> PauseActiveRoutinesForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> DisableAndDeleteRoutinesForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<RoutineSlotClaimResult> TryClaimRoutineSlotAsync(string routineId, DateTimeOffset slotTimeUtc, string runId, bool allowRetryOfNonTerminal, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRoutineRunRecord> CompleteRoutineRunAsync(WorkerRoutineRunRecord run, CancellationToken ct = default) => throw NotConfigured();
    public Task<WorkerRoutineRunRecord?> GetRoutineRunBySlotAsync(string routineId, DateTimeOffset slotTimeUtc, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRoutineRunsAsync(string routineId, int limit = 50, CancellationToken ct = default) => throw NotConfigured();
    public Task<PersonalMcpServerRecord> UpsertPersonalMcpServerAsync(PersonalMcpServerRecord server, CancellationToken ct = default) => throw NotConfigured();
    public Task<PersonalMcpServerRecord?> GetPersonalMcpServerByIdAsync(string serverId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<PersonalMcpServerRecord>> ListPersonalMcpServersForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeletePersonalMcpServerAsync(string serverId, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> DeletePersonalMcpServersForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<PersonalMcpExceptionRecord> AddPersonalMcpExceptionAsync(PersonalMcpExceptionRecord exception, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<PersonalMcpExceptionRecord>> ListPersonalMcpExceptionsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeletePersonalMcpExceptionAsync(string tenantId, string exceptionId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantByokPolicyRecord> GetOrDefaultTenantByokPolicyAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<TenantByokPolicyRecord> UpsertTenantByokPolicyAsync(TenantByokPolicyRecord policy, CancellationToken ct = default) => throw NotConfigured();
    public Task<PersonalByokModelRecord> CreatePersonalByokModelAsync(PersonalByokModelRecord model, CancellationToken ct = default) => throw NotConfigured();
    public Task<PersonalByokModelRecord?> GetPersonalByokModelByIdAsync(string keyId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<PersonalByokModelRecord>> ListPersonalByokModelsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> DeletePersonalByokModelAsync(string keyId, CancellationToken ct = default) => throw NotConfigured();
    public Task<int> DeletePersonalByokModelsForAccountAsync(string tenantId, string accountId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<string>> ListEmbedOriginsAsync(string tenantId, CancellationToken ct = default) => throw NotConfigured();
    public Task<IReadOnlyList<string>> ReplaceEmbedOriginsAsync(string tenantId, IReadOnlyList<string> origins, CancellationToken ct = default) => throw NotConfigured();
    public Task<bool> TryConsumeEmbedTicketJtiAsync(string jti, string tenantId, string accountId, DateTimeOffset expiresAtUtc, CancellationToken ct = default) => throw NotConfigured();
}
