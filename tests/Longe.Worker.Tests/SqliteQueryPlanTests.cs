using System.Globalization;
using System.Text.RegularExpressions;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Tests;

// #236 (M12 01 PR-0): Automated SQLite EXPLAIN QUERY PLAN regression gate.
// Covers:
//   1. Real Longe.Worker SqliteWorkerStore high-frequency SQL (sessions, session_entries, memories, purge, cleanup).
//   2. M11 desktop memory SQLite contract schema from docs/memory-system.md §6.1 / §8.1
//      (no FTS5 virtual table — default lexical search uses C# BM25 over precomputed tokens_text).
//      Note: pending PR #222 merge to main; once merged, bind this gate directly to DesktopSqliteMemoryStore.
//   3. Positive and negative self-tests proving injected full-table scans, virtual table scans,
//      and unexpected TEMP B-TREE sorts fail loudly.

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
    string[] ExpectedIndexMarkers,
    bool AllowFullTableScan = false,
    bool AllowTempBTreeOrderBy = false,
    bool AllowLastTermTempBTree = false,
    string? BaselineNote = null);

internal static partial class SqliteQueryPlanAuditor
{
    [GeneratedRegex(@"\bSCAN\s+(?:TABLE\s+)?(?<table>[a-zA-Z_][a-zA-Z0-9_]*)(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ScanClauseRegex();

    [GeneratedRegex(@"\bUSE\s+TEMP\s+B-TREE\s+FOR\s+ORDER\s+BY\b", RegexOptions.IgnoreCase)]
    private static partial Regex TempBTreeOrderByRegex();

    [GeneratedRegex(@"\bUSE\s+TEMP\s+B-TREE\s+FOR\s+LAST\s+TERM\s+OF\s+ORDER\s+BY\b", RegexOptions.IgnoreCase)]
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

                    if (isVirtual && !rule.AllowFullTableScan)
                    {
                        violations.Add(new QueryPlanViolation(
                            QueryPlanViolationKind.UnexpectedVirtualTableScan,
                            $"{rule.Name}: {detail}"));
                    }
                    else if (!usesIndex && !rule.AllowFullTableScan)
                    {
                        violations.Add(new QueryPlanViolation(
                            QueryPlanViolationKind.UnexpectedFullTableScan,
                            $"{rule.Name}: {detail}"));
                    }
                }
            }

            if (TempBTreeOrderByRegex().IsMatch(detail) && !rule.AllowTempBTreeOrderBy)
            {
                violations.Add(new QueryPlanViolation(
                    QueryPlanViolationKind.UnexpectedTempBTreeOrderBy,
                    $"{rule.Name}: {detail}"));
            }

