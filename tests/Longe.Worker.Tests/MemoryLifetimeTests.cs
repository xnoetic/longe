using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

public sealed class MemoryLifetimeTests
{
    private const string Marker = "合成标记 M285 每周五生成测试报表";
    private static readonly WorkerEventAudience Owner = new("tenant-a", "client-a", "test-owner");

    internal static async Task<long> PhysicalVectorCountAsync(WorkerTestHost host)
    {
#if LONGE_TEST_POSTGRES
        await using var db = await ((Longe.Worker.Storage.PostgresWorkerStoreAdapter)host.Store).ConnectionFactory.OpenConnectionAsync();
#else
        await using var db = new SqliteConnection($"Data Source={host.SqliteDbPath};Mode=ReadOnly;Pooling=False");
        await db.OpenAsync();
#endif
        using var check = db.CreateCommand();
        check.CommandText = "SELECT count(*) FROM memory_vectors";
        return Convert.ToInt64(await check.ExecuteScalarAsync());
    }

    private static async Task<(string Session, string Id)> SaveAsync(WorkerTestHost host, string token)
    {
        host.Clock.Advance(TimeSpan.FromTicks(7));
        var session = await host.CreateSessionAsync(token);
        host.ModelClient.SetHandler((req, _, _) => Task.FromResult(
            !req.Messages.Any(m => m.Role == "tool")
                ? new CoreModelResponse("", [new CoreToolCall("save", "save_memory", WorkerTestHost.SaveMemoryArgs(req, Marker))],
                    new CoreModelUsage(5, 5))
                : new CoreModelResponse("完成", [], new CoreModelUsage(5, 5))));
        using var submit = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session}/turns", token,
            new { requestId = "save-" + session, userText = "请记住：" + Marker });
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var frames = await host.ReadSseUntilAsync(token, session, 0, frame => frame.EventType == "turn.completed");
        using var saved = JsonDocument.Parse(Assert.Single(frames, frame => frame.EventType == "memorySaved").DataJson);
        Assert.Equal(Marker, saved.RootElement.GetProperty("content").GetString());
        return (session, saved.RootElement.GetProperty("memoryId").GetString()!);
    }

    private static async Task<string> MergeAsync(WorkerTestHost host, string token)
    {
        using var response = await host.SendAsync(HttpMethod.Post, "/v1/memories/consolidate", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = await WorkerTestHost.ParseJsonAsync(response);
        Assert.Equal(1, result.RootElement.GetProperty("deduplicatedCount").GetInt32());
        return result.RootElement.GetProperty("batchId").GetString()!;
    }

    [Fact]
    public async Task DeleteTwoHopProduct_WithdrawsAlreadyAttachedQueuedAndReplayedSavedEvents()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var account = await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var actor = new AuthenticatedDataPrincipal(new WorkerPrincipal(Owner.TenantId, Owner.ClientAppId, Owner.AccountId, 1), account);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var store = host.Store.UnifiedMemories;
        var bus = host.Services.GetRequiredService<WorkerEventBus>();
        var service = host.Services.GetRequiredService<WorkerMemoryService>();
        var first = await SaveAsync(host, token);
        var second = await SaveAsync(host, token);
        using var attached = bus.Subscribe(first.Session, new(bus.Epoch, 0), Owner);
        var held = Assert.Single(attached.BackfillEvents, evt => evt.EventType == "memorySaved");
        Assert.Equal(first.Id, held.MemoryReference?.Id);
        Assert.Equal("{}", held.DataJson);
        var firstRecord = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(first.Id));
        using var queued = bus.Subscribe(first.Session, new(bus.Epoch, attached.CurrentHeadSeq), Owner);
        bus.PublishMemory(first.Session, "memorySaved", Owner, held.MemoryReference!);
        bus.Publish(first.Session, "unrelated", "{}");
        var other = Owner with { ClientAppId = "client-b" };
        bus.PublishMemory(first.Session, "memorySaved", other, held.MemoryReference!);

        await MergeAsync(host, token);
        var middle = (await store.GetMemoryByIdAsync(first.Id))!.SupersededBy!;
        var third = await SaveAsync(host, token);
        await MergeAsync(host, token);
        var top = (await store.GetMemoryByIdAsync(middle))!.SupersededBy!;
        var vector = new MemoryVectorRecord(top, "loop", "v1", 2, [1, 0], firstRecord.ContentSha256, host.Clock.GetUtcNow());
        await store.UpsertVectorAsync(vector);
        Assert.Single(await store.ListActiveVectorsAsync(WorkerMemoryService.PartitionOf(actor), "loop", "v1", 2));
        await store.CreateCandidateAsync(new MemoryCandidateRecord(first.Id, Owner.TenantId, Owner.ClientAppId, Owner.AccountId,
            MemoryScopeKind.Global, "", MemoryCategory.Context, Marker, "测试", MemorySourceOriginKind.UserMultiTurn,
            first.Session, null, SensitivityLevel.Public, "UTC", null, host.Clock.GetUtcNow()));
        using var delete = await host.SendAsync(HttpMethod.Delete, $"/v1/memories/{top}", token);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        foreach (var id in new[] { first.Id, second.Id, third.Id, middle, top })
            Assert.Null(await store.GetMemoryByIdAsync(id));
        Assert.Null(await store.GetCandidateByIdAsync(first.Id));
        await store.UpsertVectorAsync(vector); // Simulate a late write after deletion.
        Assert.Equal(0L, await PhysicalVectorCountAsync(host));

        Assert.DoesNotContain(attached.BackfillEvents, evt => evt.EventType == "memorySaved");
        Assert.True(queued.LiveEvents.TryRead(out var remaining));
        Assert.Equal("unrelated", remaining.EventType);
        Assert.False(queued.LiveEvents.TryRead(out _));
        using var crossClient = bus.Subscribe(first.Session, new(bus.Epoch, 0), other);
        Assert.Single(crossClient.BackfillEvents, evt => evt.EventType == "memorySaved");

        // An old enumerator may already have captured the event. Sending and late publication both recheck.
        Assert.True(await service.SendNoticeAsync(actor, held, () => Task.FromResult(true), _ => throw new InvalidOperationException("deleted frame"), default));
        await service.PublishNoticeAsync(actor, first.Session, "memorySaved", held.MemoryReference!, default);
        Assert.False(queued.LiveEvents.TryRead(out _));
        foreach (var (session, _) in new[] { first, second, third })
        {
            var replay = await host.ReadSseUntilAsync(token, session, "0", frame => frame.EventType == "turn.completed");
            Assert.DoesNotContain(replay, frame => frame.EventType == "memorySaved");
        }
    }

    // R-7 §3. A plan from an earlier read cannot drop a later edit or restore part of a batch.
    [Fact]
    public async Task WorkerRestoreCannotOverwriteAnEditOrLoseAnArchivedSource()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var (_, first) = await SaveAsync(host, token);
        var (_, second) = await SaveAsync(host, token);
        var batch = await MergeAsync(host, token);
        var store = host.Store.UnifiedMemories;
        var source = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(first));
        var product = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(source.SupersededBy!));
        var plan = new ConsolidationRestoreCommit(batch, product.MemoryId, product.UpdatedAtUtc,
            [first, second], DateTimeOffset.UtcNow);
        using var response = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{product.MemoryId}", token, new { pinned = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var edited = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(product.MemoryId));
        Assert.True(edited.Pinned);
        Assert.False(await store.CommitConsolidationRestoresAsync([plan]));
        Assert.Equal(edited, await store.GetMemoryByIdAsync(product.MemoryId));
        Assert.Equal(source, await store.GetMemoryByIdAsync(first));

        // Even a fresh product version cannot authorize a partial restore.
        Assert.True(await store.DeleteMemoryPermanentlyAsync(second));
        Assert.False(await store.CommitConsolidationRestoresAsync(
            [plan with { ExpectedMergedUpdatedAtUtc = edited.UpdatedAtUtc }]));
        Assert.Equal(edited, await store.GetMemoryByIdAsync(product.MemoryId));
        Assert.Equal(source, await store.GetMemoryByIdAsync(first));
        Assert.Null(await store.GetMemoryByIdAsync(second));
    }

    // R-7 §1. Metadata edits keep the content digest, so the commit must also compare the source version.
    [Fact]
    public async Task WorkerMergeRejectsASourceWhoseSensitivityChangedAfterPlanning()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var (_, first) = await SaveAsync(host, token);
        var (_, second) = await SaveAsync(host, token);
        var store = host.Store.UnifiedMemories;
        var a = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(first));
        var b = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(second));
        var plan = new ConsolidationBatchCommit("batch-stale", a with { MemoryId = "merged-stale" }, [first, second], DateTimeOffset.UtcNow,
            [new(first, a.ContentSha256) { Original = a }, new(second, b.ContentSha256) { Original = b }]);
        var raised = Assert.IsType<MemoryRecord>(await store.UpdateMemoryAsync(
            b with { SensitivityLevel = SensitivityLevel.Secret, UpdatedAtUtc = b.UpdatedAtUtc.AddMilliseconds(1) }));
        Assert.Equal(b.ContentSha256, raised.ContentSha256);
        Assert.False(await store.CommitConsolidationBatchesAsync([plan]));
        Assert.Null(await store.GetMemoryByIdAsync("merged-stale"));
        Assert.Equal(a, await store.GetMemoryByIdAsync(first));
        Assert.Equal(raised, await store.GetMemoryByIdAsync(second));
        // The same plan commits once it is rebuilt from the live version.
        Assert.True(await store.CommitConsolidationBatchesAsync([plan with { ExpectedSources =
            [plan.ExpectedSources![0], new(second, raised.ContentSha256) { Original = raised }] }]));
    }

    [Fact]
    public async Task ArchivedRows_AreImmutableAtHttpAndStorageBoundaries_AndRestoreOriginalValues()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var (_, id) = await SaveAsync(host, token);
        await SaveAsync(host, token);
        var store = host.Store.UnifiedMemories;
        var original = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(id));
        var batch = await MergeAsync(host, token);
        var archived = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(id));
        Assert.Equal(MemoryLifecycleStatus.ArchivedSuperseded, archived.Status);
        using var response = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{id}", token,
            new { content = "禁止写入", category = "lesson", pinned = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = await WorkerTestHost.ParseJsonAsync(response);
        Assert.Equal("MEMORY_ARCHIVED", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Null(await store.UpdateMemoryAsync(original with { Pinned = true }));
        Assert.Null(await host.Store.UpdateMemoryAsync(id, "旧调用方"));
        Assert.Equal(archived, await store.GetMemoryByIdAsync(id));
        var other = host.IssueDataToken(Owner.TenantId, "client-b", Owner.AccountId);
        using var cross = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{id}", other, new { pinned = true });
        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        using var restore = await host.SendAsync(HttpMethod.Post, $"/v1/memories/archive/{batch}/restore", token, new { });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var restored = Assert.IsType<MemoryRecord>(await store.GetMemoryByIdAsync(id));
        Assert.Equal(MemoryLifecycleStatus.Active, restored.Status);
        Assert.Equal(original.ContentSha256, restored.ContentSha256);
        Assert.Equal(original.Content, restored.Content);
        Assert.Equal(original.Category, restored.Category);
        Assert.Equal(original.Pinned, restored.Pinned);
    }

    [Fact]
    public async Task QueuedNoticeRechecksAccessAfterWaitingAndCannotSubstituteEditedText()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var account = await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var actor = new AuthenticatedDataPrincipal(new WorkerPrincipal(Owner.TenantId, Owner.ClientAppId, Owner.AccountId, 1), account);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var (session, id) = await SaveAsync(host, token);
        var bus = host.Services.GetRequiredService<WorkerEventBus>();
        var service = host.Services.GetRequiredService<WorkerMemoryService>();
        var sessions = host.Services.GetRequiredService<WorkerSessionService>();
        Task<bool> MayRead() => sessions.MayReadAsync(actor, session);
        static Task<bool> NoWrite(string _) => throw new InvalidOperationException("stale notice");
        using var attached = bus.Subscribe(session, new(bus.Epoch, 0), Owner);
        var old = Assert.Single(attached.BackfillEvents, e => e.EventType == "memorySaved");
        using var change = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{id}", token,
            new { content = "合成编辑 M285" });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.True(await service.SendNoticeAsync(actor, old, MayRead, NoWrite, default));

        var second = await SaveAsync(host, token);
        using var waiting = bus.Subscribe(second.Session, new(bus.Epoch, 0), Owner);
        var notice = Assert.Single(waiting.BackfillEvents, e => e.EventType == "memorySaved");
        Task<bool> sending;
        using (await bus.EnterMemoryAsync(Owner, default))
        {
            sending = service.SendNoticeAsync(actor, notice, () => sessions.MayReadAsync(actor, second.Session), NoWrite, default);
            Assert.False(sending.IsCompleted);
            var admin = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin", Owner.TenantId);
            var path = $"/admin/v1/tenants/{Owner.TenantId}/accounts/{Owner.AccountId}/";
            using var suspend = await host.SendAsync(HttpMethod.Post, path + "suspend", admin, new { }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
            using var restore = await host.SendAsync(HttpMethod.Post, path + "restore", admin, new { }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        }
        Assert.False(await sending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SlowWriteDoesNotBlockDeletion_AndPendingProposalsVanishEvenAfterBufferEviction()
    {
        await using var host = await WorkerTestHost.StartAsync(maxBufferedEventsPerSession: 2);
        var account = await host.SeedAccountAsync(Owner.TenantId, Owner.AccountId);
        var actor = new AuthenticatedDataPrincipal(new WorkerPrincipal(Owner.TenantId, Owner.ClientAppId, Owner.AccountId, 1), account);
        var token = host.IssueDataToken(Owner.TenantId, Owner.ClientAppId, Owner.AccountId);
        var session = await host.CreateSessionAsync(token);
        var bus = host.Services.GetRequiredService<WorkerEventBus>();
        var service = host.Services.GetRequiredService<WorkerMemoryService>();
        var pending = new MemoryCandidateRecord("cand-285", Owner.TenantId, Owner.ClientAppId, Owner.AccountId,
            MemoryScopeKind.Global, "", MemoryCategory.Context, Marker, "测试", MemorySourceOriginKind.UserMultiTurn,
            session, null, SensitivityLevel.Public, "UTC", null, host.Clock.GetUtcNow());
        await host.Store.UnifiedMemories.CreateCandidateAsync(pending);
        using var live = bus.Subscribe(session, new(bus.Epoch, bus.GetCurrentHeadSeq(session)), Owner);
        var notice = bus.PublishMemory(session, "memoryProposed", Owner, new(pending.CandidateId, pending.ProposedAtUtc));
        using var backfill = bus.Subscribe(session, new(bus.Epoch, notice.EventSeq - 1), Owner);
        for (var i = 0; i < 4; i++) bus.Publish(session, "unrelated", "{}");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = service.SendNoticeAsync(actor, notice, () => Task.FromResult(true), json =>
        {
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(Marker, doc.RootElement.GetProperty("content").GetString());
            started.SetResult();
            return slow.Task;
        }, default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var result = await service.IgnoreCandidateAsync(actor, pending.CandidateId).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(result.Succeeded);
            Assert.Empty(backfill.BackfillEvents);
            for (var i = 0; i < 4; i++)
                Assert.True(live.LiveEvents.TryRead(out var evt) && evt.EventType == "unrelated");
            Assert.False(live.LiveEvents.TryRead(out _));
            Assert.True(await service.SendNoticeAsync(actor, notice, () => Task.FromResult(true), _ => throw new InvalidOperationException("late frame"), default));
        }
        finally
        {
            slow.TrySetResult(true);
        }
        Assert.True(await sending);
    }
}
