using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Storage;

namespace Longe.Storage.Tests;

/// <summary>进程内 backend 假件：用于验证 hub 语义（顺序、错误、CAS）。</summary>
internal class MemoryBackend : IStorageBackend
{
    private readonly Dictionary<string, StorageEnvelope> _records = new(StringComparer.Ordinal);
    private int _revision;

    public List<string> Operations { get; } = [];

    public string Medium => "memory";

    public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
    {
        return ValueTask.FromResult(_records.TryGetValue(key, out var envelope) ? envelope : null);
    }

    public virtual ValueTask<StorageEnvelope> WriteAsync(
        string key,
        StorageEnvelope envelope,
        StorageExpectation? expectation,
        CancellationToken cancellation = default)
    {
        if (expectation is not null)
        {
            if (expectation.Etag is null)
            {
                if (_records.ContainsKey(key))
                {
                    throw new StorageException(StorageErrorCodes.Conflict, $"record '{key}' already exists");
                }
            }
            else if (!_records.TryGetValue(key, out var current)
                || !string.Equals(current.Etag, expectation.Etag, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorCodes.Conflict, $"record '{key}' etag mismatch");
            }
        }

        var stored = envelope with { Etag = $"rev-{++_revision}" };
        _records[key] = stored;
        Operations.Add($"write:{key}");
        return ValueTask.FromResult(stored);
    }

    public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
    {
        _records.Remove(key);
        Operations.Add($"delete:{key}");
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
    {
        return ValueTask.FromResult<IReadOnlyList<string>>(_records.Keys.ToArray());
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed record SampleState(string Name, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SampleState))]
internal sealed partial class SampleJsonContext : JsonSerializerContext;

public class StorageHubTests : IDisposable
{
    private readonly MemoryBackend _backend = new();
    private readonly StorageHub _hub = new();

