using System.Globalization;
using System.Text.RegularExpressions;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Tests;

// #236 (M12 01 PR-0): Automated SQLite EXPLAIN QUERY PLAN regression gate.
// Covers:
//   1. Real Longe.Worker SqliteWorkerStore high-frequency SQL (sessions, session_entries, memories, purge, cleanup).
//   2. M11 Worker memory. The desktop gate stays in Longe.Agent.Tests to keep this project portable.
//   3. Positive and negative self-tests for full scans and unexpected sorts.

internal sealed record QueryPlanRow(long Id, long Parent, long NotUsed, string Detail);

internal enum QueryPlanViolationKind
{
    EmptyPlan,
    UnexpectedFullTableScan,
    UnexpectedVirtualTableScan,
    UnexpectedTempBTreeOrderBy,
    UnexpectedTempBTreeLastTermOrderBy,
    MissingExpectedIndex
}

internal sealed record QueryPlanViolation(QueryPlanViolationKind Kind, string Detail);

internal sealed record QueryPlanRule(
    string Name,
    string Sql,
    (string Name, object? Value)[] Parameters,
    string[] ExpectedIndexMarkers);

internal static partial class SqliteQueryPlanAuditor
{
    [GeneratedRegex(@"\bSCAN\s+(?:TABLE\s+)?(?<table>[a-zA-Z_][a-zA-Z0-9_]*)(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ScanClauseRegex();

    [GeneratedRegex(@"\bUSE\s+TEMP\s+B-TREE\s+FOR\s+ORDER\s+BY\b", RegexOptions.IgnoreCase)]
    private static partial Regex TempBTreeOrderByRegex();

    [GeneratedRegex(@"\bUSE\s+TEMP\s+B-TREE\s+FOR\s+(?:LAST\s+(?:\d+\s+)?TERMS?|RIGHT\s+PART)\s+OF\s+ORDER\s+BY\b", RegexOptions.IgnoreCase)]
    private static partial Regex TempBTreeLastTermRegex();

    public static async Task<IReadOnlyList<QueryPlanRow>> ExplainAsync(
        SqliteConnection connection,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

        var rows = new List<QueryPlanRow>();
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            rows.Add(new QueryPlanRow(
                Id: reader.GetInt64(0),
                Parent: reader.GetInt64(1),
                NotUsed: reader.GetInt64(2),
                Detail: reader.GetString(3)));
        }
        return rows;
    }

    public static IReadOnlyList<QueryPlanViolation> Inspect(
        IReadOnlyList<QueryPlanRow> rows,
        QueryPlanRule rule)
    {
        var violations = new List<QueryPlanViolation>();
        if (rows.Count == 0)
        {
            violations.Add(new QueryPlanViolation(QueryPlanViolationKind.EmptyPlan, $"{rule.Name}: empty query plan"));
            return violations;
        }

        foreach (var row in rows)
        {
            var detail = row.Detail;
            var scan = ScanClauseRegex().Match(detail);
            if (scan.Success)
            {
                var table = scan.Groups["table"].Value;
                var rest = scan.Groups["rest"].Value;
                if (!string.Equals(table, "CONSTANT", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(table, "SUBQUERY", StringComparison.OrdinalIgnoreCase))
                {
                    var isVirtual = rest.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase);
                    var usesIndex =
                        rest.Contains("USING INDEX", StringComparison.OrdinalIgnoreCase) ||
                        rest.Contains("USING COVERING INDEX", StringComparison.OrdinalIgnoreCase) ||
                        rest.Contains("USING INTEGER PRIMARY KEY", StringComparison.OrdinalIgnoreCase);

                    if (isVirtual)
                    {
                        violations.Add(new QueryPlanViolation(
                            QueryPlanViolationKind.UnexpectedVirtualTableScan,
                            $"{rule.Name}: {detail}"));
                    }
                    else if (!usesIndex)
                    {
                        violations.Add(new QueryPlanViolation(
                            QueryPlanViolationKind.UnexpectedFullTableScan,
                            $"{rule.Name}: {detail}"));
                    }
                }
            }

            if (TempBTreeOrderByRegex().IsMatch(detail))
            {
                violations.Add(new QueryPlanViolation(
                    QueryPlanViolationKind.UnexpectedTempBTreeOrderBy,
                    $"{rule.Name}: {detail}"));
            }

            if (TempBTreeLastTermRegex().IsMatch(detail))
            {
                violations.Add(new QueryPlanViolation(
                    QueryPlanViolationKind.UnexpectedTempBTreeLastTermOrderBy,
                    $"{rule.Name}: {detail}"));
            }
        }

        foreach (var marker in rule.ExpectedIndexMarkers)
        {
            if (!rows.Any(r => r.Detail.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                violations.Add(new QueryPlanViolation(
                    QueryPlanViolationKind.MissingExpectedIndex,
                    $"{rule.Name}: expected plan marker '{marker}' not found in [{string.Join(" | ", rows.Select(r => r.Detail))}]"));
            }
        }

        return violations;
    }

    public static async Task<IReadOnlyList<QueryPlanRow>> AssertPlanAsync(
        SqliteConnection connection,
        QueryPlanRule rule)
    {
        var rows = await ExplainAsync(connection, rule.Sql, rule.Parameters).ConfigureAwait(false);
        var violations = Inspect(rows, rule);
        Assert.True(
            violations.Count == 0,
            $"EQP gate failed for '{rule.Name}':\n  Violations:\n    - {string.Join("\n    - ", violations.Select(v => $"{v.Kind}: {v.Detail}"))}\n  Actual plan:\n    - {string.Join("\n    - ", rows.Select(r => r.Detail))}");
        return rows;
    }
}

public sealed class SqliteQueryPlanTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"longe-eqp-{Guid.NewGuid():N}");

