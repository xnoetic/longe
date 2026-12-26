using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// F-3, F-4, D-20, D-88, D-90, R-2, R-4, R-5, R-6, R-7, R-8, R-9.
// SQLite persistence methods for Blind Secret Vault, Unified Skills Catalog, Agent Profiles,
// Model Pool, Enterprise Controlled MCP Tools, and Account Lifecycle/Reconciliation.

public sealed partial class SqliteWorkerStore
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO tenants (tenant_id, cross_client_session_read, personal_mcp_enabled, config_revision, updated_at_utc)
                VALUES ($tid, 0, $enabled, 1, $now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    personal_mcp_enabled = excluded.personal_mcp_enabled,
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            int deletedSessions;
            await using (var delActiveWork = conn.CreateCommand())
            {
                delActiveWork.Transaction = tx;
                delActiveWork.CommandText = "DELETE FROM session_active_work WHERE tenant_id = $tid AND account_id = $aid";
                delActiveWork.Parameters.AddWithValue("$tid", tenantId);
                delActiveWork.Parameters.AddWithValue("$aid", accountId);
                await delActiveWork.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var delSessions = conn.CreateCommand())
            {
                delSessions.Transaction = tx;
                delSessions.CommandText = "DELETE FROM sessions WHERE tenant_id = $tid AND account_id = $aid";
                delSessions.Parameters.AddWithValue("$tid", tenantId);
                delSessions.Parameters.AddWithValue("$aid", accountId);
                deletedSessions = await delSessions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // M11 R-7 §3 / Worker R-9: Delete memory_vectors BEFORE deleting memories so subquery resolves cleanly.
            int deletedVectors;
            await using (var delVectors = conn.CreateCommand())
            {
                delVectors.Transaction = tx;
                delVectors.CommandText = "DELETE FROM memory_vectors WHERE memory_id IN (SELECT memory_id FROM memories WHERE tenant_id = $tid AND account_id = $aid)";
                delVectors.Parameters.AddWithValue("$tid", tenantId);
                delVectors.Parameters.AddWithValue("$aid", accountId);
                deletedVectors = await delVectors.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedMemories;
            await using (var delMemories = conn.CreateCommand())
            {
                delMemories.Transaction = tx;
                delMemories.CommandText = "DELETE FROM memories WHERE tenant_id = $tid AND account_id = $aid";
                delMemories.Parameters.AddWithValue("$tid", tenantId);
                delMemories.Parameters.AddWithValue("$aid", accountId);
                deletedMemories = await delMemories.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedCandidates;
            await using (var delCandidates = conn.CreateCommand())
            {
                delCandidates.Transaction = tx;
                delCandidates.CommandText = "DELETE FROM memory_candidates WHERE tenant_id = $tid AND account_id = $aid";
                delCandidates.Parameters.AddWithValue("$tid", tenantId);
                delCandidates.Parameters.AddWithValue("$aid", accountId);
                deletedCandidates = await delCandidates.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedSecrets;
            await using (var delSecrets = conn.CreateCommand())
            {
                delSecrets.Transaction = tx;
                delSecrets.CommandText = "DELETE FROM secrets WHERE tenant_id = $tid AND account_id = $aid";
                delSecrets.Parameters.AddWithValue("$tid", tenantId);
                delSecrets.Parameters.AddWithValue("$aid", accountId);
                deletedSecrets = await delSecrets.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedRoutines;
            await using (var delRoutines = conn.CreateCommand())
            {
                delRoutines.Transaction = tx;
                delRoutines.CommandText = "DELETE FROM routines WHERE tenant_id = $tid AND account_id = $aid";
                delRoutines.Parameters.AddWithValue("$tid", tenantId);
                delRoutines.Parameters.AddWithValue("$aid", accountId);
                deletedRoutines = await delRoutines.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedPersonalMcp;
            await using (var delMcp = conn.CreateCommand())
            {
                delMcp.Transaction = tx;
                delMcp.CommandText = "DELETE FROM personal_mcp_servers WHERE tenant_id = $tid AND account_id = $aid";
                delMcp.Parameters.AddWithValue("$tid", tenantId);
                delMcp.Parameters.AddWithValue("$aid", accountId);
                deletedPersonalMcp = await delMcp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int deletedByok;
            await using (var delByok = conn.CreateCommand())
            {
                delByok.Transaction = tx;
                delByok.CommandText = "DELETE FROM personal_byok_models WHERE tenant_id = $tid AND account_id = $aid";
                delByok.Parameters.AddWithValue("$tid", tenantId);
                delByok.Parameters.AddWithValue("$aid", accountId);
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
                        updated_at_utc = $now
                    WHERE tenant_id = $tid AND account_id = $aid
                    """;
                redactDecisions.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
                redactDecisions.Parameters.AddWithValue("$tid", tenantId);
                redactDecisions.Parameters.AddWithValue("$aid", accountId);
                await redactDecisions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var markRetained = conn.CreateCommand())
            {
                markRetained.Transaction = tx;
                markRetained.CommandText = """
                    UPDATE accounts
                    SET data_retained = 0, updated_at_utc = $now
                    WHERE tenant_id = $tid AND account_id = $aid
                    """;
                markRetained.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
                markRetained.Parameters.AddWithValue("$tid", tenantId);
                markRetained.Parameters.AddWithValue("$aid", accountId);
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
            SELECT snapshot_json FROM session_active_work
            WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid AND session_id = $sid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$cid", clientAppId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is string json ? json : null;
    }

    public async Task UpsertSessionActiveWorkAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        string sessionId,
        long throughSeq,
        long redactedThroughSeq,
        SensitivityLevel watermarkLevel,
        string snapshotJson,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO session_active_work (
                    tenant_id, client_app_id, account_id, session_id,
                    through_seq, redacted_through_seq, watermark_level, snapshot_json, updated_at_utc
                )
                VALUES ($tid, $cid, $aid, $sid, $through, $redacted, $wm, $snap, $now)
                ON CONFLICT(session_id) DO UPDATE SET
                    through_seq = excluded.through_seq,
                    redacted_through_seq = excluded.redacted_through_seq,
                    watermark_level = MAX(session_active_work.watermark_level, excluded.watermark_level),
                    snapshot_json = excluded.snapshot_json,
                    updated_at_utc = excluded.updated_at_utc
                WHERE session_active_work.tenant_id = excluded.tenant_id
                  AND session_active_work.client_app_id = excluded.client_app_id
                  AND session_active_work.account_id = excluded.account_id
                """;
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$cid", clientAppId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$through", throughSeq);
            cmd.Parameters.AddWithValue("$redacted", redactedThroughSeq);
            cmd.Parameters.AddWithValue("$wm", (int)watermarkLevel);
            cmd.Parameters.AddWithValue("$snap", snapshotJson);
            cmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<bool> DeleteSessionActiveWorkAsync(string sessionId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM session_active_work WHERE session_id = $sid";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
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
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc
            FROM decisions
            WHERE tenant_id = $tid AND account_id = $aid
            ORDER BY created_at_utc DESC, decision_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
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
                   idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc
            FROM decisions
            WHERE session_id = $sid
            ORDER BY created_at_utc ASC, decision_id ASC
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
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
                SET status = $status, late_result_json = $late, updated_at_utc = $now
                WHERE decision_id = $did
                """;
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$late", (object?)lateResultJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$did", decisionId);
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
                var name = $"$from{i++}";
                placeholders.Add(name);
                cmd.Parameters.AddWithValue(name, expected);
            }

            // R-2 §3, R-9 §3: single conditional UPDATE — exactly one concurrent caller wins the claim.
            cmd.CommandText = $"""
                UPDATE decisions
                SET status = $status, updated_at_utc = $now
                WHERE decision_id = $did AND status IN ({string.Join(", ", placeholders)})
                """;
            cmd.Parameters.AddWithValue("$status", newStatus);
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$did", decisionId);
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
                SET status = 'voided', updated_at_utc = $now
                WHERE tenant_id = $tid AND account_id = $aid AND status = 'pending'
                """;
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE decisions
                    SET status = 'unknown', updated_at_utc = $now
                    WHERE tenant_id = $tid AND account_id = $aid AND status = 'executing'
                    """;
                update.Parameters.AddWithValue("$now", FormatUtc(now));
                update.Parameters.AddWithValue("$tid", tenantId);
                update.Parameters.AddWithValue("$aid", accountId);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var unknowns = new List<WorkerDecisionRecord>();
            await using (var select = conn.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = """
                    SELECT decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                           tool_name, target_ref, expected_version, payload_json, payload_sha256,
                           idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc
                    FROM decisions
                    WHERE tenant_id = $tid AND account_id = $aid AND status = 'unknown'
                    ORDER BY created_at_utc ASC, decision_id ASC
                    """;
                select.Parameters.AddWithValue("$tid", tenantId);
                select.Parameters.AddWithValue("$aid", accountId);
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
                SET status = 'unknown', updated_at_utc = $now
                WHERE status = 'executing'
                RETURNING decision_id, session_id, tenant_id, origin_client_app_id, account_id,
                          tool_name, target_ref, expected_version, payload_json, payload_sha256,
                          idempotency_key, status, created_at_utc, auth_generation, late_result_json, updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, record.TenantId, record.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO secrets (
                    tenant_id, account_id, slot, wrapped_dek, dek_nonce, dek_tag,
                    ciphertext, payload_nonce, payload_tag, updated_at_utc)
                VALUES (
                    $tid, $aid, $slot, $wdek, $dnonce, $dtag,
                    $ctext, $pnonce, $ptag, $now)
                ON CONFLICT(tenant_id, account_id, slot) DO UPDATE SET
                    wrapped_dek = excluded.wrapped_dek,
                    dek_nonce = excluded.dek_nonce,
                    dek_tag = excluded.dek_tag,
                    ciphertext = excluded.ciphertext,
                    payload_nonce = excluded.payload_nonce,
                    payload_tag = excluded.payload_tag,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", record.TenantId);
            cmd.Parameters.AddWithValue("$aid", record.AccountId);
            cmd.Parameters.AddWithValue("$slot", record.Slot);
            cmd.Parameters.AddWithValue("$wdek", record.WrappedDek);
            cmd.Parameters.AddWithValue("$dnonce", record.DekNonce);
            cmd.Parameters.AddWithValue("$dtag", record.DekTag);
            cmd.Parameters.AddWithValue("$ctext", record.Ciphertext);
            cmd.Parameters.AddWithValue("$pnonce", record.PayloadNonce);
            cmd.Parameters.AddWithValue("$ptag", record.PayloadTag);
            cmd.Parameters.AddWithValue("$now", FormatUtc(record.UpdatedAtUtc));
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
            WHERE tenant_id = $tid AND account_id = $aid AND slot = $slot
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$slot", slot);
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
            UpdatedAtUtc: ParseUtc(reader.GetString(9)));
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
        cmd.CommandText = "SELECT 1 FROM secrets WHERE tenant_id = $tid AND account_id = $aid AND slot = $slot LIMIT 1";
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$slot", slot);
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
            cmd.CommandText = "DELETE FROM secrets WHERE tenant_id = $tid AND account_id = $aid AND slot = $slot";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$slot", slot);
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
            cmd.CommandText = "DELETE FROM secrets WHERE tenant_id = $tid AND account_id = $aid";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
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
            WHERE tenant_id = $tid
            ORDER BY skill_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
            WHERE tenant_id = $tid AND skill_id = $sid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$sid", skillId);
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
            WHERE tenant_id = $tid
            ORDER BY revision DESC
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
            WHERE tenant_id = $tid AND revision = $rev
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$rev", revision);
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
            WHERE tenant_id = $tid
            ORDER BY revision DESC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM skill_packages WHERE tenant_id = $tid";
                del.Parameters.AddWithValue("$tid", tenantId);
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
                        $tid, $sid, $name, $ver, $desc, $mode,
                        $content, $sha, $bytes, $enabled, $rev, $now)
                    """;
                ins.Parameters.AddWithValue("$tid", tenantId);
                ins.Parameters.AddWithValue("$sid", s.SkillId);
                ins.Parameters.AddWithValue("$name", s.Name);
                ins.Parameters.AddWithValue("$ver", s.Version);
                ins.Parameters.AddWithValue("$desc", s.Description);
                ins.Parameters.AddWithValue("$mode", s.TriggerMode == SkillTriggerMode.AlwaysOn ? "always_on" : "manual");
                ins.Parameters.AddWithValue("$content", s.Content);
                ins.Parameters.AddWithValue("$sha", s.ContentSha256);
                ins.Parameters.AddWithValue("$bytes", s.ByteLength);
                ins.Parameters.AddWithValue("$enabled", s.Enabled ? 1 : 0);
                ins.Parameters.AddWithValue("$rev", nextRevision);
                ins.Parameters.AddWithValue("$now", FormatUtc(now));
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var insRev = conn.CreateCommand())
            {
                insRev.Transaction = tx;
                insRev.CommandText = """
                    INSERT INTO skill_catalog_revisions (tenant_id, revision, digest, snapshot_json, created_at_utc)
                    VALUES ($tid, $rev, $digest, $snap, $now)
                    """;
                insRev.Parameters.AddWithValue("$tid", tenantId);
                insRev.Parameters.AddWithValue("$rev", nextRevision);
                insRev.Parameters.AddWithValue("$digest", digest);
                insRev.Parameters.AddWithValue("$snap", snapshotJson);
                insRev.Parameters.AddWithValue("$now", FormatUtc(now));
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
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, profile_id, current_revision, layer1_prompt, white_label_vars_json,
                   always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                   content_digest, updated_at_utc
            FROM agent_profiles
            WHERE tenant_id = $tid AND profile_id = $pid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$pid", profileId);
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
                   content_digest, updated_at_utc
            FROM agent_profiles
            WHERE tenant_id = $tid
            ORDER BY profile_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
                   content_digest, created_at_utc
            FROM profile_revisions
            WHERE tenant_id = $tid AND profile_id = $pid AND revision = $rev
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$pid", profileId);
        cmd.Parameters.AddWithValue("$rev", revision);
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
                   content_digest, created_at_utc
            FROM profile_revisions
            WHERE tenant_id = $tid AND profile_id = $pid
            ORDER BY revision DESC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$pid", profileId);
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var insRev = conn.CreateCommand())
            {
                insRev.Transaction = tx;
                insRev.CommandText = """
                    INSERT INTO profile_revisions (
                        tenant_id, profile_id, revision, layer1_prompt, white_label_vars_json,
                        always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                        content_digest, created_at_utc)
                    VALUES (
                        $tid, $pid, $rev, $l1, $vars,
                        $skills, $aliases, $tools, $digest, $created)
                    """;
                insRev.Parameters.AddWithValue("$tid", revisionRecord.TenantId);
                insRev.Parameters.AddWithValue("$pid", revisionRecord.ProfileId);
                insRev.Parameters.AddWithValue("$rev", revisionRecord.Revision);
                insRev.Parameters.AddWithValue("$l1", revisionRecord.Layer1Prompt);
                insRev.Parameters.AddWithValue("$vars", varsJson);
                insRev.Parameters.AddWithValue("$skills", skillsJson);
                insRev.Parameters.AddWithValue("$aliases", aliasesJson);
                insRev.Parameters.AddWithValue("$tools", toolsJson);
                insRev.Parameters.AddWithValue("$digest", revisionRecord.ContentDigest);
                insRev.Parameters.AddWithValue("$created", FormatUtc(revisionRecord.CreatedAtUtc));
                await insRev.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO agent_profiles (
                        tenant_id, profile_id, current_revision, layer1_prompt, white_label_vars_json,
                        always_on_skill_ids_json, allowed_model_aliases_json, enabled_tool_names_json,
                        content_digest, updated_at_utc)
                    VALUES (
                        $tid, $pid, $rev, $l1, $vars,
                        $skills, $aliases, $tools, $digest, $updated)
                    ON CONFLICT(tenant_id, profile_id) DO UPDATE SET
                        current_revision = excluded.current_revision,
                        layer1_prompt = excluded.layer1_prompt,
                        white_label_vars_json = excluded.white_label_vars_json,
                        always_on_skill_ids_json = excluded.always_on_skill_ids_json,
                        allowed_model_aliases_json = excluded.allowed_model_aliases_json,
                        enabled_tool_names_json = excluded.enabled_tool_names_json,
                        content_digest = excluded.content_digest,
                        updated_at_utc = excluded.updated_at_utc
                    """;
                upsert.Parameters.AddWithValue("$tid", profile.TenantId);
                upsert.Parameters.AddWithValue("$pid", profile.ProfileId);
                upsert.Parameters.AddWithValue("$rev", profile.CurrentRevision);
                upsert.Parameters.AddWithValue("$l1", profile.Layer1Prompt);
                upsert.Parameters.AddWithValue("$vars", varsJson);
                upsert.Parameters.AddWithValue("$skills", skillsJson);
                upsert.Parameters.AddWithValue("$aliases", aliasesJson);
                upsert.Parameters.AddWithValue("$tools", toolsJson);
                upsert.Parameters.AddWithValue("$digest", profile.ContentDigest);
                upsert.Parameters.AddWithValue("$updated", FormatUtc(profile.UpdatedAtUtc));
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
                VALUES ($tid, $pid, $tmpl, $name, $url, $slot, $enabled, $now)
                ON CONFLICT(tenant_id, provider_id) DO UPDATE SET
                    template_id = excluded.template_id,
                    display_name = excluded.display_name,
                    endpoint_url = excluded.endpoint_url,
                    secret_slot = excluded.secret_slot,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", provider.TenantId);
            cmd.Parameters.AddWithValue("$pid", provider.ProviderId);
            cmd.Parameters.AddWithValue("$tmpl", provider.TemplateId);
            cmd.Parameters.AddWithValue("$name", provider.DisplayName);
            cmd.Parameters.AddWithValue("$url", provider.EndpointUrl);
            cmd.Parameters.AddWithValue("$slot", provider.SecretSlot);
            cmd.Parameters.AddWithValue("$enabled", provider.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(provider.UpdatedAtUtc));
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
            WHERE tenant_id = $tid AND provider_id = $pid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$pid", providerId);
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
            WHERE tenant_id = $tid
            ORDER BY provider_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
                VALUES ($tid, $sid, $pid, $mname, $trust, $maxin, $prio, $enabled, $now)
                ON CONFLICT(tenant_id, source_id) DO UPDATE SET
                    provider_id = excluded.provider_id,
                    model_name = excluded.model_name,
                    egress_trust_level = excluded.egress_trust_level,
                    effective_max_input_bytes = excluded.effective_max_input_bytes,
                    priority = excluded.priority,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", source.TenantId);
            cmd.Parameters.AddWithValue("$sid", source.SourceId);
            cmd.Parameters.AddWithValue("$pid", source.ProviderId);
            cmd.Parameters.AddWithValue("$mname", source.ModelName);
            cmd.Parameters.AddWithValue("$trust", (int)source.EgressTrustLevel);
            cmd.Parameters.AddWithValue("$maxin", source.EffectiveMaxInputBytes);
            cmd.Parameters.AddWithValue("$prio", source.Priority);
            cmd.Parameters.AddWithValue("$enabled", source.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(source.UpdatedAtUtc));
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
            WHERE tenant_id = $tid AND source_id = $sid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$sid", sourceId);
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
            WHERE tenant_id = $tid
            ORDER BY priority ASC, source_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
                VALUES ($tid, $aid, $name, $sids, $enabled, $now)
                ON CONFLICT(tenant_id, alias_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    source_ids_json = excluded.source_ids_json,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", alias.TenantId);
            cmd.Parameters.AddWithValue("$aid", alias.AliasId);
            cmd.Parameters.AddWithValue("$name", alias.DisplayName);
            cmd.Parameters.AddWithValue("$sids", JsonSerializer.Serialize(alias.SourceIds, CoreDigest.Json));
            cmd.Parameters.AddWithValue("$enabled", alias.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(alias.UpdatedAtUtc));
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
            WHERE tenant_id = $tid AND alias_id = $aid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", aliasId);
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
            WHERE tenant_id = $tid
            ORDER BY alias_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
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
                VALUES ($tid, $name, $url, $desc, $write, $sens, $reqVer, $noVer, $reqIdem, $enabled, $now, $schema)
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
            cmd.Parameters.AddWithValue("$tid", tool.TenantId);
            cmd.Parameters.AddWithValue("$name", tool.ToolName);
            cmd.Parameters.AddWithValue("$url", tool.EndpointUrl);
            cmd.Parameters.AddWithValue("$desc", tool.Description);
            cmd.Parameters.AddWithValue("$write", tool.IsWrite ? 1 : 0);
            cmd.Parameters.AddWithValue("$sens", (int)tool.DefaultSensitivity);
            cmd.Parameters.AddWithValue("$reqVer", tool.RequiresExpectedVersion ? 1 : 0);
            cmd.Parameters.AddWithValue("$noVer", tool.NoVersionApplicable ? 1 : 0);
            cmd.Parameters.AddWithValue("$reqIdem", tool.RequiresIdempotencyKey ? 1 : 0);
            cmd.Parameters.AddWithValue("$enabled", tool.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", FormatUtc(tool.UpdatedAtUtc));
            cmd.Parameters.AddWithValue("$schema", (object?)tool.InputSchemaJson ?? DBNull.Value);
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
            WHERE tenant_id = $tid AND tool_name = $name
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$name", toolName);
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
            WHERE tenant_id = $tid
            ORDER BY tool_name ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        var list = new List<WorkerEnterpriseMcpToolRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadEnterpriseMcpTool(reader));
        return list;
    }

    // Databases written before tools could be registered with a parameter schema.
    private static async Task UpgradeEnterpriseMcpToolsAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('enterprise_mcp_tools') WHERE name = 'input_schema_json'";
        if ((long)(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false))! > 0)
            return;
        await using var upgrade = conn.CreateCommand();
        upgrade.CommandText = "ALTER TABLE enterprise_mcp_tools ADD COLUMN input_schema_json TEXT NULL";
        await upgrade.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Readers ---

    private static WorkerDecisionRecord ReadDecision(SqliteDataReader reader) =>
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
            CreatedAtUtc: ParseUtc(reader.GetString(12)),
            AuthGeneration: reader.GetInt64(13),
            LateResultJson: reader.IsDBNull(14) ? null : reader.GetString(14),
            UpdatedAtUtc: ParseUtc(reader.GetString(15)));

    private static WorkerSkillPackageRecord ReadSkillPackage(SqliteDataReader reader) =>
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
            Enabled: reader.GetInt64(9) != 0,
            Revision: reader.GetInt64(10),
            UpdatedAtUtc: ParseUtc(reader.GetString(11)));

    private static WorkerSkillCatalogRevisionRecord ReadSkillCatalogRevision(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            Revision: reader.GetInt64(1),
            Digest: reader.GetString(2),
            SnapshotJson: reader.GetString(3),
            CreatedAtUtc: ParseUtc(reader.GetString(4)));

    private static WorkerAgentProfileRecord ReadAgentProfile(SqliteDataReader reader) =>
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
            UpdatedAtUtc: ParseUtc(reader.GetString(9)));

    private static WorkerProfileRevisionRecord ReadProfileRevision(SqliteDataReader reader) =>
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
            CreatedAtUtc: ParseUtc(reader.GetString(9)));

    private static WorkerModelProviderRecord ReadModelProvider(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ProviderId: reader.GetString(1),
            TemplateId: reader.GetString(2),
            DisplayName: reader.GetString(3),
            EndpointUrl: reader.GetString(4),
            SecretSlot: reader.GetString(5),
            Enabled: reader.GetInt64(6) != 0,
            UpdatedAtUtc: ParseUtc(reader.GetString(7)));

    private static WorkerModelSourceRecord ReadModelSource(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            SourceId: reader.GetString(1),
            ProviderId: reader.GetString(2),
            ModelName: reader.GetString(3),
            EgressTrustLevel: (EgressTrustLevel)reader.GetInt32(4),
            EffectiveMaxInputBytes: reader.GetInt32(5),
            Priority: reader.GetInt32(6),
            Enabled: reader.GetInt64(7) != 0,
            UpdatedAtUtc: ParseUtc(reader.GetString(8)));

    private static WorkerModelAliasRecord ReadModelAlias(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            AliasId: reader.GetString(1),
            DisplayName: reader.GetString(2),
            SourceIds: JsonSerializer.Deserialize<string[]>(reader.GetString(3), CoreDigest.Json) ?? [],
            Enabled: reader.GetInt64(4) != 0,
            UpdatedAtUtc: ParseUtc(reader.GetString(5)));

    private static WorkerEnterpriseMcpToolRecord ReadEnterpriseMcpTool(SqliteDataReader reader) =>
        new(
            TenantId: reader.GetString(0),
            ToolName: reader.GetString(1),
            EndpointUrl: reader.GetString(2),
            Description: reader.GetString(3),
            IsWrite: reader.GetInt64(4) != 0,
            DefaultSensitivity: (SensitivityLevel)reader.GetInt32(5),
            RequiresExpectedVersion: reader.GetInt64(6) != 0,
            NoVersionApplicable: reader.GetInt64(7) != 0,
            RequiresIdempotencyKey: reader.GetInt64(8) != 0,
            Enabled: reader.GetInt64(9) != 0,
            UpdatedAtUtc: ParseUtc(reader.GetString(10)),
            InputSchemaJson: reader.IsDBNull(11) ? null : reader.GetString(11));
}