    public void Dispose() => _hub.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private StorageDomain<SampleState> DeclareDomain()
        => _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));

    [Fact]
    public void Duplicate_backend_names_fail_loud()
    {
        _hub.RegisterBackend("main", _backend);
        var failure = Assert.Throws<StorageException>(() => _hub.RegisterBackend("main", new MemoryBackend()));
        Assert.Equal(StorageErrorCodes.DuplicateBackend, failure.Code);
    }

    [Fact]
    public void Duplicate_domain_with_different_type_or_version_fails()
    {
        _hub.RegisterBackend("main", _backend);
        var first = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));
        var same = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));
        Assert.Same(first, same);

        var versionFailure = Assert.Throws<StorageException>(() =>
            _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 2)));
        Assert.Equal(StorageErrorCodes.DuplicateDomain, versionFailure.Code);
    }

    [Fact]
    public void Unknown_backend_routes_fail()
    {
        var backendFailure = Assert.Throws<StorageException>(() => _hub.KeyValue("ghost"));
        Assert.Equal(StorageErrorCodes.UnknownRoute, backendFailure.Code);

        var domainFailure = Assert.Throws<StorageException>(() =>
            _hub.Domain("sample", new StorageDomainOptions<SampleState>("ghost", SampleJsonContext.Default.SampleState, 1)));
        Assert.Equal(StorageErrorCodes.UnknownRoute, domainFailure.Code);
    }

    [Fact]
    public async Task Put_is_durable_before_memory_and_change_notification()
    {
        _hub.RegisterBackend("main", _backend);
        var domain = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));
        var observed = new List<string>();
        _hub.Changes.Subscribe(change =>
        {
            observed.Add($"{change.Kind}:{change.Domain}:{change.Key}");
            return ValueTask.CompletedTask;
        });

        await domain.PutAsync(new SampleState("alpha", 3));

        // durable 写发生在内存镜像与通知之前。
        Assert.Equal(["write:domain:sample"], _backend.Operations);
        Assert.Equal("alpha", (await domain.ReadAsync())?.Name);
        Assert.Equal(["Put:sample:domain:sample"], observed);
    }

    [Fact]
    public async Task Prefix_record_listing_matches_full_listing_with_and_without_backend_capability()
    {
        var prefixBackend = new PrefixMemoryBackend();
        await using var prefixHub = new StorageHub();
        prefixHub.RegisterBackend("main", prefixBackend);
        _hub.RegisterBackend("main", _backend);
        foreach (var hub in new IStorageHub[] { _hub, prefixHub })
        {
            var domain = hub.Domain("sample", new StorageDomainOptions<SampleState>(
                "main", SampleJsonContext.Default.SampleState, 1, kind: StorageDomainKind.AuthoritativeRecords));
            var other = hub.Domain("sample2", new StorageDomainOptions<SampleState>(
                "main", SampleJsonContext.Default.SampleState, 1, kind: StorageDomainKind.AuthoritativeRecords));
            foreach (var key in new[] { "s1:2", "s1:1", "s10:1", "s2:1" })
            {
                await domain.PutRecordAsync(key, new SampleState(key, 1));
                await other.PutRecordAsync(key, new SampleState(key, 1));
            }

            Assert.Equal(["s1:1", "s1:2"], await domain.ListRecordKeysByPrefixAsync("s1:"));
            Assert.Equal(["s10:1", "s1:1", "s1:2"], await domain.ListRecordKeysByPrefixAsync("s1"));
            Assert.Empty(await domain.ListRecordKeysByPrefixAsync("s3"));
            await Assert.ThrowsAsync<ArgumentException>(() => domain.ListRecordKeysByPrefixAsync("s/").AsTask());
        }

        Assert.Equal(0, prefixBackend.FullLists);
    }

    private sealed class PrefixMemoryBackend : MemoryBackend, IStorageBackend, IStoragePrefixListing
    {
        public int FullLists { get; private set; }

        public new ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
        {
            FullLists++;
            return base.ListAsync(cancellation);
        }

        public async ValueTask<IReadOnlyList<string>> ListByPrefixAsync(string prefix, CancellationToken cancellation = default)
            => (await base.ListAsync(cancellation)).Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public async Task Format_mismatch_between_medium_and_domain_fails_read()
    {
        _hub.RegisterBackend("main", _backend);
        var domain = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));

        // 介质上被外部写成版本 2。
        var payload = JsonSerializer.SerializeToElement(new SampleState("beta", 1));
        await _backend.WriteAsync("domain:sample", new StorageEnvelope(2, payload, string.Empty), null);

        var failure = await Assert.ThrowsAsync<StorageException>(() => domain.ReadAsync().AsTask());
        Assert.Equal(StorageErrorCodes.FormatMismatch, failure.Code);
    }

    [Fact]
    public async Task Corrupt_payload_that_codec_rejects_fails_decode()
    {
        _hub.RegisterBackend("main", _backend);
        var domain = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));
        var payload = JsonSerializer.SerializeToElement(new { wrong = "shape" });
        await _backend.WriteAsync("domain:sample", new StorageEnvelope(1, payload, string.Empty), null);

        var failure = await Assert.ThrowsAsync<StorageException>(() => domain.ReadAsync().AsTask());
        Assert.Equal(StorageErrorCodes.DecodeFailure, failure.Code);
    }

    [Fact]
    public async Task KeyValue_facet_round_trips_and_cas_conflicts()
    {
        _hub.RegisterBackend("main", _backend);
        var kv = _hub.KeyValue("main");

        Assert.Null(await kv.GetAsync("missing"));
        var etag = await kv.PutAsync("theme", JsonSerializer.SerializeToElement("dark"));
        var dark = await kv.GetAsync("theme");
        Assert.Equal("dark", dark!.Value.GetString());

        var conflict = await Assert.ThrowsAsync<StorageException>(() =>
            kv.PutAsync("theme", JsonSerializer.SerializeToElement("light"), expectedEtag: string.Empty).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        var createConflict = await Assert.ThrowsAsync<StorageException>(() =>
            kv.PutAsync("theme", JsonSerializer.SerializeToElement("light"), expectedEtag: "rev-999").AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, createConflict.Code);

        await kv.PutAsync("theme", JsonSerializer.SerializeToElement("light"), expectedEtag: etag);
        var light = await kv.GetAsync("theme");
        Assert.Equal("light", light!.Value.GetString());

        Assert.True(await kv.DeleteAsync("theme"));
        Assert.False(await kv.DeleteAsync("theme"));
        Assert.Null(await kv.GetAsync("theme"));
    }

    [Fact]
    public async Task Backend_removal_reclaims_and_unroutes()
    {
        var registration = _hub.RegisterBackend("main", _backend);
        var kv = _hub.KeyValue("main");
        await kv.PutAsync("k", JsonSerializer.SerializeToElement(1));
        await registration.DisposeAsync();

        Assert.Empty(_hub.BackendNames);
        Assert.Throws<StorageException>(() => _hub.KeyValue("main"));
    }

    [Fact]
    public async Task Hub_disposal_disposes_backends_and_rejects_later_use()
    {
        var first = new MemoryBackend();
        var second = new MemoryBackend();
        _hub.RegisterBackend("first", first);
        _hub.RegisterBackend("second", second);
        await _hub.DisposeAsync();
        Assert.Empty(_hub.BackendNames);
        Assert.Throws<ObjectDisposedException>(() => _hub.RegisterBackend("third", new MemoryBackend()));
    }

    /// <summary>后端写落地前可挂起的 fake，用于制造确定的并发写交错。</summary>
    private sealed class SlowBackend(TimeSpan delay) : MemoryBackend
    {
        public override async ValueTask<StorageEnvelope> WriteAsync(
            string key,
            StorageEnvelope envelope,
            StorageExpectation? expectation,
            CancellationToken cancellation = default)
        {
            await Task.Delay(delay, cancellation);
            return await base.WriteAsync(key, envelope, expectation, cancellation);
        }
    }

    [Fact]
    public async Task Change_notifications_are_serialized_across_concurrent_domain_writes()
    {
        _hub.RegisterBackend("main", new SlowBackend(TimeSpan.FromMilliseconds(50)));
        var domain = _hub.Domain("sample", new StorageDomainOptions<SampleState>("main", SampleJsonContext.Default.SampleState, 1));
        var inFlight = 0;
        var maxInFlight = 0;
        _hub.Changes.Subscribe(async _ =>
        {
            maxInFlight = Math.Max(maxInFlight, Interlocked.Increment(ref inFlight));
            await Task.Delay(30);
            Interlocked.Decrement(ref inFlight);
        });

        // 两个并发写各自发布：同一 listener 在旧实现下会被两个 publish 并发重入。
        await Task.WhenAll(
            domain.PutAsync(new SampleState("a", 1)).AsTask(),
            domain.PutAsync(new SampleState("b", 2)).AsTask());
        Assert.Equal(1, maxInFlight);
    }

    [Fact]
    public async Task Change_notifications_are_serialized_across_kv_and_record_writes()
    {
        _hub.RegisterBackend("main", new SlowBackend(TimeSpan.FromMilliseconds(40)));
        var kv = _hub.KeyValue("main");
        var records = _hub.Domain("recs", new StorageDomainOptions<SampleState>(
            "main", SampleJsonContext.Default.SampleState, 1,
            kind: StorageDomainKind.AuthoritativeRecords));
        var inFlight = 0;
        var maxInFlight = 0;
        var observed = new List<string>();
        _hub.Changes.Subscribe(async change =>
        {
            maxInFlight = Math.Max(maxInFlight, Interlocked.Increment(ref inFlight));
            observed.Add(change.Key);
            await Task.Delay(25);
            Interlocked.Decrement(ref inFlight);
        });

        var value = JsonSerializer.SerializeToElement(1);
        await Task.WhenAll(
            kv.PutAsync("k", value).AsTask(),
            kv.PutAsync("j", value).AsTask(),
            records.PutRecordAsync("r", new SampleState("x", 1)).AsTask());
        Assert.Equal(1, maxInFlight);
        Assert.Equal(3, observed.Count);
    }

    /// <summary>backend dispose 时记录 probe 观察到的 domain 状态，用于断言回收顺序。</summary>
    private sealed class DisposalOrderBackend(Func<bool> domainDisposed, IList<string> order) : IStorageBackend
    {
        public string Medium => "memory";

        public int DisposeCalls { get; private set; }

        public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
            => ValueTask.FromResult<StorageEnvelope?>(null);

        public ValueTask<StorageEnvelope> WriteAsync(
            string key,
            StorageEnvelope envelope,
            StorageExpectation? expectation,
            CancellationToken cancellation = default)
            => ValueTask.FromResult(envelope);

        public ValueTask DeleteAsync(string key, CancellationToken cancellation = default) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
            => ValueTask.FromResult<IReadOnlyList<string>>([]);

        public async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            order.Add($"domain-disposed-before-backend:{domainDisposed()}");
            order.Add("backend");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Backend_removal_disposes_hub_owned_domains_before_the_backend_owner()
    {
        var order = new List<string>();
        Func<bool> domainDisposed = () => false;
        var backend = new DisposalOrderBackend(() => domainDisposed(), order);
        var registration = _hub.RegisterBackend("main", backend);
        var domain = DeclareDomain();
        domainDisposed = () => domain.IsDisposed;
        await domain.PutAsync(new SampleState("alpha", 1));

        await registration.DisposeAsync();

        // domain handle 在 backend owner 之前先回收（drain 完 write gate）。
        Assert.Equal(["domain-disposed-before-backend:True", "backend"], order);
        Assert.Equal(1, backend.DisposeCalls);
        Assert.True(domain.IsDisposed);
        Assert.Empty(_hub.BackendNames);
    }

    [Fact]
    public async Task Backend_removal_forgets_its_domains_so_remount_declares_a_fresh_handle()
    {
        var backend = new MemoryBackend();
        var registration = _hub.RegisterBackend("main", backend);
        var domain = DeclareDomain();
        await domain.PutAsync(new SampleState("alpha", 1));
        await registration.DisposeAsync();
        Assert.True(domain.IsDisposed);

        // backend 重注册后 remount：同 domain 名必须拿到全新 handle，而不是已 dispose 的 memoized 旧值。
        _hub.RegisterBackend("main", new MemoryBackend());
        var remounted = DeclareDomain();
        Assert.NotSame(domain, remounted);
        await remounted.PutAsync(new SampleState("beta", 2));
        Assert.Equal("beta", (await remounted.ReadAsync())?.Name);
    }

    [Fact]
    public async Task Hub_disposal_disposes_domains_before_backend_owners_and_is_idempotent()
    {
        var order = new List<string>();
        Func<bool> domainDisposed = () => false;
        var backend = new DisposalOrderBackend(() => domainDisposed(), order);
        _hub.RegisterBackend("main", backend);
        var domain = DeclareDomain();
        domainDisposed = () => domain.IsDisposed;

        await _hub.DisposeAsync();
        await _hub.DisposeAsync();

        Assert.Equal(["domain-disposed-before-backend:True", "backend"], order);
        Assert.Equal(1, backend.DisposeCalls);
        Assert.True(domain.IsDisposed);
        Assert.Empty(_hub.BackendNames);
    }

    [Fact]
    public async Task Directly_disposed_domain_handle_unpoisons_the_memoized_declaration()
    {
        _hub.RegisterBackend("main", _backend);
        var domain = DeclareDomain();
        await domain.DisposeAsync();

        // 消费者绕过 hub 直接 dispose：同 domain 名的后续声明仍拿到全新可用 handle。
        var redeclared = DeclareDomain();
        Assert.NotSame(domain, redeclared);
        await redeclared.PutAsync(new SampleState("gamma", 5));
        Assert.Equal("gamma", (await redeclared.ReadAsync())?.Name);
    }
}
