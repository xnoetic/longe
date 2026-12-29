using System.Data.Common;
using Longe.Agent.Core;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Policy;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// F-3, F-4, D-20, D-88, D-90, R-2, R-4, R-5, R-6, R-7, R-8, R-9.
// Relational persistence methods for Blind Secret Vault, Unified Skills Catalog, Agent Profiles,
// Model Pool, Enterprise Controlled MCP Tools, and Account Lifecycle/Reconciliation.

public abstract partial class RelationalWorkerStore
{
    public async Task<TenantRecord> SetPersonalMcpEnabledAsync(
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
                INSERT INTO tenants (tenant_id, cross_client_session_read, personal_mcp_enabled, config_revision, updated_at_utc)
                VALUES (@tid, FALSE, @enabled, 1, @now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    personal_mcp_enabled = excluded.personal_mcp_enabled,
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

    public async Task<AccountPurgeSummary> PurgeAccountDataAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            int deletedSessions;
            await using (var delActiveWork = conn.CreateCommand())
            {
                delActiveWork.Transaction = tx;
                delActiveWork.CommandText = "DELETE FROM session_active_work WHERE tenant_id = @tid AND account_id = @aid";
                delActiveWork.Bind("@tid", tenantId);
                delActiveWork.Bind("@aid", accountId);
                await delActiveWork.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var delSessions = conn.CreateCommand())
            {
                delSessions.Transaction = tx;
                delSessions.CommandText = "DELETE FROM sessions WHERE tenant_id = @tid AND account_id = @aid";
                delSessions.Bind("@tid", tenantId);
                delSessions.Bind("@aid", accountId);
                deletedSessions = await delSessions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // M11 R-7 §3 / Worker R-9: Delete memory_vectors BEFORE deleting memories so subquery resolves cleanly.
            int deletedVectors;
            await using (var delVectors = conn.CreateCommand())
            {
                delVectors.Transaction = tx;
                delVectors.CommandText = "DELETE FROM memory_vectors WHERE memory_id IN (SELECT memory_id FROM memories WHERE tenant_id = @tid AND account_id = @aid)";
                delVectors.Bind("@tid", tenantId);
                delVectors.Bind("@aid", accountId);
                deletedVectors = await delVectors.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedMemories;
            await using (var delMemories = conn.CreateCommand())
            {
                delMemories.Transaction = tx;
                delMemories.CommandText = "DELETE FROM memories WHERE tenant_id = @tid AND account_id = @aid";
                delMemories.Bind("@tid", tenantId);
                delMemories.Bind("@aid", accountId);
                deletedMemories = await delMemories.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedCandidates;
            await using (var delCandidates = conn.CreateCommand())
            {
                delCandidates.Transaction = tx;
                delCandidates.CommandText = "DELETE FROM memory_candidates WHERE tenant_id = @tid AND account_id = @aid";
                delCandidates.Bind("@tid", tenantId);
                delCandidates.Bind("@aid", accountId);
                deletedCandidates = await delCandidates.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedSecrets;
            await using (var delSecrets = conn.CreateCommand())
            {
                delSecrets.Transaction = tx;
                delSecrets.CommandText = "DELETE FROM secrets WHERE tenant_id = @tid AND account_id = @aid";
                delSecrets.Bind("@tid", tenantId);
                delSecrets.Bind("@aid", accountId);
                deletedSecrets = await delSecrets.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedRoutines;
            await using (var delRoutines = conn.CreateCommand())
            {
                delRoutines.Transaction = tx;
                delRoutines.CommandText = "DELETE FROM routines WHERE tenant_id = @tid AND account_id = @aid";
                delRoutines.Bind("@tid", tenantId);
                delRoutines.Bind("@aid", accountId);
                deletedRoutines = await delRoutines.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedPersonalMcp;
            await using (var delMcp = conn.CreateCommand())
            {
                delMcp.Transaction = tx;
                delMcp.CommandText = "DELETE FROM personal_mcp_servers WHERE tenant_id = @tid AND account_id = @aid";
                delMcp.Bind("@tid", tenantId);
                delMcp.Bind("@aid", accountId);
                deletedPersonalMcp = await delMcp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedByok;
            await using (var delByok = conn.CreateCommand())
            {
                delByok.Transaction = tx;
                delByok.CommandText = "DELETE FROM personal_byok_models WHERE tenant_id = @tid AND account_id = @aid";
                delByok.Bind("@tid", tenantId);
                delByok.Bind("@aid", accountId);
                deletedByok = await delByok.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // R-9 §2, R-10, A-13a: Offboarding clears the business payload of every decision owned by (T, A)
            // while keeping redacted reconciliation fields (tool name, target ref, idempotency key, status).
            // Completed results (which embed enterprise output) are dropped; late_* reconciliation receipts only
            // carry redacted fields and are kept for the unknown-write audit trail.
            await using (var redactDecisions = conn.CreateCommand())
            {
                redactDecisions.Transaction = tx;
                redactDecisions.CommandText = """
                    UPDATE decisions
                    SET payload_json = '{}',
                        late_result_json = CASE WHEN status LIKE 'late\_%' ESCAPE '\' THEN late_result_json ELSE NULL END,
                        updated_at_utc = @now
                    WHERE tenant_id = @tid AND account_id = @aid
                    """;
                redactDecisions.Bind("@now", clock.GetUtcNow());
                redactDecisions.Bind("@tid", tenantId);
                redactDecisions.Bind("@aid", accountId);
                await redactDecisions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var markRetained = conn.CreateCommand())
            {
                markRetained.Transaction = tx;
                markRetained.CommandText = """
                    UPDATE accounts
                    SET data_retained = FALSE, updated_at_utc = @now
                    WHERE tenant_id = @tid AND account_id = @aid
                    """;
                markRetained.Bind("@now", clock.GetUtcNow());
                markRetained.Bind("@tid", tenantId);
                markRetained.Bind("@aid", accountId);
                await markRetained.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            await CheckpointTruncateAsync(conn, ct).ConfigureAwait(false);
            return new AccountPurgeSummary(
                deletedSessions,
                deletedMemories,
                deletedSecrets,
                deletedRoutines,
                deletedPersonalMcp,
                deletedByok,
                deletedCandidates,
                deletedVectors);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<string?> GetSessionActiveWorkAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        string sessionId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT w.snapshot_json FROM session_active_work w
            JOIN accounts a ON a.tenant_id = w.tenant_id AND a.account_id = w.account_id
            JOIN sessions s ON s.session_id = w.session_id AND s.tenant_id = w.tenant_id
                AND s.origin_client_app_id = w.client_app_id AND s.account_id = w.account_id
            WHERE w.tenant_id = @tid AND w.client_app_id = @cid AND w.account_id = @aid AND w.session_id = @sid
              AND a.status = 'active' AND a.data_retained = TRUE AND s.incognito = FALSE
              AND w.redacted_through_seq = 0
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@cid", clientAppId);
        cmd.Bind("@aid", accountId);
        cmd.Bind("@sid", sessionId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is string json ? json : null;
    }

    private sealed record CompactionInput(WorkerSessionRecord Expected, long ThroughSeq, long Generation, string SnapshotJson);

    public Task<WorkerTurnCommitResult> CommitCompactionAsync(
        WorkerSessionRecord expected,
        long throughSeq,
        long authGeneration,
        WorkerEntryDraft summary,
        SensitivityLevel watermark,
        string snapshotJson,
        CancellationToken ct = default)
    {
        if (summary is not { Role: "system", Kind: "compaction_summary", RequestId: null, TaskId: null } ||
            throughSeq < 0 || string.IsNullOrWhiteSpace(snapshotJson))
            throw new ArgumentException("Invalid compaction");
        return CommitEntriesAsync(expected.SessionId, expected.Revision, [summary], watermark, null, false, ct,
            new CompactionInput(expected, throughSeq, authGeneration, snapshotJson));
    }

    private static async Task WriteActiveWorkAsync(
        DbConnection conn, DbTransaction tx, WorkerSessionRecord session, CompactionInput compaction,
        SensitivityLevel watermark, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_active_work (
                tenant_id, client_app_id, account_id, session_id,
                through_seq, redacted_through_seq, watermark_level, snapshot_json, updated_at_utc
            )
            VALUES (@tid, @cid, @aid, @sid, @through, 0, @wm, @snap, @now)
            ON CONFLICT(session_id) DO UPDATE SET
                through_seq = excluded.through_seq,
                watermark_level = excluded.watermark_level,
                snapshot_json = excluded.snapshot_json,
                updated_at_utc = excluded.updated_at_utc
            WHERE session_active_work.tenant_id = excluded.tenant_id
              AND session_active_work.client_app_id = excluded.client_app_id
              AND session_active_work.account_id = excluded.account_id
              AND session_active_work.through_seq <= excluded.through_seq
              AND session_active_work.watermark_level <= excluded.watermark_level
              AND session_active_work.redacted_through_seq = 0
            """;
        cmd.Bind("@tid", session.TenantId);
        cmd.Bind("@cid", session.OriginClientAppId);
        cmd.Bind("@aid", session.AccountId);
        cmd.Bind("@sid", session.SessionId);
        cmd.Bind("@through", compaction.ThroughSeq);
        cmd.Bind("@wm", (int)watermark);
        cmd.Bind("@snap", compaction.SnapshotJson);
        cmd.Bind("@now", now);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new AgentCoreException("COMPACTION_CONFLICT", "压缩快照已变化，未保存本次摘要。");
    }

    public async Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                   tool_name, target_ref, expected_version, payload_json, payload_sha256,
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc, screen_tool_reply
            FROM decisions
            WHERE tenant_id = @tid AND account_id = @aid
            ORDER BY created_at_utc DESC, decision_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);
        var list = new List<WorkerDecisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadDecision(reader));
        return list;
    }

    public async Task<IReadOnlyList<WorkerDecisionRecord>> ListDecisionsForSessionAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                   tool_name, target_ref, expected_version, payload_json, payload_sha256,
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc, screen_tool_reply
            FROM decisions
            WHERE session_id = @sid
            ORDER BY created_at_utc ASC, decision_id ASC
            """;
        cmd.Bind("@sid", sessionId);
        var list = new List<WorkerDecisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadDecision(reader));
        return list;
    }

    public async Task<bool> UpdateDecisionOutcomeAsync(
        string decisionId,
        string status,
        string? lateResultJson,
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
                UPDATE decisions
                SET status = @status, late_result_json = @late, updated_at_utc = @now
                WHERE decision_id = @did
                """;
            cmd.Bind("@status", status);
            cmd.Bind("@late", (object?)lateResultJson ?? DBNull.Value);
            cmd.Bind("@now", now);
            cmd.Bind("@did", decisionId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<bool> TryTransitionDecisionStatusAsync(
        string decisionId,
        IReadOnlyCollection<string> expectedStatuses,
        string newStatus,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expectedStatuses);
        if (expectedStatuses.Count == 0)
            return false;

        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            var placeholders = new List<string>(expectedStatuses.Count);
            var i = 0;
            foreach (var expected in expectedStatuses)
            {
                var name = $"@from{i++}";
                placeholders.Add(name);
                cmd.Bind(name, expected);
            }

            // R-2 §3, R-9 §3: single conditional UPDATE — exactly one concurrent caller wins the claim.
            cmd.CommandText = $"""
                UPDATE decisions
                SET status = @status, updated_at_utc = @now
                WHERE decision_id = @did AND status IN ({string.Join(", ", placeholders)})
                """;
            cmd.Bind("@status", newStatus);
            cmd.Bind("@now", now);
            cmd.Bind("@did", decisionId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> VoidPendingDecisionsForAccountAsync(
        string tenantId,
        string accountId,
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
                UPDATE decisions
                SET status = 'voided', updated_at_utc = @now
                WHERE tenant_id = @tid AND account_id = @aid AND status = 'pending'
                """;
            cmd.Bind("@now", now);
            cmd.Bind("@tid", tenantId);
            cmd.Bind("@aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkerDecisionRecord>> MarkExecutingDecisionsUnknownForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE decisions
                    SET status = 'unknown', updated_at_utc = @now
                    WHERE tenant_id = @tid AND account_id = @aid AND status = 'executing'
                    """;
                update.Bind("@now", now);
                update.Bind("@tid", tenantId);
                update.Bind("@aid", accountId);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var unknowns = new List<WorkerDecisionRecord>();
            await using (var select = conn.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = """
                    SELECT decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                           tool_name, target_ref, expected_version, payload_json, payload_sha256,
                           idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc, screen_tool_reply
                    FROM decisions
                    WHERE tenant_id = @tid AND account_id = @aid AND status = 'unknown'
                    ORDER BY created_at_utc ASC, decision_id ASC
                    """;
                select.Bind("@tid", tenantId);
                select.Bind("@aid", accountId);
                await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    unknowns.Add(ReadDecision(reader));
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return unknowns;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<WorkerDecisionRecord>> MarkLeftoverExecutingDecisionsUnknownAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE decisions
                SET status = 'unknown', updated_at_utc = @now
                WHERE status = 'executing'
                RETURNING decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                          tool_name, target_ref, expected_version, payload_json, payload_sha256,
                          idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc, screen_tool_reply
                """;
            cmd.Bind("@now", clock.GetUtcNow());
            var changed = new List<WorkerDecisionRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                changed.Add(ReadDecision(reader));
            return changed;
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Blind Secret Vault (R-8) ---

    public async Task UpsertEncryptedSecretAsync(EncryptedSecretRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, record.TenantId, record.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO secrets (
                    tenant_id, account_id, slot, wrapped_dek, dek_nonce, dek_tag,
                    ciphertext, payload_nonce, payload_tag, updated_at_utc)
                VALUES (
                    @tid, @aid, @slot, @wdek, @dnonce, @dtag,
                    @ctext, @pnonce, @ptag, @now)
                ON CONFLICT(tenant_id, account_id, slot) DO UPDATE SET
                    wrapped_dek = excluded.wrapped_dek,
                    dek_nonce = excluded.dek_nonce,
                    dek_tag = excluded.dek_tag,
                    ciphertext = excluded.ciphertext,
                    payload_nonce = excluded.payload_nonce,
                    payload_tag = excluded.payload_tag,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Bind("@tid", record.TenantId);
            cmd.Bind("@aid", record.AccountId);
            cmd.Bind("@slot", record.Slot);
            cmd.Bind("@wdek", record.WrappedDek);
            cmd.Bind("@dnonce", record.DekNonce);
            cmd.Bind("@dtag", record.DekTag);
            cmd.Bind("@ctext", record.Ciphertext);
            cmd.Bind("@pnonce", record.PayloadNonce);
            cmd.Bind("@ptag", record.PayloadTag);
            cmd.Bind("@now", record.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<EncryptedSecretRecord?> GetEncryptedSecretAsync(
        string tenantId,
        string accountId,
        string slot,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, account_id, slot, wrapped_dek, dek_nonce, dek_tag,
                   ciphertext, payload_nonce, payload_tag, updated_at_utc
            FROM secrets
            WHERE tenant_id = @tid AND account_id = @aid AND slot = @slot
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);
        cmd.Bind("@slot", slot);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;

        return new EncryptedSecretRecord(
            TenantId: reader.GetString(0),
            AccountId: reader.GetString(1),
            Slot: reader.GetString(2),
            WrappedDek: (byte[])reader.GetValue(3),
            DekNonce: (byte[])reader.GetValue(4),
            DekTag: (byte[])reader.GetValue(5),
            Ciphertext: (byte[])reader.GetValue(6),
            PayloadNonce: (byte[])reader.GetValue(7),
            PayloadTag: (byte[])reader.GetValue(8),
            UpdatedAtUtc: ReadUtc(reader, 9));
    }

    public async Task<bool> HasEncryptedSecretAsync(
        string tenantId,
        string accountId,
        string slot,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM secrets WHERE tenant_id = @tid AND account_id = @aid AND slot = @slot LIMIT 1";
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", accountId);
        cmd.Bind("@slot", slot);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public async Task<bool> DeleteEncryptedSecretAsync(
        string tenantId,
        string accountId,
        string slot,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM secrets WHERE tenant_id = @tid AND account_id = @aid AND slot = @slot";
            cmd.Bind("@tid", tenantId);
            cmd.Bind("@aid", accountId);
            cmd.Bind("@slot", slot);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> DeleteEncryptedSecretsForScopeAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM secrets WHERE tenant_id = @tid AND account_id = @aid";
            cmd.Bind("@tid", tenantId);
            cmd.Bind("@aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Unified Skills Catalog (R-4, R-6) ---

    public async Task<IReadOnlyList<WorkerSkillPackageRecord>> ListSkillPackagesAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, skill_id, name, version, description, trigger_mode,
                   content, content_sha256, byte_length, enabled, revision, updated_at_utc
            FROM skill_packages
            WHERE tenant_id = @tid
            ORDER BY skill_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerSkillPackageRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadSkillPackage(reader));
        return list;
    }

    public async Task<WorkerSkillPackageRecord?> GetSkillPackageAsync(
        string tenantId,
        string skillId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, skill_id, name, version, description, trigger_mode,
                   content, content_sha256, byte_length, enabled, revision, updated_at_utc
            FROM skill_packages
            WHERE tenant_id = @tid AND skill_id = @sid
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@sid", skillId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSkillPackage(reader) : null;
    }

    public async Task<WorkerSkillCatalogRevisionRecord?> GetLatestSkillCatalogRevisionAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, revision, digest, snapshot_json, created_at_utc
            FROM skill_catalog_revisions
            WHERE tenant_id = @tid
            ORDER BY revision DESC
            LIMIT 1
            """;
        cmd.Bind("@tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSkillCatalogRevision(reader) : null;
    }

    public async Task<WorkerSkillCatalogRevisionRecord?> GetSkillCatalogRevisionAsync(
        string tenantId,
        long revision,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, revision, digest, snapshot_json, created_at_utc
            FROM skill_catalog_revisions
            WHERE tenant_id = @tid AND revision = @rev
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@rev", revision);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSkillCatalogRevision(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerSkillCatalogRevisionRecord>> ListSkillCatalogRevisionsAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, revision, digest, snapshot_json, created_at_utc
            FROM skill_catalog_revisions
            WHERE tenant_id = @tid
            ORDER BY revision DESC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerSkillCatalogRevisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadSkillCatalogRevision(reader));
        return list;
    }

    public async Task<WorkerSkillCatalogRevisionRecord> ReplaceSkillsAndRecordRevisionAsync(
        string tenantId,
        IReadOnlyList<WorkerSkillPackageRecord> nextSkills,
        long nextRevision,
        string digest,
        string snapshotJson,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nextSkills);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM skill_packages WHERE tenant_id = @tid";
                del.Bind("@tid", tenantId);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var s in nextSkills)
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO skill_packages (
                        tenant_id, skill_id, name, version, description, trigger_mode,
                        content, content_sha256, byte_length, enabled, revision, updated_at_utc)
                    VALUES (
                        @tid, @sid, @name, @ver, @desc, @mode,
                        @content, @sha, @bytes, @enabled, @rev, @now)
                    """;
                ins.Bind("@tid", tenantId);
                ins.Bind("@sid", s.SkillId);
                ins.Bind("@name", s.Name);
                ins.Bind("@ver", s.Version);
                ins.Bind("@desc", s.Description);
                ins.Bind("@mode", s.TriggerMode == SkillTriggerMode.AlwaysOn ? "always_on" : "manual");
                ins.Bind("@content", s.Content);
                ins.Bind("@sha", s.ContentSha256);
                ins.Bind("@bytes", s.ByteLength);
                ins.Bind("@enabled", s.Enabled);
                ins.Bind("@rev", nextRevision);
                ins.Bind("@now", now);
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var insRev = conn.CreateCommand())
            {
                insRev.Transaction = tx;
                insRev.CommandText = """
                    INSERT INTO skill_catalog_revisions (tenant_id, revision, digest, snapshot_json, created_at_utc)
                    VALUES (@tid, @rev, @digest, @snap, @now)
                    """;
                insRev.Bind("@tid", tenantId);
                insRev.Bind("@rev", nextRevision);
                insRev.Bind("@digest", digest);
                insRev.Bind("@snap", snapshotJson);
                insRev.Bind("@now", now);
                await insRev.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new WorkerSkillCatalogRevisionRecord(tenantId, nextRevision, digest, snapshotJson, now);
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Agent Profiles & Revisions (R-4, R-5) ---

    public async Task<WorkerAgentProfileRecord?> GetAgentProfileAsync(
        string tenantId,
        string profileId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadProfileAsync(conn, null, tenantId, profileId, ct).ConfigureAwait(false);
    }

    private static async Task<WorkerAgentProfileRecord?> ReadProfileAsync(
        DbConnection conn, DbTransaction? tx, string tenantId, string profileId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT tenant_id, profile_id, current_revision, layer1_prompt, white_label_vars_json,
                   always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                   content_digest, updated_at_utc, phishing_defense_mode, external_zero_permission
            FROM agent_profiles
            WHERE tenant_id = @tid AND profile_id = @pid
            """;
        // R-14. Another instance may publish a stricter policy meanwhile. Hold the row until this write commits.
        if (tx is not null && conn is not SqliteConnection)
            cmd.CommandText += " FOR SHARE";
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@pid", profileId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAgentProfile(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerAgentProfileRecord>> ListAgentProfilesAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, profile_id, current_revision, layer1_prompt, white_label_vars_json,
                   always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                   content_digest, updated_at_utc, phishing_defense_mode, external_zero_permission
            FROM agent_profiles
            WHERE tenant_id = @tid
            ORDER BY profile_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerAgentProfileRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadAgentProfile(reader));
        return list;
    }

    public async Task<WorkerProfileRevisionRecord?> GetProfileRevisionAsync(
        string tenantId,
        string profileId,
        long revision,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, profile_id, revision, layer1_prompt, white_label_vars_json,
                   always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                   content_digest, created_at_utc, phishing_defense_mode, external_zero_permission
            FROM profile_revisions
            WHERE tenant_id = @tid AND profile_id = @pid AND revision = @rev
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@pid", profileId);
        cmd.Bind("@rev", revision);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadProfileRevision(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerProfileRevisionRecord>> ListProfileRevisionsAsync(
        string tenantId,
        string profileId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, profile_id, revision, layer1_prompt, white_label_vars_json,
                   always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                   content_digest, created_at_utc, phishing_defense_mode, external_zero_permission
            FROM profile_revisions
            WHERE tenant_id = @tid AND profile_id = @pid
            ORDER BY revision DESC
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@pid", profileId);
        var list = new List<WorkerProfileRevisionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadProfileRevision(reader));
        return list;
    }

    public async Task<WorkerAgentProfileRecord> PublishAgentProfileRevisionAsync(
        WorkerAgentProfileRecord profile,
        WorkerProfileRevisionRecord revisionRecord,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(revisionRecord);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var varsJson = JsonSerializer.Serialize(profile.WhiteLabelVariables, CoreDigest.Json);
            var skillsJson = JsonSerializer.Serialize(profile.AlwaysOnSkillIds, CoreDigest.Json);
            var aliasesJson = JsonSerializer.Serialize(profile.AllowedModelAliases, CoreDigest.Json);
            var toolsJson = JsonSerializer.Serialize(profile.EnabledToolNames, CoreDigest.Json);

            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var insRev = conn.CreateCommand())
            {
                insRev.Transaction = tx;
                insRev.CommandText = """
                    INSERT INTO profile_revisions (
                        tenant_id, profile_id, revision, layer1_prompt, white_label_vars_json,
                        always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                        content_digest, phishing_defense_mode, external_zero_permission, created_at_utc)
                    VALUES (
                        @tid, @pid, @rev, @l1, @vars,
                        @skills, @aliases, @tools, @digest, @pmode, @extzero, @created)
                    """;
                insRev.Bind("@tid", revisionRecord.TenantId);
                insRev.Bind("@pid", revisionRecord.ProfileId);
                insRev.Bind("@rev", revisionRecord.Revision);
                insRev.Bind("@l1", revisionRecord.Layer1Prompt);
                insRev.Bind("@vars", varsJson);
                insRev.Bind("@skills", skillsJson);
                insRev.Bind("@aliases", aliasesJson);
                insRev.Bind("@tools", toolsJson);
                insRev.Bind("@digest", revisionRecord.ContentDigest);
                insRev.Bind("@pmode", (int)revisionRecord.PhishingDefenseMode);
                insRev.Bind("@extzero", revisionRecord.ExternalZeroPermission );
                insRev.Bind("@created", revisionRecord.CreatedAtUtc);
                await insRev.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO agent_profiles (
                        tenant_id, profile_id, current_revision, layer1_prompt, white_label_vars_json,
                        always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                        content_digest, phishing_defense_mode, external_zero_permission, updated_at_utc)
                    VALUES (
                        @tid, @pid, @rev, @l1, @vars,
                        @skills, @aliases, @tools, @digest, @pmode, @extzero, @updated)
                    ON CONFLICT(tenant_id, profile_id) DO UPDATE SET
                        current_revision = excluded.current_revision,
                        layer1_prompt = excluded.layer1_prompt,
                        white_label_vars_json = excluded.white_label_vars_json,
                        always_on_skill_ids_json = excluded.always_on_skill_ids_json,
                        allowed_model_aliases_json = excluded.allowed_model_aliases_json,
                        enabled_tool_names_json = excluded.enabled_tool_names_json,
                        content_digest = excluded.content_digest,
                        phishing_defense_mode = excluded.phishing_defense_mode,
                        external_zero_permission = excluded.external_zero_permission,
                        updated_at_utc = excluded.updated_at_utc
                    """;
                upsert.Bind("@tid", profile.TenantId);
                upsert.Bind("@pid", profile.ProfileId);
                upsert.Bind("@rev", profile.CurrentRevision);
                upsert.Bind("@l1", profile.Layer1Prompt);
                upsert.Bind("@vars", varsJson);
                upsert.Bind("@skills", skillsJson);
                upsert.Bind("@aliases", aliasesJson);
                upsert.Bind("@tools", toolsJson);
                upsert.Bind("@digest", profile.ContentDigest);
                upsert.Bind("@pmode", (int)profile.PhishingDefenseMode);
                upsert.Bind("@extzero", profile.ExternalZeroPermission );
                upsert.Bind("@updated", profile.UpdatedAtUtc);
                await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return profile;
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Unified Model Pool (R-7, R-8) ---

    public async Task<WorkerModelProviderRecord> UpsertModelProviderAsync(
        WorkerModelProviderRecord provider,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO model_providers (
                    tenant_id, provider_id, template_id, display_name, endpoint_url, secret_slot, enabled, updated_at_utc)
                VALUES (@tid, @pid, @tmpl, @name, @url, @slot, @enabled, @now)
                ON CONFLICT(tenant_id, provider_id) DO UPDATE SET
                    template_id = excluded.template_id,
                    display_name = excluded.display_name,
                    endpoint_url = excluded.endpoint_url,
                    secret_slot = excluded.secret_slot,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Bind("@tid", provider.TenantId);
            cmd.Bind("@pid", provider.ProviderId);
            cmd.Bind("@tmpl", provider.TemplateId);
            cmd.Bind("@name", provider.DisplayName);
            cmd.Bind("@url", provider.EndpointUrl);
            cmd.Bind("@slot", provider.SecretSlot);
            cmd.Bind("@enabled", provider.Enabled);
            cmd.Bind("@now", provider.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return provider;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerModelProviderRecord?> GetModelProviderAsync(
        string tenantId,
        string providerId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, provider_id, template_id, display_name, endpoint_url, secret_slot, enabled, updated_at_utc
            FROM model_providers
            WHERE tenant_id = @tid AND provider_id = @pid
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@pid", providerId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadModelProvider(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerModelProviderRecord>> ListModelProvidersAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, provider_id, template_id, display_name, endpoint_url, secret_slot, enabled, updated_at_utc
            FROM model_providers
            WHERE tenant_id = @tid
            ORDER BY provider_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerModelProviderRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadModelProvider(reader));
        return list;
    }

    public async Task<WorkerModelSourceRecord> UpsertModelSourceAsync(
        WorkerModelSourceRecord source,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO model_sources (
                    tenant_id, source_id, provider_id, model_name, egress_trust_level,
                    effective_max_input_bytes, priority, enabled, updated_at_utc)
                VALUES (@tid, @sid, @pid, @mname, @trust, @maxin, @prio, @enabled, @now)
                ON CONFLICT(tenant_id, source_id) DO UPDATE SET
                    provider_id = excluded.provider_id,
                    model_name = excluded.model_name,
                    egress_trust_level = excluded.egress_trust_level,
                    effective_max_input_bytes = excluded.effective_max_input_bytes,
                    priority = excluded.priority,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Bind("@tid", source.TenantId);
            cmd.Bind("@sid", source.SourceId);
            cmd.Bind("@pid", source.ProviderId);
            cmd.Bind("@mname", source.ModelName);
            cmd.Bind("@trust", (int)source.EgressTrustLevel);
            cmd.Bind("@maxin", source.EffectiveMaxInputBytes);
            cmd.Bind("@prio", source.Priority);
            cmd.Bind("@enabled", source.Enabled);
            cmd.Bind("@now", source.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return source;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerModelSourceRecord?> GetModelSourceAsync(
        string tenantId,
        string sourceId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, source_id, provider_id, model_name, egress_trust_level,
                   effective_max_input_bytes, priority, enabled, updated_at_utc
            FROM model_sources
            WHERE tenant_id = @tid AND source_id = @sid
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@sid", sourceId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadModelSource(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerModelSourceRecord>> ListModelSourcesAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, source_id, provider_id, model_name, egress_trust_level,
                   effective_max_input_bytes, priority, enabled, updated_at_utc
            FROM model_sources
            WHERE tenant_id = @tid
            ORDER BY priority ASC, source_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerModelSourceRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadModelSource(reader));
        return list;
    }

    public async Task<WorkerModelAliasRecord> UpsertModelAliasAsync(
        WorkerModelAliasRecord alias,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO model_aliases (
                    tenant_id, alias_id, display_name, source_ids_json, enabled, updated_at_utc)
                VALUES (@tid, @aid, @name, @sids, @enabled, @now)
                ON CONFLICT(tenant_id, alias_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    source_ids_json = excluded.source_ids_json,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Bind("@tid", alias.TenantId);
            cmd.Bind("@aid", alias.AliasId);
            cmd.Bind("@name", alias.DisplayName);
            cmd.Bind("@sids", JsonSerializer.Serialize(alias.SourceIds, CoreDigest.Json));
            cmd.Bind("@enabled", alias.Enabled);
            cmd.Bind("@now", alias.UpdatedAtUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return alias;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerModelAliasRecord?> GetModelAliasAsync(
        string tenantId,
        string aliasId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, alias_id, display_name, source_ids_json, enabled, updated_at_utc
            FROM model_aliases
            WHERE tenant_id = @tid AND alias_id = @aid
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@aid", aliasId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadModelAlias(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerModelAliasRecord>> ListModelAliasesAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, alias_id, display_name, source_ids_json, enabled, updated_at_utc
            FROM model_aliases
            WHERE tenant_id = @tid
            ORDER BY alias_id ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerModelAliasRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadModelAlias(reader));
        return list;
    }

    // --- Enterprise Controlled MCP Tools (R-2, R-7, R-8) ---

    public async Task<WorkerEnterpriseMcpToolRecord> UpsertEnterpriseMcpToolAsync(
        WorkerEnterpriseMcpToolRecord tool,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO enterprise_mcp_tools (
                    tenant_id, tool_name, endpoint_url, description, is_write, default_sensitivity,
                    requires_expected_version, no_version_applicable, requires_idempotency_key, enabled, updated_at_utc, input_schema_json)
                VALUES (@tid, @name, @url, @desc, @write, @sens, @reqVer, @noVer, @reqIdem, @enabled, @now, @schema)
                ON CONFLICT(tenant_id, tool_name) DO UPDATE SET
                    endpoint_url = excluded.endpoint_url,
                    description = excluded.description,
                    is_write = excluded.is_write,
                    default_sensitivity = excluded.default_sensitivity,
                    requires_expected_version = excluded.requires_expected_version,
                    no_version_applicable = excluded.no_version_applicable,
                    requires_idempotency_key = excluded.requires_idempotency_key,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc,
                    input_schema_json = excluded.input_schema_json
                """;
            cmd.Bind("@tid", tool.TenantId);
            cmd.Bind("@name", tool.ToolName);
            cmd.Bind("@url", tool.EndpointUrl);
            cmd.Bind("@desc", tool.Description);
            cmd.Bind("@write", tool.IsWrite);
            cmd.Bind("@sens", (int)tool.DefaultSensitivity);
            cmd.Bind("@reqVer", tool.RequiresExpectedVersion);
            cmd.Bind("@noVer", tool.NoVersionApplicable);
            cmd.Bind("@reqIdem", tool.RequiresIdempotencyKey);
            cmd.Bind("@enabled", tool.Enabled);
            cmd.Bind("@now", tool.UpdatedAtUtc);
            cmd.Bind("@schema", (object?)tool.InputSchemaJson ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return tool;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerEnterpriseMcpToolRecord?> GetEnterpriseMcpToolAsync(
        string tenantId,
        string toolName,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, tool_name, endpoint_url, description, is_write, default_sensitivity,
                   requires_expected_version, no_version_applicable, requires_idempotency_key, enabled, updated_at_utc, input_schema_json
            FROM enterprise_mcp_tools
            WHERE tenant_id = @tid AND tool_name = @name
            """;
        cmd.Bind("@tid", tenantId);
        cmd.Bind("@name", toolName);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadEnterpriseMcpTool(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerEnterpriseMcpToolRecord>> ListEnterpriseMcpToolsAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, tool_name, endpoint_url, description, is_write, default_sensitivity,
                   requires_expected_version, no_version_applicable, requires_idempotency_key, enabled, updated_at_utc, input_schema_json
            FROM enterprise_mcp_tools
            WHERE tenant_id = @tid
            ORDER BY tool_name ASC
            """;
        cmd.Bind("@tid", tenantId);
        var list = new List<WorkerEnterpriseMcpToolRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadEnterpriseMcpTool(reader));
        return list;
    }

    // Databases written before tools could be registered with a parameter schema.
    private protected static async Task UpgradeEnterpriseMcpToolsAsync(DbConnection conn, CancellationToken ct)
    {
        await using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('enterprise_mcp_tools') WHERE name = 'input_schema_json'";
        if ((long)(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false))! > 0)
            return;
        await using var upgrade = conn.CreateCommand();
        upgrade.CommandText = "ALTER TABLE enterprise_mcp_tools ADD COLUMN input_schema_json TEXT NULL";
        await upgrade.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // Databases written before #237 (R-14) added profile phishing-defense policy columns.
    private protected static async Task UpgradeAgentProfilesAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cards = conn.CreateCommand();
        cards.CommandText = "SELECT COUNT(*) FROM pragma_table_info('decisions') WHERE name = 'screen_tool_reply'";
        if ((long)(await cards.ExecuteScalarAsync(ct).ConfigureAwait(false))! == 0)
        {
            cards.CommandText = "ALTER TABLE decisions ADD COLUMN screen_tool_reply INTEGER NOT NULL DEFAULT 1";
            await cards.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var table in new[] { "agent_profiles", "profile_revisions" })
        {
            await using var probeMode = conn.CreateCommand();
            probeMode.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'phishing_defense_mode'";
            if ((long)(await probeMode.ExecuteScalarAsync(ct).ConfigureAwait(false))! == 0)
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN phishing_defense_mode INTEGER NOT NULL DEFAULT 0";
                await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var probeExt = conn.CreateCommand();
            probeExt.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'external_zero_permission'";
            if ((long)(await probeExt.ExecuteScalarAsync(ct).ConfigureAwait(false))! == 0)
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN external_zero_permission INTEGER NOT NULL DEFAULT 0";
                await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    // --- Readers ---

    private static WorkerDecisionRecord ReadDecision(DbDataReader reader) =>
        new(
            DecisionId: reader.GetString(0),
            SessionId: reader.GetString(1),
            TenantId: reader.GetString(2),
            OriginClientAppId: reader.GetString(3),
            AccountId: reader.GetString(4),
            ToolName: reader.GetString(5),
            TargetRef: reader.GetString(6),
            ExpectedVersion: reader.IsDBNull(7) ? null : reader.GetString(7),
            PayloadJson: reader.GetString(8),
            PayloadSha256: reader.GetString(9),
            IdempotencyKey: reader.GetString(10),
            Status: reader.GetString(11),
            CreatedAtUtc: ReadUtc(reader, 12),
            AuthGeneration: reader.GetInt64(13),
            LateResultJson: reader.IsDBNull(14) ? null : reader.GetString(14),
            UpdatedAtUtc: ReadUtc(reader, 15))
        { ScreenToolReply = reader.GetInt64(16) != 0 };

    private static WorkerSkillPackageRecord ReadSkillPackage(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            SkillId: reader.GetString(1),
            Name: reader.GetString(2),
            Version: reader.GetString(3),
            Description: reader.GetString(4),
            TriggerMode: string.Equals(reader.GetString(5), "always_on", StringComparison.OrdinalIgnoreCase)
                ? SkillTriggerMode.AlwaysOn
                : SkillTriggerMode.Manual,
            Content: reader.GetString(6),
            ContentSha256: reader.GetString(7),
            ByteLength: reader.GetInt32(8),
            Enabled: reader.GetBoolean(9),
            Revision: reader.GetInt64(10),
            UpdatedAtUtc: ReadUtc(reader, 11));

    private static WorkerSkillCatalogRevisionRecord ReadSkillCatalogRevision(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            Revision: reader.GetInt64(1),
            Digest: reader.GetString(2),
            SnapshotJson: reader.GetString(3),
            CreatedAtUtc: ReadUtc(reader, 4));

    private static WorkerAgentProfileRecord ReadAgentProfile(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ProfileId: reader.GetString(1),
            CurrentRevision: reader.GetInt64(2),
            Layer1Prompt: reader.GetString(3),
            WhiteLabelVariables: JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4), CoreDigest.Json)
                ?? new Dictionary<string, string>(StringComparer.Ordinal),
            AlwaysOnSkillIds: JsonSerializer.Deserialize<string[]>(reader.GetString(5), CoreDigest.Json) ?? [],
            AllowedModelAliases: JsonSerializer.Deserialize<string[]>(reader.GetString(6), CoreDigest.Json) ?? [],
            EnabledToolNames: JsonSerializer.Deserialize<string[]>(reader.GetString(7), CoreDigest.Json) ?? [],
            ContentDigest: reader.GetString(8),
            UpdatedAtUtc: ReadUtc(reader, 9),
            PhishingDefenseMode: (PhishingDefenseMode)reader.GetInt32(10),
            ExternalZeroPermission: reader.GetBoolean(11));

    private static WorkerProfileRevisionRecord ReadProfileRevision(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ProfileId: reader.GetString(1),
            Revision: reader.GetInt64(2),
            Layer1Prompt: reader.GetString(3),
            WhiteLabelVariables: JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4), CoreDigest.Json)
                ?? new Dictionary<string, string>(StringComparer.Ordinal),
            AlwaysOnSkillIds: JsonSerializer.Deserialize<string[]>(reader.GetString(5), CoreDigest.Json) ?? [],
            AllowedModelAliases: JsonSerializer.Deserialize<string[]>(reader.GetString(6), CoreDigest.Json) ?? [],
            EnabledToolNames: JsonSerializer.Deserialize<string[]>(reader.GetString(7), CoreDigest.Json) ?? [],
            ContentDigest: reader.GetString(8),
            CreatedAtUtc: ReadUtc(reader, 9),
            PhishingDefenseMode: (PhishingDefenseMode)reader.GetInt32(10),
            ExternalZeroPermission: reader.GetBoolean(11));

    private static WorkerModelProviderRecord ReadModelProvider(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ProviderId: reader.GetString(1),
            TemplateId: reader.GetString(2),
            DisplayName: reader.GetString(3),
            EndpointUrl: reader.GetString(4),
            SecretSlot: reader.GetString(5),
            Enabled: reader.GetBoolean(6),
            UpdatedAtUtc: ReadUtc(reader, 7));

    private static WorkerModelSourceRecord ReadModelSource(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            SourceId: reader.GetString(1),
            ProviderId: reader.GetString(2),
            ModelName: reader.GetString(3),
            EgressTrustLevel: (EgressTrustLevel)reader.GetInt32(4),
            EffectiveMaxInputBytes: reader.GetInt32(5),
            Priority: reader.GetInt32(6),
            Enabled: reader.GetBoolean(7),
            UpdatedAtUtc: ReadUtc(reader, 8));

    private static WorkerModelAliasRecord ReadModelAlias(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            AliasId: reader.GetString(1),
            DisplayName: reader.GetString(2),
            SourceIds: JsonSerializer.Deserialize<string[]>(reader.GetString(3), CoreDigest.Json) ?? [],
            Enabled: reader.GetBoolean(4),
            UpdatedAtUtc: ReadUtc(reader, 5));

    private static WorkerEnterpriseMcpToolRecord ReadEnterpriseMcpTool(DbDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ToolName: reader.GetString(1),
            EndpointUrl: reader.GetString(2),
            Description: reader.GetString(3),
            IsWrite: reader.GetBoolean(4),
            DefaultSensitivity: (SensitivityLevel)reader.GetInt32(5),
            RequiresExpectedVersion: reader.GetBoolean(6),
            NoVersionApplicable: reader.GetBoolean(7),
            RequiresIdempotencyKey: reader.GetBoolean(8),
            Enabled: reader.GetBoolean(9),
            UpdatedAtUtc: ReadUtc(reader, 10),
            InputSchemaJson: reader.IsDBNull(11) ? null : reader.GetString(11));
}