    public SqliteQueryPlanTests()
    {
        Directory.CreateDirectory(tempDir);
    }

    [Fact]
    public async Task WorkerStore_HighFrequencyQueries_PassEqpAuditGate()
    {
        var dbPath = Path.Combine(tempDir, "worker-eqp.db");
        using var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath });
        await store.InitializeAsync();
        await SeedWorkerDatabaseAsync(dbPath, sessionCount: 2048, entriesPerSession: 2, memoryCount: 2048);

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite }.ToString());
        await conn.OpenAsync();
        await using (var analyze = conn.CreateCommand())
        {
            analyze.CommandText = "ANALYZE;";
            await analyze.ExecuteNonQueryAsync();
        }

        var rules = new QueryPlanRule[]
        {
            // Sessions list (account-wide & client-scoped).
            new(
                Name: "worker.list_sessions_account",
                Sql: """
                    SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                           watermark_level, incognito, revision, archived, draft_text, draft_version,
                           draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc
                    FROM sessions
                    WHERE tenant_id = $tid AND account_id = $aid
                    ORDER BY updated_at_utc DESC, session_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_sessions_tenant_account_ordered"]),
            new(
                Name: "worker.list_sessions_client",
                Sql: """
                    SELECT session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                           watermark_level, incognito, revision, archived, draft_text, draft_version,
                           draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc
                    FROM sessions
                    WHERE tenant_id = $tid AND account_id = $aid AND origin_client_app_id = $cid
                    ORDER BY updated_at_utc DESC, session_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0"), ("$cid", "client-0")],
                ExpectedIndexMarkers: ["ix_sessions_tenant_account_ordered"]),
            // Session entries tail, head and point lookup — must stay zero-scan, zero-sort.
            new(
                Name: "worker.session_entries_after_seq",
                Sql: """
                    SELECT session_id, seq, role, kind, content, payload_json,
                           request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
                    FROM session_entries
                    WHERE session_id = $sid AND seq > $afterSeq
                    ORDER BY seq ASC
                    """,
                Parameters: [("$sid", "ses-0001"), ("$afterSeq", 1L)],
                ExpectedIndexMarkers: ["sqlite_autoindex_session_entries_1"]),
            new(
                Name: "worker.session_entries_head",
                Sql: """
                    SELECT seq, entry_hash FROM session_entries
                    WHERE session_id = $sid
                    ORDER BY seq DESC
                    LIMIT 1
                    """,
                Parameters: [("$sid", "ses-0001")],
                ExpectedIndexMarkers: ["sqlite_autoindex_session_entries_1"]),
            new(
                Name: "worker.session_entry_by_seq",
                Sql: """
                    SELECT session_id, seq, role, kind, content, payload_json,
                           request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc
                    FROM session_entries
                    WHERE session_id = $sid AND seq = $seq
                    """,
                Parameters: [("$sid", "ses-0001"), ("$seq", 1L)],
                ExpectedIndexMarkers: ["sqlite_autoindex_session_entries_1"]),
            // Session search — outer sessions and correlated entries both hit indexes.
            new(
                Name: "worker.search_sessions",
                Sql: """
                    SELECT s.session_id
                    FROM sessions s
                    WHERE s.tenant_id = $tid AND s.account_id = $aid
                      AND (
                          s.title LIKE $pat ESCAPE '\'
                          OR s.draft_text LIKE $pat ESCAPE '\'
                          OR EXISTS (
                              SELECT 1 FROM session_entries e
                              WHERE e.session_id = s.session_id AND e.content LIKE $pat ESCAPE '\'
                          )
                      )
                    ORDER BY s.updated_at_utc DESC, s.session_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0"), ("$pat", "%release%")],
                ExpectedIndexMarkers: ["ix_sessions_tenant_account_ordered", "sqlite_autoindex_session_entries_1"]),
            // Memories read/write/delete.
            new(
                Name: "worker.list_memories",
                Sql: """
                    SELECT memory_id, tenant_id, client_app_id, account_id, content,
                           source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                           created_at_utc, updated_at_utc
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid AND undone = 0 AND status = 'active'
                    ORDER BY created_at_utc ASC, memory_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$cid", "client-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_memories_partition_ordered"]),
            new(
                Name: "worker.unified_memory_recall",
                Sql: """
                    SELECT memory_id, content, tokens_text FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid AND undone = 0 AND status = 'active'
                    ORDER BY updated_at_utc DESC, memory_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$cid", "client-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_memories_active_ordered"]),
            new(
                Name: "worker.get_memory_by_id",
                Sql: "SELECT memory_id, content FROM memories WHERE memory_id = $mid AND undone = 0",
                Parameters: [("$mid", "mem-0001")],
                ExpectedIndexMarkers: ["sqlite_autoindex_memories_1"]),
            new(
                Name: "worker.update_memory",
                Sql: "UPDATE memories SET content = $content, updated_at_utc = $now WHERE memory_id = $mid AND undone = 0",
                Parameters: [("$content", "updated"), ("$now", "2026-12-25T00:00:00.0000000+00:00"), ("$mid", "mem-0001")],
                ExpectedIndexMarkers: ["sqlite_autoindex_memories_1"]),
            new(
                Name: "worker.delete_memory",
                Sql: "DELETE FROM memories WHERE memory_id = $mid",
                Parameters: [("$mid", "mem-0001")],
                ExpectedIndexMarkers: ["sqlite_autoindex_memories_1"]),
            // Account offboard purge queries (R-9).
            new(
                Name: "worker.purge_sessions",
                Sql: "DELETE FROM sessions WHERE tenant_id = $tid AND account_id = $aid",
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_sessions_tenant_account_ordered"]),
            new(
                Name: "worker.purge_memories",
                Sql: "DELETE FROM memories WHERE tenant_id = $tid AND account_id = $aid",
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_memories_account_cleanup"]),
            new(
                Name: "worker.list_decisions_account",
                Sql: "SELECT decision_id FROM decisions WHERE tenant_id = $tid AND account_id = $aid ORDER BY created_at_utc DESC",
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_decisions_account"]),
            new(
                Name: "worker.list_due_routines",
                Sql: "SELECT routine_id FROM routines WHERE status = 'active' AND next_slot_utc IS NOT NULL AND next_slot_utc <= $now ORDER BY next_slot_utc ASC",
                Parameters: [("$now", "2026-12-25T00:00:00.0000000+00:00")],
                ExpectedIndexMarkers: ["ix_routines_due"])
        };

        foreach (var rule in rules)
            await SqliteQueryPlanAuditor.AssertPlanAsync(conn, rule);

        await SqliteQueryPlanAuditor.AssertPlanAsync(conn, new QueryPlanRule(
            "worker.prune_embed_tickets", "DELETE FROM embed_used_tickets WHERE expires_at_utc < $cutoff",
            [("$cutoff", "2026-12-25T00:00:00.0000000+00:00")], ["ix_embed_ticket_expiry"]));
    }

    [Fact]
    public async Task EqpAuditor_PositiveAndNegativeSelfTests_RejectInjectedScansAndSorts()
    {
        var dbPath = Path.Combine(tempDir, "eqp-selftest.db");
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        await conn.OpenAsync();
        await using (var seed = conn.CreateCommand())
        {
            seed.CommandText = """
                CREATE TABLE memories(memory_id TEXT PRIMARY KEY, content TEXT, category TEXT, updated_at_utc TEXT);
                INSERT INTO memories VALUES ('mem-0001', 'benchmark', 'lesson', '2026-12-01');
                """;
            await seed.ExecuteNonQueryAsync();
        }

        // Positive: indexed point lookup passes cleanly.
        var pointRule = new QueryPlanRule(
            Name: "selftest.positive_pk",
            Sql: "SELECT memory_id, content FROM memories WHERE memory_id = $mid",
            Parameters: [("$mid", "mem-0001")],
            ExpectedIndexMarkers: ["sqlite_autoindex_memories_1"]);
        await SqliteQueryPlanAuditor.AssertPlanAsync(conn, pointRule);

        // Negative 1: deliberately injected unindexed full-table scan MUST fail red.
        var scanRows = await SqliteQueryPlanAuditor.ExplainAsync(
            conn,
            "SELECT memory_id FROM memories WHERE content LIKE $pat",
            ("$pat", "%benchmark%"));
        var scanViolations = SqliteQueryPlanAuditor.Inspect(
            scanRows,
            new QueryPlanRule("selftest.negative_full_scan", "", [], []));
        Assert.Contains(scanViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedFullTableScan);

        // Negative 2: deliberately injected unindexed ORDER BY MUST fail red with TempBTreeOrderBy.
        var sortRows = await SqliteQueryPlanAuditor.ExplainAsync(
            conn,
            "SELECT memory_id FROM memories WHERE category = $cat ORDER BY updated_at_utc DESC",
            ("$cat", "lesson"));
        var sortViolations = SqliteQueryPlanAuditor.Inspect(
            sortRows,
            new QueryPlanRule("selftest.negative_temp_btree_sort", "", [], []));
        Assert.Contains(sortViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedTempBTreeOrderBy);
        Assert.Contains(sortViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedFullTableScan);

        // Negative 3: missing expected index marker MUST fail red.
        var wrongIndexViolations = SqliteQueryPlanAuditor.Inspect(
            await SqliteQueryPlanAuditor.ExplainAsync(conn, pointRule.Sql, pointRule.Parameters),
            pointRule with { ExpectedIndexMarkers = ["ix_nonexistent_index"] });
        Assert.Contains(wrongIndexViolations, v => v.Kind == QueryPlanViolationKind.MissingExpectedIndex);

        // Negative 4: LAST TERM temp B-tree MUST fail red when disallowed.
        var lastTermViolations = SqliteQueryPlanAuditor.Inspect(
            [new QueryPlanRow(4, 0, 50, "SEARCH memories USING INDEX ix_memories_scope_status_updated (tenant_id=?)"),
             new QueryPlanRow(21, 0, 0, "USE TEMP B-TREE FOR LAST TERM OF ORDER BY")],
            new QueryPlanRule("selftest.negative_last_term", "", [], []));
        Assert.Contains(lastTermViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedTempBTreeLastTermOrderBy);

        // Negative 5: virtual table scan row MUST fail red.
        var vtabViolations = SqliteQueryPlanAuditor.Inspect(
            [new QueryPlanRow(4, 0, 0, "SCAN memories_fts VIRTUAL TABLE INDEX 0:")],
            new QueryPlanRule("selftest.negative_virtual_table", "", [], []));
        Assert.Contains(vtabViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedVirtualTableScan);

        // Negative 6: empty query plan MUST fail red.
        var emptyViolations = SqliteQueryPlanAuditor.Inspect(
            [],
            new QueryPlanRule("selftest.negative_empty", "", [], []));
        Assert.Contains(emptyViolations, v => v.Kind == QueryPlanViolationKind.EmptyPlan);
    }

    private static async Task SeedWorkerDatabaseAsync(string dbPath, int sessionCount, int entriesPerSession, int memoryCount)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite }.ToString());
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO tenants (tenant_id, cross_client_session_read, config_revision, updated_at_utc)
                VALUES ($tid, 0, 1, $now)
                """;
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            cmd.Parameters.AddWithValue("$now", baseTime.ToString("O", CultureInfo.InvariantCulture));
            for (var t = 0; t < 2; t++)
            {
                pTid.Value = $"tenant-{t}";
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sessions (
                    session_id, tenant_id, origin_client_app_id, account_id, profile_id, title,
                    watermark_level, incognito, revision, archived, draft_text, draft_version,
                    draft_attachments_json, parent_session_id, forked_through_seq, created_at_utc, updated_at_utc)
                VALUES (
                    $sid, $tid, $cid, $aid, 'default', $title,
                    0, 0, 1, 0, '', 0, '[]', NULL, NULL, $ts, $ts)
                """;
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
            var pAid = cmd.Parameters.Add("$aid", SqliteType.Text);
            var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < sessionCount; i++)
            {
                var ts = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                pSid.Value = $"ses-{i:D4}";
                pTid.Value = $"tenant-{i % 2}";
                pCid.Value = $"client-{i % 3}";
                pAid.Value = $"account-{i % 4}";
                pTitle.Value = $"Session {i} release checklist";
                pTs.Value = ts;
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session_entries (
                    session_id, seq, role, kind, content, payload_json,
                    request_id, request_fingerprint, task_id, prev_hash, entry_hash, metadata_json, created_at_utc)
                VALUES (
                    $sid, $seq, 'user', 'turn_accepted', $content, '{}',
                    NULL, NULL, NULL, '0', '1', NULL, $ts)
                """;
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pSeq = cmd.Parameters.Add("$seq", SqliteType.Integer);
            var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < sessionCount; i++)
            {
                var sid = $"ses-{i:D4}";
                var ts = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                for (var s = 1; s <= entriesPerSession; s++)
                {
                    pSid.Value = sid;
                    pSeq.Value = s;
                    pContent.Value = $"Synthetic entry {i}-{s}";
                    pTs.Value = ts;
                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, content,
                    source_session_id, source_seq, sensitivity_level, auto_saved, undone, created_at_utc, updated_at_utc)
                VALUES (
                    $mid, $tid, $cid, $aid, $content, NULL, NULL, $sens, 0, 0, $ts, $ts)
                """;
            var pMid = cmd.Parameters.Add("$mid", SqliteType.Text);
            var pTid = cmd.Parameters.Add("$tid", SqliteType.Text);
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
            var pAid = cmd.Parameters.Add("$aid", SqliteType.Text);
            var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
            var pSens = cmd.Parameters.Add("$sens", SqliteType.Integer);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < memoryCount; i++)
            {
                pMid.Value = $"mem-{i:D4}";
                pTid.Value = $"tenant-{i % 2}";
                pCid.Value = $"client-{i % 3}";
                pAid.Value = $"account-{i % 4}";
                pContent.Value = $"Synthetic memory {i}";
                pSens.Value = i % 4;
                pTs.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO embed_used_tickets (jti, tenant_id, account_id, expires_at_utc, consumed_at_utc)
                VALUES ($jti, 'tenant-0', 'account-0', $exp, $now)
                """;
            var pJti = cmd.Parameters.Add("$jti", SqliteType.Text);
            var pExp = cmd.Parameters.Add("$exp", SqliteType.Text);
            cmd.Parameters.AddWithValue("$now", baseTime.ToString("O", CultureInfo.InvariantCulture));
            for (var i = 0; i < 64; i++)
            {
                pJti.Value = $"jti-{i:D3}";
                pExp.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await tx.CommitAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }
}
