using System.Globalization;
using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// D-20, D-88, D-90, R-1, R-2, R-3, R-4, R-7, R-9, R-10.
// Production-grade SQLite persistence backend (WAL mode, parameterized queries, monotonic seq,
// canonical SessionHashChain integrity, optimistic concurrency) for zero-container local verification.

public sealed partial class SqliteWorkerStore : IWorkerStore, IDisposable
{
    private readonly string connectionString;
    private readonly string dbPath;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private volatile bool initialized;

    public SqliteWorkerStore(WorkerStorageOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        clock = timeProvider ?? TimeProvider.System;

        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            connectionString = options.ConnectionString;
            var parsed = new SqliteConnectionStringBuilder(connectionString);
            dbPath = parsed.DataSource;
        }
        else
        {
            dbPath = string.IsNullOrWhiteSpace(options.SqliteDbPath)
                ? Path.Combine(Path.GetTempPath(), $"longe-worker-{Guid.NewGuid():N}.db")
                : options.SqliteDbPath;
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true
            }.ToString();
        }
    }

    public WorkerDatabaseProvider Provider => WorkerDatabaseProvider.Sqlite;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (initialized)
            return;

        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (initialized)
                return;

            if (!string.IsNullOrWhiteSpace(dbPath) && !string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
            }

            await using var conn = await OpenConnectionCoreAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                PRAGMA secure_delete = ON;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS tenants (
                    tenant_id TEXT PRIMARY KEY,
                    cross_client_session_read INTEGER NOT NULL DEFAULT 0,
                    personal_mcp_enabled INTEGER NOT NULL DEFAULT 0,
                    config_revision INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS accounts (
                    tenant_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT 'active',
                    auth_generation INTEGER NOT NULL DEFAULT 1,
                    auto_save_memory INTEGER NOT NULL DEFAULT 1,
                    data_retained INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, account_id)
                );

                CREATE TABLE IF NOT EXISTS sessions (
                    session_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    origin_client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    profile_id TEXT NOT NULL DEFAULT 'default',
                    title TEXT NOT NULL DEFAULT '',
                    watermark_level INTEGER NOT NULL DEFAULT 0,
                    incognito INTEGER NOT NULL DEFAULT 0,
                    revision INTEGER NOT NULL DEFAULT 1,
                    archived INTEGER NOT NULL DEFAULT 0,
                    draft_text TEXT NOT NULL DEFAULT '',
                    draft_version INTEGER NOT NULL DEFAULT 0,
                    draft_attachments_json TEXT NOT NULL DEFAULT '[]',
                    parent_session_id TEXT NULL,
                    forked_through_seq INTEGER NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                -- #236: include the stable tiebreaker, including on upgrades from the shorter index.
                CREATE INDEX IF NOT EXISTS ix_sessions_tenant_account_ordered
                    ON sessions (tenant_id, account_id, updated_at_utc DESC, session_id ASC);

                CREATE TABLE IF NOT EXISTS session_entries (
                    session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
                    seq INTEGER NOT NULL,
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
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (session_id, seq)
                );

                CREATE TABLE IF NOT EXISTS session_requests (
                    session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
                    request_id TEXT NOT NULL,
                    fingerprint TEXT NOT NULL,
                    task_id TEXT NOT NULL,
                    accepted_seq INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    result_json TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (session_id, request_id)
                );

                CREATE TABLE IF NOT EXISTS session_active_work (
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    session_id TEXT PRIMARY KEY REFERENCES sessions(session_id) ON DELETE CASCADE,
                    through_seq INTEGER NOT NULL,
                    redacted_through_seq INTEGER NOT NULL,
                    watermark_level INTEGER NOT NULL DEFAULT 0,
                    snapshot_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS attachments (
                    attachment_id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
                    tenant_id TEXT NOT NULL,
                    origin_client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    content_type TEXT NOT NULL,
                    content_bytes BLOB NOT NULL,
                    sha256 TEXT NOT NULL,
                    sensitivity_level INTEGER NOT NULL DEFAULT 1,
                    erased INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_attachments_session
                    ON attachments (session_id, created_at_utc ASC);

                CREATE TABLE IF NOT EXISTS memories (
                    memory_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    content TEXT NOT NULL,
                    source_session_id TEXT NULL,
                    source_seq INTEGER NULL,
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    auto_saved INTEGER NOT NULL DEFAULT 0,
                    undone INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_memories_partition_ordered
                    ON memories (tenant_id, client_app_id, account_id, created_at_utc ASC, memory_id ASC);
                CREATE INDEX IF NOT EXISTS ix_memories_account_cleanup
                    ON memories (tenant_id, account_id);

                CREATE TABLE IF NOT EXISTS decisions (
                    decision_id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    tenant_id TEXT NOT NULL,
                    origin_client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    auth_generation INTEGER NOT NULL DEFAULT 1,
                    tool_name TEXT NOT NULL,
                    target_ref TEXT NOT NULL,
                    expected_version TEXT NULL,
                    payload_json TEXT NOT NULL,
                    payload_sha256 TEXT NOT NULL,
                    idempotency_key TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT 'pending',
                    late_result_json TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_decisions_account
                    ON decisions (tenant_id, account_id, created_at_utc DESC);

                CREATE INDEX IF NOT EXISTS ix_decisions_session
                    ON decisions (session_id, created_at_utc ASC);

                CREATE TABLE IF NOT EXISTS audit_logs (
                    audit_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    actor_kind TEXT NOT NULL,
                    actor_id TEXT NOT NULL,
                    action TEXT NOT NULL,
                    target_ref TEXT NOT NULL,
                    outcome TEXT NOT NULL,
                    details_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_audit_logs_tenant
                    ON audit_logs (tenant_id, created_at_utc DESC);

                CREATE TABLE IF NOT EXISTS provider_settings (
                    tenant_id TEXT PRIMARY KEY,
                    revision INTEGER NOT NULL DEFAULT 1,
                    settings_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS secrets (
                    tenant_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    slot TEXT NOT NULL,
                    wrapped_dek BLOB NOT NULL,
                    dek_nonce BLOB NOT NULL,
                    dek_tag BLOB NOT NULL,
                    ciphertext BLOB NOT NULL,
                    payload_nonce BLOB NOT NULL,
                    payload_tag BLOB NOT NULL,
                    updated_at_utc TEXT NOT NULL,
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
                    byte_length INTEGER NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    revision INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, skill_id)
                );

                CREATE TABLE IF NOT EXISTS skill_catalog_revisions (
                    tenant_id TEXT NOT NULL,
                    revision INTEGER NOT NULL,
                    digest TEXT NOT NULL,
                    snapshot_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, revision)
                );

                CREATE TABLE IF NOT EXISTS agent_profiles (
                    tenant_id TEXT NOT NULL,
                    profile_id TEXT NOT NULL,
                    current_revision INTEGER NOT NULL DEFAULT 1,
                    layer1_prompt TEXT NOT NULL DEFAULT '',
                    white_label_vars_json TEXT NOT NULL DEFAULT '{}',
                    always_on_skill_ids_json TEXT NOT NULL DEFAULT '[]',
                    allowed_model_aliases_json TEXT NOT NULL DEFAULT '[]',
                    enabled_tool_names_json TEXT NOT NULL DEFAULT '[]',
                    content_digest TEXT NOT NULL DEFAULT '',
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, profile_id)
                );

                CREATE TABLE IF NOT EXISTS profile_revisions (
                    tenant_id TEXT NOT NULL,
                    profile_id TEXT NOT NULL,
                    revision INTEGER NOT NULL,
                    layer1_prompt TEXT NOT NULL DEFAULT '',
                    white_label_vars_json TEXT NOT NULL DEFAULT '{}',
                    always_on_skill_ids_json TEXT NOT NULL DEFAULT '[]',
                    allowed_model_aliases_json TEXT NOT NULL DEFAULT '[]',
                    enabled_tool_names_json TEXT NOT NULL DEFAULT '[]',
                    content_digest TEXT NOT NULL DEFAULT '',
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, profile_id, revision)
                );

                CREATE TABLE IF NOT EXISTS model_providers (
                    tenant_id TEXT NOT NULL,
                    provider_id TEXT NOT NULL,
                    template_id TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    endpoint_url TEXT NOT NULL,
                    secret_slot TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, provider_id)
                );

                CREATE TABLE IF NOT EXISTS model_sources (
                    tenant_id TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    provider_id TEXT NOT NULL,
                    model_name TEXT NOT NULL,
                    egress_trust_level INTEGER NOT NULL,
                    effective_max_input_bytes INTEGER NOT NULL,
                    priority INTEGER NOT NULL DEFAULT 100,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, source_id)
                );

                CREATE TABLE IF NOT EXISTS model_aliases (
                    tenant_id TEXT NOT NULL,
                    alias_id TEXT NOT NULL,
                    display_name TEXT NOT NULL,
                    source_ids_json TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, alias_id)
                );

                CREATE TABLE IF NOT EXISTS enterprise_mcp_tools (
                    tenant_id TEXT NOT NULL,
                    tool_name TEXT NOT NULL,
                    endpoint_url TEXT NOT NULL,
                    description TEXT NOT NULL,
                    is_write INTEGER NOT NULL DEFAULT 0,
                    default_sensitivity INTEGER NOT NULL,
                    requires_expected_version INTEGER NOT NULL DEFAULT 0,
                    no_version_applicable INTEGER NOT NULL DEFAULT 0,
                    requires_idempotency_key INTEGER NOT NULL DEFAULT 0,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    updated_at_utc TEXT NOT NULL,
                    input_schema_json TEXT NULL,
                    PRIMARY KEY (tenant_id, tool_name)
                );

                CREATE TABLE IF NOT EXISTS tenant_routine_policies (
                    tenant_id TEXT PRIMARY KEY,
                    max_active_per_account INTEGER NOT NULL DEFAULT 10,
                    min_interval_seconds INTEGER NOT NULL DEFAULT 300,
                    max_consecutive_failures INTEGER NOT NULL DEFAULT 3,
                    max_concurrent_runs INTEGER NOT NULL DEFAULT 4,
                    timezone TEXT NOT NULL DEFAULT 'UTC',
                    updated_at_utc TEXT NOT NULL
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
                    cron_or_interval_seconds INTEGER NOT NULL,
                    timezone TEXT NOT NULL DEFAULT 'UTC',
                    freshness_window_seconds INTEGER NOT NULL DEFAULT 3600,
                    jitter_seconds INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL DEFAULT 'draft',
                    consecutive_failures INTEGER NOT NULL DEFAULT 0,
                    next_slot_utc TEXT NULL,
                    last_slot_utc TEXT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    schedule_json TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS ix_routines_account
                    ON routines (tenant_id, account_id, status);

                CREATE INDEX IF NOT EXISTS ix_routines_due
                    ON routines (status, next_slot_utc);

                CREATE TABLE IF NOT EXISTS routine_runs (
                    run_id TEXT PRIMARY KEY,
                    routine_id TEXT NOT NULL REFERENCES routines(routine_id) ON DELETE CASCADE,
                    slot_time_utc TEXT NOT NULL,
                    status TEXT NOT NULL,
                    model_calls INTEGER NOT NULL DEFAULT 0,
                    enterprise_reads INTEGER NOT NULL DEFAULT 0,
                    detail TEXT NOT NULL DEFAULT '',
                    created_at_utc TEXT NOT NULL,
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
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_personal_mcp_servers_account
                    ON personal_mcp_servers (tenant_id, account_id);

                CREATE TABLE IF NOT EXISTS personal_mcp_exceptions (
                    exception_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    domain TEXT NOT NULL,
                    port INTEGER NOT NULL,
                    allowed_cidr TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    UNIQUE (tenant_id, domain, port, allowed_cidr)
                );

                CREATE TABLE IF NOT EXISTS tenant_byok_policies (
                    tenant_id TEXT PRIMARY KEY,
                    enabled INTEGER NOT NULL DEFAULT 0,
                    max_requests_per_minute_per_account INTEGER NOT NULL DEFAULT 20,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS personal_byok_models (
                    key_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    provider_template TEXT NOT NULL,
                    model_name TEXT NOT NULL,
                    secret_slot TEXT NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_personal_byok_models_account
                    ON personal_byok_models (tenant_id, account_id);

                CREATE TABLE IF NOT EXISTS tenant_embed_origins (
                    tenant_id TEXT NOT NULL,
                    origin TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    PRIMARY KEY (tenant_id, origin)
                );

                CREATE TABLE IF NOT EXISTS embed_used_tickets (
                    jti TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    expires_at_utc TEXT NOT NULL,
                    consumed_at_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_embed_ticket_expiry
                    ON embed_used_tickets (expires_at_utc);
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await UpgradeRoutineTablesAsync(conn, ct).ConfigureAwait(false);
            await UpgradeEnterpriseMcpToolsAsync(conn, ct).ConfigureAwait(false);
            await UpgradeMemoryV2TablesAsync(conn, ct).ConfigureAwait(false);
            initialized = true;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<TenantRecord?> GetTenantAsync(string tenantId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, cross_client_session_read, config_revision, updated_at_utc, personal_mcp_enabled
            FROM tenants WHERE tenant_id = $tid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTenant(reader) : null;
    }

    public async Task<TenantRecord> EnsureTenantAsync(
        string tenantId,
        bool defaultCrossClientSessionRead = false,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT OR IGNORE INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES ($tid, $cross, 1, $now)
                """;
            insert.Parameters.AddWithValue("$tid", tenantId);
            insert.Parameters.AddWithValue("$cross", defaultCrossClientSessionRead ? 1 : 0);
            insert.Parameters.AddWithValue("$now", FormatUtc(now));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            return (await ReadTenantByConnAsync(conn, tenantId, ct).ConfigureAwait(false))!;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<TenantRecord> SetCrossClientSessionReadAsync(
        string tenantId,
        bool enabled,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES ($tid, $enabled, 1, $now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    cross_client_session_read = excluded.cross_client_session_read,
                    config_revision = tenants.config_revision + 1,
                    updated_at_utc = excluded.updated_at_utc
                """;
            upsert.Parameters.AddWithValue("$tid", tenantId);
            upsert.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            upsert.Parameters.AddWithValue("$now", FormatUtc(now));
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return (await ReadTenantByConnAsync(conn, tenantId, ct).ConfigureAwait(false))!;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<AccountRecord?> GetAccountAsync(string tenantId, string accountId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadAccountByConnAsync(conn, tenantId, accountId, ct).ConfigureAwait(false);
    }

    public async Task<AccountProvisionResult> ProvisionAccountAsync(
        string tenantId,
        string accountId,
        bool? autoSaveMemory = null,
        CancellationToken ct = default)
    {
        await EnsureTenantAsync(tenantId, false, ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO accounts (tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc)
                VALUES ($tid, $aid, $active, 1, $autoSave, $now)
                ON CONFLICT(tenant_id, account_id) DO NOTHING
                """;
            insert.Parameters.AddWithValue("$tid", tenantId);
            insert.Parameters.AddWithValue("$aid", accountId);
            insert.Parameters.AddWithValue("$active", FormatAccountStatus(WorkerAccountStatus.Active));
            insert.Parameters.AddWithValue("$autoSave", autoSaveMemory ?? true ? 1 : 0);
            insert.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            var created = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;

            if (!created && autoSaveMemory.HasValue)
            {
                await using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE accounts
                    SET auto_save_memory = $autoSave, updated_at_utc = $now
                    WHERE tenant_id = $tid AND account_id = $aid AND status <> $offboarded
                    """;
                update.Parameters.AddWithValue("$autoSave", autoSaveMemory.Value ? 1 : 0);
                update.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
                update.Parameters.AddWithValue("$tid", tenantId);
                update.Parameters.AddWithValue("$aid", accountId);
                update.Parameters.AddWithValue("$offboarded", FormatAccountStatus(WorkerAccountStatus.Offboarded));
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            var account = (await ReadAccountByConnAsync(conn, tenantId, accountId, ct).ConfigureAwait(false))!;
            var outcome = created
                ? AccountProvisionOutcome.Created
                : account.Status == WorkerAccountStatus.Offboarded
                    ? AccountProvisionOutcome.RefusedOffboarded
                    : AccountProvisionOutcome.Updated;
            return new AccountProvisionResult(outcome, account);
        }
        finally
        {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Writes an account row with an arbitrary status and generation. Test fixtures only: it bypasses the R-9 lifecycle,
    /// so it stays off <see cref="IWorkerStore"/> and out of every request path.
    /// </summary>
    internal async Task<AccountRecord> SeedAccountAsync(
        string tenantId,
        string accountId,
        WorkerAccountStatus status = WorkerAccountStatus.Active,
        long authGeneration = 1,
        bool autoSaveMemory = true,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var ensureTenant = conn.CreateCommand();
            ensureTenant.Transaction = tx;
            ensureTenant.CommandText = """
                INSERT OR IGNORE INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES ($tid, 0, 1, $now)
                """;
            ensureTenant.Parameters.AddWithValue("$tid", tenantId);
            ensureTenant.Parameters.AddWithValue("$now", FormatUtc(now));
            await ensureTenant.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO accounts (tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc)
                VALUES ($tid, $aid, $status, $gen, $autoSave, $now)
                ON CONFLICT(tenant_id, account_id) DO UPDATE SET
                    status = excluded.status,
                    auth_generation = excluded.auth_generation,
                    auto_save_memory = excluded.auto_save_memory,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$status", FormatAccountStatus(status));
            cmd.Parameters.AddWithValue("$gen", authGeneration);
            cmd.Parameters.AddWithValue("$autoSave", autoSaveMemory ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return (await ReadAccountByConnAsync(conn, tenantId, accountId, ct).ConfigureAwait(false))!;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<AccountRecord> SetAccountAutoSaveMemoryAsync(
        string tenantId,
        string accountId,
        bool autoSaveEnabled,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE accounts
                SET auto_save_memory = $autoSave, updated_at_utc = $now
                WHERE tenant_id = $tid AND account_id = $aid
                """;
            cmd.Parameters.AddWithValue("$autoSave", autoSaveEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            var changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (changed == 0)
                throw new AgentCoreException("ACCOUNT_NOT_FOUND", "账号不存在。");

            return (await ReadAccountByConnAsync(conn, tenantId, accountId, ct).ConfigureAwait(false))!;
        }
        finally
        {
            writeGate.Release();
        }
    }

    /// <summary>
    /// R-9 §2, D-90 Q1: Reads the current state, applies <see cref="WorkerLifecyclePolicy.StepAccount"/> and stores the
    /// result in one write transaction, so a transition is never computed from a state another one already replaced.
    /// </summary>
    public async Task<WorkerAccountTransition?> TransitionAccountAsync(
        string tenantId,
        string accountId,
        WorkerLifecycleAction action,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var previous = await ReadAccountByConnAsync(conn, tenantId, accountId, ct, tx).ConfigureAwait(false);
            if (previous is null)
                return null;

            var next = WorkerLifecyclePolicy.StepAccount(
                new WorkerAccountRecord(previous.Status, previous.AuthGeneration, previous.DataRetained), action);
            var now = clock.GetUtcNow();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE accounts
                    SET status = $status, auth_generation = $gen, data_retained = $retained, updated_at_utc = $now
                    WHERE tenant_id = $tid AND account_id = $aid
                    """;
                cmd.Parameters.AddWithValue("$status", FormatAccountStatus(next.Status));
                cmd.Parameters.AddWithValue("$gen", next.AuthGen);
                cmd.Parameters.AddWithValue("$retained", next.DataRetained ? 1 : 0);
                cmd.Parameters.AddWithValue("$now", FormatUtc(now));
                cmd.Parameters.AddWithValue("$tid", tenantId);
                cmd.Parameters.AddWithValue("$aid", accountId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new WorkerAccountTransition(previous, previous with
            {
                Status = next.Status,
                AuthGeneration = next.AuthGen,
                DataRetained = next.DataRetained,
                UpdatedAtUtc = now
            });
        }
        finally
        {
            writeGate.Release();
        }
    }

    /// <summary>
    /// R-9: accounts whose state was stored but whose cleanup may not have finished (the process stopped in between):
    /// suspended ones, and offboarded ones without the audit entry that ends a purge.
    /// </summary>
    public async Task<IReadOnlyList<AccountRecord>> ListAccountsWithUnfinishedTransitionAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc, data_retained
            FROM accounts a
            WHERE status = $suspended
               OR (status = $offboarded AND NOT EXISTS (
                    SELECT 1 FROM audit_logs l
                    WHERE l.tenant_id = a.tenant_id AND l.action = 'account.offboard' AND l.target_ref = 'account:' || a.account_id))
            ORDER BY tenant_id, account_id
            """;
        cmd.Parameters.AddWithValue("$suspended", FormatAccountStatus(WorkerAccountStatus.Suspended));
        cmd.Parameters.AddWithValue("$offboarded", FormatAccountStatus(WorkerAccountStatus.Offboarded));
        var list = new List<AccountRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadAccount(reader));
        return list;
    }

    public async Task<WorkerSessionRecord> CreateSessionAsync(WorkerSessionRecord session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, session.TenantId, session.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sessions (
                    session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                    watermark_level, incognito, revision, archived, draft_text, draft_version,
                    draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc)
                VALUES (
                    $sid, $tid, $cid, $aid, $pid, $title,
                    $wm, $incog, $rev, $arch, $draft, $dver,
                    $datts, $parent, $fseq, $created, $updated)
                """;
            cmd.Parameters.AddWithValue("$sid", session.SessionId);
            cmd.Parameters.AddWithValue("$tid", session.TenantId);
            cmd.Parameters.AddWithValue("$cid", session.OriginClientAppId);
            cmd.Parameters.AddWithValue("$aid", session.AccountId);
            cmd.Parameters.AddWithValue("$pid", session.ProfileId);
            cmd.Parameters.AddWithValue("$title", session.Title);
            cmd.Parameters.AddWithValue("$wm", (int)session.WatermarkLevel);
            cmd.Parameters.AddWithValue("$incog", session.Incognito ? 1 : 0);
            cmd.Parameters.AddWithValue("$rev", session.Revision);
            cmd.Parameters.AddWithValue("$arch", session.Archived ? 1 : 0);
            cmd.Parameters.AddWithValue("$draft", session.DraftText);
            cmd.Parameters.AddWithValue("$dver", session.DraftVersion);
            cmd.Parameters.AddWithValue("$datts", JsonSerializer.Serialize(session.DraftAttachmentIds, CoreDigest.Json));
            cmd.Parameters.AddWithValue("$parent", (object?)session.ParentSessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fseq", (object?)session.ForkedThroughSeq ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatUtc(session.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(session.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return session;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerSessionRecord?> GetSessionByIdAsync(string sessionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadSessionByConnAsync(conn, sessionId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkerSessionRecord>> ListSessionsForAccountAsync(
        string tenantId,
        string accountId,
        string? originClientAppId = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (originClientAppId is null)
        {
            cmd.CommandText = """
                SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                       watermark_level, incognito, revision, archived, draft_text, draft_version,
                       draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc
                FROM sessions
                WHERE tenant_id = $tid AND account_id = $aid
                ORDER BY updated_at_utc DESC, session_id ASC
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                       watermark_level, incognito, revision, archived, draft_text, draft_version,
                       draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc
                FROM sessions
                WHERE tenant_id = $tid AND account_id = $aid AND origin_client_app_id = $cid
                ORDER BY updated_at_utc DESC, session_id ASC
                """;
            cmd.Parameters.AddWithValue("$cid", originClientAppId);
        }
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);

        var list = new List<WorkerSessionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task<IReadOnlyList<WorkerSessionRecord>> SearchSessionsForAccountAsync(
        string tenantId,
        string accountId,
        string query,
        string? originClientAppId = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var needle = (query ?? string.Empty).Trim();
        if (needle.Length == 0)
            return await ListSessionsForAccountAsync(tenantId, accountId, originClientAppId, ct).ConfigureAwait(false);

        var escaped = needle.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        var pattern = $"%{escaped}%";

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var clientClause = originClientAppId is null ? string.Empty : "AND s.origin_client_app_id = $cid";
        cmd.CommandText = $"""
            SELECT s.session_id, s.tenant_id, s.origin_client_app_id, s.account_id, s.profile_id, s.title,
                   s.watermark_level, s.incognito, s.revision, s.archived, s.draft_text, s.draft_version,
                   s.draft_attachments_json, s.parent_session_id, s.forked_through_seq, s.created_at_utc, s.updated_at_utc
            FROM sessions s
            WHERE s.tenant_id = $tid AND s.account_id = $aid {clientClause}
              AND (
                  s.title LIKE $pat ESCAPE '\'
                  OR s.draft_text LIKE $pat ESCAPE '\'
                  OR EXISTS (
                      SELECT 1 FROM session_entries e
                      WHERE e.session_id = s.session_id AND e.content LIKE $pat ESCAPE '\'
                  )
              )
            ORDER BY s.updated_at_utc DESC, s.session_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$pat", pattern);
        if (originClientAppId is not null)
            cmd.Parameters.AddWithValue("$cid", originClientAppId);

        var list = new List<WorkerSessionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task<WorkerSessionRecord> SaveDraftAsync(
        string sessionId,
        long? expectedDraftVersion,
        string draftText,
        IReadOnlyList<string>? attachmentIds = null,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var existing = await ReadSessionByConnAsync(conn, sessionId, ct, tx).ConfigureAwait(false)
                ?? throw new AgentCoreException("NO_SESSION", "会话不存在。");
            if (existing.Archived)
                throw new AgentCoreException("READ_ONLY", "已归档会话禁止修改草稿。");
            if (expectedDraftVersion.HasValue && expectedDraftVersion.Value != existing.DraftVersion)
                throw new AgentCoreException("STALE_DRAFT_VERSION", $"草稿版本冲突（期望 {expectedDraftVersion.Value}，当前 {existing.DraftVersion}）。");

            var now = clock.GetUtcNow();
            var nextDraftVersion = existing.DraftVersion + 1;
            var nextAttachments = attachmentIds is not null ? [..attachmentIds] : existing.DraftAttachmentIds;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE sessions
                SET draft_text = $draft,
                    draft_version = $dver,
                    draft_attachments_json = $datts,
                    updated_at_utc = $now
                WHERE session_id = $sid
                """;
            cmd.Parameters.AddWithValue("$draft", draftText ?? string.Empty);
            cmd.Parameters.AddWithValue("$dver", nextDraftVersion);
            cmd.Parameters.AddWithValue("$datts", JsonSerializer.Serialize(nextAttachments, CoreDigest.Json));
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return existing with
            {
                DraftText = draftText ?? string.Empty,
                DraftVersion = nextDraftVersion,
                DraftAttachmentIds = nextAttachments,
                UpdatedAtUtc = now
            };
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerSessionRecord> ArchiveSessionAsync(string sessionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions
                SET archived = 1, revision = revision + 1, updated_at_utc = $now
                WHERE session_id = $sid
                """;
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            var rows = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (rows == 0)
                throw new AgentCoreException("NO_SESSION", "会话不存在。");

            return (await ReadSessionByConnAsync(conn, sessionId, ct).ConfigureAwait(false))!;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerSessionRecord> RaiseSessionWatermarkAsync(
        string sessionId,
        SensitivityLevel minimumLevel,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var existing = await ReadSessionByConnAsync(conn, sessionId, ct, tx).ConfigureAwait(false)
                ?? throw new AgentCoreException("NO_SESSION", "会话不存在。");
            var nextLevel = WorkerTaintPolicy.SessionIngest(existing.WatermarkLevel, minimumLevel);
            if (nextLevel == existing.WatermarkLevel)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return existing;
            }

            var now = clock.GetUtcNow();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE sessions
                SET watermark_level = $wm, updated_at_utc = $now
                WHERE session_id = $sid
                """;
            cmd.Parameters.AddWithValue("$wm", (int)nextLevel);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return existing with { WatermarkLevel = nextLevel, UpdatedAtUtc = now };
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerSessionRecord> ForkSessionAsync(
        string sourceSessionId,
        string targetSessionId,
        string? title,
        long? throughSeq,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var source = await ReadSessionByConnAsync(conn, sourceSessionId, ct, tx).ConfigureAwait(false)
                ?? throw new AgentCoreException("NO_SESSION", "源会话不存在。");
            await EnsureAccountAcceptsWritesAsync(conn, tx, source.TenantId, source.AccountId, ct).ConfigureAwait(false);
            var sourceEntries = await ReadEntriesByConnAsync(conn, sourceSessionId, 0, ct, tx).ConfigureAwait(false);
            var maxSeq = sourceEntries.Count == 0 ? 0 : sourceEntries[^1].Seq;
            var effectiveThroughSeq = throughSeq ?? maxSeq;
            if (effectiveThroughSeq < 0 || effectiveThroughSeq > maxSeq)
                throw new AgentCoreException("BAD_FORK_SEQ", $"分叉序号 {effectiveThroughSeq} 超出源会话范围 0..{maxSeq}。");

            // R-7 §3: Forked session inherits parent session sensitivity watermark verbatim.
            var inheritedWatermark = WorkerTaintPolicy.ForkLevel(source.WatermarkLevel);
            var now = clock.GetUtcNow();
            var forked = new WorkerSessionRecord(
                SessionId: targetSessionId,
                TenantId: source.TenantId,
                OriginClientAppId: source.OriginClientAppId,
                AccountId: source.AccountId,
                ProfileId: source.ProfileId,
                Title: string.IsNullOrWhiteSpace(title) ? $"{source.Title} (fork)".Trim() : title,
                WatermarkLevel: inheritedWatermark,
                Incognito: source.Incognito,
                Revision: 1,
                Archived: false,
                DraftText: string.Empty,
                DraftVersion: 0,
                DraftAttachmentIds: [],
                ParentSessionId: sourceSessionId,
                ForkedThroughSeq: effectiveThroughSeq,
                CreatedAtUtc: now,
                UpdatedAtUtc: now);

            await using (var insertSession = conn.CreateCommand())
            {
                insertSession.Transaction = tx;
                insertSession.CommandText = """
                    INSERT INTO sessions (
                        session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                        watermark_level, incognito, revision, archived, draft_text, draft_version,
                        draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc)
                    VALUES (
                        $sid, $tid, $cid, $aid, $pid, $title,
                        $wm, $incog, $rev, $arch, $draft, $dver,
                        $datts, $parent, $fseq, $created, $updated)
                    """;
                insertSession.Parameters.AddWithValue("$sid", forked.SessionId);
                insertSession.Parameters.AddWithValue("$tid", forked.TenantId);
                insertSession.Parameters.AddWithValue("$cid", forked.OriginClientAppId);
                insertSession.Parameters.AddWithValue("$aid", forked.AccountId);
                insertSession.Parameters.AddWithValue("$pid", forked.ProfileId);
                insertSession.Parameters.AddWithValue("$title", forked.Title);
                insertSession.Parameters.AddWithValue("$wm", (int)forked.WatermarkLevel);
                insertSession.Parameters.AddWithValue("$incog", forked.Incognito ? 1 : 0);
                insertSession.Parameters.AddWithValue("$rev", forked.Revision);
                insertSession.Parameters.AddWithValue("$arch", 0);
                insertSession.Parameters.AddWithValue("$draft", string.Empty);
                insertSession.Parameters.AddWithValue("$dver", 0);
                insertSession.Parameters.AddWithValue("$datts", "[]");
                insertSession.Parameters.AddWithValue("$parent", sourceSessionId);
                insertSession.Parameters.AddWithValue("$fseq", effectiveThroughSeq);
                insertSession.Parameters.AddWithValue("$created", FormatUtc(now));
                insertSession.Parameters.AddWithValue("$updated", FormatUtc(now));
                await insertSession.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var prevHash = SessionHashChain.GenesisHash;
            foreach (var entry in sourceEntries.Where(e => e.Seq <= effectiveThroughSeq))
            {
                var rehashed = SessionHashChain.ComputeEntryHash(
                    targetSessionId,
                    entry.Seq,
                    prevHash,
                    entry.Kind,
                    entry.PayloadJson,
                    entry.RequestId,
                    entry.TaskId);

                await using var insertEntry = conn.CreateCommand();
                insertEntry.Transaction = tx;
                insertEntry.CommandText = """
                    INSERT INTO session_entries (
                        session_id, seq, role, kind, content, payload_json,
                        request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc)
                    VALUES (
                        $sid, $seq, $role, $kind, $content, $payload,
                        $reqId, $reqFp, $taskId, $prevHash, $entryHash, $meta, $created)
                    """;
                insertEntry.Parameters.AddWithValue("$sid", targetSessionId);
                insertEntry.Parameters.AddWithValue("$seq", entry.Seq);
                insertEntry.Parameters.AddWithValue("$role", entry.Role);
                insertEntry.Parameters.AddWithValue("$kind", entry.Kind);
                insertEntry.Parameters.AddWithValue("$content", entry.Content);
                insertEntry.Parameters.AddWithValue("$payload", entry.PayloadJson);
                insertEntry.Parameters.AddWithValue("$reqId", (object?)entry.RequestId ?? DBNull.Value);
                insertEntry.Parameters.AddWithValue("$reqFp", (object?)entry.RequestFingerprint ?? DBNull.Value);
                insertEntry.Parameters.AddWithValue("$taskId", (object?)entry.TaskId ?? DBNull.Value);
                insertEntry.Parameters.AddWithValue("$prevHash", prevHash);
                insertEntry.Parameters.AddWithValue("$entryHash", rehashed);
                insertEntry.Parameters.AddWithValue("$meta", (object?)entry.MetadataJson ?? DBNull.Value);
                insertEntry.Parameters.AddWithValue("$created", FormatUtc(entry.CreatedAtUtc));
                await insertEntry.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                prevHash = rehashed;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return forked;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkerSessionEntryRecord>> GetEntriesAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadEntriesByConnAsync(conn, sessionId, afterSeq, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkerSessionEntryRecord>>> GetEntriesForSessionsAsync(
        IReadOnlyList<string> sessionIds,
        CancellationToken ct = default)
    {
        var map = new Dictionary<string, IReadOnlyList<WorkerSessionEntryRecord>>(StringComparer.Ordinal);
        if (sessionIds is null || sessionIds.Count == 0)
            return map;

        var unique = sessionIds.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
        if (unique.Length == 0)
            return map;

        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

        var buckets = new Dictionary<string, List<WorkerSessionEntryRecord>>(unique.Length, StringComparer.Ordinal);
        foreach (var sid in unique)
            buckets[sid] = [];

        const int chunkSize = 200;
        for (var offset = 0; offset < unique.Length; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, unique.Length - offset);
            await using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var p = $"$sid{i}";
                paramNames.Add(p);
                cmd.Parameters.AddWithValue(p, unique[offset + i]);
            }

            cmd.CommandText = $"""
                SELECT session_id, seq, role, kind, content, payload_json,
                       request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
                FROM session_entries
                WHERE session_id IN ({string.Join(", ", paramNames)})
                ORDER BY session_id ASC, seq ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var entry = ReadEntry(reader);
                if (buckets.TryGetValue(entry.SessionId, out var list))
                    list.Add(entry);
            }
        }

        foreach (var (sid, list) in buckets)
            map[sid] = list;
        return map;
    }

    public async Task<WorkerSessionEntryRecord?> GetEntryBySeqAsync(
        string sessionId,
        long seq,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, seq, role, kind, content, payload_json,
                   request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
            FROM session_entries
            WHERE session_id = $sid AND seq = $seq
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$seq", seq);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task<WorkerEntryAppendResult> AppendEntryAsync(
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
        CancellationToken ct = default)
    {
        var result = await CommitEntriesAsync(
            sessionId,
            expectedRevision,
            [new WorkerEntryDraft(role, kind, content, payloadJson, requestId, requestFingerprint, taskId, metadataJson)],
            raiseWatermark,
            receipt: null,
            newReceipt: false,
            ct).ConfigureAwait(false);
        return new WorkerEntryAppendResult(
            result.Committed,
            result.FailureCode == "STALE_REVISION",
            result.Entries.Count == 0 ? null : result.Entries[^1],
            result.CurrentSeq,
            result.CurrentHeadHash,
            result.CurrentRevision,
            result.CurrentWatermark,
            result.FailureCode);
    }

    /// <inheritdoc />
    public Task<WorkerTurnCommitResult> CommitTurnAsync(
        string sessionId,
        long? expectedRevision,
        IReadOnlyList<WorkerEntryDraft> entries,
        SensitivityLevel? raiseWatermark,
        Func<IReadOnlyList<WorkerSessionEntryRecord>, WorkerRequestReceiptRecord> receipt,
        bool newReceipt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return CommitEntriesAsync(sessionId, expectedRevision, entries, raiseWatermark, receipt, newReceipt, ct);
    }

    // Entries, session head and (for a turn) its receipt are committed together or not at all (R-2 §1).
    private async Task<WorkerTurnCommitResult> CommitEntriesAsync(
        string sessionId,
        long? expectedRevision,
        IReadOnlyList<WorkerEntryDraft> drafts,
        SensitivityLevel? raiseWatermark,
        Func<IReadOnlyList<WorkerSessionEntryRecord>, WorkerRequestReceiptRecord>? receipt,
        bool newReceipt,
        CancellationToken ct,
        CompactionInput? compaction = null)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var session = await ReadSessionByConnAsync(conn, sessionId, ct, tx).ConfigureAwait(false);
            if (session is null)
                return new WorkerTurnCommitResult(false, [], 0, SessionHashChain.GenesisHash, 0, SensitivityLevel.Public, "NO_SESSION");

            long lastSeq = 0;
            string prevHash = SessionHashChain.GenesisHash;
            await using (var headCmd = conn.CreateCommand())
            {
                headCmd.Transaction = tx;
                headCmd.CommandText = """
                    SELECT seq, entry_hash FROM session_entries
                    WHERE session_id = $sid
                    ORDER BY seq DESC
                    LIMIT 1
                    """;
                headCmd.Parameters.AddWithValue("$sid", sessionId);
                await using var r = await headCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    lastSeq = r.GetInt64(0);
                    prevHash = r.GetString(1);
                }
            }

            if (expectedRevision.HasValue && expectedRevision.Value != session.Revision)
                return new WorkerTurnCommitResult(false, [], lastSeq, prevHash, session.Revision, session.WatermarkLevel, "STALE_REVISION");

            if (compaction is { } input)
            {
                var account = await ReadAccountByConnAsync(conn, session.TenantId, session.AccountId, ct, tx).ConfigureAwait(false);
                if (account is not { Status: WorkerAccountStatus.Active } || account.AuthGeneration != input.Generation ||
                    session.Archived || input.ThroughSeq != lastSeq || session.TenantId != input.Expected.TenantId ||
                    session.OriginClientAppId != input.Expected.OriginClientAppId || session.AccountId != input.Expected.AccountId ||
                    session.Incognito != input.Expected.Incognito)
                    return new WorkerTurnCommitResult(false, [], lastSeq, prevHash, session.Revision, session.WatermarkLevel, "COMPACTION_CONFLICT");
            }

            var now = clock.GetUtcNow();
            var committed = new List<WorkerSessionEntryRecord>(drafts.Count);
            foreach (var draft in drafts)
            {
                var seq = lastSeq + 1;
                var entryHash = SessionHashChain.ComputeEntryHash(
                    sessionId, seq, prevHash, draft.Kind, draft.PayloadJson, draft.RequestId, draft.TaskId);
                var entry = new WorkerSessionEntryRecord(
                    SessionId: sessionId,
                    Seq: seq,
                    Role: draft.Role,
                    Kind: draft.Kind,
                    Content: draft.Content,
                    PayloadJson: draft.PayloadJson,
                    RequestId: draft.RequestId,
                    RequestFingerprint: draft.RequestFingerprint,
                    TaskId: draft.TaskId,
                    PrevHash: prevHash,
                    EntryHash: entryHash,
                    MetadataJson: draft.MetadataJson,
                    CreatedAtUtc: now);
                await InsertEntryAsync(conn, tx, entry, ct).ConfigureAwait(false);
                committed.Add(entry);
                lastSeq = seq;
                prevHash = entryHash;
            }

            var nextWatermark = raiseWatermark.HasValue
                ? WorkerTaintPolicy.SessionIngest(session.WatermarkLevel, raiseWatermark.Value)
                : session.WatermarkLevel;
            var nextRevision = session.Revision + drafts.Count;
            await using (var updateCmd = conn.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE sessions
                    SET revision = $rev, watermark_level = $wm, updated_at_utc = $now
                    WHERE session_id = $sid
                    """;
                updateCmd.Parameters.AddWithValue("$rev", nextRevision);
                updateCmd.Parameters.AddWithValue("$wm", (int)nextWatermark);
                updateCmd.Parameters.AddWithValue("$now", FormatUtc(now));
                updateCmd.Parameters.AddWithValue("$sid", sessionId);
                await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (compaction is not null && !session.Incognito)
                await WriteActiveWorkAsync(conn, tx, session, compaction, nextWatermark, now, ct).ConfigureAwait(false);
            if (receipt is not null)
                await WriteReceiptAsync(conn, tx, receipt(committed), newReceipt, ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new WorkerTurnCommitResult(true, committed, lastSeq, prevHash, nextRevision, nextWatermark);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static async Task InsertEntryAsync(SqliteConnection conn, SqliteTransaction tx, WorkerSessionEntryRecord entry, CancellationToken ct)
    {
        await using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText = """
            INSERT INTO session_entries (
                session_id, seq, role, kind, content, payload_json,
                request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc)
            VALUES (
                $sid, $seq, $role, $kind, $content, $payload,
                $reqId, $reqFp, $taskId, $prevHash, $entryHash, $meta, $created)
            """;
        insertCmd.Parameters.AddWithValue("$sid", entry.SessionId);
        insertCmd.Parameters.AddWithValue("$seq", entry.Seq);
        insertCmd.Parameters.AddWithValue("$role", entry.Role);
        insertCmd.Parameters.AddWithValue("$kind", entry.Kind);
        insertCmd.Parameters.AddWithValue("$content", entry.Content);
        insertCmd.Parameters.AddWithValue("$payload", entry.PayloadJson);
        insertCmd.Parameters.AddWithValue("$reqId", (object?)entry.RequestId ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$reqFp", (object?)entry.RequestFingerprint ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$taskId", (object?)entry.TaskId ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$prevHash", entry.PrevHash);
        insertCmd.Parameters.AddWithValue("$entryHash", entry.EntryHash);
        insertCmd.Parameters.AddWithValue("$meta", (object?)entry.MetadataJson ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$created", FormatUtc(entry.CreatedAtUtc));
        await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task VerifySessionHashChainAsync(string sessionId, CancellationToken ct = default)
    {
        var entries = await GetEntriesAsync(sessionId, afterSeq: 0, ct).ConfigureAwait(false);
        var mapped = entries.Select(e => new AgentSessionEntry(
            Seq: e.Seq,
            Timestamp: e.CreatedAtUtc,
            Kind: e.Kind,
            PayloadJson: e.PayloadJson,
            PrevHash: e.PrevHash,
            EntryHash: e.EntryHash,
            RequestId: e.RequestId,
            RequestFingerprint: e.RequestFingerprint,
            TaskId: e.TaskId)).ToArray();

        SessionHashChain.VerifyChain(sessionId, mapped);
    }

    public async Task<WorkerRequestReceiptRecord?> LookupRequestReceiptAsync(
        string sessionId,
        string requestId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, request_id, fingerprint, task_id, accepted_seq, status, result_json, created_at_utc
            FROM session_requests
            WHERE session_id = $sid AND request_id = $reqId
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$reqId", requestId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;

        return ReadReceipt(reader);
    }

    public async Task<WorkerRequestReceiptRecord> UpsertRequestReceiptAsync(
        WorkerRequestReceiptRecord receipt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await WriteReceiptAsync(conn, null, receipt, newReceipt: false, ct).ConfigureAwait(false);
            return receipt;
        }
        finally
        {
            writeGate.Release();
        }
    }

    // A new request must not replace an existing receipt: the primary key makes that insert, and its transaction, fail.
    private static async Task WriteReceiptAsync(
        SqliteConnection conn, SqliteTransaction? tx, WorkerRequestReceiptRecord receipt, bool newReceipt, CancellationToken ct)
    {
        const string insert = """
            INSERT INTO session_requests (
                session_id, request_id, fingerprint, task_id, accepted_seq, status, result_json, created_at_utc)
            VALUES ($sid, $reqId, $fp, $taskId, $aseq, $status, $res, $created)
            """;
        const string upsert = insert + """

            ON CONFLICT(session_id, request_id) DO UPDATE SET
                status = excluded.status,
                result_json = excluded.result_json
            """;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = newReceipt ? insert : upsert;
        cmd.Parameters.AddWithValue("$sid", receipt.SessionId);
        cmd.Parameters.AddWithValue("$reqId", receipt.RequestId);
        cmd.Parameters.AddWithValue("$fp", receipt.Fingerprint);
        cmd.Parameters.AddWithValue("$taskId", receipt.TaskId);
        cmd.Parameters.AddWithValue("$aseq", receipt.AcceptedSeq);
        cmd.Parameters.AddWithValue("$status", receipt.Status);
        cmd.Parameters.AddWithValue("$res", (object?)receipt.ResultJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", FormatUtc(receipt.CreatedAtUtc));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WorkerRequestReceiptRecord>> ListRunningRequestReceiptsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, request_id, fingerprint, task_id, accepted_seq, status, result_json, created_at_utc
            FROM session_requests
            WHERE status = 'running'
            ORDER BY created_at_utc, session_id
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<WorkerRequestReceiptRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadReceipt(reader));
        return list;
    }

    private static WorkerRequestReceiptRecord ReadReceipt(SqliteDataReader reader) =>
        new(
            SessionId: reader.GetString(0),
            RequestId: reader.GetString(1),
            Fingerprint: reader.GetString(2),
            TaskId: reader.GetString(3),
            AcceptedSeq: reader.GetInt64(4),
            Status: reader.GetString(5),
            ResultJson: reader.IsDBNull(6) ? null : reader.GetString(6),
            CreatedAtUtc: ParseUtc(reader.GetString(7)));

    public async Task<WorkerAttachmentRecord> PutAttachmentAsync(
        WorkerAttachmentRecord attachment,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO attachments (
                    attachment_id, session_id, tenant_id, origin_client_app_id, account_id,
                    file_name, content_type, content_bytes, sha256, sensitivity_level, erased, created_at_utc)
                VALUES (
                    $attId, $sid, $tid, $cid, $aid,
                    $name, $ctype, $bytes, $sha, $sens, $erased, $created)
                """;
            cmd.Parameters.AddWithValue("$attId", attachment.AttachmentId);
            cmd.Parameters.AddWithValue("$sid", attachment.SessionId);
            cmd.Parameters.AddWithValue("$tid", attachment.TenantId);
            cmd.Parameters.AddWithValue("$cid", attachment.OriginClientAppId);
            cmd.Parameters.AddWithValue("$aid", attachment.AccountId);
            cmd.Parameters.AddWithValue("$name", attachment.FileName);
            cmd.Parameters.AddWithValue("$ctype", attachment.ContentType);
            cmd.Parameters.AddWithValue("$bytes", attachment.ContentBytes);
            cmd.Parameters.AddWithValue("$sha", attachment.Sha256);
            cmd.Parameters.AddWithValue("$sens", (int)attachment.SensitivityLevel);
            cmd.Parameters.AddWithValue("$erased", attachment.Erased ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", FormatUtc(attachment.CreatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // R-7 §3: Attachment sensitivity monotonically elevates session watermark.
            await using var wmCmd = conn.CreateCommand();
            wmCmd.Transaction = tx;
            wmCmd.CommandText = """
                UPDATE sessions
                SET watermark_level = MAX(watermark_level, $sens), updated_at_utc = $now
                WHERE session_id = $sid
                """;
            wmCmd.Parameters.AddWithValue("$sens", (int)attachment.SensitivityLevel);
            wmCmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            wmCmd.Parameters.AddWithValue("$sid", attachment.SessionId);
            await wmCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return attachment;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerAttachmentRecord?> GetAttachmentByIdAsync(string attachmentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT attachment_id, session_id, tenant_id, origin_client_app_id, account_id,
                   file_name, content_type, content_bytes, sha256, sensitivity_level, erased, created_at_utc
            FROM attachments
            WHERE attachment_id = $attId
            """;
        cmd.Parameters.AddWithValue("$attId", attachmentId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAttachment(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerAttachmentRecord>> ListAttachmentsAsync(string sessionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT attachment_id, session_id, tenant_id, origin_client_app_id, account_id,
                   file_name, content_type, content_bytes, sha256, sensitivity_level, erased, created_at_utc
            FROM attachments
            WHERE session_id = $sid
            ORDER BY created_at_utc ASC, attachment_id ASC
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var list = new List<WorkerAttachmentRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadAttachment(reader));
        return list;
    }

    public async Task<bool> EraseAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE attachments
                SET content_bytes = X'', erased = 1
                WHERE attachment_id = $attId AND erased = 0
                """;
            cmd.Parameters.AddWithValue("$attId", attachmentId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerMemoryRecord> CreateMemoryAsync(WorkerMemoryRecord memory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, memory.TenantId, memory.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, content, content_sha256, pinned, pin_order,
                    source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                    time_zone_id, origin_anchors_json, status, superseded_by, consolidation_batch_id,
                    archived_at_utc, tokens_text, created_at_utc, updated_at_utc)
                VALUES (
                    $mid, $tid, $cid, $aid, 'global', '',
                    $cat, $content, $sha, $pin, $po,
                    $ssid, $sseq, $sens, $auto, $undone,
                    $tz, $anc, $status, $sup, $batch,
                    $arch, $tok, $created, $updated)
                """;
            cmd.Parameters.AddWithValue("$mid", memory.MemoryId);
            cmd.Parameters.AddWithValue("$tid", memory.TenantId);
            cmd.Parameters.AddWithValue("$cid", memory.ClientAppId);
            cmd.Parameters.AddWithValue("$aid", memory.AccountId);
            cmd.Parameters.AddWithValue("$cat", SqliteUnifiedMemoryPort.FormatCategory(memory.Category));
            cmd.Parameters.AddWithValue("$content", memory.Content);
            cmd.Parameters.AddWithValue("$sha", MemoryContentDigest.ComputeSha256(memory.Content));
            cmd.Parameters.AddWithValue("$pin", memory.Pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$po", memory.PinOrder);
            cmd.Parameters.AddWithValue("$ssid", (object?)memory.SourceSessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sseq", (object?)memory.SourceSeq ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sens", (int)memory.SensitivityLevel);
            cmd.Parameters.AddWithValue("$auto", memory.AutoSaved ? 1 : 0);
            cmd.Parameters.AddWithValue("$undone", memory.Undone ? 1 : 0);
            cmd.Parameters.AddWithValue("$tz", memory.TimeZoneId);
            cmd.Parameters.AddWithValue("$anc", (object?)memory.OriginAnchorsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", SqliteUnifiedMemoryPort.FormatStatus(memory.Status));
            cmd.Parameters.AddWithValue("$sup", (object?)memory.SupersededBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$batch", (object?)memory.ConsolidationBatchId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$arch", memory.ArchivedAtUtc.HasValue ? FormatUtc(memory.ArchivedAtUtc.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$tok", MemoryTokenizer.BuildTokensText(memory.Content));
            cmd.Parameters.AddWithValue("$created", FormatUtc(memory.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(memory.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return memory;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerMemoryRecord?> GetMemoryByIdAsync(string memoryId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT memory_id, tenant_id, client_app_id, account_id, content,
                   source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                   created_at_utc, updated_at_utc, category, pinned, pin_order,
                   time_zone_id, origin_anchors_json, status, superseded_by, consolidation_batch_id, archived_at_utc
            FROM memories
            WHERE memory_id = $mid AND undone = 0
            """;
        cmd.Parameters.AddWithValue("$mid", memoryId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMemory(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerMemoryRecord>> ListMemoriesAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT memory_id, tenant_id, client_app_id, account_id, content,
                   source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                   created_at_utc, updated_at_utc, category, pinned, pin_order,
                   time_zone_id, origin_anchors_json, status, superseded_by, consolidation_batch_id, archived_at_utc
            FROM memories
            WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid AND undone = 0 AND status = 'active'
            ORDER BY created_at_utc ASC, memory_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$cid", clientAppId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        var list = new List<WorkerMemoryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadMemory(reader));
        return list;
    }

    public async Task<WorkerMemoryRecord?> UpdateMemoryAsync(
        string memoryId,
        string newContent,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE memories
                SET content = $content, content_sha256 = $sha, tokens_text = $tok, updated_at_utc = $now
                WHERE memory_id = $mid AND undone = 0
                """;
            cmd.Parameters.AddWithValue("$content", newContent);
            cmd.Parameters.AddWithValue("$sha", MemoryContentDigest.ComputeSha256(newContent));
            cmd.Parameters.AddWithValue("$tok", MemoryTokenizer.BuildTokensText(newContent));
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$mid", memoryId);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                return null;

            await using var select = conn.CreateCommand();
            select.CommandText = """
                SELECT memory_id, tenant_id, client_app_id, account_id, content,
                       source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                       created_at_utc, updated_at_utc, category, pinned, pin_order,
                       time_zone_id, origin_anchors_json, status, superseded_by, consolidation_batch_id, archived_at_utc
                FROM memories WHERE memory_id = $mid
                """;
            select.Parameters.AddWithValue("$mid", memoryId);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMemory(reader) : null;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<bool> DeleteMemoryAsync(string memoryId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // R-3 §2 / R-7 §3 / D-90 Q4: One-click undo and delete physically delete the personal memory row AND its vectors.
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var vcmd = conn.CreateCommand())
            {
                vcmd.Transaction = tx;
                vcmd.CommandText = "DELETE FROM memory_vectors WHERE memory_id = $mid";
                vcmd.Parameters.AddWithValue("$mid", memoryId);
                await vcmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            int removed;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM memories WHERE memory_id = $mid";
                cmd.Parameters.AddWithValue("$mid", memoryId);
                removed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return removed > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerDecisionRecord> SaveDecisionAsync(WorkerDecisionRecord decision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var updatedAt = decision.UpdatedAtUtc ?? decision.CreatedAtUtc;
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO decisions (
                    decision_id, session_id, tenant_id, origin_client_app_id, account_id, auth_generation,
                    tool_name, target_ref, expected_version, payload_json, payload_sha256,
                    idempotency_key, status, late_result_json, created_at_utc, updated_at_utc)
                VALUES (
                    $did, $sid, $tid, $cid, $aid, $gen,
                    $tool, $tref, $ever, $payload, $sha,
                    $ikey, $status, $late, $created, $updated)
                """;
            cmd.Parameters.AddWithValue("$did", decision.DecisionId);
            cmd.Parameters.AddWithValue("$sid", decision.SessionId);
            cmd.Parameters.AddWithValue("$tid", decision.TenantId);
            cmd.Parameters.AddWithValue("$cid", decision.OriginClientAppId);
            cmd.Parameters.AddWithValue("$aid", decision.AccountId);
            cmd.Parameters.AddWithValue("$gen", decision.AuthGeneration);
            cmd.Parameters.AddWithValue("$tool", decision.ToolName);
            cmd.Parameters.AddWithValue("$tref", decision.TargetRef);
            cmd.Parameters.AddWithValue("$ever", (object?)decision.ExpectedVersion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$payload", decision.PayloadJson);
            cmd.Parameters.AddWithValue("$sha", decision.PayloadSha256);
            cmd.Parameters.AddWithValue("$ikey", decision.IdempotencyKey);
            cmd.Parameters.AddWithValue("$status", decision.Status);
            cmd.Parameters.AddWithValue("$late", (object?)decision.LateResultJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatUtc(decision.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(updatedAt));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return decision with { UpdatedAtUtc = updatedAt };
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerDecisionRecord?> GetDecisionByIdAsync(string decisionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                   tool_name, target_ref, expected_version, payload_json, payload_sha256,
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc
            FROM decisions
            WHERE decision_id = $did
            """;
        cmd.Parameters.AddWithValue("$did", decisionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDecision(reader) : null;
    }

    public async Task<bool> UpdateDecisionStatusAsync(string decisionId, string status, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE decisions SET status = $status, updated_at_utc = $now WHERE decision_id = $did";
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$did", decisionId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task AppendAuditLogAsync(WorkerAuditLogRecord audit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO audit_logs (
                    audit_id, tenant_id, actor_kind, actor_id, action, target_ref, outcome, details_json, created_at_utc)
                VALUES ($id, $tid, $akind, $aid, $action, $tref, $outcome, $details, $created)
                """;
            cmd.Parameters.AddWithValue("$id", audit.AuditId);
            cmd.Parameters.AddWithValue("$tid", audit.TenantId);
            cmd.Parameters.AddWithValue("$akind", audit.ActorKind);
            cmd.Parameters.AddWithValue("$aid", audit.ActorId);
            cmd.Parameters.AddWithValue("$action", audit.Action);
            cmd.Parameters.AddWithValue("$tref", audit.TargetRef);
            cmd.Parameters.AddWithValue("$outcome", audit.Outcome);
            cmd.Parameters.AddWithValue("$details", audit.DetailsJson);
            cmd.Parameters.AddWithValue("$created", FormatUtc(audit.CreatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkerAuditLogRecord>> ListAuditLogsAsync(
        string tenantId,
        int limit = 100,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var clamped = Math.Clamp(limit, 1, 500);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT audit_id, tenant_id, actor_kind, actor_id, action, target_ref, outcome, details_json, created_at_utc
            FROM audit_logs
            WHERE tenant_id = $tid
            ORDER BY created_at_utc DESC, audit_id DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$lim", clamped);
        var list = new List<WorkerAuditLogRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new WorkerAuditLogRecord(
                AuditId: reader.GetString(0),
                TenantId: reader.GetString(1),
                ActorKind: reader.GetString(2),
                ActorId: reader.GetString(3),
                Action: reader.GetString(4),
                TargetRef: reader.GetString(5),
                Outcome: reader.GetString(6),
                DetailsJson: reader.GetString(7),
                CreatedAtUtc: ParseUtc(reader.GetString(8))));
        }
        return list;
    }

    public async Task<(long Revision, string? SettingsJson)> GetProviderSettingsAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT revision, settings_json FROM provider_settings WHERE tenant_id = $tid";
        cmd.Parameters.AddWithValue("$tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return (0, null);
        return (reader.GetInt64(0), reader.GetString(1));
    }

    public async Task<long> SaveProviderSettingsAsync(
        string tenantId,
        long expectedRevision,
        string settingsJson,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            long currentRev = 0;
            await using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT revision FROM provider_settings WHERE tenant_id = $tid";
                check.Parameters.AddWithValue("$tid", tenantId);
                var scalar = await check.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (scalar is long rev)
                    currentRev = rev;
            }

            if (currentRev != expectedRevision)
                throw new AgentCoreException("STALE_REVISION", $"提供方配置修订冲突（期望 {expectedRevision}，当前 {currentRev}）。");

            var nextRev = currentRev + 1;
            var now = clock.GetUtcNow();
            await using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO provider_settings (tenant_id, revision, settings_json, updated_at_utc)
                    VALUES ($tid, $rev, $json, $now)
                    ON CONFLICT(tenant_id) DO UPDATE SET
                        revision = excluded.revision,
                        settings_json = excluded.settings_json,
                        updated_at_utc = excluded.updated_at_utc
                    """;
                upsert.Parameters.AddWithValue("$tid", tenantId);
                upsert.Parameters.AddWithValue("$rev", nextRev);
                upsert.Parameters.AddWithValue("$json", settingsJson);
                upsert.Parameters.AddWithValue("$now", FormatUtc(now));
                await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return nextRev;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public void Dispose()
    {
        using (var conn = new SqliteConnection(connectionString))
            SqliteConnection.ClearPool(conn);
        writeGate.Dispose();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = await OpenConnectionCoreAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task CheckpointTruncateAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionCoreAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task<TenantRecord?> ReadTenantByConnAsync(
        SqliteConnection conn,
        string tenantId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, cross_client_session_read, config_revision, updated_at_utc, personal_mcp_enabled
            FROM tenants WHERE tenant_id = $tid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTenant(reader) : null;
    }

    internal const string AccountInactiveCode = "ACCOUNT_INACTIVE";

    /// <summary>
    /// R-9: a write that was authorized before a suspension or purge must not land after it. Runs inside the write's own
    /// transaction. The `_tenant` scope has no account row and is not subject to this check.
    /// </summary>
    private static async Task EnsureAccountAcceptsWritesAsync(
        SqliteConnection conn, SqliteTransaction tx, string tenantId, string accountId, CancellationToken ct)
    {
        if (await ReadAccountByConnAsync(conn, tenantId, accountId, ct, tx).ConfigureAwait(false) is { Status: not WorkerAccountStatus.Active })
            throw new AgentCoreException(AccountInactiveCode, "账号已停用或离职，本次没有保存（R-9）。");
    }

    private static async Task<AccountRecord?> ReadAccountByConnAsync(
        SqliteConnection conn,
        string tenantId,
        string accountId,
        CancellationToken ct,
        SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc, data_retained
            FROM accounts WHERE tenant_id = $tid AND account_id = $aid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    private static async Task<WorkerSessionRecord?> ReadSessionByConnAsync(
        SqliteConnection conn,
        string sessionId,
        CancellationToken ct,
        SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                   watermark_level, incognito, revision, archived, draft_text, draft_version,
                   draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc
            FROM sessions WHERE session_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private static async Task<IReadOnlyList<WorkerSessionEntryRecord>> ReadEntriesByConnAsync(
        SqliteConnection conn,
        string sessionId,
        long afterSeq,
        CancellationToken ct,
        SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, seq, role, kind, content, payload_json,
                   request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
            FROM session_entries
            WHERE session_id = $sid AND seq > $afterSeq
            ORDER BY seq ASC
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$afterSeq", afterSeq);
        var list = new List<WorkerSessionEntryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadEntry(reader));
        return list;
    }

    private static TenantRecord ReadTenant(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            CrossClientSessionRead: reader.GetInt64(1) != 0,
            ConfigRevision: reader.GetInt64(2),
            UpdatedAtUtc: ParseUtc(reader.GetString(3)),
            PersonalMcpEnabled: reader.GetInt64(4) != 0);

    private static AccountRecord ReadAccount(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            AccountId: reader.GetString(1),
            Status: ParseAccountStatus(reader.GetString(2)),
            AuthGeneration: reader.GetInt64(3),
            AutoSaveMemory: reader.GetInt64(4) != 0,
            UpdatedAtUtc: ParseUtc(reader.GetString(5)),
            DataRetained: reader.GetInt64(6) != 0);

    private static WorkerSessionRecord ReadSession(SqliteDataReader reader)
    {
        var attJson = reader.GetString(12);
        var atts = JsonSerializer.Deserialize<string[]>(attJson, CoreDigest.Json) ?? [];
        return new WorkerSessionRecord(
            SessionId: reader.GetString(0),
            TenantId: reader.GetString(1),
            OriginClientAppId: reader.GetString(2),
            AccountId: reader.GetString(3),
            ProfileId: reader.GetString(4),
            Title: reader.GetString(5),
            WatermarkLevel: (SensitivityLevel)reader.GetInt32(6),
            Incognito: reader.GetInt64(7) != 0,
            Revision: reader.GetInt64(8),
            Archived: reader.GetInt64(9) != 0,
            DraftText: reader.GetString(10),
            DraftVersion: reader.GetInt64(11),
            DraftAttachmentIds: atts,
            ParentSessionId: reader.IsDBNull(13) ? null : reader.GetString(13),
            ForkedThroughSeq: reader.IsDBNull(14) ? null : reader.GetInt64(14),
            CreatedAtUtc: ParseUtc(reader.GetString(15)),
            UpdatedAtUtc: ParseUtc(reader.GetString(16)));
    }

    private static WorkerSessionEntryRecord ReadEntry(SqliteDataReader reader) =>
        new(
            SessionId: reader.GetString(0),
            Seq: reader.GetInt64(1),
            Role: reader.GetString(2),
            Kind: reader.GetString(3),
            Content: reader.GetString(4),
            PayloadJson: reader.GetString(5),
            RequestId: reader.IsDBNull(6) ? null : reader.GetString(6),
            RequestFingerprint: reader.IsDBNull(7) ? null : reader.GetString(7),
            TaskId: reader.IsDBNull(8) ? null : reader.GetString(8),
            PrevHash: reader.GetString(9),
            EntryHash: reader.GetString(10),
            MetadataJson: reader.IsDBNull(11) ? null : reader.GetString(11),
            CreatedAtUtc: ParseUtc(reader.GetString(12)));

    private static WorkerAttachmentRecord ReadAttachment(SqliteDataReader reader) =>
        new(
            AttachmentId: reader.GetString(0),
            SessionId: reader.GetString(1),
            TenantId: reader.GetString(2),
            OriginClientAppId: reader.GetString(3),
            AccountId: reader.GetString(4),
            FileName: reader.GetString(5),
            ContentType: reader.GetString(6),
            ContentBytes: (byte[])reader.GetValue(7),
            Sha256: reader.GetString(8),
            SensitivityLevel: (SensitivityLevel)reader.GetInt32(9),
            Erased: reader.GetInt64(10) != 0,
            CreatedAtUtc: ParseUtc(reader.GetString(11)));

    private static WorkerMemoryRecord ReadMemory(SqliteDataReader reader) =>
        new(
            MemoryId: reader.GetString(0),
            TenantId: reader.GetString(1),
            ClientAppId: reader.GetString(2),
            AccountId: reader.GetString(3),
            Content: reader.GetString(4),
            SourceSessionId: reader.IsDBNull(5) ? null : reader.GetString(5),
            SourceSeq: reader.IsDBNull(6) ? null : reader.GetInt64(6),
            SensitivityLevel: (SensitivityLevel)reader.GetInt32(7),
            AutoSaved: reader.GetInt64(8) != 0,
            Undone: reader.GetInt64(9) != 0,
            CreatedAtUtc: ParseUtc(reader.GetString(10)),
            UpdatedAtUtc: ParseUtc(reader.GetString(11)),
            Category: SqliteUnifiedMemoryPort.ParseCategory(reader.GetString(12)),
            Pinned: reader.GetInt64(13) != 0,
            PinOrder: reader.GetInt32(14),
            TimeZoneId: reader.GetString(15),
            OriginAnchorsJson: reader.IsDBNull(16) ? null : reader.GetString(16),
            Status: SqliteUnifiedMemoryPort.ParseStatus(reader.GetString(17)),
            SupersededBy: reader.IsDBNull(18) ? null : reader.GetString(18),
            ConsolidationBatchId: reader.IsDBNull(19) ? null : reader.GetString(19),
            ArchivedAtUtc: reader.IsDBNull(20) ? null : ParseUtc(reader.GetString(20)));

    private static string FormatUtc(DateTimeOffset utc) =>
        utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseUtc(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string FormatAccountStatus(WorkerAccountStatus status) => status switch
    {
        WorkerAccountStatus.Active => "active",
        WorkerAccountStatus.Suspended => "suspended",
        WorkerAccountStatus.Offboarded => "offboarded",
        _ => "suspended"
    };

    private static WorkerAccountStatus ParseAccountStatus(string status) => status switch
    {
        "active" => WorkerAccountStatus.Active,
        "suspended" => WorkerAccountStatus.Suspended,
        "offboarded" => WorkerAccountStatus.Offboarded,
        _ => WorkerAccountStatus.Suspended
    };
}
