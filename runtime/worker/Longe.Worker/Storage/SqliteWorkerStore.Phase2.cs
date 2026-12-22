using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Routines;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Storage;

// F-5, D-20, D-88, D-90 Q5, R-9, R-11, R-12, S-12, S-13, S-14, A-13b, A-15, A-16, A-17, A-18.
// SQLite persistence methods for Phase 2 Scheduled Routines, Personal MCP Governance,
// Optional Employee BYOK, and Embeddable Web UI Origin Whitelists / One-Time Ticket Consumption.

public sealed partial class SqliteWorkerStore
{
    private static readonly HashSet<string> NonTerminalRunStatuses = new(StringComparer.Ordinal)
    {
        "skipped_unverified",
        "queued_busy",
        "interrupted"
    };

    // --- Scheduled Routines (R-11, S-12, A-15, A-16, A-13b) ---

    public async Task<TenantRoutinePolicyRecord> GetOrDefaultTenantRoutinePolicyAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, max_active_per_account, min_interval_seconds,
                   max_consecutive_failures, max_concurrent_runs, timezone, updated_at_utc
            FROM tenant_routine_policies
            WHERE tenant_id = $tid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return new TenantRoutinePolicyRecord(
                TenantId: reader.GetString(0),
                MaxActivePerAccount: reader.GetInt32(1),
                MinIntervalSeconds: reader.GetInt32(2),
                MaxConsecutiveFailures: reader.GetInt32(3),
                MaxConcurrentRuns: reader.GetInt32(4),
                Timezone: reader.GetString(5),
                UpdatedAtUtc: ParseUtc(reader.GetString(6)));
        }

        return new TenantRoutinePolicyRecord(
            TenantId: tenantId,
            MaxActivePerAccount: 10,
            MinIntervalSeconds: 300,
            MaxConsecutiveFailures: 3,
            MaxConcurrentRuns: 4,
            Timezone: "UTC",
            UpdatedAtUtc: clock.GetUtcNow());
    }

    public async Task<TenantRoutinePolicyRecord> UpsertTenantRoutinePolicyAsync(
        TenantRoutinePolicyRecord policy,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tenant_routine_policies (
                    tenant_id, max_active_per_account, min_interval_seconds,
                    max_consecutive_failures, max_concurrent_runs, timezone, updated_at_utc)
                VALUES ($tid, $maxAct, $minInt, $maxFail, $maxConc, $tz, $now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    max_active_per_account = excluded.max_active_per_account,
                    min_interval_seconds = excluded.min_interval_seconds,
                    max_consecutive_failures = excluded.max_consecutive_failures,
                    max_concurrent_runs = excluded.max_concurrent_runs,
                    timezone = excluded.timezone,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", policy.TenantId);
            cmd.Parameters.AddWithValue("$maxAct", policy.MaxActivePerAccount);
            cmd.Parameters.AddWithValue("$minInt", policy.MinIntervalSeconds);
            cmd.Parameters.AddWithValue("$maxFail", policy.MaxConsecutiveFailures);
            cmd.Parameters.AddWithValue("$maxConc", policy.MaxConcurrentRuns);
            cmd.Parameters.AddWithValue("$tz", policy.Timezone);
            cmd.Parameters.AddWithValue("$now", FormatUtc(policy.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return policy;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerRoutineRecord> CreateRoutineAsync(WorkerRoutineRecord routine, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, routine.TenantId, routine.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO routines (
                    routine_id, tenant_id, client_app_id, account_id, target_session_id,
                    name, prompt_text, precheck_tool_name, cron_or_interval_seconds,
                    timezone, freshness_window_seconds, jitter_seconds, status,
                    consecutive_failures, next_slot_utc, last_slot_utc, created_at_utc, updated_at_utc, schedule_json)
                VALUES (
                    $rid, $tid, $cid, $aid, $tsid,
                    $name, $prompt, $precheck, $interval,
                    $tz, $fresh, $jitter, $status,
                    $fails, $nextSlot, $lastSlot, $created, $updated, $schedule)
                """;
            BindRoutineParameters(cmd, routine);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return routine;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerRoutineRecord?> GetRoutineByIdAsync(string routineId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT routine_id, tenant_id, client_app_id, account_id, target_session_id,
                   name, prompt_text, precheck_tool_name, cron_or_interval_seconds,
                   timezone, freshness_window_seconds, jitter_seconds, status,
                   consecutive_failures, next_slot_utc, last_slot_utc, created_at_utc, updated_at_utc, schedule_json
            FROM routines
            WHERE routine_id = $rid
            """;
        cmd.Parameters.AddWithValue("$rid", routineId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRoutine(reader) : null;
    }

    public async Task<IReadOnlyList<WorkerRoutineRecord>> ListRoutinesForAccountAsync(
        string tenantId,
        string clientAppId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT routine_id, tenant_id, client_app_id, account_id, target_session_id,
                   name, prompt_text, precheck_tool_name, cron_or_interval_seconds,
                   timezone, freshness_window_seconds, jitter_seconds, status,
                   consecutive_failures, next_slot_utc, last_slot_utc, created_at_utc, updated_at_utc, schedule_json
            FROM routines
            WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
            ORDER BY created_at_utc DESC, routine_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$cid", clientAppId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        var list = new List<WorkerRoutineRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadRoutine(reader));
        return list;
    }

    public async Task<IReadOnlyList<WorkerRoutineRecord>> ListDueActiveRoutinesAsync(
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT routine_id, tenant_id, client_app_id, account_id, target_session_id,
                   name, prompt_text, precheck_tool_name, cron_or_interval_seconds,
                   timezone, freshness_window_seconds, jitter_seconds, status,
                   consecutive_failures, next_slot_utc, last_slot_utc, created_at_utc, updated_at_utc, schedule_json
            FROM routines
            WHERE status = 'active' AND next_slot_utc IS NOT NULL AND next_slot_utc <= $now
            ORDER BY next_slot_utc ASC, routine_id ASC
            """;
        cmd.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
        var list = new List<WorkerRoutineRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadRoutine(reader));
        return list;
    }

    private static bool IsRetryableRun(WorkerRoutineRunRecord run) =>
        run.UserNotice is null && NonTerminalRunStatuses.Contains(run.Status);

    // Databases written before structured schedules: the old text cannot be trusted, so those routines stop (R-11).
    private static async Task UpgradeRoutineTablesAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var probe = conn.CreateCommand();
        probe.CommandText = """
            SELECT (SELECT COUNT(*) FROM pragma_table_info('routines') WHERE name = 'schedule_json'),
                   (SELECT COUNT(*) FROM pragma_table_info('routine_runs') WHERE name = 'user_notice')
            """;
        long hasSchedule, hasNotice;
        await using (var reader = await probe.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            (hasSchedule, hasNotice) = (reader.GetInt64(0), reader.GetInt64(1));
        }

        await using var upgrade = conn.CreateCommand();
        upgrade.CommandText =
            (hasSchedule == 0 ? "ALTER TABLE routines ADD COLUMN schedule_json TEXT NOT NULL DEFAULT '';" : string.Empty) +
            (hasNotice == 0 ? "ALTER TABLE routine_runs ADD COLUMN user_notice TEXT NULL;" : string.Empty) +
            "UPDATE routines SET status = 'paused' WHERE status = 'active' AND schedule_json = '';";
        await upgrade.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-11: activates a draft or paused routine only if, in the same transaction, the tenant's current minimum
    /// interval holds and the account is below its active limit. The limit is per person, across client apps.
    /// </summary>
    public async Task<RoutineActivationResult> TryActivateRoutineAsync(
        string routineId,
        IReadOnlyCollection<string> fromStatuses,
        DateTimeOffset nextSlotUtc,
        CancellationToken ct = default)
    {
        var routine = await GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
        if (routine is null)
            return RoutineActivationResult.StateChanged;

        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Policy writes take the same gate, so this value cannot change before the update below.
            var policy = await GetOrDefaultTenantRoutinePolicyAsync(routine.TenantId, ct).ConfigureAwait(false);
            if (routine.CronOrIntervalSeconds < policy.MinIntervalSeconds)
                return RoutineActivationResult.IntervalTooShort;

            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, routine.TenantId, routine.AccountId, ct).ConfigureAwait(false);
            await using var count = conn.CreateCommand();
            count.Transaction = tx;
            count.CommandText = """
                SELECT COUNT(*) FROM routines
                WHERE tenant_id = $tid AND account_id = $aid AND status = 'active' AND routine_id <> $rid
                """;
            count.Parameters.AddWithValue("$tid", routine.TenantId);
            count.Parameters.AddWithValue("$aid", routine.AccountId);
            count.Parameters.AddWithValue("$rid", routineId);
            if ((long)(await count.ExecuteScalarAsync(ct).ConfigureAwait(false))! >= policy.MaxActivePerAccount)
                return RoutineActivationResult.MaxActiveExceeded;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE routines
                SET status = 'active', consecutive_failures = 0, next_slot_utc = $next, updated_at_utc = $now
                WHERE routine_id = $rid AND status IN (SELECT value FROM json_each($from))
                """;
            cmd.Parameters.AddWithValue("$rid", routineId);
            cmd.Parameters.AddWithValue("$next", FormatUtc(nextSlotUtc));
            cmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            cmd.Parameters.AddWithValue("$from", JsonSerializer.Serialize(fromStatuses));
            var changed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return changed == 1 ? RoutineActivationResult.Activated : RoutineActivationResult.StateChanged;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<bool> TryPauseRoutineAsync(string routineId, CancellationToken ct = default) =>
        await WriteRoutineAsync("""
            UPDATE routines SET status = 'paused', updated_at_utc = $now
            WHERE routine_id = $rid AND status IN ('active', 'auto_paused', 'paused')
            """, routineId, null, ct).ConfigureAwait(false) > 0;

    public Task DisableRoutineAsync(string routineId, DateTimeOffset slotTimeUtc, CancellationToken ct = default) =>
        WriteRoutineAsync("""
            UPDATE routines SET status = 'disabled', last_slot_utc = $slot, updated_at_utc = $now
            WHERE routine_id = $rid
            """, routineId, cmd => cmd.Parameters.AddWithValue("$slot", FormatUtc(slotTimeUtc)), ct);

    /// <summary>
    /// S-12: records a finished slot without touching anything the user can change. A routine paused meanwhile stays
    /// paused, and one paused and resumed meanwhile keeps the later next slot chosen on resume.
    /// </summary>
    public async Task<WorkerRoutineRecord?> RecordRoutineSlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        DateTimeOffset nextSlotUtc,
        RoutineFailureEffect failures,
        int maxConsecutiveFailures,
        CancellationToken ct = default)
    {
        await WriteRoutineAsync("""
            UPDATE routines SET
                last_slot_utc = CASE WHEN last_slot_utc IS NULL OR last_slot_utc < $slot THEN $slot ELSE last_slot_utc END,
                next_slot_utc = CASE WHEN status = 'active' AND (next_slot_utc IS NULL OR next_slot_utc < $next)
                    THEN $next ELSE next_slot_utc END,
                consecutive_failures = CASE $effect
                    WHEN 'Reset' THEN 0
                    WHEN 'Increment' THEN consecutive_failures + 1
                    ELSE consecutive_failures END,
                status = CASE WHEN status = 'active' AND $effect = 'Increment' AND consecutive_failures + 1 >= $max
                    THEN 'auto_paused' ELSE status END,
                updated_at_utc = $now
            WHERE routine_id = $rid
            """, routineId, cmd =>
            {
                cmd.Parameters.AddWithValue("$slot", FormatUtc(slotTimeUtc));
                cmd.Parameters.AddWithValue("$next", FormatUtc(nextSlotUtc));
                cmd.Parameters.AddWithValue("$effect", failures.ToString());
                cmd.Parameters.AddWithValue("$max", maxConsecutiveFailures);
            }, ct).ConfigureAwait(false);
        return await GetRoutineByIdAsync(routineId, ct).ConfigureAwait(false);
    }

    private async Task<int> WriteRoutineAsync(string sql, string routineId, Action<SqliteCommand>? bind, CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$rid", routineId);
            cmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            bind?.Invoke(cmd);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    /// <summary>R-11: earlier slots still waiting for a retry when a newer slot takes over.</summary>
    public async Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRetryableRoutineRunsBeforeAsync(
        string routineId,
        DateTimeOffset beforeSlotUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT run_id, routine_id, slot_time_utc, status, model_calls, enterprise_reads, detail, created_at_utc, user_notice
            FROM routine_runs
            WHERE routine_id = $rid AND slot_time_utc < $before AND user_notice IS NULL
              AND status IN (SELECT value FROM json_each($retryable))
            ORDER BY slot_time_utc ASC
            """;
        cmd.Parameters.AddWithValue("$rid", routineId);
        cmd.Parameters.AddWithValue("$before", FormatUtc(beforeSlotUtc));
        cmd.Parameters.AddWithValue("$retryable", JsonSerializer.Serialize(NonTerminalRunStatuses));
        var list = new List<WorkerRoutineRunRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadRoutineRun(reader));
        return list;
    }

    /// <summary>A run still marked running at startup was cut off by a crash; its result is unknown, so it is not repeated.</summary>
    public async Task<int> CloseAbandonedRoutineRunsAsync(string detail, CancellationToken ct = default)
    {
        return await WriteRoutineAsync(
            "UPDATE routine_runs SET status = 'failed', detail = $detail WHERE status = 'running'",
            string.Empty, cmd => cmd.Parameters.AddWithValue("$detail", detail), ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteRoutineAsync(string routineId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM routines WHERE routine_id = $rid";
            cmd.Parameters.AddWithValue("$rid", routineId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> PauseActiveRoutinesForAccountAsync(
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
            cmd.CommandText = """
                UPDATE routines
                SET status = 'paused', updated_at_utc = $now
                WHERE tenant_id = $tid AND account_id = $aid AND status = 'active'
                """;
            cmd.Parameters.AddWithValue("$now", FormatUtc(clock.GetUtcNow()));
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> DisableAndDeleteRoutinesForAccountAsync(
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
            cmd.CommandText = "DELETE FROM routines WHERE tenant_id = $tid AND account_id = $aid";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<RoutineSlotClaimResult> TryClaimRoutineSlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        string runId,
        bool allowRetryOfNonTerminal,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var slotKey = FormatUtc(slotTimeUtc);
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var existing = await ReadRoutineRunBySlotConnAsync(conn, routineId, slotKey, ct, tx).ConfigureAwait(false);
            if (existing is not null)
            {
                var isRetryable = allowRetryOfNonTerminal && IsRetryableRun(existing);
                if (!isRetryable)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    var isTerminal = !IsRetryableRun(existing);
                    return new RoutineSlotClaimResult(
                        Acquired: false,
                        AlreadyTerminal: isTerminal,
                        ExistingRun: existing,
                        ClaimedRun: null);
                }

                // Transition retryable slot atomically to 'running' so concurrent callers cannot double-dispatch.
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE routine_runs
                    SET status = 'running'
                    WHERE routine_id = $rid AND slot_time_utc = $slot
                    """;
                upd.Parameters.AddWithValue("$rid", routineId);
                upd.Parameters.AddWithValue("$slot", slotKey);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);

                var claimed = existing with { Status = "running" };
                return new RoutineSlotClaimResult(true, false, existing, claimed);
            }

            // Fresh slot insertion protected by UNIQUE(routine_id, slot_time_utc).
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO routine_runs (
                    run_id, routine_id, slot_time_utc, status, model_calls, enterprise_reads, detail, created_at_utc)
                VALUES ($runId, $rid, $slot, 'running', 0, 0, '', $now)
                """;
            ins.Parameters.AddWithValue("$runId", runId);
            ins.Parameters.AddWithValue("$rid", routineId);
            ins.Parameters.AddWithValue("$slot", slotKey);
            ins.Parameters.AddWithValue("$now", FormatUtc(now));
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            var fresh = new WorkerRoutineRunRecord(runId, routineId, slotTimeUtc.ToUniversalTime(), "running", 0, 0, string.Empty, now);
            return new RoutineSlotClaimResult(true, false, null, fresh);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerRoutineRunRecord> CompleteRoutineRunAsync(
        WorkerRoutineRunRecord run,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            // Every outcome belongs to a claimed slot; when the routine was deleted meanwhile there is nothing to update.
            cmd.CommandText = """
                UPDATE routine_runs SET
                    status = $status,
                    model_calls = $models,
                    enterprise_reads = $reads,
                    detail = $detail,
                    user_notice = $notice
                WHERE routine_id = $rid AND slot_time_utc = $slot
                """;
            cmd.Parameters.AddWithValue("$rid", run.RoutineId);
            cmd.Parameters.AddWithValue("$slot", FormatUtc(run.SlotTimeUtc));
            cmd.Parameters.AddWithValue("$status", run.Status);
            cmd.Parameters.AddWithValue("$models", run.ModelCalls);
            cmd.Parameters.AddWithValue("$reads", run.EnterpriseReads);
            cmd.Parameters.AddWithValue("$detail", run.Detail ?? string.Empty);
            cmd.Parameters.AddWithValue("$notice", (object?)run.UserNotice ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return run;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<WorkerRoutineRunRecord?> GetRoutineRunBySlotAsync(
        string routineId,
        DateTimeOffset slotTimeUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadRoutineRunBySlotConnAsync(conn, routineId, FormatUtc(slotTimeUtc), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkerRoutineRunRecord>> ListRoutineRunsAsync(
        string routineId,
        int limit = 50,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT run_id, routine_id, slot_time_utc, status, model_calls, enterprise_reads, detail, created_at_utc, user_notice
            FROM routine_runs
            WHERE routine_id = $rid
            ORDER BY slot_time_utc DESC, run_id ASC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$rid", routineId);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var list = new List<WorkerRoutineRunRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadRoutineRun(reader));
        return list;
    }

    // --- Employee Self-Service Personal MCP Governance (R-12, D-90 Q5 A, S-13, A-17) ---

    public async Task<PersonalMcpServerRecord> UpsertPersonalMcpServerAsync(
        PersonalMcpServerRecord server,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, server.TenantId, server.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO personal_mcp_servers (
                    server_id, tenant_id, account_id, name, transport, endpoint_url,
                    secret_slot, enabled, created_at_utc, updated_at_utc)
                VALUES ($sid, $tid, $aid, $name, $tr, $url, $slot, $enabled, $created, $updated)
                ON CONFLICT(server_id) DO UPDATE SET
                    name = excluded.name,
                    transport = excluded.transport,
                    endpoint_url = excluded.endpoint_url,
                    secret_slot = excluded.secret_slot,
                    enabled = excluded.enabled,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$sid", server.ServerId);
            cmd.Parameters.AddWithValue("$tid", server.TenantId);
            cmd.Parameters.AddWithValue("$aid", server.AccountId);
            cmd.Parameters.AddWithValue("$name", server.Name);
            cmd.Parameters.AddWithValue("$tr", server.Transport);
            cmd.Parameters.AddWithValue("$url", server.EndpointUrl);
            cmd.Parameters.AddWithValue("$slot", server.SecretSlot);
            cmd.Parameters.AddWithValue("$enabled", server.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", FormatUtc(server.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(server.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return server;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<PersonalMcpServerRecord?> GetPersonalMcpServerByIdAsync(
        string serverId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT server_id, tenant_id, account_id, name, transport, endpoint_url,
                   secret_slot, enabled, created_at_utc, updated_at_utc
            FROM personal_mcp_servers
            WHERE server_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", serverId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadPersonalMcpServer(reader) : null;
    }

    public async Task<IReadOnlyList<PersonalMcpServerRecord>> ListPersonalMcpServersForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT server_id, tenant_id, account_id, name, transport, endpoint_url,
                   secret_slot, enabled, created_at_utc, updated_at_utc
            FROM personal_mcp_servers
            WHERE tenant_id = $tid AND account_id = $aid
            ORDER BY created_at_utc ASC, server_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        var list = new List<PersonalMcpServerRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadPersonalMcpServer(reader));
        return list;
    }

    public async Task<bool> DeletePersonalMcpServerAsync(string serverId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM personal_mcp_servers WHERE server_id = $sid";
            cmd.Parameters.AddWithValue("$sid", serverId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> DeletePersonalMcpServersForAccountAsync(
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
            cmd.CommandText = "DELETE FROM personal_mcp_servers WHERE tenant_id = $tid AND account_id = $aid";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<PersonalMcpExceptionRecord> AddPersonalMcpExceptionAsync(
        PersonalMcpExceptionRecord exception,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO personal_mcp_exceptions (
                    exception_id, tenant_id, domain, port, allowed_cidr, created_at_utc)
                VALUES ($eid, $tid, $dom, $port, $cidr, $created)
                ON CONFLICT(tenant_id, domain, port, allowed_cidr) DO UPDATE SET
                    created_at_utc = excluded.created_at_utc
                """;
            cmd.Parameters.AddWithValue("$eid", exception.ExceptionId);
            cmd.Parameters.AddWithValue("$tid", exception.TenantId);
            cmd.Parameters.AddWithValue("$dom", exception.Domain);
            cmd.Parameters.AddWithValue("$port", exception.Port);
            cmd.Parameters.AddWithValue("$cidr", exception.AllowedCidr);
            cmd.Parameters.AddWithValue("$created", FormatUtc(exception.CreatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return exception;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<PersonalMcpExceptionRecord>> ListPersonalMcpExceptionsAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT exception_id, tenant_id, domain, port, allowed_cidr, created_at_utc
            FROM personal_mcp_exceptions
            WHERE tenant_id = $tid
            ORDER BY domain ASC, port ASC, allowed_cidr ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        var list = new List<PersonalMcpExceptionRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new PersonalMcpExceptionRecord(
                ExceptionId: reader.GetString(0),
                TenantId: reader.GetString(1),
                Domain: reader.GetString(2),
                Port: reader.GetInt32(3),
                AllowedCidr: reader.GetString(4),
                CreatedAtUtc: ParseUtc(reader.GetString(5))));
        }
        return list;
    }

    public async Task<bool> DeletePersonalMcpExceptionAsync(
        string tenantId,
        string exceptionId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM personal_mcp_exceptions WHERE tenant_id = $tid AND exception_id = $eid";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$eid", exceptionId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Optional Employee BYOK (R-12, S-13, A-17, A-13b) ---

    public async Task<TenantByokPolicyRecord> GetOrDefaultTenantByokPolicyAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tenant_id, enabled, max_requests_per_minute_per_account, updated_at_utc
            FROM tenant_byok_policies
            WHERE tenant_id = $tid
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return new TenantByokPolicyRecord(
                TenantId: reader.GetString(0),
                Enabled: reader.GetInt64(1) != 0,
                MaxRequestsPerMinutePerAccount: reader.GetInt32(2),
                UpdatedAtUtc: ParseUtc(reader.GetString(3)));
        }

        return new TenantByokPolicyRecord(
            TenantId: tenantId,
            Enabled: false,
            MaxRequestsPerMinutePerAccount: 20,
            UpdatedAtUtc: clock.GetUtcNow());
    }

    public async Task<TenantByokPolicyRecord> UpsertTenantByokPolicyAsync(
        TenantByokPolicyRecord policy,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tenant_byok_policies (
                    tenant_id, enabled, max_requests_per_minute_per_account, updated_at_utc)
                VALUES ($tid, $enabled, $rpm, $now)
                ON CONFLICT(tenant_id) DO UPDATE SET
                    enabled = excluded.enabled,
                    max_requests_per_minute_per_account = excluded.max_requests_per_minute_per_account,
                    updated_at_utc = excluded.updated_at_utc
                """;
            cmd.Parameters.AddWithValue("$tid", policy.TenantId);
            cmd.Parameters.AddWithValue("$enabled", policy.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$rpm", policy.MaxRequestsPerMinutePerAccount);
            cmd.Parameters.AddWithValue("$now", FormatUtc(policy.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return policy;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<PersonalByokModelRecord> CreatePersonalByokModelAsync(
        PersonalByokModelRecord model,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await EnsureAccountAcceptsWritesAsync(conn, tx, model.TenantId, model.AccountId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO personal_byok_models (
                    key_id, tenant_id, account_id, provider_template, model_name,
                    secret_slot, enabled, created_at_utc, updated_at_utc)
                VALUES ($kid, $tid, $aid, $tmpl, $model, $slot, $enabled, $created, $updated)
                """;
            cmd.Parameters.AddWithValue("$kid", model.KeyId);
            cmd.Parameters.AddWithValue("$tid", model.TenantId);
            cmd.Parameters.AddWithValue("$aid", model.AccountId);
            cmd.Parameters.AddWithValue("$tmpl", model.ProviderTemplate);
            cmd.Parameters.AddWithValue("$model", model.ModelName);
            cmd.Parameters.AddWithValue("$slot", model.SecretSlot);
            cmd.Parameters.AddWithValue("$enabled", model.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", FormatUtc(model.CreatedAtUtc));
            cmd.Parameters.AddWithValue("$updated", FormatUtc(model.UpdatedAtUtc));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return model;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<PersonalByokModelRecord?> GetPersonalByokModelByIdAsync(
        string keyId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT key_id, tenant_id, account_id, provider_template, model_name,
                   secret_slot, enabled, created_at_utc, updated_at_utc
            FROM personal_byok_models
            WHERE key_id = $kid
            """;
        cmd.Parameters.AddWithValue("$kid", keyId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadPersonalByokModel(reader) : null;
    }

    public async Task<IReadOnlyList<PersonalByokModelRecord>> ListPersonalByokModelsForAccountAsync(
        string tenantId,
        string accountId,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT key_id, tenant_id, account_id, provider_template, model_name,
                   secret_slot, enabled, created_at_utc, updated_at_utc
            FROM personal_byok_models
            WHERE tenant_id = $tid AND account_id = $aid
            ORDER BY created_at_utc ASC, key_id ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        var list = new List<PersonalByokModelRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(ReadPersonalByokModel(reader));
        return list;
    }

    public async Task<bool> DeletePersonalByokModelAsync(string keyId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM personal_byok_models WHERE key_id = $kid";
            cmd.Parameters.AddWithValue("$kid", keyId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            writeGate.Release();
        }
    }

    public async Task<int> DeletePersonalByokModelsForAccountAsync(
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
            cmd.CommandText = "DELETE FROM personal_byok_models WHERE tenant_id = $tid AND account_id = $aid";
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Embeddable Web UI Origins & Atomic One-Time Ticket Consumption (S-14, A-18) ---

    public async Task<IReadOnlyList<string>> ListEmbedOriginsAsync(string tenantId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT origin FROM tenant_embed_origins
            WHERE tenant_id = $tid
            ORDER BY origin ASC
            """;
        cmd.Parameters.AddWithValue("$tid", tenantId);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            list.Add(reader.GetString(0));
        return list;
    }

    public async Task<IReadOnlyList<string>> ReplaceEmbedOriginsAsync(
        string tenantId,
        IReadOnlyList<string> origins,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origins);
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            var dedup = origins.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(o => o, StringComparer.Ordinal).ToArray();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM tenant_embed_origins WHERE tenant_id = $tid";
                del.Parameters.AddWithValue("$tid", tenantId);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var origin in dedup)
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO tenant_embed_origins (tenant_id, origin, created_at_utc)
                    VALUES ($tid, $origin, $now)
                    """;
                ins.Parameters.AddWithValue("$tid", tenantId);
                ins.Parameters.AddWithValue("$origin", origin);
                ins.Parameters.AddWithValue("$now", FormatUtc(now));
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return dedup;
        }
        finally
        {
            writeGate.Release();
        }
    }

    internal static readonly TimeSpan EmbedUsedTicketRetention = TimeSpan.FromMinutes(10);

    internal async Task<int> CountEmbedUsedTicketsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM embed_used_tickets";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    public async Task<bool> TryConsumeEmbedTicketJtiAsync(
        string jti,
        string tenantId,
        string accountId,
        DateTimeOffset expiresAtUtc,
        CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

            // S-14: opportunistically prune consumed jti rows long past expiry. An expired ticket is already rejected
            // by its signed `exp` before reaching here, so its row no longer guards against replay. A safety margin
            // (EmbedUsedTicketRetention) covers any configured clock skew.
            await using (var prune = conn.CreateCommand())
            {
                prune.CommandText = "DELETE FROM embed_used_tickets WHERE expires_at_utc < $cutoff";
                prune.Parameters.AddWithValue("$cutoff", FormatUtc(now - EmbedUsedTicketRetention));
                await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO embed_used_tickets (
                    jti, tenant_id, account_id, expires_at_utc, consumed_at_utc)
                VALUES ($jti, $tid, $aid, $exp, $now)
                """;
            cmd.Parameters.AddWithValue("$jti", jti);
            cmd.Parameters.AddWithValue("$tid", tenantId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$exp", FormatUtc(expiresAtUtc));
            cmd.Parameters.AddWithValue("$now", FormatUtc(now));
            var inserted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return inserted == 1;
        }
        finally
        {
            writeGate.Release();
        }
    }

    // --- Helpers & Readers ---

    private static void BindRoutineParameters(SqliteCommand cmd, WorkerRoutineRecord r)
    {
        cmd.Parameters.AddWithValue("$rid", r.RoutineId);
        cmd.Parameters.AddWithValue("$tid", r.TenantId);
        cmd.Parameters.AddWithValue("$cid", r.ClientAppId);
        cmd.Parameters.AddWithValue("$aid", r.AccountId);
        cmd.Parameters.AddWithValue("$tsid", (object?)r.TargetSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", r.Name);
        cmd.Parameters.AddWithValue("$prompt", r.PromptText);
        cmd.Parameters.AddWithValue("$precheck", (object?)r.PrecheckToolName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$interval", r.CronOrIntervalSeconds);
        cmd.Parameters.AddWithValue("$tz", r.Timezone);
        cmd.Parameters.AddWithValue("$fresh", r.FreshnessWindowSeconds);
        cmd.Parameters.AddWithValue("$jitter", r.JitterSeconds);
        cmd.Parameters.AddWithValue("$status", r.Status);
        cmd.Parameters.AddWithValue("$fails", r.ConsecutiveFailures);
        cmd.Parameters.AddWithValue("$nextSlot", r.NextSlotUtc.HasValue ? FormatUtc(r.NextSlotUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSlot", r.LastSlotUtc.HasValue ? FormatUtc(r.LastSlotUtc.Value) : DBNull.Value);
        cmd.Parameters.AddWithValue("$created", FormatUtc(r.CreatedAtUtc));
        cmd.Parameters.AddWithValue("$updated", FormatUtc(r.UpdatedAtUtc));
        cmd.Parameters.AddWithValue("$schedule", r.Schedule is null ? string.Empty : JsonSerializer.Serialize(r.Schedule, CoreDigest.Json));
    }

    private static async Task<WorkerRoutineRunRecord?> ReadRoutineRunBySlotConnAsync(
        SqliteConnection conn,
        string routineId,
        string slotKey,
        CancellationToken ct,
        SqliteTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT run_id, routine_id, slot_time_utc, status, model_calls, enterprise_reads, detail, created_at_utc, user_notice
            FROM routine_runs
            WHERE routine_id = $rid AND slot_time_utc = $slot
            """;
        cmd.Parameters.AddWithValue("$rid", routineId);
        cmd.Parameters.AddWithValue("$slot", slotKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRoutineRun(reader) : null;
    }

    private static WorkerRoutineRecord ReadRoutine(SqliteDataReader r) =>
        new(
            RoutineId: r.GetString(0),
            TenantId: r.GetString(1),
            ClientAppId: r.GetString(2),
            AccountId: r.GetString(3),
            TargetSessionId: r.IsDBNull(4) ? null : r.GetString(4),
            Name: r.GetString(5),
            PromptText: r.GetString(6),
            PrecheckToolName: r.IsDBNull(7) ? null : r.GetString(7),
            CronOrIntervalSeconds: r.GetInt32(8),
            Timezone: r.GetString(9),
            FreshnessWindowSeconds: r.GetInt32(10),
            JitterSeconds: r.GetInt32(11),
            Status: r.GetString(12),
            ConsecutiveFailures: r.GetInt32(13),
            NextSlotUtc: r.IsDBNull(14) ? null : ParseUtc(r.GetString(14)),
            LastSlotUtc: r.IsDBNull(15) ? null : ParseUtc(r.GetString(15)),
            CreatedAtUtc: ParseUtc(r.GetString(16)),
            UpdatedAtUtc: ParseUtc(r.GetString(17)),
            Schedule: ReadSchedule(r.GetString(18)));

    // An unreadable schedule stays null, and a routine without a schedule never runs (R-11).
    private static RoutineSchedule? ReadSchedule(string json)
    {
        if (json.Length == 0)
            return null;
        try
        {
            return JsonSerializer.Deserialize<RoutineSchedule>(json, CoreDigest.Json)?.Normalize();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static WorkerRoutineRunRecord ReadRoutineRun(SqliteDataReader r) =>
        new(
            RunId: r.GetString(0),
            RoutineId: r.GetString(1),
            SlotTimeUtc: ParseUtc(r.GetString(2)),
            Status: r.GetString(3),
            ModelCalls: r.GetInt32(4),
            EnterpriseReads: r.GetInt32(5),
            Detail: r.GetString(6),
            CreatedAtUtc: ParseUtc(r.GetString(7)),
            UserNotice: r.IsDBNull(8) ? null : r.GetString(8));

    private static PersonalMcpServerRecord ReadPersonalMcpServer(SqliteDataReader r) =>
        new(
            ServerId: r.GetString(0),
            TenantId: r.GetString(1),
            AccountId: r.GetString(2),
            Name: r.GetString(3),
            Transport: r.GetString(4),
            EndpointUrl: r.GetString(5),
            SecretSlot: r.GetString(6),
            Enabled: r.GetInt64(7) != 0,
            CreatedAtUtc: ParseUtc(r.GetString(8)),
            UpdatedAtUtc: ParseUtc(r.GetString(9)));

    private static PersonalByokModelRecord ReadPersonalByokModel(SqliteDataReader r) =>
        new(
            KeyId: r.GetString(0),
            TenantId: r.GetString(1),
            AccountId: r.GetString(2),
            ProviderTemplate: r.GetString(3),
            ModelName: r.GetString(4),
            SecretSlot: r.GetString(5),
            Enabled: r.GetInt64(6) != 0,
            CreatedAtUtc: ParseUtc(r.GetString(7)),
            UpdatedAtUtc: ParseUtc(r.GetString(8)));
}
