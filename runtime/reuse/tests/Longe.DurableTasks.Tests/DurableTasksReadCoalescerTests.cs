using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.DurableTasks;
using Longe.Storage;
using Longe.Storage.Json;
using LongePlugins.DurableTasks;

namespace Longe.PluginExtensions.Tests;

/// <summary>
/// 扫描读合并（sfind-6bcf955a / sfind-8a4b70de 剩余 I/O）：调用方只加入在其到达之后才开始的轮次；
/// 取消、失败、释放各自按原调用契约结束，不丢请求。
/// </summary>
public sealed class DurableTasksReadCoalescerTests
{
    private sealed class ScriptedReads
    {
        private readonly ConcurrentQueue<(string Key, CancellationToken Token, TaskCompletionSource<string> Result)> _started = new();
        private readonly SemaphoreSlim _signal = new(0);

        public ValueTask<string> ReadAsync(string key, CancellationToken token)
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _started.Enqueue((key, token, result));
            _signal.Release();
            return new ValueTask<string>(result.Task);
        }

        public async Task<(string Key, CancellationToken Token, TaskCompletionSource<string> Result)> NextAsync()
        {
            Assert.True(await _signal.WaitAsync(TimeSpan.FromSeconds(10)), "expected a read round to start");
            Assert.True(_started.TryDequeue(out var started));
            return started;
        }

        public async Task AssertNoneStartedAsync()
        {
            Assert.False(await _signal.WaitAsync(TimeSpan.FromMilliseconds(100)), "no further read round may start");
        }
    }

    [Fact]
    public async Task Arrivals_during_a_round_join_the_next_round_never_the_running_one()
    {
        var reads = new ScriptedReads();
        await using var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        var a = coalescer.ReadAsync("k");
        var r1 = await reads.NextAsync();
        var b = coalescer.ReadAsync("k");
        var c = coalescer.ReadAsync("k");
        await reads.AssertNoneStartedAsync();

        r1.Result.SetResult("v1");
        Assert.Equal("v1", await a);
        var r2 = await reads.NextAsync();
        Assert.False(b.IsCompleted);
        r2.Result.SetResult("v2");
        Assert.Equal("v2", await b);
        Assert.Equal("v2", await c);
        Assert.Equal(2, coalescer.Rounds);
        await reads.AssertNoneStartedAsync();
        Assert.Equal(0, coalescer.ActiveKeys);
    }

    [Fact]
    public async Task Distinct_keys_never_share_a_round()
    {
        var reads = new ScriptedReads();
        await using var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        var a = coalescer.ReadAsync("a");
        var b = coalescer.ReadAsync("b");
        var first = await reads.NextAsync();
        var second = await reads.NextAsync();
        Assert.Equal(new[] { "a", "b" }, new[] { first.Key, second.Key }.Order());
        first.Result.SetResult(first.Key);
        second.Result.SetResult(second.Key);
        Assert.Equal("a", await a);
        Assert.Equal("b", await b);
    }

    [Fact]
    public async Task Failure_reaches_every_caller_of_that_round_and_no_other()
    {
        var reads = new ScriptedReads();
        await using var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        var a = coalescer.ReadAsync("k");
        var r1 = await reads.NextAsync();
        var b = coalescer.ReadAsync("k");
        var c = coalescer.ReadAsync("k");
        r1.Result.SetResult("v1");
        Assert.Equal("v1", await a);

        var r2 = await reads.NextAsync();
        var failure = new StorageException(StorageErrorCodes.CorruptMedium, "injected");
        r2.Result.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<StorageException>(() => b));
        Assert.Same(failure, await Assert.ThrowsAsync<StorageException>(() => c));

        var d = coalescer.ReadAsync("k");
        var r3 = await reads.NextAsync();
        r3.Result.SetResult("v3");
        Assert.Equal("v3", await d);
    }

    [Fact]
    public async Task Caller_cancellation_ends_only_its_own_wait()
    {
        var reads = new ScriptedReads();
        await using var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        using var cancelA = new CancellationTokenSource();
        using var cancelB = new CancellationTokenSource();
        var a = coalescer.ReadAsync("k", cancelA.Token);
        var r1 = await reads.NextAsync();
        Assert.False(r1.Token.CanBeCanceled);
        var b = coalescer.ReadAsync("k", cancelB.Token);
        var c = coalescer.ReadAsync("k");

        cancelA.Cancel();
        cancelB.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);

        r1.Result.SetResult("v1");
        var r2 = await reads.NextAsync();
        Assert.False(r2.Token.CanBeCanceled);
        r2.Result.SetResult("v2");
        Assert.Equal("v2", await c);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coalescer.ReadAsync("k", cancelled.Token));
    }

    [Fact]
    public async Task Dispose_stops_accepting_and_waits_for_running_and_queued_rounds()
    {
        var reads = new ScriptedReads();
        var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        var a = coalescer.ReadAsync("k");
        var r1 = await reads.NextAsync();
        var b = coalescer.ReadAsync("k");
        var disposing = coalescer.DisposeAsync().AsTask();
        Assert.False(disposing.IsCompleted);

        Assert.Throws<ObjectDisposedException>(() => { _ = coalescer.ReadAsync("k"); });

        r1.Result.SetResult("v1");
        Assert.Equal("v1", await a);
        var r2 = await reads.NextAsync();
        await Task.Delay(50);
        Assert.False(disposing.IsCompleted);
        r2.Result.SetResult("v2");
        Assert.Equal("v2", await b);
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, coalescer.ActiveKeys);
        await coalescer.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_waits_for_rounds_whose_callers_all_cancelled()
    {
        var reads = new ScriptedReads();
        var coalescer = new ReadCoalescer<string>(reads.ReadAsync);
        using var cancel = new CancellationTokenSource();
        var a = coalescer.ReadAsync("k", cancel.Token);
        var r1 = await reads.NextAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);

        var disposing = coalescer.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(disposing.IsCompleted);
        r1.Result.SetException(new ObjectDisposedException("late"));
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
    }
}

