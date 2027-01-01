using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// #186, #187, D-20, D-88. Verifies Longe.Worker and Longe.Worker.Tests reference ONLY Longe.Agent.Core
// (zero Longe.LocalStorage, zero desktop Longe.Agent), and validates SQLite + PostgreSQL store contracts.
public sealed class WorkerAssemblyBoundaryTests
{
    [Fact]
    public void WorkerAssemblyReferencesOnlyAgentCoreNotDesktopAgentOrLocalStorage()
    {
        var referenced = typeof(WorkerApplication).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.Contains(referenced, name =>
            string.Equals(name, "Longe.Agent.Core", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.LocalStorage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.Agent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WorkerTestAssemblyHasZeroReferenceToDesktopAgentOrLocalStorage()
    {
        var referenced = typeof(WorkerAssemblyBoundaryTests).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.LocalStorage", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, name =>
            string.Equals(name, "Longe.Agent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PostgresStoreAdapterDocumentsCanonicalSchemaAndProvider_D20()
    {
        var missing = new StubPgFactory();
        using var adapter = new PostgresWorkerStoreAdapter(missing);
        Assert.Equal(WorkerDatabaseProvider.PostgreSql, adapter.Provider);
        Assert.Contains("CREATE TABLE IF NOT EXISTS tenants", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS accounts", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS sessions", adapter.SchemaSql);
        Assert.Contains("ALTER TABLE sessions ADD COLUMN IF NOT EXISTS agui_read_only BOOLEAN NOT NULL DEFAULT FALSE;", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS session_entries", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS session_requests", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS agui_interrupts", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS attachments", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS memories", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS audit_logs", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS secrets", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS skill_packages", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS skill_catalog_revisions", adapter.SchemaSql);
        // Schema parity only. An actual provider check requires the PostgreSQL integration tree.
        const string flag = "screen_tool_reply INT NOT NULL DEFAULT 1";
        var decisions = adapter.SchemaSql.Split("CREATE TABLE IF NOT EXISTS decisions (", StringSplitOptions.None);
        Assert.Equal(2, decisions.Length);
        Assert.Contains(flag, decisions[1].Split(");", StringSplitOptions.None)[0]);
        Assert.Contains("ALTER TABLE decisions ADD COLUMN IF NOT EXISTS " + flag + ";", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS agent_profiles", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS profile_revisions", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS model_providers", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS model_sources", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS model_aliases", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS enterprise_mcp_tools", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS tenant_routine_policies", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS routines", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS routine_runs", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS personal_mcp_servers", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS personal_mcp_exceptions", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS tenant_byok_policies", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS personal_byok_models", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS tenant_embed_origins", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS embed_used_tickets", adapter.SchemaSql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS session_active_work", adapter.SchemaSql);
        // Explicitly unavailable is a negative test, never evidence of a successful PostgreSQL operation.
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.InitializeAsync());
        Assert.Equal(1, missing.Calls);
    }

    [Fact]
    public async Task CoreStorageAdapterBridgesSqliteIntoAgentCorePorts_D88()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"longe-core-bridge-{Guid.NewGuid():N}.db");
        using var store = new SqliteWorkerStore(new WorkerStorageOptions { SqliteDbPath = dbPath });
        try
        {
            await store.InitializeAsync();
            var adapter = new WorkerCoreStorageAdapter(store);

            // D-88: Desktop document store is null on Worker Phase 1.
            Assert.Null(adapter.Documents);

            var partition = new AgentPartitionKey("t-1", "client-a", "emp-1");
            var created = await adapter.Sessions.CreateSessionAsync(partition, "ses-core-1");
            Assert.Equal("ses-core-1", created.SessionId);

            var append = await adapter.Sessions.AppendEntryAsync(
                partition,
                "ses-core-1",
                expectedRevision: created.Revision,
                kind: "turn_accepted",
                payloadJson: """{"userText":"hello core"}""",
                requestId: "r-1");
            Assert.True(append.Committed);
            Assert.Equal(1, append.CurrentSeq);

            await adapter.Sessions.VerifyHashChainAsync(partition, "ses-core-1");

            // Cross-partition read through Core storage adapter is denied (null).
            var other = await adapter.Sessions.GetSnapshotAsync(new AgentPartitionKey("t-1", "client-a", "emp-2"), "ses-core-1");
            Assert.Null(other);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    [Fact]
    public void WorkerTaintPolicyMatchesLeanContractInvariants_R7()
    {
        // Missing or invalid tool tag fails closed to Secret.
        Assert.Equal(SensitivityLevel.Secret, WorkerTaintPolicy.ClassifyToolOutput(SensitivityLevel.Public, null, tagValid: false));
        Assert.Equal(SensitivityLevel.Secret, WorkerTaintPolicy.ClassifyToolOutput(SensitivityLevel.Internal, SensitivityLevel.Public, tagValid: false));
        Assert.Equal(SensitivityLevel.Confidential, WorkerTaintPolicy.ClassifyToolOutput(SensitivityLevel.Internal, SensitivityLevel.Confidential, tagValid: true));
        Assert.Equal(SensitivityLevel.Internal, WorkerTaintPolicy.ClassifyToolOutput(SensitivityLevel.Internal, SensitivityLevel.Public, tagValid: true));

        // Alias effective level is strictly minimum across backing sources.
        Assert.Null(WorkerTaintPolicy.ComputeAliasEffectiveLevel([]));
        Assert.Equal(SensitivityLevel.Public, WorkerTaintPolicy.ComputeAliasEffectiveLevel([SensitivityLevel.Secret, SensitivityLevel.Public, SensitivityLevel.Internal]));

        // External personal MCP forced to Public ceiling.
        Assert.True(WorkerTaintPolicy.CanEgress(SensitivityLevel.Public, SensitivityLevel.Secret, isExternalPersonalMcp: true));
        Assert.False(WorkerTaintPolicy.CanEgress(SensitivityLevel.Internal, SensitivityLevel.Secret, isExternalPersonalMcp: true));
    }

    private sealed class StubPgFactory : IPostgresConnectionFactory
    {
        public int Calls { get; private set; }
        public ValueTask<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken ct = default)
        {
            Calls++;
            throw new InvalidOperationException("No test factory connection");
        }
    }
}
