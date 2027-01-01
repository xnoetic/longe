using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Routines;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// Both providers use the same authorization checks, partition predicates, CAS, hash chain
// and receipt transactions. Only schema creation, connections and type conversions vary.
public abstract partial class RelationalWorkerStore : IWorkerStore, IDisposable
{
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private volatile bool initialized;

    private protected RelationalWorkerStore(TimeProvider? timeProvider) => clock = timeProvider ?? TimeProvider.System;

    public abstract WorkerDatabaseProvider Provider { get; }
    private protected abstract Task InitializeSchemaAsync(CancellationToken ct);
    private protected abstract Task<DbConnection> OpenConnectionAsync(CancellationToken ct);

    public virtual void Dispose() => writeGate.Dispose();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (initialized)
            return;

        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (initialized)
                return;

            await InitializeSchemaAsync(ct).ConfigureAwait(false);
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
            FROM tenants WHERE tenant_id = @tid
            """;
        cmd.Bind("@tid", tenantId);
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
                INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES (@tid, @cross, 1, @now) ON CONFLICT DO NOTHING;
                """;
            insert.Bind("@tid", tenantId);
            insert.Bind("@cross", defaultCrossClientSessionRead);
            insert.Bind("@now", now);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES (@tid, @enabled, 1, @now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    cross_client_session_read = excluded.cross_client_session_read,
                    config_revision = tenants.config_revision + 1,
                    updated_at_utc = excluded.updated_at_utc
                """;
            upsert.Bind("@tid", tenantId);
            upsert.Bind("@enabled", enabled);
            upsert.Bind("@now", now);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO accounts (tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc)
                VALUES (@tid, @aid, @active, 1, @autoSave, @now)
                ON CONFLICT(tenant_id, account_id) DO NOTHING
                """;
            insert.Bind("@tid", tenantId);
            insert.Bind("@aid", accountId);
            insert.Bind("@active", FormatAccountStatus(WorkerAccountStatus.Active));
            insert.Bind("@autoSave", autoSaveMemory ?? true);
            insert.Bind("@now", clock.GetUtcNow());
            var created = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;

            if (!created && autoSaveMemory.HasValue)
            {
                await using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE accounts
                    SET auto_save_memory = @autoSave, updated_at_utc = @now
                    WHERE tenant_id = @tid AND account_id = @aid AND status <> @offboarded
                    """;
                update.Bind("@autoSave", autoSaveMemory.Value);
                update.Bind("@now", clock.GetUtcNow());
                update.Bind("@tid", tenantId);
                update.Bind("@aid", accountId);
                update.Bind("@offboarded", FormatAccountStatus(WorkerAccountStatus.Offboarded));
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var ensureTenant = conn.CreateCommand();
            ensureTenant.Transaction = tx;
            ensureTenant.CommandText = """
                INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES (@tid, FALSE, 1, @now) ON CONFLICT DO NOTHING;
                """;
            ensureTenant.Bind("@tid", tenantId);
            ensureTenant.Bind("@now", now);
            await ensureTenant.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO accounts (tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc)
                VALUES (@tid, @aid, @status, @gen, @autoSave, @now)
                ON CONFLICT(tenant_id, account_id) DO UPDATE SET
                    status = excluded.status,
                    auth_generation = excluded.auth_generation,
                    auto_save_memory = excluded.auto_save_memory,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Bind("@tid", tenantId);
            cmd.Bind("@aid", accountId);
            cmd.Bind("@status", FormatAccountStatus(status));
            cmd.Bind("@gen", authGeneration);
            cmd.Bind("@autoSave", autoSaveMemory);
            cmd.Bind("@now", now);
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
                SET auto_save_memory = @autoSave, updated_at_utc = @now
                WHERE tenant_id = @tid AND account_id = @aid
                """;
            cmd.Bind("@autoSave", autoSaveEnabled);
            cmd.Bind("@now", now);
            cmd.Bind("@tid", tenantId);
            cmd.Bind("@aid", accountId);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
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
                    SET status = @status, auth_generation = @gen, data_retained = @retained, updated_at_utc = @now
                    WHERE tenant_id = @tid AND account_id = @aid
                    """;
                cmd.Bind("@status", FormatAccountStatus(next.Status));
                cmd.Bind("@gen", next.AuthGen);
                cmd.Bind("@retained", next.DataRetained);
                cmd.Bind("@now", now);
                cmd.Bind("@tid", tenantId);
                cmd.Bind("@aid", accountId);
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
            WHERE status = @suspended
               OR (status = @offboarded AND NOT EXISTS (
                    SELECT 1 FROM audit_logs l
                    WHERE l.tenant_id = a.tenant_id AND l.action = 'account.offboard' AND l.target_ref = 'account:' || a.account_id))
            ORDER BY tenant_id, account_id
            """;
        cmd.Bind("@suspended", FormatAccountStatus(WorkerAccountStatus.Suspended));
        cmd.Bind("@offboarded", FormatAccountStatus(WorkerAccountStatus.Offboarded));
        var list = new List<AccountRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadAccount(reader));
        return list;
    }