            if (TempBTreeLastTermRegex().IsMatch(detail) && !rule.AllowLastTermTempBTree)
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
            // Known PR-0 baseline finding on main: ix_sessions_tenant_account ends with updated_at_utc DESC
            // without session_id ASC, so SQLite emits USE TEMP B-TREE FOR LAST TERM OF ORDER BY.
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
                ExpectedIndexMarkers: ["ix_sessions_tenant_account"],
                AllowLastTermTempBTree: true,
                BaselineNote: "PR-0 finding: trailing session_id ASC tiebreaker triggers LAST TERM temp B-tree."),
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
                ExpectedIndexMarkers: ["ix_sessions_tenant_account"],
                AllowLastTermTempBTree: true,
                BaselineNote: "PR-0 finding: origin_client_app_id is filtered post-seek; session_id ASC triggers LAST TERM temp B-tree."),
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
                ExpectedIndexMarkers: ["ix_sessions_tenant_account", "sqlite_autoindex_session_entries_1"],
                AllowLastTermTempBTree: true,
                BaselineNote: "PR-0 finding: LIKE '%...%' scans content within indexed session rows; session_id ASC triggers LAST TERM temp B-tree."),
            // Memories read/write/delete.
            new(
                Name: "worker.list_memories",
                Sql: """
                    SELECT memory_id, tenant_id, client_app_id, account_id, content,
                           source_session_id, source_seq, sensitivity_level, auto_saved, undone,
                           created_at_utc, updated_at_utc
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid AND undone = 0
                    ORDER BY created_at_utc ASC, memory_id ASC
                    """,
                Parameters: [("$tid", "tenant-0"), ("$cid", "client-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_memories_partition"],
                AllowLastTermTempBTree: true,
                BaselineNote: "PR-0 finding: memory_id ASC tiebreaker triggers LAST TERM temp B-tree."),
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
                ExpectedIndexMarkers: ["ix_sessions_tenant_account"]),
            new(
                Name: "worker.purge_memories",
                Sql: "DELETE FROM memories WHERE tenant_id = $tid AND account_id = $aid",
                Parameters: [("$tid", "tenant-0"), ("$aid", "account-0")],
                ExpectedIndexMarkers: ["ix_memories_partition"]),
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

        // Lock known PR-0 finding on embed_used_tickets opportunistic prune (no index on expires_at_utc on main).
        // If a future PR adds the index, this assertion intentionally notifies us to promote the rule to strict mode.
        var pruneRows = await SqliteQueryPlanAuditor.ExplainAsync(
            conn,
            "DELETE FROM embed_used_tickets WHERE expires_at_utc < $cutoff",
            ("$cutoff", "2026-12-25T00:00:00.0000000+00:00"));
        var pruneViolations = SqliteQueryPlanAuditor.Inspect(
            pruneRows,
            new QueryPlanRule("worker.prune_embed_tickets", "", [], []));
        Assert.Contains(pruneViolations, v => v.Kind == QueryPlanViolationKind.UnexpectedFullTableScan);
    }

    [Fact]
    public async Task M11DesktopMemoryContract_HighFrequencyQueries_HitIndexesWithZeroTempBTree()
    {
        // Schema and indexes derived strictly from main's docs/memory-system.md §6.1 / §8.1.
        // Zero FTS5 virtual table: lexical retrieval executes in C# over precomputed tokens_text.
        var dbPath = Path.Combine(tempDir, "m11-contract-eqp.db");
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        await conn.OpenAsync();
        await CreateAndSeedM11ContractDatabaseAsync(conn, memoryCount: 2048);

        var rules = new QueryPlanRule[]
        {
            new(
                Name: "m11.lexical_candidates_global_scope",
                Sql: """
                    SELECT memory_id, content, category, pinned, sensitivity_level, updated_at_utc, tokens_text
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
                      AND status = 'active' AND scope_kind = 'global' AND scope_id = ''
                      AND sensitivity_level <= $maxLevel
                    ORDER BY updated_at_utc DESC, memory_id ASC
                    """,
                Parameters: [("$tid", "local-desktop"), ("$cid", "desktop-workbench"), ("$aid", "profile-pr0"), ("$maxLevel", 1)],
                ExpectedIndexMarkers: ["ix_memories_scope_status_updated"]),
            new(
                Name: "m11.lexical_candidates_project_scope",
                Sql: """
                    SELECT memory_id, content, category, pinned, sensitivity_level, updated_at_utc, tokens_text
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
                      AND status = 'active' AND scope_kind = 'project' AND scope_id = $pid
                      AND sensitivity_level <= $maxLevel
                    ORDER BY updated_at_utc DESC, memory_id ASC
                    """,
                Parameters: [("$tid", "local-desktop"), ("$cid", "desktop-workbench"), ("$aid", "profile-pr0"), ("$pid", "proj-0"), ("$maxLevel", 1)],
                ExpectedIndexMarkers: ["ix_memories_scope_status_updated"]),
            new(
                Name: "m11.pinned_core_active",
                Sql: """
                    SELECT memory_id, content, pin_order, updated_at_utc
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
                      AND status = 'active' AND pinned = 1
                      AND scope_kind = 'global' AND scope_id = ''
                    ORDER BY pin_order ASC, updated_at_utc DESC, memory_id ASC
                    """,
                Parameters: [("$tid", "local-desktop"), ("$cid", "desktop-workbench"), ("$aid", "profile-pr0")],
                ExpectedIndexMarkers: ["ix_memories_pinned_active"]),
            new(
                Name: "m11.consolidation_unpinned_active",
                Sql: """
                    SELECT memory_id, content_sha256, sensitivity_level
                    FROM memories
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
                      AND status = 'active' AND pinned = 0 AND scope_kind = 'project' AND scope_id = $pid
                    ORDER BY updated_at_utc DESC, memory_id ASC
                    """,
                Parameters: [("$tid", "local-desktop"), ("$cid", "desktop-workbench"), ("$aid", "profile-pr0"), ("$pid", "proj-0")],
                ExpectedIndexMarkers: ["ix_memories_unpinned_active"]),
            new(
                Name: "m11.archive_expiry_cleanup",
                Sql: """
                    DELETE FROM memories
                    WHERE status = 'archived_superseded' AND archived_at_utc IS NOT NULL AND archived_at_utc < $cutoff
                    """,
                Parameters: [("$cutoff", "2026-11-25T00:00:00.0000000+00:00")],
                ExpectedIndexMarkers: ["ix_memories_archived_expiry"]),
            new(
                Name: "m11.pending_candidates_list",
                Sql: """
                    SELECT candidate_id, content, source_origin_kind, sensitivity_level, proposed_at_utc
                    FROM memory_candidates
                    WHERE tenant_id = $tid AND client_app_id = $cid AND account_id = $aid
                    ORDER BY proposed_at_utc DESC, candidate_id ASC
                    """,
                Parameters: [("$tid", "local-desktop"), ("$cid", "desktop-workbench"), ("$aid", "profile-pr0")],
                ExpectedIndexMarkers: ["ix_memory_candidates_partition_proposed"]),
            new(
                Name: "m11.vector_cache_lookup",
                Sql: """
                    SELECT memory_id, vector_blob, content_sha256
                    FROM memory_vectors
                    WHERE embedding_provider = $provider AND embedding_model_id = $model AND vector_dim = $dim
                    """,
                Parameters: [("$provider", "local"), ("$model", "stub-embed"), ("$dim", 384)],
                ExpectedIndexMarkers: ["ix_memory_vectors_model"]),
            new(
                Name: "m11.vector_delete_by_memory",
                Sql: "DELETE FROM memory_vectors WHERE memory_id = $mid",
                Parameters: [("$mid", "mem-0001")],
                ExpectedIndexMarkers: ["sqlite_autoindex_memory_vectors_1"])
        };

        foreach (var rule in rules)
            await SqliteQueryPlanAuditor.AssertPlanAsync(conn, rule);
    }

    [Fact]
    public async Task EqpAuditor_PositiveAndNegativeSelfTests_RejectInjectedScansAndSorts()
    {
        var dbPath = Path.Combine(tempDir, "eqp-selftest.db");
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        await conn.OpenAsync();
        await CreateAndSeedM11ContractDatabaseAsync(conn, memoryCount: 256);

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
            new QueryPlanRule("selftest.negative_last_term", "", [], [], AllowLastTermTempBTree: false));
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

    private static async Task CreateAndSeedM11ContractDatabaseAsync(SqliteConnection conn, int memoryCount)
    {
        await using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                PRAGMA foreign_keys = ON;

                CREATE TABLE memories (
                    memory_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    scope_kind TEXT NOT NULL,
                    scope_id TEXT NOT NULL,
                    category TEXT NOT NULL,
                    pinned INTEGER NOT NULL DEFAULT 0,
                    pin_order INTEGER NOT NULL DEFAULT 0,
                    content TEXT NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    tokens_text TEXT NOT NULL,
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL DEFAULT 'active',
                    superseded_by TEXT NULL,
                    consolidation_batch_id TEXT NULL,
                    archived_at_utc TEXT NULL,
                    time_zone_id TEXT NOT NULL DEFAULT 'Asia/Shanghai',
                    origin_anchors_json TEXT NOT NULL DEFAULT '{}',
                    source_session_id TEXT NULL,
                    source_seq INTEGER NULL,
                    auto_saved INTEGER NOT NULL DEFAULT 0,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memories_scope_status_updated
                    ON memories (tenant_id, client_app_id, account_id, status, scope_kind, scope_id, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_pinned_active
                    ON memories (tenant_id, client_app_id, account_id, status, pinned, scope_kind, scope_id, pin_order ASC, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_unpinned_active
                    ON memories (tenant_id, client_app_id, account_id, status, pinned, scope_kind, scope_id, updated_at_utc DESC, memory_id ASC);

                CREATE INDEX ix_memories_archived_expiry
                    ON memories (status, archived_at_utc)
                    WHERE status = 'archived_superseded' AND archived_at_utc IS NOT NULL;

                CREATE TABLE memory_candidates (
                    candidate_id TEXT PRIMARY KEY,
                    tenant_id TEXT NOT NULL,
                    client_app_id TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    scope_kind TEXT NOT NULL,
                    scope_id TEXT NOT NULL,
                    content TEXT NOT NULL,
                    category TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    source_origin_kind TEXT NOT NULL,
                    source_session_id TEXT NULL,
                    source_refs_json TEXT NOT NULL DEFAULT '[]',
                    sensitivity_level INTEGER NOT NULL DEFAULT 0,
                    time_zone_id TEXT NOT NULL DEFAULT 'Asia/Shanghai',
                    origin_anchors_json TEXT NOT NULL DEFAULT '{}',
                    proposed_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memory_candidates_partition_proposed
                    ON memory_candidates (tenant_id, client_app_id, account_id, proposed_at_utc DESC, candidate_id ASC);

                CREATE TABLE memory_vectors (
                    memory_id TEXT PRIMARY KEY REFERENCES memories(memory_id) ON DELETE CASCADE,
                    embedding_provider TEXT NOT NULL,
                    embedding_model_id TEXT NOT NULL,
                    vector_dim INTEGER NOT NULL,
                    vector_blob BLOB NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL
                );

                CREATE INDEX ix_memory_vectors_model
                    ON memory_vectors (embedding_provider, embedding_model_id, vector_dim, memory_id);
                """;
            await ddl.ExecuteNonQueryAsync();
        }

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        string[] categories = ["preference", "context", "lesson", "status"];

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    category, pinned, pin_order, content, content_sha256, tokens_text,
                    sensitivity_level, status, archived_at_utc, created_at_utc, updated_at_utc)
                VALUES (
                    $mid, 'local-desktop', 'desktop-workbench', 'profile-pr0', $sk, $sid,
                    $cat, $pin, $pinOrder, $content, $sha, $tokens,
                    $sens, $status, $archivedAt, $ts, $ts)
                """;
            var pMid = cmd.Parameters.Add("$mid", SqliteType.Text);
            var pSk = cmd.Parameters.Add("$sk", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
            var pPin = cmd.Parameters.Add("$pin", SqliteType.Integer);
            var pPinOrder = cmd.Parameters.Add("$pinOrder", SqliteType.Integer);
            var pContent = cmd.Parameters.Add("$content", SqliteType.Text);
            var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
            var pTokens = cmd.Parameters.Add("$tokens", SqliteType.Text);
            var pSens = cmd.Parameters.Add("$sens", SqliteType.Integer);
            var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
            var pArchivedAt = cmd.Parameters.Add("$archivedAt", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < memoryCount; i++)
            {
                var isGlobal = i % 3 == 0;
                var archived = i % 10 == 0;
                var pinned = !archived && i % 25 == 0;
                var ts = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                pMid.Value = $"mem-{i:D4}";
                pSk.Value = isGlobal ? "global" : "project";
                pSid.Value = isGlobal ? "" : $"proj-{i % 8}";
                pCat.Value = categories[i % categories.Length];
                pPin.Value = pinned ? 1 : 0;
                pPinOrder.Value = pinned ? i : 0;
                pContent.Value = $"合成记忆条目 {i} benchmark release checklist";
                pSha.Value = $"{i:x64}";
                pTokens.Value = "合 成 记 忆 条 目 benchmark release checklist";
                pSens.Value = i % 4;
                pStatus.Value = archived ? "archived_superseded" : "active";
                pArchivedAt.Value = archived ? baseTime.AddDays(-40).ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;
                pTs.Value = ts;
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memory_candidates (
                    candidate_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                    content, category, reason, source_origin_kind, proposed_at_utc)
                VALUES (
                    $cid, 'local-desktop', 'desktop-workbench', 'profile-pr0', 'global', '',
                    'candidate memory', 'lesson', 'synthesis', 'user_multi_turn', $ts)
                """;
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
            for (var i = 0; i < 32; i++)
            {
                pCid.Value = $"cand-{i:D3}";
                pTs.Value = baseTime.AddMinutes(i).ToString("O", CultureInfo.InvariantCulture);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await tx.CommitAsync();
        await using var analyze = conn.CreateCommand();
        analyze.CommandText = "ANALYZE;";
        await analyze.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }
}
