using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;
using Microsoft.Data.Sqlite;

namespace Longe.PerfHarness;

// #236 (M12 01 PR-0): Hot-path benchmark runner covering:
//   1. Real desktop Journal (.events/.head) cold enumeration, cold/warm sidebar list,
//      cold/warm single-session snapshot/tail snapshot, and AgentDesk history search.
//   2. M11 desktop memory SQLite candidate fetch + C# lexical BM25 reference engine
//      (strictly derived from docs/memory-system.md §6.1; pending PR #222 merge for live code).
//   3. Real Longe.Worker SqliteWorkerStore hot paths + verbatim EXPLAIN QUERY PLAN outputs.

internal sealed record MetricStats(
    string Name,
    string Source,
    int Iterations,
    int Warmup,
    double MinMs,
    double P50Ms,
    double P95Ms,
    double MaxMs,
    double MeanMs,
    long P50AllocatedBytes,
    long MaxAllocatedBytes,
    string? Note = null);

internal sealed record QueryPlanSnapshot(string Name, string Source, string[] Plan);

internal sealed record BenchmarkReport(
    string Schema,
    string RuntimeVersion,
    string OsDescription,
    string ProcessArchitecture,
    bool IsServerGc,
    bool OptimizeBuild,
    FixtureManifest Fixture,
    MetricStats[] DesktopJournal,
    MetricStats[] M11MemoryContract,
    MetricStats[] WorkerSqlite,
    QueryPlanSnapshot[] ExplainQueryPlans);