    // R-14. A profile may tighten after the HTTP preflight. Use the current write
    // transaction so the policy and the entries (including snapshots and the receipt)
    // have one order relative to a concurrent publish. Never reauthorize via a client flag.
    private static async ValueTask EnsureSecretWriteAllowedAsync(
        DbConnection conn, DbTransaction tx, WorkerSessionRecord session,
        string? text, bool warningConfirmed, CancellationToken ct)
    {
        if (!CredentialPhishingScreener.ScreenOutboundShapes(text).IsBlocked) return;
        var profile = await ReadProfileAsync(conn, tx, session.TenantId, session.ProfileId, ct).ConfigureAwait(false);
        var mode = profile?.EffectivePhishingDefenseMode ??
            (session.ProfileId == WorkerProfileService.DefaultProfileId ? PhishingDefenseMode.Off : PhishingDefenseMode.Block);
        if (mode == PhishingDefenseMode.Off || (mode == PhishingDefenseMode.WarnConfirm && warningConfirmed)) return;
        throw new AgentCoreException("SECRET_SHAPE_BLOCKED", "当前助手的防护策略已变更，疑似机密没有保存或发送。请脱敏后重试。");
    }

    public async Task<WorkerSessionRecord> CreateSessionAsync(WorkerSessionRecord session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, session.TenantId, session.AccountId, ct).ConfigureAwait(false);
            await EnsureSecretWriteAllowedAsync(conn, tx, session, session.Title, false, ct).ConfigureAwait(false);
            await EnsureSecretWriteAllowedAsync(conn, tx, session, session.DraftText, false, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sessions (
                    session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                    watermark_level, incognito, revision, archived, draft_text, draft_version,
                    draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc, agui_read_only)
                VALUES (
                    @sid, @tid, @cid, @aid, @pid, @title,
                    @wm, @incog, @rev, @arch, @draft, @dver,
                    @datts, @parent, @fseq, @created, @updated, @aguiRo)
                """;
            cmd.Bind("@sid", session.SessionId);
            cmd.Bind("@tid", session.TenantId);
            cmd.Bind("@cid", session.OriginClientAppId);
            cmd.Bind("@aid", session.AccountId);
            cmd.Bind("@pid", session.ProfileId);
            cmd.Bind("@title", session.Title);
            cmd.Bind("@wm", (int)session.WatermarkLevel);
            cmd.Bind("@incog", session.Incognito);
            cmd.Bind("@rev", session.Revision);
            cmd.Bind("@arch", session.Archived);
            cmd.Bind("@draft", session.DraftText);
            cmd.Bind("@dver", session.DraftVersion);
            cmd.Bind("@datts", JsonSerializer.Serialize(session.DraftAttachmentIds, CoreDigest.Json));
            cmd.Bind("@parent", (object?)session.ParentSessionId ?? DBNull.Value);
            cmd.Bind("@fseq", (object?)session.ForkedThroughSeq ?? DBNull.Value);
            cmd.Bind("@created", session.CreatedAtUtc);
            cmd.Bind("@updated", session.UpdatedAtUtc);
            cmd.Bind("@aguiRo", session.AgUiReadOnly);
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
                       draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc, agui_read_only
                FROM sessions
                WHERE tenant_id = @tid AND account_id = @aid
                ORDER BY updated_at_utc DESC, session_id ASC
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                       watermark_level, incognito, revision, archived, draft_text, draft_version,
                       draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc, agui_read_only
                FROM sessions
                WHERE tenant_id = @tid AND account_id = @aid AND origin_client_app_id = @cid
                ORDER BY updated_at_utc DESC, session_id ASC
                """;
            cmd.Bind("@cid", originClientAppId);
        }
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);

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
        var clientClause = originClientAppId is null ? string.Empty : "AND s.origin_client_app_id = @cid";
        cmd.CommandText = $"""
            SELECT s.session_id, s.tenant_id, s.origin_client_app_id, s.account_id, s.profile_id, s.title,
                   s.watermark_level, s.incognito, s.revision, s.archived, s.draft_text, s.draft_version,
                   s.draft_attachments_json, s.parent_session_id, s.forked_through_seq, s.created_at_utc, s.updated_at_utc, s.agui_read_only
            FROM sessions s
            WHERE s.tenant_id = @tid AND s.account_id = @aid {clientClause}
              AND (
                  s.title LIKE @pat ESCAPE '\'
                  OR s.draft_text LIKE @pat ESCAPE '\'
                  OR EXISTS (
                      SELECT 1 FROM session_entries e
                      WHERE e.session_id = s.session_id AND e.content LIKE @pat ESCAPE '\'
                  )
              )
            ORDER BY s.updated_at_utc DESC, s.session_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);
        cmd.Bind("@pat", pattern);
        if (originClientAppId is not null)
            cmd.Bind("@cid", originClientAppId);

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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var existing = await ReadSessionByConnAsync(conn, sessionId, ct, tx).ConfigureAwait(false)
                ?? throw new AgentCoreException("NO_SESSION", "会话不存在。");
            if (existing.Archived)
                throw new AgentCoreException("READ_ONLY", "已归档会话禁止修改草稿。");
            if (expectedDraftVersion.HasValue && expectedDraftVersion.Value != existing.DraftVersion)
                throw new AgentCoreException("STALE_DRAFT_VERSION", $"草稿版本冲突（期望 {expectedDraftVersion.Value}，当前 {existing.DraftVersion}）。");

            await EnsureSecretWriteAllowedAsync(conn, tx, existing, draftText, false, ct).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var nextDraftVersion = existing.DraftVersion + 1;
            var nextAttachments = attachmentIds is not null ? [..attachmentIds] : existing.DraftAttachmentIds;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE sessions
                SET draft_text = @draft,
                    draft_version = @dver,
                    draft_attachments_json = @datts,
                    updated_at_utc = @now
                WHERE session_id = @sid
                """;
            cmd.Bind("@draft", draftText ?? string.Empty);
            cmd.Bind("@dver", nextDraftVersion);
            cmd.Bind("@datts", JsonSerializer.Serialize(nextAttachments, CoreDigest.Json));
            cmd.Bind("@now", now);
            cmd.Bind("@sid", sessionId);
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
                SET archived = TRUE, revision = revision + 1, updated_at_utc = @now
                WHERE session_id = @sid
                """;
            cmd.Bind("@now", now);
            cmd.Bind("@sid", sessionId);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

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
                SET watermark_level = @wm, updated_at_utc = @now
                WHERE session_id = @sid
                """;
            cmd.Bind("@wm", (int)nextLevel);
            cmd.Bind("@now", now);
            cmd.Bind("@sid", sessionId);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var source = await ReadSessionByConnAsync(conn, sourceSessionId, ct, tx).ConfigureAwait(false)
                ?? throw new AgentCoreException("NO_SESSION", "源会话不存在。");
            await EnsureAccountAcceptsWritesAsync(conn, tx, source.TenantId, source.AccountId, ct).ConfigureAwait(false);
            await EnsureSecretWriteAllowedAsync(conn, tx, source, title, false, ct).ConfigureAwait(false);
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
                UpdatedAtUtc: now,
                AgUiReadOnly: source.AgUiReadOnly);

            await using (var insertSession = conn.CreateCommand())
            {
                insertSession.Transaction = tx;
                insertSession.CommandText = """
                    INSERT INTO sessions (
                        session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                        watermark_level, incognito, revision, archived, draft_text, draft_version,
                        draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc, agui_read_only)
                    VALUES (
                        @sid, @tid, @cid, @aid, @pid, @title,
                        @wm, @incog, @rev, @arch, @draft, @dver,
                        @datts, @parent, @fseq, @created, @updated, @aguiRo)
                    """;
                insertSession.Bind("@sid", forked.SessionId);
                insertSession.Bind("@tid", forked.TenantId);
                insertSession.Bind("@cid", forked.OriginClientAppId);
                insertSession.Bind("@aid", forked.AccountId);
                insertSession.Bind("@pid", forked.ProfileId);
                insertSession.Bind("@title", forked.Title);
                insertSession.Bind("@wm", (int)forked.WatermarkLevel);
                insertSession.Bind("@incog", forked.Incognito);
                insertSession.Bind("@rev", forked.Revision);
                insertSession.Bind("@arch", false);
                insertSession.Bind("@draft", string.Empty);
                insertSession.Bind("@aguiRo", forked.AgUiReadOnly);
                insertSession.Bind("@dver", 0);
                insertSession.Bind("@datts", "[]");
                insertSession.Bind("@parent", sourceSessionId);
                insertSession.Bind("@fseq", effectiveThroughSeq);
                insertSession.Bind("@created", now);
                insertSession.Bind("@updated", now);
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
                        @sid, @seq, @role, @kind, @content, @payload,
                        @reqId, @reqFp, @taskId, @prevHash, @entryHash, @meta, @created)
                    """;
                insertEntry.Bind("@sid", targetSessionId);
                insertEntry.Bind("@seq", entry.Seq);
                insertEntry.Bind("@role", entry.Role);
                insertEntry.Bind("@kind", entry.Kind);
                insertEntry.Bind("@content", entry.Content);
                insertEntry.Bind("@payload", entry.PayloadJson);
                insertEntry.Bind("@reqId", (object?)entry.RequestId ?? DBNull.Value);
                insertEntry.Bind("@reqFp", (object?)entry.RequestFingerprint ?? DBNull.Value);
                insertEntry.Bind("@taskId", (object?)entry.TaskId ?? DBNull.Value);
                insertEntry.Bind("@prevHash", prevHash);
                insertEntry.Bind("@entryHash", rehashed);
                insertEntry.Bind("@meta", (object?)entry.MetadataJson ?? DBNull.Value);
                insertEntry.Bind("@created", entry.CreatedAtUtc);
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
                var p = $"@sid{i}";
                paramNames.Add(p);
                cmd.Bind(p, unique[offset + i]);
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
            WHERE session_id = @sid AND seq = @seq
            """;
        cmd.Bind("@sid", sessionId);
        cmd.Bind("@seq", seq);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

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
                    WHERE session_id = @sid
                    ORDER BY seq DESC
                    LIMIT 1
                    """;
                headCmd.Bind("@sid", sessionId);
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
                await EnsureSecretWriteAllowedAsync(conn, tx, session, input.SnapshotJson, false, ct).ConfigureAwait(false);
            }

            foreach (var draft in drafts)
            {
                if (draft.Kind == "routine_result" && RoutineScreening.Inbound(draft.Content).IsBlocked &&
                    await RequiresRoutineGuardAsync(conn, tx, session.TenantId, session.SessionId, ct).ConfigureAwait(false))
                    throw new AgentCoreException("ROUTINE_OUTPUT_BLOCKED", CredentialPhishingScreener.InboundAssistantBlockReplacement);
                if (draft.Kind is WorkerEntryKinds.TurnAccepted or WorkerEntryKinds.InterviewAnswer or
                    WorkerEntryKinds.InterviewFreeText or "interview_answered" or "compaction_summary")
                {
                    var confirmed = newReceipt && draft.Kind == WorkerEntryKinds.TurnAccepted && draft.SecretWarningConfirmed;
                    await EnsureSecretWriteAllowedAsync(conn, tx, session, draft.Content, confirmed, ct).ConfigureAwait(false);
                }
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
                    SET revision = @rev, watermark_level = @wm, updated_at_utc = @now
                    WHERE session_id = @sid
                    """;
                updateCmd.Bind("@rev", nextRevision);
                updateCmd.Bind("@wm", (int)nextWatermark);
                updateCmd.Bind("@now", now);
                updateCmd.Bind("@sid", sessionId);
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

    private static async Task InsertEntryAsync(DbConnection conn, DbTransaction tx, WorkerSessionEntryRecord entry, CancellationToken ct)
    {
        await using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText = """
            INSERT INTO session_entries (
                session_id, seq, role, kind, content, payload_json,
                request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc)
            VALUES (
                @sid, @seq, @role, @kind, @content, @payload,
                @reqId, @reqFp, @taskId, @prevHash, @entryHash, @meta, @created)
            """;
        insertCmd.Bind("@sid", entry.SessionId);
        insertCmd.Bind("@seq", entry.Seq);
        insertCmd.Bind("@role", entry.Role);
        insertCmd.Bind("@kind", entry.Kind);
        insertCmd.Bind("@content", entry.Content);
        insertCmd.Bind("@payload", entry.PayloadJson);
        insertCmd.Bind("@reqId", (object?)entry.RequestId ?? DBNull.Value);
        insertCmd.Bind("@reqFp", (object?)entry.RequestFingerprint ?? DBNull.Value);
        insertCmd.Bind("@taskId", (object?)entry.TaskId ?? DBNull.Value);
        insertCmd.Bind("@prevHash", entry.PrevHash);
        insertCmd.Bind("@entryHash", entry.EntryHash);
        insertCmd.Bind("@meta", (object?)entry.MetadataJson ?? DBNull.Value);
        insertCmd.Bind("@created", entry.CreatedAtUtc);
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
            WHERE session_id = @sid AND request_id = @reqId
            """;
        cmd.Bind("@sid", sessionId);
        cmd.Bind("@reqId", requestId);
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
        DbConnection conn, DbTransaction? tx, WorkerRequestReceiptRecord receipt, bool newReceipt, CancellationToken ct)
    {
        const string insert = """
            INSERT INTO session_requests (
                session_id, request_id, fingerprint, task_id, accepted_seq, status, result_json, created_at_utc)
            VALUES (@sid, @reqId, @fp, @taskId, @aseq, @status, @res, @created)
            """;
        const string upsert = insert + """

            ON CONFLICT(session_id, request_id) DO UPDATE SET
                status = excluded.status,
                result_json = excluded.result_json
            """;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = newReceipt ? insert : upsert;
        cmd.Bind("@sid", receipt.SessionId);
        cmd.Bind("@reqId", receipt.RequestId);
        cmd.Bind("@fp", receipt.Fingerprint);
        cmd.Bind("@taskId", receipt.TaskId);
        cmd.Bind("@aseq", receipt.AcceptedSeq);
        cmd.Bind("@status", receipt.Status);
        cmd.Bind("@res", (object?)receipt.ResultJson ?? DBNull.Value);
        cmd.Bind("@created", receipt.CreatedAtUtc);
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

    private static WorkerRequestReceiptRecord ReadReceipt(DbDataReader reader) =>
        new(
            SessionId: reader.GetString(0),
            RequestId: reader.GetString(1),
            Fingerprint: reader.GetString(2),
            TaskId: reader.GetString(3),
            AcceptedSeq: reader.GetInt64(4),
            Status: reader.GetString(5),
            ResultJson: reader.IsDBNull(6) ? null : reader.GetString(6),
            CreatedAtUtc: ReadUtc(reader, 7));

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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO attachments (
                    attachment_id, session_id, tenant_id, origin_client_app_id, account_id,
                    file_name, content_type, content_bytes, sha256, sensitivity_level, erased, created_at_utc)
                VALUES (
                    @attId, @sid, @tid, @cid, @aid,
                    @name, @ctype, @bytes, @sha, @sens, @erased, @created)
                ON CONFLICT(attachment_id) DO UPDATE SET
                    file_name = excluded.file_name,
                    content_type = excluded.content_type,
                    content_bytes = excluded.content_bytes,
                    sha256 = excluded.sha256,
                    sensitivity_level = excluded.sensitivity_level,
                    erased = excluded.erased,
                    created_at_utc = excluded.created_at_utc
                WHERE attachments.session_id = excluded.session_id AND
                      attachments.tenant_id = excluded.tenant_id AND
                      attachments.origin_client_app_id = excluded.origin_client_app_id AND
                      attachments.account_id = excluded.account_id;
                """;
            cmd.Bind("@attId", attachment.AttachmentId);
            cmd.Bind("@sid", attachment.SessionId);
            cmd.Bind("@tid", attachment.TenantId);
            cmd.Bind("@cid", attachment.OriginClientAppId);
            cmd.Bind("@aid", attachment.AccountId);
            cmd.Bind("@name", attachment.FileName);
            cmd.Bind("@ctype", attachment.ContentType);
            cmd.Bind("@bytes", attachment.ContentBytes);
            cmd.Bind("@sha", attachment.Sha256);
            cmd.Bind("@sens", (int)attachment.SensitivityLevel);
            cmd.Bind("@erased", attachment.Erased);
            cmd.Bind("@created", attachment.CreatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // R-7 §3: Attachment sensitivity monotonically elevates session watermark.
            await using var wmCmd = conn.CreateCommand();
            wmCmd.Transaction = tx;
            wmCmd.CommandText = """
                UPDATE sessions
                SET watermark_level = CASE WHEN watermark_level < @sens THEN @sens ELSE watermark_level END, updated_at_utc = @now
                WHERE session_id = @sid
                """;
            wmCmd.Bind("@sens", (int)attachment.SensitivityLevel);
            wmCmd.Bind("@now", clock.GetUtcNow());
            wmCmd.Bind("@sid", attachment.SessionId);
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
            WHERE attachment_id = @attId
            """;
        cmd.Bind("@attId", attachmentId);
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
            WHERE session_id = @sid
            ORDER BY created_at_utc ASC, attachment_id ASC
            """;
        cmd.Bind("@sid", sessionId);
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
                SET content_bytes = @emptyBytes, erased = TRUE
                WHERE attachment_id = @attId AND erased = FALSE
                """;
            cmd.Bind("@emptyBytes", Array.Empty<byte>());
            cmd.Bind("@attId", attachmentId);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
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
                    @mid, @tid, @cid, @aid, 'global', '',
                    @cat, @content, @sha, @pin, @po,
                    @ssid, @sseq, @sens, @auto, @undone,
                    @tz, @anc, @status, @sup, @batch,
                    @arch, @tok, @created, @updated)
                """;
            cmd.Bind("@mid", memory.MemoryId);
            cmd.Bind("@tid", memory.TenantId);
            cmd.Bind("@cid", memory.ClientAppId);
            cmd.Bind("@aid", memory.AccountId);
            cmd.Bind("@cat", UnifiedMemoryPort.FormatCategory(memory.Category));
            cmd.Bind("@content", memory.Content);
            cmd.Bind("@sha", MemoryContentDigest.ComputeSha256(memory.Content));
            cmd.Bind("@pin", memory.Pinned);
            cmd.Bind("@po", memory.PinOrder);
            cmd.Bind("@ssid", (object?)memory.SourceSessionId ?? DBNull.Value);
            cmd.Bind("@sseq", (object?)memory.SourceSeq ?? DBNull.Value);
            cmd.Bind("@sens", (int)memory.SensitivityLevel);
            cmd.Bind("@auto", memory.AutoSaved);
            cmd.Bind("@undone", memory.Undone);
            cmd.Bind("@tz", memory.TimeZoneId);
            cmd.Bind("@anc", (object?)memory.OriginAnchorsJson ?? DBNull.Value);
            cmd.Bind("@status", UnifiedMemoryPort.FormatStatus(memory.Status));
            cmd.Bind("@sup", (object?)memory.SupersededBy ?? DBNull.Value);
            cmd.Bind("@batch", (object?)memory.ConsolidationBatchId ?? DBNull.Value);
            cmd.Bind("@arch", memory.ArchivedAtUtc.HasValue ? memory.ArchivedAtUtc.Value : DBNull.Value);
            cmd.Bind("@tok", MemoryTokenizer.BuildTokensText(memory.Content));
            cmd.Bind("@created", memory.CreatedAtUtc);
            cmd.Bind("@updated", memory.UpdatedAtUtc);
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
            WHERE memory_id = @mid AND undone = FALSE
            """;
        cmd.Bind("@mid", memoryId);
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
            WHERE tenant_id = @tid AND client_app_id = @cid AND account_id = @aid AND undone = FALSE AND status = 'active'
            ORDER BY created_at_utc ASC, memory_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@cid", clientAppId);
        cmd.Bind("@aid", accountId);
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
                SET content = @content, content_sha256 = @sha, tokens_text = @tok, updated_at_utc = @now
                WHERE memory_id = @mid AND undone = FALSE AND status = 'active'
                """;
            cmd.Bind("@content", newContent);
            cmd.Bind("@sha", MemoryContentDigest.ComputeSha256(newContent));
            cmd.Bind("@tok", MemoryTokenizer.BuildTokensText(newContent));
            cmd.Bind("@now", now);
            cmd.Bind("@mid", memoryId);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                return null;

            await using var select = conn.CreateCommand();
            select.CommandText = """
                SELECT memory_id, tenant_id, client_app_id, account_id, content,
                       source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                       created_at_utc, updated_at_utc, category, pinned, pin_order,
                       time_zone_id, origin_anchors_json, status, superseded_by, consolidation_batch_id, archived_at_utc
                FROM memories WHERE memory_id = @mid
                """;
            select.Bind("@mid", memoryId);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMemory(reader) : null;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public Task<bool> DeleteMemoryAsync(string memoryId, CancellationToken ct = default) =>
        UnifiedMemories.DeleteMemoryPermanentlyAsync(memoryId, ct);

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
                INSERT INTO decisions (
                    decision_id, session_id, tenant_id, origin_client_app_id, account_id, auth_generation,
                    tool_name, target_ref, expected_version, payload_json, payload_sha256,
                    idempotency_key, status, late_result_json, created_at_utc, updated_at_utc, screen_tool_reply)
                VALUES (
                    @did, @sid, @tid, @cid, @aid, @gen,
                    @tool, @tref, @ever, @payload, @sha,
                    @ikey, @status, @late, @created, @updated, @screenReply)
                ON CONFLICT(decision_id) DO UPDATE SET
                    auth_generation = excluded.auth_generation,
                    tool_name = excluded.tool_name,
                    target_ref = excluded.target_ref,
                    expected_version = excluded.expected_version,
                    payload_json = excluded.payload_json,
                    payload_sha256 = excluded.payload_sha256,
                    idempotency_key = excluded.idempotency_key,
                    status = excluded.status,
                    late_result_json = excluded.late_result_json,
                    created_at_utc = excluded.created_at_utc,
                    updated_at_utc = excluded.updated_at_utc,
                    screen_tool_reply = excluded.screen_tool_reply
                WHERE decisions.session_id = excluded.session_id AND
                      decisions.tenant_id = excluded.tenant_id AND
                      decisions.origin_client_app_id = excluded.origin_client_app_id AND
                      decisions.account_id = excluded.account_id;
                """;
            cmd.Bind("@did", decision.DecisionId);
            cmd.Bind("@sid", decision.SessionId);
            cmd.Bind("@tid", decision.TenantId);
            cmd.Bind("@cid", decision.OriginClientAppId);
            cmd.Bind("@aid", decision.AccountId);
            cmd.Bind("@gen", decision.AuthGeneration);
            cmd.Bind("@tool", decision.ToolName);
            cmd.Bind("@tref", decision.TargetRef);
            cmd.Bind("@ever", (object?)decision.ExpectedVersion ?? DBNull.Value);
            cmd.Bind("@payload", decision.PayloadJson);
            cmd.Bind("@sha", decision.PayloadSha256);
            cmd.Bind("@ikey", decision.IdempotencyKey);
            cmd.Bind("@status", decision.Status);
            cmd.Bind("@late", (object?)decision.LateResultJson ?? DBNull.Value);
            cmd.Bind("@screenReply", decision.ScreenToolReply ? 1 : 0);
            cmd.Bind("@created", decision.CreatedAtUtc);
            cmd.Bind("@updated", updatedAt);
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
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc, screen_tool_reply
            FROM decisions
            WHERE decision_id = @did
            """;
        cmd.Bind("@did", decisionId);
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
            cmd.CommandText = "UPDATE decisions SET status = @status, updated_at_utc = @now WHERE decision_id = @did";
            cmd.Bind("@status", status);
            cmd.Bind("@now", now);
            cmd.Bind("@did", decisionId);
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
                VALUES (@id, @tid, @akind, @aid, @action, @tref, @outcome, @details, @created)
                """;
            cmd.Bind("@id", audit.AuditId);
            cmd.Bind("@tid", audit.TenantId);
            cmd.Bind("@akind", audit.ActorKind);
            cmd.Bind("@aid", audit.ActorId);
            cmd.Bind("@action", audit.Action);
            cmd.Bind("@tref", audit.TargetRef);
            cmd.Bind("@outcome", audit.Outcome);
            cmd.Bind("@details", audit.DetailsJson);
            cmd.Bind("@created", audit.CreatedAtUtc);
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
            WHERE tenant_id = @tid
            ORDER BY created_at_utc DESC, audit_id DESC
            LIMIT @lim
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@lim", clamped);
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
                CreatedAtUtc: ReadUtc(reader, 8)));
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
        cmd.CommandText = "SELECT revision, settings_json FROM provider_settings WHERE tenant_id = @tid";
        cmd.Bind("@tid", tenantId);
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
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            long currentRev = 0;
            await using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT revision FROM provider_settings WHERE tenant_id = @tid";
                check.Bind("@tid", tenantId);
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
                    VALUES (@tid, @rev, @json, @now)
                    ON CONFLICT(tenant_id) DO UPDATE SET
                        revision = excluded.revision,
                        settings_json = excluded.settings_json,
                        updated_at_utc = excluded.updated_at_utc
                    """;
                upsert.Bind("@tid", tenantId);
                upsert.Bind("@rev", nextRev);
                upsert.Bind("@json", settingsJson);
                upsert.Bind("@now", now);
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

    private static async Task CheckpointTruncateAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        if (conn is not SqliteConnection) return;
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<TenantRecord?> ReadTenantByConnAsync(
        DbConnection conn,
        string tenantId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, cross_client_session_read, config_revision, updated_at_utc, personal_mcp_enabled
            FROM tenants WHERE tenant_id = @tid
            """;
        cmd.Bind("@tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTenant(reader) : null;
    }

    internal const string AccountInactiveCode = "ACCOUNT_INACTIVE";

    /// <summary>
    /// R-9: a write that was authorized before a suspension or purge must not land after it. Runs inside the write's own
    /// transaction. The `_tenant` scope has no account row and is not subject to this check.
    /// </summary>
    private static async Task EnsureAccountAcceptsWritesAsync(
        DbConnection conn, DbTransaction tx, string tenantId, string accountId, CancellationToken ct)
    {
        if (await ReadAccountByConnAsync(conn, tenantId, accountId, ct, tx).ConfigureAwait(false) is { Status: not WorkerAccountStatus.Active })
            throw new AgentCoreException(AccountInactiveCode, "账号已停用或离职，本次没有保存（R-9）。");
    }

    private static async Task<AccountRecord?> ReadAccountByConnAsync(
        DbConnection conn,
        string tenantId,
        string accountId,
        CancellationToken ct,
        DbTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT tenant_id, account_id, status, auth_generation, auto_save_memory, updated_at_utc, data_retained
            FROM accounts WHERE tenant_id = @tid AND account_id = @aid
            """;
        if (tx is not null && conn is not SqliteConnection)
            cmd.CommandText += " FOR UPDATE";
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    private static async Task<WorkerSessionRecord?> ReadSessionByConnAsync(
        DbConnection conn,
        string sessionId,
        CancellationToken ct,
        DbTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                   watermark_level, incognito, revision, archived, draft_text, draft_version,
                   draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc, agui_read_only
            FROM sessions WHERE session_id = @sid
            """;
        if (tx is not null && conn is not SqliteConnection)
            cmd.CommandText += " FOR UPDATE";
        cmd.Bind("@sid", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    private static async Task<IReadOnlyList<WorkerSessionEntryRecord>> ReadEntriesByConnAsync(
        DbConnection conn,
        string sessionId,
        long afterSeq,
        CancellationToken ct,
        DbTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, seq, role, kind, content, payload_json,
                   request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
            FROM session_entries
            WHERE session_id = @sid AND seq > @afterSeq
            ORDER BY seq ASC
            """;
        cmd.Bind("@sid", sessionId);
        cmd.Bind("@afterSeq", afterSeq);
        var list = new List<WorkerSessionEntryRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadEntry(reader));
        return list;
    }

    private static TenantRecord ReadTenant(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            CrossClientSessionRead: reader.GetBoolean(1),
            ConfigRevision: reader.GetInt64(2),
            UpdatedAtUtc: ReadUtc(reader, 3),
            PersonalMcpEnabled: reader.GetBoolean(4));

    private static AccountRecord ReadAccount(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            AccountId: reader.GetString(1),
            Status: ParseAccountStatus(reader.GetString(2)),
            AuthGeneration: reader.GetInt64(3),
            AutoSaveMemory: reader.GetBoolean(4),
            UpdatedAtUtc: ReadUtc(reader, 5),
            DataRetained: reader.GetBoolean(6));

    private static WorkerSessionRecord ReadSession(DbDataReader reader)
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
            Incognito: reader.GetBoolean(7),
            Revision: reader.GetInt64(8),
            Archived: reader.GetBoolean(9),
            DraftText: reader.GetString(10),
            DraftVersion: reader.GetInt64(11),
            DraftAttachmentIds: atts,
            ParentSessionId: reader.IsDBNull(13) ? null : reader.GetString(13),
            ForkedThroughSeq: reader.IsDBNull(14) ? null : reader.GetInt64(14),
            CreatedAtUtc: ReadUtc(reader, 15),
            UpdatedAtUtc: ReadUtc(reader, 16),
            AgUiReadOnly: reader.FieldCount > 17 && reader.GetBoolean(17));
    }

    private protected static async Task UpgradeAgUiSessionsAsync(DbConnection conn, CancellationToken ct)
    {
        await using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name = 'agui_read_only'";
        if ((long)(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false))! == 0)
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE sessions ADD COLUMN agui_read_only INTEGER NOT NULL DEFAULT 0";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task SaveAgUiInterruptAsync(WorkerAgUiInterruptRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO agui_interrupts (
                    session_id, interrupt_id, source_task_id, question, options_json,
                    multi_select, allow_free_text, status, resume_run_id, resume_fingerprint,
                    internal_request_id, expires_at_utc, created_at_utc, updated_at_utc)
                VALUES (
                    @sid, @iid, @tid, @q, @opts,
                    @ms, @aft, @status, @rrid, @rfp,
                    @ireq, @exp, @created, @updated)
                ON CONFLICT (session_id, interrupt_id) DO NOTHING
                """;
            cmd.Bind("@sid", record.SessionId);
            cmd.Bind("@iid", record.InterruptId);
            cmd.Bind("@tid", record.SourceTaskId);
            cmd.Bind("@q", record.Question);
            cmd.Bind("@opts", JsonSerializer.Serialize(record.Options, CoreDigest.Json));
            cmd.Bind("@ms", record.MultiSelect);
            cmd.Bind("@aft", record.AllowFreeText);
            cmd.Bind("@status", record.Status);
            cmd.Bind("@rrid", (object?)record.ResumeRunId ?? DBNull.Value);
            cmd.Bind("@rfp", (object?)record.ResumeFingerprint ?? DBNull.Value);
            cmd.Bind("@ireq", (object?)record.InternalRequestId ?? DBNull.Value);
            cmd.Bind("@exp", record.ExpiresAtUtc);
            cmd.Bind("@created", record.CreatedAtUtc);
            cmd.Bind("@updated", record.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerAgUiInterruptRecord?> GetAgUiInterruptAsync(
        string sessionId, string interruptId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, interrupt_id, source_task_id, question, options_json,
                   multi_select, allow_free_text, status, resume_run_id, resume_fingerprint,
                   internal_request_id, expires_at_utc, created_at_utc, updated_at_utc
            FROM agui_interrupts
            WHERE session_id = @sid AND interrupt_id = @iid
            """;
        cmd.Bind("@sid", sessionId);
        cmd.Bind("@iid", interruptId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAgUiInterrupt(reader) : null;
    }

    public async Task<WorkerAgUiInterruptRecord?> GetLatestAgUiInterruptAsync(
        string sessionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, interrupt_id, source_task_id, question, options_json,
                   multi_select, allow_free_text, status, resume_run_id, resume_fingerprint,
                   internal_request_id, expires_at_utc, created_at_utc, updated_at_utc
            FROM agui_interrupts
            WHERE session_id = @sid
            ORDER BY created_at_utc DESC, interrupt_id DESC
            LIMIT 1
            """;
        cmd.Bind("@sid", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAgUiInterrupt(reader) : null;
    }

    public async Task<bool> TryClaimAgUiInterruptAsync(
        string sessionId,
        string interruptId,
        string newStatus,
        string? resumeRunId,
        string? resumeFingerprint,
        string? internalRequestId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE agui_interrupts
                SET status = @newStatus,
                    resume_run_id = @rrid,
                    resume_fingerprint = @rfp,
                    internal_request_id = @ireq,
                    updated_at_utc = @now
                WHERE session_id = @sid
                  AND interrupt_id = @iid
                  AND status = 'pending'
                  AND expires_at_utc > @now
                """;
            cmd.Bind("@newStatus", newStatus);
            cmd.Bind("@rrid", (object?)resumeRunId ?? DBNull.Value);
            cmd.Bind("@rfp", (object?)resumeFingerprint ?? DBNull.Value);
            cmd.Bind("@ireq", (object?)internalRequestId ?? DBNull.Value);
            cmd.Bind("@now", nowUtc);
            cmd.Bind("@sid", sessionId);
            cmd.Bind("@iid", interruptId);
            var changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return changed == 1;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<bool> MarkAgUiInterruptExpiredAsync(
        string sessionId,
        string interruptId,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE agui_interrupts
                SET status = 'expired', updated_at_utc = @now
                WHERE session_id = @sid AND interrupt_id = @iid AND status = 'pending' AND expires_at_utc <= @now
                """;
            cmd.Bind("@now", nowUtc);
            cmd.Bind("@sid", sessionId);
            cmd.Bind("@iid", interruptId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static WorkerAgUiInterruptRecord ReadAgUiInterrupt(DbDataReader reader)
    {
        var optsJson = reader.GetString(4);
        var opts = JsonSerializer.Deserialize<string[]>(optsJson, CoreDigest.Json) ?? [];
        return new WorkerAgUiInterruptRecord(
            SessionId: reader.GetString(0),
            InterruptId: reader.GetString(1),
            SourceTaskId: reader.GetString(2),
            Question: reader.GetString(3),
            Options: opts,
            MultiSelect: reader.GetBoolean(5),
            AllowFreeText: reader.GetBoolean(6),
            Status: reader.GetString(7),
            ResumeRunId: reader.IsDBNull(8) ? null : reader.GetString(8),
            ResumeFingerprint: reader.IsDBNull(9) ? null : reader.GetString(9),
            InternalRequestId: reader.IsDBNull(10) ? null : reader.GetString(10),
            ExpiresAtUtc: ReadUtc(reader, 11),
            CreatedAtUtc: ReadUtc(reader, 12),
            UpdatedAtUtc: ReadUtc(reader, 13));
    }

    private static WorkerSessionEntryRecord ReadEntry(DbDataReader reader) =>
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
            CreatedAtUtc: ReadUtc(reader, 12));

    private static WorkerAttachmentRecord ReadAttachment(DbDataReader reader) =>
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
            Erased: reader.GetBoolean(10),
            CreatedAtUtc: ReadUtc(reader, 11));

    private static WorkerMemoryRecord ReadMemory(DbDataReader reader) =>
        new(
            MemoryId: reader.GetString(0),
            TenantId: reader.GetString(1),
            ClientAppId: reader.GetString(2),
            AccountId: reader.GetString(3),
            Content: reader.GetString(4),
            SourceSessionId: reader.IsDBNull(5) ? null : reader.GetString(5),
            SourceSeq: reader.IsDBNull(6) ? null : reader.GetInt64(6),
            SensitivityLevel: (SensitivityLevel)reader.GetInt32(7),
            AutoSaved: reader.GetBoolean(8),
            Undone: reader.GetBoolean(9),
            CreatedAtUtc: ReadUtc(reader, 10),
            UpdatedAtUtc: ReadUtc(reader, 11),
            Category: UnifiedMemoryPort.ParseCategory(reader.GetString(12)),
            Pinned: reader.GetBoolean(13),
            PinOrder: reader.GetInt32(14),
            TimeZoneId: reader.GetString(15),
            OriginAnchorsJson: reader.IsDBNull(16) ? null : reader.GetString(16),
            Status: UnifiedMemoryPort.ParseStatus(reader.GetString(17)),
            SupersededBy: reader.IsDBNull(18) ? null : reader.GetString(18),
            ConsolidationBatchId: reader.IsDBNull(19) ? null : reader.GetString(19),
            ArchivedAtUtc: reader.IsDBNull(20) ? null : ReadUtc(reader, 20));

    private static string StatusValues(DbConnection conn, string parameter) =>
        conn is SqliteConnection
            ? $"SELECT value FROM json_each({parameter})"
            : $"SELECT jsonb_array_elements_text(CAST({parameter} AS JSONB))";

    private static DateTimeOffset ReadUtc(DbDataReader reader, int column) =>
        reader.GetValue(column) switch
        {
            DateTime { Kind: DateTimeKind.Utc } utc => new DateTimeOffset(utc),
            DateTimeOffset utc => utc.ToUniversalTime(),
            string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            _ => throw new InvalidDataException("Invalid worker timestamp")
        };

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
