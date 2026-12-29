#if LONGE_TEST_POSTGRES
using System.Data.Common;
using System.Net;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;
using Npgsql;

namespace Longe.Worker.Tests;

// This fixture never consumes a configured database URL. Each host owns a separate schema
// inside the disposable, Unix-socket-only cluster started by build/test-worker-postgres.py.
internal sealed class PrivatePostgresFixture(string connectionString) : IPostgresConnectionFactory
{
    internal static async Task<PrivatePostgresFixture> CreateAsync()
    {
        var socket = Environment.GetEnvironmentVariable("LONGE_TEST_PG_SOCKET");
        if (socket is null || !Path.IsPathFullyQualified(socket) ||
            !Path.GetFileName(socket).StartsWith("longe-pg-", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(socket, "synthetic-only")))
            throw new InvalidOperationException("A disposable Longe test cluster is required.");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = socket,
            Username = "longe_case",
            Database = "longe_cases",
            Port = 5432,
            Pooling = false,
            SslMode = SslMode.Disable,
            Timeout = 5,
            CommandTimeout = 15
        };
        var schema = "test_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandText = "CREATE SCHEMA " + schema;
        await create.ExecuteNonQueryAsync();
        settings.SearchPath = schema;
        return new PrivatePostgresFixture(settings.ConnectionString);
    }

    public async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

public sealed class PostgresWorkflowTests
{
    [Fact]
    public async Task A21_RealHttpEntriesIndependentReadsCasAndOffboarding()
    {
        await using var s = await WorkerScenario.StartAsync();
        var store = Assert.IsType<PostgresWorkerStoreAdapter>(s.Host.Store);
        Assert.Equal(WorkerDatabaseProvider.PostgreSql, store.Provider);
        var sid = await s.CreateSessionAsync();
        var body = new { requestId = "pg-request", userText = "请继续分支 feat/pg-example 和 PR #235" };
        using (await s.DataAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", body, HttpStatusCode.Accepted)) { }
        await s.Host.ReadSseUntilAsync(s.DataToken, sid, 0, e => e.EventType == "turn.completed");
        using (await s.DataAsync(HttpMethod.Post, $"/v1/sessions/{sid}/turns", body)) { }
        using (await s.DataAsync(HttpMethod.Post, $"/v1/sessions/{sid}/compact",
            new { summaryText = "仅供参考的叙述" })) { }
        await using var conn = await store.ConnectionFactory.OpenConnectionAsync();
        async Task<long> Count(string sql)
        {
            await using var command = conn.CreateCommand();
            command.CommandText = sql;
            var key = command.CreateParameter();
            key.ParameterName = "sid";
            key.Value = sid;
            command.Parameters.Add(key);
            return (long)(await command.ExecuteScalarAsync())!;
        }
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM session_requests WHERE session_id=@sid AND request_id='pg-request'"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM session_entries WHERE session_id=@sid AND kind='turn_accepted'"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM session_entries WHERE session_id=@sid AND kind='compaction_summary'"));
        Assert.Equal(1, await Count("""
            SELECT COUNT(*) FROM session_active_work WHERE session_id=@sid AND tenant_id='tenant-a'
              AND client_app_id='client-a' AND account_id='emp-jia' AND snapshot_json LIKE '%feat/pg-example%'
            """));
        Assert.Null(await store.GetSessionActiveWorkAsync(WorkerScenario.Tenant, "other", WorkerScenario.Account, sid));

        // Separate connections and separate per-instance mutexes must still serialize a same-revision write.
        using var other = new PostgresWorkerStoreAdapter(store.ConnectionFactory);
        await other.InitializeAsync();
        var head = (await store.GetSessionByIdAsync(sid))!;
        var race = await Task.WhenAll(
            store.AppendEntryAsync(sid, head.Revision, "system", "test_note", "甲", "{}"),
            other.AppendEntryAsync(sid, head.Revision, "system", "test_note", "乙", "{}"));
        Assert.Single(race, r => r.Committed);
        Assert.Single(race, r => r.OptimisticConcurrencyConflict);
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM session_entries WHERE session_id=@sid AND kind='test_note'"));

        using (await s.AdminAsync(HttpMethod.Post, $"accounts/{WorkerScenario.Account}/offboard", new { })) { }
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM session_active_work WHERE session_id=@sid"));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM session_entries WHERE session_id=@sid"));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM session_requests WHERE session_id=@sid"));
        Assert.Null(await other.GetSessionByIdAsync(sid));
    }

    // Memory R-7 §3. A second instance is halfway through deletion while an embedding reply arrives here.
    [Fact]
    public async Task A11_LateVectorWaitsForAnotherInstanceAndNeverOutlivesTheMemory()
    {
        await using var s = await WorkerScenario.StartAsync();
        var store = Assert.IsType<PostgresWorkerStoreAdapter>(s.Host.Store);
        var now = DateTimeOffset.UtcNow;
        const string text = "每周五生成测试报表";
        var sha = MemoryContentDigest.ComputeSha256(text);
        var memory = new MemoryRecord("race-memory", WorkerScenario.Tenant, "client-a", WorkerScenario.Account,
            MemoryScopeKind.Global, "", MemoryCategory.Preference, text, sha, false, 0, "s", null,
            SensitivityLevel.Public, false, "UTC", null, MemoryLifecycleStatus.Active, null, null, null,
            MemoryTokenizer.BuildTokensText(text), now, now);
        await store.UnifiedMemories.CreateMemoryAsync(memory);
        await using var other = await store.ConnectionFactory.OpenConnectionAsync();
        await using var deletion = await other.BeginTransactionAsync();
        async Task Run(string sql)
        {
            await using var command = other.CreateCommand();
            command.Transaction = deletion;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        await Run($"SELECT 1 FROM accounts WHERE tenant_id='{WorkerScenario.Tenant}' AND account_id='{WorkerScenario.Account}' FOR UPDATE");
        await Run("DELETE FROM memory_vectors WHERE memory_id='race-memory'");
        await Run("DELETE FROM memories WHERE memory_id='race-memory'");
        var late = store.UnifiedMemories.UpsertVectorAsync(new MemoryVectorRecord("race-memory", "loop", "v1", 2, [1, 0], sha, now));
        Assert.NotSame(late, await Task.WhenAny(late, Task.Delay(300)));
        await deletion.CommitAsync();
        await late;
        await using var count = other.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM memory_vectors";
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }
}
#endif
