using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// D-20, D-88. The default SQLite database retains its WAL, secure deletion, migrations and UTC encoding.
public sealed class SqliteWorkerStore : RelationalWorkerStore
{
    private readonly string connectionString;
    private readonly string dbPath;

    public SqliteWorkerStore(WorkerStorageOptions options, TimeProvider? timeProvider = null) : base(timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);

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

    public override WorkerDatabaseProvider Provider => WorkerDatabaseProvider.Sqlite;

    private protected override async Task InitializeSchemaAsync(CancellationToken ct)
    {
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
                updated_at_utc TEXT NOT NULL,
                agui_read_only INTEGER NOT NULL DEFAULT 0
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

            CREATE TABLE IF NOT EXISTS agui_interrupts (
                session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
                interrupt_id TEXT NOT NULL,
                source_task_id TEXT NOT NULL,
                question TEXT NOT NULL,
                options_json TEXT NOT NULL,
                multi_select INTEGER NOT NULL DEFAULT 0,
                allow_free_text INTEGER NOT NULL DEFAULT 1,
                status TEXT NOT NULL DEFAULT 'pending',
                resume_run_id TEXT NULL,
                resume_fingerprint TEXT NULL,
                internal_request_id TEXT NULL,
                expires_at_utc TEXT NOT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (session_id, interrupt_id)
            );

            CREATE INDEX IF NOT EXISTS ix_agui_interrupts_session_created
                ON agui_interrupts (session_id, created_at_utc DESC, interrupt_id DESC);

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
                screen_tool_reply INTEGER NOT NULL DEFAULT 1,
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
                phishing_defense_mode INTEGER NOT NULL DEFAULT 0,
                external_zero_permission INTEGER NOT NULL DEFAULT 0,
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
                phishing_defense_mode INTEGER NOT NULL DEFAULT 0,
                external_zero_permission INTEGER NOT NULL DEFAULT 0,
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
        await UpgradeAgentProfilesAsync(conn, ct).ConfigureAwait(false);
        await UpgradeAgUiSessionsAsync(conn, ct).ConfigureAwait(false);
    }

    private protected override async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = await OpenConnectionCoreAsync(ct).ConfigureAwait(false);
        try
        {
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<SqliteConnection> OpenConnectionCoreAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public override void Dispose()
    {
        using (var conn = new SqliteConnection(connectionString))
            SqliteConnection.ClearPool(conn);
        base.Dispose();
    }
}
