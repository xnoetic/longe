using Longe.Agent.Core.Memory;
using Longe.Agent.Memory;
using Microsoft.Data.Sqlite;

namespace Longe.Agent.Tests;

// #236 / M11 R-1, R-2, R-7: production schema and the exact commands used by desktop memory.
public sealed class DesktopMemoryQueryPlanTests
{
    [Fact]
    public void DesktopMemory_AuditsRealGlobalProjectPinnedAndCleanupQueries()
    {
        var root = Directory.CreateTempSubdirectory("longe-m11-eqp-");
        try
        {
            using var store = new DesktopSqliteMemoryStore(root.FullName, OpenStorage.Instance);
            var global = MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);
            var project = MemoryPartition.ForDesktopProject(global.AccountId, "project-1");
            store.SaveSettings(global.AccountId, new DesktopMemorySettings(), DateTimeOffset.UtcNow);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = store.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using (var seed = db.CreateCommand())
            {
                seed.CommandText = """
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i + 1 FROM n WHERE i < 2048)
                    INSERT INTO memories(memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id,
                                         content, content_sha256, pinned, created_at_utc, updated_at_utc)
                    SELECT 'm-' || i, $t, $c, CASE WHEN i % 5 = 0 THEN 'other' ELSE $a END,
                           CASE WHEN i % 3 = 0 THEN 'project' ELSE 'global' END,
                           CASE WHEN i % 3 = 0 THEN 'project-' || (i % 8) ELSE '' END,
                           'fixture', 'synthetic', i % 23 = 0, '2026-12-01', '2026-12-01' FROM n;
                    INSERT INTO memory_candidates(candidate_id, tenant_id, client_app_id, account_id,
                                                  scope_kind, scope_id, content, proposed_at_utc)
                    SELECT memory_id, tenant_id, client_app_id, account_id, scope_kind, scope_id, content, created_at_utc
                    FROM memories WHERE pinned = 1;
                    ANALYZE;
                    """;
                seed.Parameters.AddWithValue("$t", global.TenantId);
                seed.Parameters.AddWithValue("$c", global.ClientAppId);
                seed.Parameters.AddWithValue("$a", global.AccountId);
                seed.ExecuteNonQuery();
            }
            foreach (var owner in new[] { global, project })
            {
                foreach (var pinned in new bool?[] { null, true, false })
                {
                    using var memory = db.CreateCommand();
                    DesktopSqliteMemoryStore.PrepareMemoryList(memory, new MemoryQueryFilter(owner, PinnedOnly: pinned));
                    StrictPlan(memory, pinned.HasValue ? "idx_memories_owner_pinned_ordered" : "idx_memories_owner_ordered");
                }
                using var candidates = db.CreateCommand();
                DesktopSqliteMemoryStore.PrepareCandidateList(candidates, owner, false);
                StrictPlan(candidates, "idx_candidates_owner_ordered");
            }
            using var expire = db.CreateCommand();
            expire.CommandText = """
                DELETE FROM memories WHERE status = 'archived_superseded'
                  AND archived_at_utc IS NOT NULL AND archived_at_utc <= $cut;
                """;
            expire.Parameters.AddWithValue("$cut", "2026-12-01");
            StrictPlan(expire, "idx_memories_archived_expiry");

            using var vector = db.CreateCommand();
            vector.CommandText = """
                SELECT memory_id, vector_blob FROM memory_vectors
                WHERE embedding_provider = 'local' AND embedding_model_id = 'synthetic' AND vector_dim = 4;
                """;
            StrictPlan(vector, "idx_vectors_version");
            vector.CommandText = "DELETE FROM memory_vectors WHERE memory_id = 'm-1';";
            StrictPlan(vector, "sqlite_autoindex_memory_vectors_1");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void StrictPlan(SqliteCommand command, string index)
    {
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        using var reader = command.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read()) plan.Add(reader.GetString(3));
        var detail = string.Join(" | ", plan);
        Assert.Contains("SEARCH ", detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(index, detail, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN ", detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TEMP B-TREE", detail, StringComparison.OrdinalIgnoreCase);
    }
}
