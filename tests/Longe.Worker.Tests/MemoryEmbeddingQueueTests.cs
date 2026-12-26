using System.Net;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

public sealed partial class UnifiedMemoryUpgradeTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(5);
    private static readonly MemoryPartition QueueOwner = MemoryPartition.ForServer("tenant-a", "client-a", "queue-owner");

    private static Task<WorkerTestHost> StartQueueHostAsync(LoopbackEmbeddingServer endpoint, int capacity = 64) =>
        WorkerTestHost.StartAsync(configureWorker: options =>
        {
            options.MemoryVector.Enabled = true;
            options.MemoryVector.Provider = "loop";
            options.MemoryVector.ModelId = "v1";
            options.MemoryVector.VectorDim = 4;
            options.MemoryVector.EndpointUrl = endpoint.EndpointUrl;
            options.MemoryVector.EgressTrustLevel = EgressTrustLevel.ExternalByok;
            options.MemoryVector.TimeoutMs = 10000;
            options.MemoryVector.MaxCircuitBreakerFailures = 3;
            options.MemoryVector.CircuitOpenSeconds = 60;
            options.MemoryVector.IndexQueueCapacity = capacity;
        });

    private static WorkerEmbeddingQueue QueueOf(WorkerTestHost host) =>
        host.Services.GetRequiredService<WorkerMemoryService>().IndexQueue;

    private static async Task<string> SeedQueueAsync(WorkerTestHost host, int count, string? duplicate = null)
    {
        await host.SeedAccountAsync("tenant-a", "queue-owner");
        var now = host.Clock.GetUtcNow();
        for (int i = 0; i < count; i++)
        {
            var content = duplicate ?? $"backlog-{i:D2} synthetic";
            await host.Store.UnifiedMemories.CreateMemoryAsync(new MemoryRecord(
                $"queue-{i:D2}", "tenant-a", "client-a", "queue-owner", MemoryScopeKind.Global, "",
                MemoryCategory.Context, content, MemoryContentDigest.ComputeSha256(content), false, 0, null, null,
                SensitivityLevel.Public, false, "UTC", null, MemoryLifecycleStatus.Active, null, null, null,
                MemoryTokenizer.BuildTokensText(content), now, now));
        }
        return host.IssueDataToken("tenant-a", "client-a", "queue-owner");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task AcceptedWhileBackfillBlocked_QueueIsBoundedCoalescedAndLimitedToSixteen()
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint, capacity: 3);
        var token = await SeedQueueAsync(host, 20);
        var queue = QueueOf(host);
        var started = Signal();
        var release = Signal();
        endpoint.BeforeReply = (input, ct) =>
        {
            if (!input.StartsWith("backlog-", StringComparison.Ordinal))
                return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        };

        var session = await host.CreateSessionAsync(token);
        var submit = host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session}/turns", token,
            new { requestId = "async-backlog", userText = "query synthetic", modelAlias = "internal-default" });
        try
        {
            await started.Task.WaitAsync(TestLimit);
            using var response = await submit.WaitAsync(TestLimit);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Single(endpoint.ReceivedInputs, x => x.StartsWith("backlog-", StringComparison.Ordinal));
            Assert.Single(endpoint.ReceivedInputs, x => x == "query synthetic");
            for (int i = 0; i < 100; i++)
                Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
            Assert.Equal(1, queue.PendingCount);
            Assert.True(queue.Schedule(QueueOwner, "absent-a", 1));
            Assert.True(queue.Schedule(QueueOwner, "absent-b", 1));
            Assert.False(queue.Schedule(QueueOwner, "absent-c", 1));
            Assert.Equal(queue.Capacity, queue.PendingCount);
            await host.ReadSseUntilAsync(token, session, 0, frame => frame.EventType == "turn.completed", TestLimit);
        }
        finally { release.TrySetResult(); }

        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Equal(0, queue.PendingCount);
        Assert.Equal(16, endpoint.ReceivedInputs.Count(x => x.StartsWith("backlog-", StringComparison.Ordinal)));
        var vectors = await host.Store.UnifiedMemories.ListActiveVectorsAsync(QueueOwner, "loop", "v1", 4);
        Assert.Equal(16, vectors.Count);
        Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Equal(20, (await host.Store.UnifiedMemories.ListActiveVectorsAsync(QueueOwner, "loop", "v1", 4)).Count);
        Assert.Equal(21, endpoint.ReceivedInputs.Count);
    }

    [Fact]
    public async Task ConcurrentReadAndWriteFailuresSpendOnlyThreeRequests_ThenOneHalfOpenProbe()
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint);
        var token = await SeedQueueAsync(host, 10);
        var queue = QueueOf(host);
        var both = Signal();
        endpoint.Mode = MockEmbedMode.Http500;
        endpoint.BeforeReply = (_, ct) =>
        {
            if (endpoint.ReceivedInputs.Count >= 2)
                both.TrySetResult();
            return both.Task.WaitAsync(ct);
        };
        async Task Submit(string request)
        {
            var session = await host.CreateSessionAsync(token);
            using var response = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session}/turns", token,
                new { requestId = request, userText = "query synthetic", modelAlias = "internal-default" }).WaitAsync(TestLimit);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await host.ReadSseUntilAsync(token, session, 0, frame => frame.EventType == "turn.completed");
        }

        await Submit("trip");
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Equal(3, endpoint.ReceivedInputs.Count);
        Assert.Single(endpoint.ReceivedInputs, s => s == "query synthetic");
        Assert.False(queue.ScheduleBackfill(QueueOwner, 1));
        await Submit("tripped");
        Assert.Equal(3, endpoint.ReceivedInputs.Count);

        var probe = Signal();
        var release = Signal();
        endpoint.Mode = MockEmbedMode.Normal;
        endpoint.BeforeReply = (_, ct) =>
        {
            probe.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        try
        {
            Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
            await probe.Task.WaitAsync(TestLimit);
            await Submit("one-probe");
            Assert.Equal(4, endpoint.ReceivedInputs.Count);
        }
        finally { release.TrySetResult(); }
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Equal(10, (await host.Store.UnifiedMemories.ListActiveVectorsAsync(QueueOwner, "loop", "v1", 4)).Count);
    }

    [Fact]
    public async Task ConsolidationAndRestoreIndexTheirProductsWithoutAnotherTurn()
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint);
        var token = await SeedQueueAsync(host, 2, "synthetic merge marker");
        var queue = QueueOf(host);
        using var merge = await host.SendAsync(HttpMethod.Post, "/v1/memories/consolidate", token);
        Assert.Equal(HttpStatusCode.OK, merge.StatusCode);
        using var doc = await WorkerTestHost.ParseJsonAsync(merge);
        string batch = doc.RootElement.GetProperty("batchId").GetString()!;
        await queue.WhenIdle.WaitAsync(TestLimit);
        var store = host.Store.UnifiedMemories;
        var vector = Assert.Single(await store.ListActiveVectorsAsync(QueueOwner, "loop", "v1", 4));
        Assert.Equal((await store.GetMemoryByIdAsync("queue-00"))!.SupersededBy, vector.MemoryId);
        Assert.Single(endpoint.ReceivedInputs);
        using var restore = await host.SendAsync(HttpMethod.Post, $"/v1/memories/archive/{batch}/restore", token, new { });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        await queue.WhenIdle.WaitAsync(TestLimit);
        var restored = await store.ListActiveVectorsAsync(QueueOwner, "loop", "v1", 4);
        Assert.Equal(new[] { "queue-00", "queue-01" }, restored.Select(v => v.MemoryId).Order());
        Assert.Equal(3, endpoint.ReceivedInputs.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateIndexReplyCannotSurviveDeletionOrSameDigestSensitivityUpgrade(bool delete)
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint);
        var token = await SeedQueueAsync(host, 2);
        var queue = QueueOf(host);
        var started = Signal();
        var release = Signal();
        endpoint.BeforeReply = (_, ct) =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        try
        {
            Assert.True(queue.Schedule(QueueOwner, "queue-00", 1));
            await started.Task.WaitAsync(TestLimit);
            Assert.True(queue.Schedule(QueueOwner, "queue-01", 1));
            foreach (var id in new[] { "queue-00", "queue-01" })
            {
                using var mutation = delete
                    ? await host.SendAsync(HttpMethod.Delete, $"/v1/memories/{id}", token).WaitAsync(TestLimit)
                    : await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{id}", token,
                        new { sensitivityLevel = "confidential" }).WaitAsync(TestLimit);
                Assert.Equal(HttpStatusCode.OK, mutation.StatusCode);
            }
        }
        finally { release.TrySetResult(); }
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Single(endpoint.ReceivedInputs);
        await using var conn = new SqliteConnection($"Data Source={host.SqliteDbPath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM memory_vectors";
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SuspensionCancelsIndexingAndRestoringDoesNotReauthorizeOldQueueEntries()
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint);
        await SeedQueueAsync(host, 3);
        var queue = QueueOf(host);
        var started = Signal();
        var canceled = Signal();
        endpoint.BeforeReply = async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { canceled.TrySetResult(); }
        };
        Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
        await started.Task.WaitAsync(TestLimit);
        Assert.True(queue.Schedule(QueueOwner, "queue-02", 1));
        var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", "tenant-a");
        const string path = "/admin/v1/tenants/tenant-a/accounts/queue-owner/";
        using var suspend = await host.SendAsync(HttpMethod.Post, path + "suspend", admin, new { });
        Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        await canceled.Task.WaitAsync(TestLimit);
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Single(endpoint.ReceivedInputs);
        using var restore = await host.SendAsync(HttpMethod.Post, path + "restore", admin, new { });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        endpoint.BeforeReply = null;
        Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Single(endpoint.ReceivedInputs);
        var restored = await host.Store.GetAccountAsync("tenant-a", "queue-owner");
        Assert.True(queue.ScheduleBackfill(QueueOwner, restored!.AuthGeneration));
        await queue.WhenIdle.WaitAsync(TestLimit);
        Assert.Equal(4, endpoint.ReceivedInputs.Count);
    }

    [Fact]
    public async Task ShutdownCancelsSlowRequestAndDropsPendingWork()
    {
        await using var endpoint = await LoopbackEmbeddingServer.StartAsync();
        await using var host = await StartQueueHostAsync(endpoint);
        await SeedQueueAsync(host, 4);
        var queue = QueueOf(host);
        var started = Signal();
        var canceled = Signal();
        endpoint.BeforeReply = async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { canceled.TrySetResult(); }
        };
        Assert.True(queue.ScheduleBackfill(QueueOwner, 1));
        await started.Task.WaitAsync(TestLimit);
        Assert.True(queue.Schedule(QueueOwner, "queue-03", 1));
        await queue.DisposeAsync().AsTask().WaitAsync(TestLimit);
        await canceled.Task.WaitAsync(TestLimit);
        Assert.Equal(0, queue.PendingCount);
        Assert.False(queue.ScheduleBackfill(QueueOwner, 1));
        Assert.Single(endpoint.ReceivedInputs);
    }
}
