using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.DurableTasks;
using Longe.Storage;
using Longe.Storage.Json;
using static Longe.TestSupport.Eventually;

namespace Longe.PluginExtensions.Tests;

/// <summary>
/// durable-tasks 记录解码缓存（性能发现 sfind-6bcf955a / sfind-8a4b70de）：每次仍权威读取每条记录，
/// 只在原文未变时复用解码结果；跨进程改写、删除与同键重建立即可见。
/// </summary>
public partial class DurableTasksTests
{
    private const string TaskKeyPrefix = "domain:durable-tasks/";

    [Fact]
    public async Task Idle_scans_still_read_every_record_and_match_direct_reads()
    {
        using var temp = new TempDir();
        ReadCountingBackend? counting = null;
        await using var host = await MountAsync(temp, pollMs: 40,
            wrapBackend: inner => counting = new ReadCountingBackend(inner));
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var ids = new List<string>();
        for (var i = 0; i < 24; i++)
        {
            ids.Add((await host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
                Producer = "test",
            })).Id);
        }

        foreach (var id in ids)
        {
            await WaitTerminalAsync(host, id);
        }

        // 缓存只复用解码结果：每轮扫描、每次列表/终态查询仍逐条权威读取（I/O 与直读相同）。
        var readsBefore = counting!.TaskReads;
        var listsBefore = counting.Lists;
        await EventuallyAsync(() => counting.Lists >= listsBefore + 4, "two idle scheduler scans");
        Assert.True(counting.TaskReads - readsBefore >= ids.Count,
            $"idle scans must still read every record; reads={counting.TaskReads - readsBefore}");

        readsBefore = counting.TaskReads;
        var listed = await host.Tasks.ListAsync(new DurableTaskFilter { Kind = "counter" });
        var outcomes = await host.Tasks.OutcomesAsync(new DurableTaskFilter { Kind = "counter" });
        Assert.True(counting.TaskReads - readsBefore >= 2 * ids.Count);
        Assert.Equal(ids.Order(StringComparer.Ordinal), listed.Select(task => task.Id));
        Assert.Equal(ids.Order(StringComparer.Ordinal), outcomes.Select(view => view.Id));
        foreach (var task in listed)
        {
            var fresh = await host.Tasks.GetAsync(task.Id);
            Assert.Equal(JsonSerializer.Serialize(fresh), JsonSerializer.Serialize(task));
        }
    }

    [Fact]
    public async Task Non_terminal_records_are_reread_every_scan()
    {
        using var temp = new TempDir();
        ReadCountingBackend? counting = null;
        await using var host = await MountAsync(temp, pollMs: 40,
            wrapBackend: inner => counting = new ReadCountingBackend(inner));
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1, hold = true }),
            Producer = "test",
        });
        await SpinAsync(async () => (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Running);
        var readsBefore = counting!.ReadsOf(created.Id);
        var listsBefore = counting.Lists;
        await EventuallyAsync(() => counting.Lists >= listsBefore + 10, "five scheduler scans");
        Assert.True(counting.ReadsOf(created.Id) - readsBefore >= 4,
            $"running record must be reread per scan; reads={counting.ReadsOf(created.Id) - readsBefore}");
        await host.Tasks.AbortAsync(created.Id);
        Assert.Equal(DurableTaskOutcome.Cancelled, (await WaitTerminalAsync(host, created.Id)).Outcome);
    }

    [Theory]
    [InlineData("rewrite")]
    [InlineData("delete")]
    [InlineData("recreate")]
    public async Task Cross_process_changes_to_cached_records_are_visible_immediately(string mode)
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-shared");
        await using var host = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var kept = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
            Producer = "test",
        });
        await WaitTerminalAsync(host, kept.Id);
        await WarmCacheAsync(host);

        // 另一进程等价写者：同目录独立 backend 实例，不经本宿主 hub。
        await using var external = new JsonStorageBackend(new JsonStorageOptions { Directory = storage });
        var key = TaskKeyPrefix + kept.Id;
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
            default:
                await external.DeleteAsync(key);
                await external.WriteAsync(key, rewritten, new StorageExpectation(null));
                break;
        }

        var listed = await host.Tasks.ListAsync(new DurableTaskFilter());
        var outcomes = await host.Tasks.OutcomesAsync(new DurableTaskFilter());
        if (mode == "delete")
        {
            Assert.Empty(listed);
            Assert.Empty(outcomes);
        }
        else
        {
            Assert.True(listed.Single().Output!.Value.GetProperty("rewritten").GetBoolean());
            Assert.True(outcomes.Single().Output!.Value.GetProperty("rewritten").GetBoolean());
        }
    }

    [Theory]
    [InlineData("taskId")]
    [InlineData("requestId")]
    public async Task Same_key_recreated_by_another_host_is_visible_and_scheduled_immediately(string path)
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-shared");
        await using var host = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        DurableTaskCreateOptions Options(int steps) => new()
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps }),
            Producer = "test",
            TaskId = path == "taskId" ? "reused-task" : null,
            RequestId = path == "requestId" ? "reused-request" : null,
        };
        var first = await host.Tasks.CreateAsync(Options(1));
        await WaitTerminalAsync(host, first.Id);
        await WarmCacheAsync(host);

        // 另一进程（同 home → 被动宿主、独立 hub）按同键重建：等价于 GC 后显式 TaskId 复用 /
        // tombstone 过期后的 requestId 重建。
        await using var other = new JsonStorageBackend(new JsonStorageOptions { Directory = storage });
        await other.DeleteAsync(TaskKeyPrefix + first.Id);
        await using var passive = await MountAsync(temp, pollMs: 40, sharedStorage: storage);
        await passive.Registry.RegisterAsync(passive.Context, new CounterDefinition());
        Assert.False(passive.Scheduler.IsPrimary);
        var second = await passive.Tasks.CreateAsync(Options(1));
        Assert.Equal(first.Id, second.Id);

        var listed = Assert.Single(await host.Tasks.ListAsync(new DurableTaskFilter()));
        Assert.Equal(second.CreatedAt, listed.CreatedAt);
        var settled = await WaitTerminalAsync(host, second.Id);
        Assert.Equal(second.CreatedAt, settled.CreatedAt);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
    }

    private static async Task WarmCacheAsync(Host host)
    {
        // 两次全量枚举：第一次回填解码结果，第二次命中。
        await host.Tasks.ListAsync(new DurableTaskFilter());
        await host.Tasks.ListAsync(new DurableTaskFilter());
    }

    [Fact]
    public async Task Disabled_cache_reads_every_record_per_list()
    {
        using var temp = new TempDir();
        ReadCountingBackend? counting = null;
        await using var host = await MountAsync(temp, pollMs: 40, recordCache: false,
            wrapBackend: inner => counting = new ReadCountingBackend(inner));
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
            Producer = "test",
        });
        await WaitTerminalAsync(host, created.Id);
        var before = counting!.ReadsOf(created.Id);
        await host.Tasks.ListAsync(new DurableTaskFilter());
        Assert.True(counting.ReadsOf(created.Id) > before);
    }

    [Fact]
    public async Task Wait_returns_on_settle_without_waiting_for_the_fallback_poll()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 40);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1, hold = true }),
            Producer = "test",
        });
        await SpinAsync(async () => (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Running);
        var waiting = host.Tasks.WaitAsync(created.Id, TimeSpan.FromSeconds(30)).AsTask();
        Assert.False(waiting.IsCompleted);
        await host.Tasks.AbortAsync(created.Id, "stop");
        var settled = await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DurableTaskStateKind.Terminal, settled.State);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
    }

    private sealed class ReadCountingBackend(IStorageBackend inner) : IStorageBackend
    {
        private readonly Dictionary<string, int> _reads = new(StringComparer.Ordinal);
        private int _taskReads;
        private int _lists;

        public int TaskReads => Volatile.Read(ref _taskReads);

        public int Lists => Volatile.Read(ref _lists);

        public string Medium => inner.Medium;

        public int ReadsOf(string id)
        {
            lock (_reads)
            {
                return _reads.GetValueOrDefault(TaskKeyPrefix + id);
            }
        }

        public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
        {
            if (key.StartsWith(TaskKeyPrefix, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _taskReads);
                lock (_reads)
                {
                    _reads[key] = _reads.GetValueOrDefault(key) + 1;
                }
            }

            return inner.ReadAsync(key, cancellation);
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

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