internal static class BenchmarkRunner
{
    public static async Task<BenchmarkReport> RunAsync(string fixtureDir, int iterations, int warmup)
    {
        var manifestPath = Path.Combine(fixtureDir, "fixture-manifest.json");
        var manifest = JsonSerializer.Deserialize<FixtureManifest>(
            await File.ReadAllBytesAsync(manifestPath).ConfigureAwait(false),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException("Invalid fixture-manifest.json");

        var desktopMetrics = await RunDesktopJournalBenchmarksAsync(fixtureDir, manifest, iterations, warmup).ConfigureAwait(false);
        var (m11Metrics, m11Plans) = await RunM11MemoryBenchmarksAsync(fixtureDir, manifest, iterations, warmup).ConfigureAwait(false);
        var (workerMetrics, workerPlans) = await RunWorkerSqliteBenchmarksAsync(fixtureDir, manifest, iterations, warmup).ConfigureAwait(false);

#if DEBUG
        const bool optimized = false;
#else
        const bool optimized = true;
#endif
        return new BenchmarkReport(
            Schema: "longe-pr0-bench-v1",
            RuntimeVersion: Environment.Version.ToString(),
            OsDescription: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ProcessArchitecture: System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            IsServerGc: System.Runtime.GCSettings.IsServerGC,
            OptimizeBuild: optimized,
            Fixture: manifest,
            DesktopJournal: desktopMetrics,
            M11MemoryContract: m11Metrics,
            WorkerSqlite: workerMetrics,
            ExplainQueryPlans: [.. workerPlans, .. m11Plans]);
    }

    private static async Task<MetricStats[]> RunDesktopJournalBenchmarksAsync(
        string fixtureDir,
        FixtureManifest manifest,
        int iterations,
        int warmup)
    {
        var sessionsDir = Path.Combine(fixtureDir, "desktop-profile", "workbench-sessions-v1");
        var owner = manifest.WorkbenchOwnerIdentity;
        var sampleId = manifest.SampleSessionIds[0];
        var results = new List<MetricStats>();

        DeskBinding MakeBinding() => new(
            Identity: owner,
            Store: sessionsDir,
            Generation: 1,
            PackageHash: new string('a', 64),
            Services: [],
            EditorVersion: "1.0.0",
            AtBoundary: static (action, _) => { action(); return Task.CompletedTask; });

        // 1. Cold Journal.List() enumeration (real Journal.cs:71).
        results.Add(Measure("desktop.journal.list_cold", "main:Journal.List", iterations, warmup, () =>
        {
            using var j = new Journal(sessionsDir, owner, TimeProvider.System);
            var ids = j.List();
            if (ids.Length != manifest.DesktopSessions)
                throw new InvalidOperationException($"Expected {manifest.DesktopSessions} sessions, got {ids.Length}");
        }, note: "Fresh Journal directory validation + *.events enumeration + ordinal sort."));

        // 2. Cold sidebar list build (fresh AgentDesk + Journal cache, verifies SHA-256 hash chain on all sessions).
        var coldListIters = Math.Min(iterations, 5);
        results.Add(await MeasureAsync("desktop.desk.list_sessions_cold", "main:AgentDesk.ListSessions", coldListIters, 1, async () =>
        {
            await using var desk = new AgentDesk(MakeBinding(), [new PracticeModel()], workspaceTools: false);
            var payload = (JsonElement)desk.Invoke("list", JsonSerializer.SerializeToElement(new { }), trusted: false);
            if (payload.GetProperty("sessions").GetArrayLength() != manifest.DesktopSessions)
                throw new InvalidOperationException("Unexpected session count in cold list");
        }, note: "Cold Journal cache: reads, SHA-256 hash-verifies and projects every .events/.head file.").ConfigureAwait(false));

        // 3. Warm sidebar list build (populated Journal cache; still validates file handle, version and .head).
        await using var warmDesk = new AgentDesk(MakeBinding(), [new PracticeModel()], workspaceTools: false);
        var warmListFirst = (JsonElement)warmDesk.Invoke("list", JsonSerializer.SerializeToElement(new { }), trusted: false);
        var firstSeq = warmListFirst.GetProperty("sessions")[0].GetProperty("seq").GetInt64();
        var tailAfter = Math.Max(0, firstSeq - 4);

        results.Add(Measure("desktop.desk.list_sessions_warm", "main:AgentDesk.ListSessions", iterations, warmup, () =>
        {
            var payload = (JsonElement)warmDesk.Invoke("list", JsonSerializer.SerializeToElement(new { }), trusted: false);
            _ = payload.GetProperty("sessions").GetArrayLength();
        }, note: "Warm Journal cache: still stats/validates every .events and reads every .head file."));

        // 4. Cold single-session snapshot (after=0).
        results.Add(await MeasureAsync("desktop.desk.snapshot_cold_full", "main:AgentDesk.Snapshot", iterations, warmup, async () =>
        {
            await using var coldDesk = new AgentDesk(MakeBinding(), [new PracticeModel()], workspaceTools: false);
            var snap = (JsonElement)coldDesk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = sampleId, after = 0 }), trusted: false);
            _ = snap.GetProperty("seq").GetInt64();
        }).ConfigureAwait(false));

        // 5. Warm single-session full snapshot (after=0) and tail snapshot (after=seq-4).
        results.Add(Measure("desktop.desk.snapshot_warm_tail", "main:AgentDesk.Snapshot", iterations, warmup, () =>
        {
            var snap = (JsonElement)warmDesk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = sampleId, after = tailAfter }), trusted: false);
            _ = snap.GetProperty("seq").GetInt64();
        }, note: "after = seq - 4 (tail page)."));

        // 6. Real AgentDesk history search (note: M11 search_past_sessions is NOT yet on main; this measures AgentDesk.Search).
        var hitTerm = manifest.SearchHitTerms[0];
        var searchColdIters = Math.Min(iterations, 5);
        results.Add(await MeasureAsync("desktop.desk.search_cold_hit", "main:AgentDesk.Search", searchColdIters, 1, async () =>
        {
            await using var coldDesk = new AgentDesk(MakeBinding(), [new PracticeModel()], workspaceTools: false);
            var res = (JsonElement)coldDesk.Invoke("search", JsonSerializer.SerializeToElement(new { query = hitTerm }), trusted: false);
            if (res.GetProperty("matches").GetArrayLength() == 0)
                throw new InvalidOperationException("Expected non-zero search matches");
        }, note: "Main has AgentDesk.Search (not M11 search_past_sessions). Cold Journal hash-checks all sessions.").ConfigureAwait(false));

        results.Add(Measure("desktop.desk.search_warm_hit", "main:AgentDesk.Search", iterations, warmup, () =>
        {
            var res = (JsonElement)warmDesk.Invoke("search", JsonSerializer.SerializeToElement(new { query = hitTerm }), trusted: false);
            _ = res.GetProperty("matches").GetArrayLength();
        }));

        results.Add(Measure("desktop.desk.search_warm_miss", "main:AgentDesk.Search", iterations, warmup, () =>
        {
            var res = (JsonElement)warmDesk.Invoke("search", JsonSerializer.SerializeToElement(new { query = "no_such_synthetic_token_xyz" }), trusted: false);
            if (res.GetProperty("matches").GetArrayLength() != 0)
                throw new InvalidOperationException("Expected zero matches");
        }));

        return [.. results];
    }

    private static async Task<(MetricStats[] Metrics, QueryPlanSnapshot[] Plans)> RunM11MemoryBenchmarksAsync(
        string fixtureDir,
        FixtureManifest manifest,
        int iterations,
        int warmup)
    {
        var dbPath = Path.Combine(fixtureDir, "desktop-memory-contract.db");
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await conn.OpenAsync().ConfigureAwait(false);

        const string fetchGlobalSql = """
            SELECT memory_id, scope_kind, scope_id, category, pinned, sensitivity_level, status, updated_at_utc, tokens_text
            FROM memories
            WHERE tenant_id = 'local-desktop' AND client_app_id = 'desktop-workbench' AND account_id = 'profile-pr0'
              AND status = 'active' AND scope_kind = 'global' AND scope_id = ''
              AND sensitivity_level <= $max
            ORDER BY updated_at_utc DESC, memory_id ASC
            """;

        const string fetchProjectSql = """
            SELECT memory_id, scope_kind, scope_id, category, pinned, sensitivity_level, status, updated_at_utc, tokens_text
            FROM memories
            WHERE tenant_id = 'local-desktop' AND client_app_id = 'desktop-workbench' AND account_id = 'profile-pr0'
              AND status = 'active' AND scope_kind = 'project' AND scope_id = $pid
              AND sensitivity_level <= $max
            ORDER BY updated_at_utc DESC, memory_id ASC
            """;

        var boundProject = manifest.SampleProjectIds[0];
        var metrics = new List<MetricStats>();

        async Task<List<MemoryRow>> LoadCandidatesAsync(bool includeProject, int maxSens)
        {
            var rows = new List<MemoryRow>(manifest.M11Memories);
            async Task ReadSqlAsync(string sql, string? pid)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$max", maxSens);
                if (pid is not null) cmd.Parameters.AddWithValue("$pid", pid);
                await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await r.ReadAsync().ConfigureAwait(false))
                {
                    var tokensText = r.GetString(8);
                    rows.Add(new MemoryRow(
                        MemoryId: r.GetString(0),
                        ScopeKind: r.GetString(1),
                        ScopeId: r.GetString(2),
                        Category: r.GetString(3),
                        Pinned: r.GetInt64(4) != 0,
                        SensitivityLevel: r.GetInt32(5),
                        Status: r.GetString(6),
                        UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                        TokensText: tokensText,
                        Tokens: tokensText.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
                }
            }
            await ReadSqlAsync(fetchGlobalSql, null).ConfigureAwait(false);
            if (includeProject) await ReadSqlAsync(fetchProjectSql, boundProject).ConfigureAwait(false);
            return rows;
        }

        // Load full active corpus (all 2,048 rows minus archived, ~1,843 active) for worst-case C# BM25 scaling probe.
        var fullCorpus = new List<MemoryRow>(manifest.M11Memories);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT memory_id, scope_kind, scope_id, category, pinned, sensitivity_level, status, updated_at_utc, tokens_text
                FROM memories
                WHERE status = 'active'
                """;
            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                var tokensText = r.GetString(8);
                fullCorpus.Add(new MemoryRow(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4) != 0, r.GetInt32(5), r.GetString(6),
                    DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    tokensText, tokensText.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
            }
        }

        // Worst-case BM25 corpus (all active rows normalized as global so every row is scored).
        var worstCaseCorpus = fullCorpus.Select(m => m with { ScopeKind = "global", ScopeId = "" }).ToArray();
        var nowUtc = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

        metrics.Add(await MeasureAsync("m11.sqlite.fetch_global_and_project", "contract:docs/memory-system.md#8.1", iterations, warmup, async () =>
        {
            var rows = await LoadCandidatesAsync(includeProject: true, maxSens: 3).ConfigureAwait(false);
            if (rows.Count == 0) throw new InvalidOperationException("No active memory candidates loaded");
        }, note: "Pending PR #222 merge; measured against contract schema."));

        metrics.Add(Measure("m11.bm25.chinese_phrase_2k_all_active", "contract:docs/memory-system.md#6.1", iterations, warmup, () =>
        {
            var hits = LexicalBm25Reference.Search(worstCaseCorpus, "发布说明 影响面 检查清单", null, 3, nowUtc);
            if (hits.Count == 0) throw new InvalidOperationException("Expected Chinese BM25 hits");
        }, note: "Worst-case ~1.8k active rows scored in C# (reference impl pending PR #222)."));

        metrics.Add(Measure("m11.bm25.code_identifier_2k_all_active", "contract:docs/memory-system.md#6.1", iterations, warmup, () =>
        {
            var hits = LexicalBm25Reference.Search(worstCaseCorpus, "sqlite_autoindex explainQueryPlan", null, 3, nowUtc);
            if (hits.Count == 0) throw new InvalidOperationException("Expected identifier BM25 hits");
        }, note: "snake_case + camelCase split tokenization."));

        metrics.Add(Measure("m11.bm25.project_scoped_zh_en", "contract:docs/memory-system.md#6.1", iterations, warmup, () =>
        {
            var hits = LexicalBm25Reference.Search(fullCorpus, "支付接口 idempotency_key", boundProject, 3, nowUtc);
            if (hits.Count == 0) throw new InvalidOperationException("Expected scoped BM25 hits");
        }, note: "Global U Project(p0); other 7 projects hard-excluded before BM25."));

        metrics.Add(Measure("m11.bm25.zero_match_short_followup", "contract:docs/memory-system.md#6.1", iterations, warmup, () =>
        {
            var hits = LexicalBm25Reference.Search(worstCaseCorpus, "继续", null, 3, nowUtc);
            if (hits.Count != 0) throw new InvalidOperationException("Expected 0 hits for short followup");
        }));

        var plans = new[]
        {
            await ExplainAsync(conn, "m11.lexical_candidates_global_scope", "contract:docs/memory-system.md#8.1", fetchGlobalSql, ("$max", 1)).ConfigureAwait(false),
            await ExplainAsync(conn, "m11.lexical_candidates_project_scope", "contract:docs/memory-system.md#8.1", fetchProjectSql, ("$pid", boundProject), ("$max", 1)).ConfigureAwait(false)
        };

        return ([.. metrics], plans);
    }

    private static async Task<(MetricStats[] Metrics, QueryPlanSnapshot[] Plans)> RunWorkerSqliteBenchmarksAsync(
        string fixtureDir,
        FixtureManifest manifest,
        int iterations,
        int warmup)
    {
        var dbPath = Path.Combine(fixtureDir, "worker.db");
        using var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath });
        await store.InitializeAsync().ConfigureAwait(false);

        var metrics = new List<MetricStats>
        {
            await MeasureAsync("worker.sqlite.list_sessions_account", "main:SqliteWorkerStore", iterations, warmup, async () =>
            {
                var rows = await store.ListSessionsForAccountAsync("tenant-0", "account-0").ConfigureAwait(false);
                if (rows.Count == 0) throw new InvalidOperationException("Empty sessions list");
            }).ConfigureAwait(false),
            await MeasureAsync("worker.sqlite.list_sessions_client", "main:SqliteWorkerStore", iterations, warmup, async () =>
            {
                var rows = await store.ListSessionsForAccountAsync("tenant-0", "account-0", "client-0").ConfigureAwait(false);
                if (rows.Count == 0) throw new InvalidOperationException("Empty client sessions list");
            }).ConfigureAwait(false),
            await MeasureAsync("worker.sqlite.get_entries_tail", "main:SqliteWorkerStore", iterations, warmup, async () =>
            {
                var rows = await store.GetEntriesAsync("ses-00000", Math.Max(0, manifest.DesktopEventsPerSession - 4)).ConfigureAwait(false);
                if (rows.Count == 0) throw new InvalidOperationException("Empty tail entries");
            }).ConfigureAwait(false),
            await MeasureAsync("worker.sqlite.search_sessions", "main:SqliteWorkerStore", iterations, warmup, async () =>
            {
                var rows = await store.SearchSessionsForAccountAsync("tenant-0", "account-0", "release_checklist").ConfigureAwait(false);
                if (rows.Count == 0) throw new InvalidOperationException("Empty session search");
            }).ConfigureAwait(false),
            await MeasureAsync("worker.sqlite.list_memories", "main:SqliteWorkerStore", iterations, warmup, async () =>
            {
                var rows = await store.ListMemoriesAsync("tenant-0", "client-0", "account-0").ConfigureAwait(false);
                if (rows.Count == 0) throw new InvalidOperationException("Empty memories list");
            }).ConfigureAwait(false)
        };

        var writeCounter = 0;
        metrics.Add(await MeasureAsync("worker.sqlite.memory_create_and_delete", "main:SqliteWorkerStore", iterations, warmup, async () =>
        {
            var id = $"mem-bench-{Interlocked.Increment(ref writeCounter)}";
            var now = DateTimeOffset.UtcNow;
            await store.CreateMemoryAsync(new WorkerMemoryRecord(
                id, "tenant-0", "client-0", "account-0", "synthetic write/delete benchmark",
                null, null, SensitivityLevel.Public, false, false, now, now)).ConfigureAwait(false);
            var deleted = await store.DeleteMemoryAsync(id).ConfigureAwait(false);
            if (!deleted) throw new InvalidOperationException("Failed to delete benchmark memory row");
        }).ConfigureAwait(false));

        // Capture verbatim EQP snapshots from the real populated worker.db.
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await conn.OpenAsync().ConfigureAwait(false);
        var plans = new[]
        {
            await ExplainAsync(conn, "worker.list_sessions_account", "main:SqliteWorkerStore",
                "SELECT session_id FROM sessions WHERE tenant_id=$tid AND account_id=$aid ORDER BY updated_at_utc DESC, session_id ASC",
                ("$tid", "tenant-0"), ("$aid", "account-0")).ConfigureAwait(false),
            await ExplainAsync(conn, "worker.list_sessions_client", "main:SqliteWorkerStore",
                "SELECT session_id FROM sessions WHERE tenant_id=$tid AND account_id=$aid AND origin_client_app_id=$cid ORDER BY updated_at_utc DESC, session_id ASC",
                ("$tid", "tenant-0"), ("$aid", "account-0"), ("$cid", "client-0")).ConfigureAwait(false),
            await ExplainAsync(conn, "worker.session_entries_tail", "main:SqliteWorkerStore",
                "SELECT seq, content FROM session_entries WHERE session_id=$sid AND seq>$after ORDER BY seq ASC",
                ("$sid", "ses-00000"), ("$after", 8L)).ConfigureAwait(false),
            await ExplainAsync(conn, "worker.search_sessions", "main:SqliteWorkerStore",
                "SELECT s.session_id FROM sessions s WHERE s.tenant_id=$tid AND s.account_id=$aid AND (s.title LIKE $p ESCAPE '\\' OR EXISTS (SELECT 1 FROM session_entries e WHERE e.session_id=s.session_id AND e.content LIKE $p ESCAPE '\\')) ORDER BY s.updated_at_utc DESC, s.session_id ASC",
                ("$tid", "tenant-0"), ("$aid", "account-0"), ("$p", "%release%")).ConfigureAwait(false),
            await ExplainAsync(conn, "worker.list_memories", "main:SqliteWorkerStore",
                "SELECT memory_id, content FROM memories WHERE tenant_id=$tid AND client_app_id=$cid AND account_id=$aid AND undone=0 ORDER BY created_at_utc ASC, memory_id ASC",
                ("$tid", "tenant-0"), ("$cid", "client-0"), ("$aid", "account-0")).ConfigureAwait(false),
            await ExplainAsync(conn, "worker.purge_memories", "main:SqliteWorkerStore",
                "DELETE FROM memories WHERE tenant_id=$tid AND account_id=$aid",
                ("$tid", "tenant-0"), ("$aid", "account-purge")).ConfigureAwait(false)
        };

        // Run account purge once on the dedicated purge account (separate single measurement).
        var purgeSw = Stopwatch.StartNew();
        var purgeAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var purged = await store.PurgeAccountDataAsync("tenant-0", "account-purge").ConfigureAwait(false);
        purgeSw.Stop();
        var purgeAlloc = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - purgeAllocBefore);
        metrics.Add(new MetricStats(
            "worker.sqlite.purge_account_64_sessions_64_memories", "main:SqliteWorkerStore",
            1, 0,
            purgeSw.Elapsed.TotalMilliseconds, purgeSw.Elapsed.TotalMilliseconds,
            purgeSw.Elapsed.TotalMilliseconds, purgeSw.Elapsed.TotalMilliseconds,
            purgeSw.Elapsed.TotalMilliseconds, purgeAlloc, purgeAlloc,
            $"Single-shot purge on dedicated account-purge ({purged.DeletedSessions} sessions, {purged.DeletedMemories} memories)."));

        return ([.. metrics], plans);
    }

    private static async Task<QueryPlanSnapshot> ExplainAsync(
        SqliteConnection conn,
        string name,
        string source,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (p, v) in parameters) cmd.Parameters.AddWithValue(p, v ?? DBNull.Value);
        var lines = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false))
            lines.Add(r.GetString(3));
        return new QueryPlanSnapshot(name, source, [.. lines]);
    }

    private static MetricStats Measure(string name, string source, int iterations, int warmup, Action body, string? note = null)
    {
        for (var w = 0; w < warmup; w++) body();
        var times = new double[iterations];
        var allocs = new long[iterations];
        for (var i = 0; i < iterations; i++)
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            body();
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
            allocs[i] = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        return Summarize(name, source, iterations, warmup, times, allocs, note);
    }

    private static async Task<MetricStats> MeasureAsync(string name, string source, int iterations, int warmup, Func<Task> body, string? note = null)
    {
        for (var w = 0; w < warmup; w++) await body().ConfigureAwait(false);
        var times = new double[iterations];
        var allocs = new long[iterations];
        for (var i = 0; i < iterations; i++)
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            await body().ConfigureAwait(false);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
            allocs[i] = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        return Summarize(name, source, iterations, warmup, times, allocs, note);
    }

    private static MetricStats Summarize(string name, string source, int iterations, int warmup, double[] times, long[] allocs, string? note)
    {
        Array.Sort(times);
        Array.Sort(allocs);
        var stats = new MetricStats(
            Name: name,
            Source: source,
            Iterations: iterations,
            Warmup: warmup,
            MinMs: Math.Round(times[0], 3),
            P50Ms: Math.Round(Percentile(times, 0.50), 3),
            P95Ms: Math.Round(Percentile(times, 0.95), 3),
            MaxMs: Math.Round(times[^1], 3),
            MeanMs: Math.Round(times.Average(), 3),
            P50AllocatedBytes: allocs[allocs.Length / 2],
            MaxAllocatedBytes: allocs[^1],
            Note: note);
        Console.WriteLine($"  [{source}] {name}: p50={stats.P50Ms}ms p95={stats.P95Ms}ms max={stats.MaxMs}ms allocP50={stats.P50AllocatedBytes}B");
        return stats;
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