public partial class DurableTasksTests
{
    [Theory]
    [InlineData("rewrite")]
    [InlineData("delete")]
    [InlineData("recreate")]
    [InlineData("error")]
    public async Task List_arriving_during_a_scan_joins_the_next_round_and_sees_prior_writes(string mode)
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-shared");
        await using var host = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
            Producer = "test",
        });
        await WaitTerminalAsync(host, created.Id);

        // recordCache: false —— 只验证合并本身保持权威读取的可见性，不叠加解码复用。
        GatedReadBackend? gated = null;
        await using var passive = await MountAsync(temp, pollMs: 40, sharedStorage: storage, recordCache: false,
            wrapBackend: inner => gated = new GatedReadBackend(inner));
        Assert.False(passive.Scheduler.IsPrimary);
        var key = TaskKeyPrefix + created.Id;
        var entered = gated!.Arm(key);
        var first = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();
        await entered.WaitAsync(TimeSpan.FromSeconds(10));

        // 第一轮已读到旧记录并阻塞；此时同进程内另一个独立 backend 实例（不经本宿主 hub，模拟另一进程写者）写入，
        // 随后到达的列表请求必须进入之后才开始的一轮。
        await using (var external = new JsonStorageBackend(new JsonStorageOptions { Directory = storage }))
        {
            var envelope = (await external.ReadAsync(key))!;
            var payload = JsonNode.Parse(envelope.Payload.GetRawText())!.AsObject();
            payload["output"] = new JsonObject { ["rewritten"] = true };
            var rewritten = new StorageEnvelope(envelope.Version, JsonSerializer.SerializeToElement(payload), string.Empty);
            switch (mode)
            {
                case "rewrite":
                    await external.WriteAsync(key, rewritten, new StorageExpectation(envelope.Etag));
                    break;
                case "delete":
                    await external.DeleteAsync(key);
                    break;
                case "recreate":
                    await external.DeleteAsync(key);
                    await external.WriteAsync(key, rewritten, new StorageExpectation(null));
                    break;
            }
        }

        var second = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();
        Assert.False(second.IsCompleted);
        gated.Release(mode == "error" ? new StorageException(StorageErrorCodes.CorruptMedium, "injected") : null);

        if (mode == "error")
        {
            await Assert.ThrowsAsync<StorageException>(() => first);
        }
        else
        {
            var old = Assert.Single(await first);
            Assert.False(old.Output is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("rewritten", out _));
        }

        var listed = await second;
        switch (mode)
        {
            case "delete":
                Assert.Empty(listed);
                break;
            case "error":
                Assert.Equal(created.Id, Assert.Single(listed).Id);
                break;
            default:
                Assert.True(Assert.Single(listed).Output!.Value.GetProperty("rewritten").GetBoolean());
                break;
        }
    }

    [Fact]
    public async Task Host_teardown_waits_for_orphaned_and_queued_scan_rounds_before_releasing_storage()
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-shared");
        await using var host = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
            Producer = "test",
        });
        await WaitTerminalAsync(host, created.Id);

        GatedReadBackend? gated = null;
        var passive = await MountAsync(temp, pollMs: 40, sharedStorage: storage, recordCache: false,
            wrapBackend: inner => gated = new GatedReadBackend(inner));
        var disposed = false;
        try
        {
            Assert.False(passive.Scheduler.IsPrimary);
            var entered = gated!.Arm(TaskKeyPrefix + created.Id);
            using var cancel = new CancellationTokenSource();
            var orphaned = passive.Tasks.ListAsync(new DurableTaskFilter(), cancel.Token).AsTask();
            await entered.WaitAsync(TimeSpan.FromSeconds(10));
            var queued = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();

            // 唯一调用方取消后，第一轮仍在 backend 上读取；宿主拆卸必须等它与排队轮次结束才释放 domain/backend。
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orphaned);
            var teardown = passive.DisposeAsync().AsTask();
            disposed = true;
            await Task.Delay(200);
            Assert.False(teardown.IsCompleted);
            Assert.False(gated.Disposed);

            gated.Release(null);
            Assert.Equal(created.Id, Assert.Single(await queued).Id);
            await teardown.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(gated.Disposed);
            Assert.False(gated.ReadAfterDispose);
        }
        finally
        {
            if (!disposed)
            {
                await passive.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Coalesced_callers_receive_isolated_memos()
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-shared");
        await using var host = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await host.Registry.RegisterAsync(host.Context, new MemoDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "memo",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await WaitTerminalAsync(host, created.Id);

        GatedReadBackend? gated = null;
        await using var passive = await MountAsync(temp, pollMs: 40, sharedStorage: storage, recordCache: false,
            wrapBackend: inner => gated = new GatedReadBackend(inner));
        Assert.False(passive.Scheduler.IsPrimary);
        var listsBefore = gated!.Lists;
        var entered = gated.Arm(TaskKeyPrefix + created.Id);
        var blocking = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();
        await entered.WaitAsync(TimeSpan.FromSeconds(10));

        // 两个调用方在第一轮阻塞期间到达：确定排进同一个共享的下一轮。
        var left = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();
        var right = passive.Tasks.ListAsync(new DurableTaskFilter()).AsTask();
        gated.Release(null);
        await blocking;
        var first = Assert.Single(await left).Memos!;
        var second = Assert.Single(await right).Memos!;
        // 被动宿主不扫描；每轮全量枚举恰好列键一次：阻塞轮 + 共享的下一轮 = 2。
        Assert.Equal(listsBefore + 2, gated.Lists);

        Assert.NotSame(first, second);
        Assert.IsNotType<Dictionary<string, JsonElement>>(first);
        Assert.Throws<NotSupportedException>(
            () => ((IDictionary<string, JsonElement>)first)["seen"] = JsonSerializer.SerializeToElement(new { v = 9 }));
        Assert.Equal(1, second["seen"].GetProperty("v").GetInt32());
        Assert.Equal(1, first["seen"].GetProperty("v").GetInt32());
    }

    private sealed class GatedReadBackend(IStorageBackend inner) : IStorageBackend
    {
        private string? _key;
        private volatile bool _disposed;
        private volatile bool _readAfterDispose;
        private int _lists;

        public int Lists => Volatile.Read(ref _lists);

        public bool Disposed => _disposed;

        public bool ReadAfterDispose => _readAfterDispose;
        private TaskCompletionSource? _entered;
        private TaskCompletionSource<Exception?>? _release;

        public string Medium => inner.Medium;

        public Task Arm(string key)
        {
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _key, key);
            return _entered.Task;
        }

        public void Release(Exception? failure) => _release!.TrySetResult(failure);

        public async ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
        {
            if (_disposed)
            {
                _readAfterDispose = true;
            }

            var envelope = await inner.ReadAsync(key, cancellation).ConfigureAwait(false);
            if (Volatile.Read(ref _key) is { } armed
                && string.Equals(armed, key, StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _key, null, armed) == armed)
            {
                _entered!.TrySetResult();
                if (await _release!.Task.ConfigureAwait(false) is { } failure)
                {
                    throw failure;
                }
            }

            return envelope;
        }

        public ValueTask<StorageEnvelope> WriteAsync(
            string key,
            StorageEnvelope envelope,
            StorageExpectation? expectation,
            CancellationToken cancellation = default)
            => inner.WriteAsync(key, envelope, expectation, cancellation);

        public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
            => inner.DeleteAsync(key, cancellation);

        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
        {
            Interlocked.Increment(ref _lists);
            return inner.ListAsync(cancellation);
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return inner.DisposeAsync();
        }
    }
}
