using System.Text.Json;
using Longe.Storage;

namespace Longe.Storage.Tests;

/// <summary>
/// 进程内 backend 假件 + quarantine capability：把 record 移入隔离字典，
/// 用于验证 domain 层的 policy、兼容读取与诊断语义。
/// </summary>
internal sealed class QuarantineMemoryBackend : MemoryBackend, IStorageRecordQuarantine
{
    private int _quarantineSeq;

    public Dictionary<string, StorageEnvelope> Quarantined { get; } = new(StringComparer.Ordinal);

    public bool FailQuarantine { get; set; }

    public async ValueTask<string> QuarantineRecordAsync(
        string key,
        string expectedEtag,
        CancellationToken cancellation = default)
    {
        if (FailQuarantine)
        {
            throw new IOException("synthetic quarantine failure");
        }

        var current = await ReadAsync(key, cancellation).ConfigureAwait(false)
            ?? throw new StorageException(
                StorageErrorCodes.QuarantineFailure,
                $"storage record '{key}': record is missing in the normal namespace");
        if (!string.Equals(current.Etag, expectedEtag, StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageErrorCodes.QuarantineFailure,
                $"storage record '{key}': record changed before quarantine");
        }

        await DeleteAsync(key, cancellation).ConfigureAwait(false);
        Quarantined[key] = current;
        return $"quarantine:{++_quarantineSeq}";
    }
}

public sealed class StorageDomainPolicyTests : IDisposable
{
    private readonly MemoryBackend _backend = new();
    private readonly StorageHub _hub = new();

    public void Dispose() => _hub.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private StorageDomainOptions<SampleState> Options(
        string backend = "main",
        int version = 1,
        IEnumerable<int>? compatible = null,
        InvalidRecordPolicy policy = InvalidRecordPolicy.FailLoud,
        StorageDomainKind kind = StorageDomainKind.SingleValue)
        => new(backend, SampleJsonContext.Default.SampleState, version, compatible, policy, kind);

    private void RegisterBackend()
        => _hub.RegisterBackend("main", _backend);

    private static JsonElement Payload(SampleState value)
        => JsonSerializer.SerializeToElement(value, SampleJsonContext.Default.SampleState);

    [Fact]
    public void Compatible_versions_must_be_unique_non_negative_and_below_current()
    {
        Assert.Throws<ArgumentException>(() => Options(version: -1));
        Assert.Throws<ArgumentException>(() => Options(version: -1, compatible: []));
        Assert.Throws<ArgumentException>(() => Options(version: 2, compatible: [1, 1]));
        Assert.Throws<ArgumentException>(() => Options(version: 2, compatible: [-1]));
        Assert.Throws<ArgumentException>(() => Options(version: 2, compatible: [2]));
        Assert.Throws<ArgumentException>(() => Options(version: 2, compatible: [3]));

        var options = Options(version: 3, compatible: [2, 1]);
        Assert.Equal([1, 2], options.CompatibleSet);
        Assert.Equal([1, 2, 3], options.AcceptedVersions);
        Assert.True(options.IsVersionAccepted(3));
        Assert.True(options.IsVersionAccepted(1));
        Assert.False(options.IsVersionAccepted(0));
        Assert.False(options.IsVersionAccepted(4));

        var empty = Options();
        Assert.Empty(empty.CompatibleSet);
        Assert.Equal([1], empty.AcceptedVersions);
    }

    [Fact]
    public void Caller_owned_compatible_collections_cannot_mutate_or_desync_the_authority()
    {
        // 调用方构造后继续改自己的集合：authority 必须已经防御性拷贝，归一化结果不动。
        var source = new List<int> { 1 };
        var options = Options(version: 3, compatible: source);
        source.Add(2);
        source.Add(9);
        source.Clear();

        Assert.Equal([1], options.CompatibleSet);
        Assert.Equal([1, 3], options.AcceptedVersions);
        Assert.True(options.IsVersionAccepted(3));
        Assert.True(options.IsVersionAccepted(1));
        Assert.False(options.IsVersionAccepted(2));

        // 同一 authority 的克隆不得读取到调用方集合的后续变化，也不得重新归一化。
        var clone = options with { };
        Assert.Equal(options.CompatibleSet, clone.CompatibleSet);
        Assert.Equal(options.AcceptedVersions, clone.AcceptedVersions);
        Assert.Equal(options.IsVersionAccepted(2), clone.IsVersionAccepted(2));

        // 返回的集合不允许通过通用接口被改写。
        Assert.True(((ICollection<int>)options.CompatibleSet).IsReadOnly);
        Assert.True(((ICollection<int>)options.AcceptedVersions).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((IList<int>)options.CompatibleSet)[0] = 2);
        Assert.Throws<NotSupportedException>(() => ((IList<int>)options.AcceptedVersions)[0] = 2);
    }

    [Fact]
    public void Duplicate_registration_compares_compatible_set_policy_and_kind()
    {
        RegisterBackend();
        var first = _hub.Domain("sample", Options(version: 2, compatible: [1]));
        var same = _hub.Domain("sample", Options(version: 2, compatible: [1]));
        Assert.Same(first, same);

        var compatibleFailure = Assert.Throws<StorageException>(() =>
            _hub.Domain("sample", Options(version: 2, compatible: null)));
        Assert.Equal(StorageErrorCodes.DuplicateDomain, compatibleFailure.Code);

        var versionFailure = Assert.Throws<StorageException>(() =>
            _hub.Domain("sample", Options(version: 3, compatible: [2, 1])));
        Assert.Equal(StorageErrorCodes.DuplicateDomain, versionFailure.Code);

        var disposable = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", disposable);
        var cache = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords));
        var cacheAgain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords));
        Assert.Same(cache, cacheAgain);

        var policyFailure = Assert.Throws<StorageException>(() =>
            _hub.Domain(
                "cache-domain",
                Options(backend: "cache", kind: StorageDomainKind.DisposableRecords)));
        Assert.Equal(StorageErrorCodes.DuplicateDomain, policyFailure.Code);
    }

    [Fact]
    public void Quarantine_policy_is_rejected_for_authoritative_and_single_value_domains()
    {
        RegisterBackend();
        var singleValue = Assert.Throws<StorageException>(() =>
            _hub.Domain("sample", Options(policy: InvalidRecordPolicy.QuarantineAndSkip)));
        Assert.Equal(StorageErrorCodes.UnsupportedPolicy, singleValue.Code);

        var authoritative = Assert.Throws<StorageException>(() =>
            _hub.Domain(
                "sample",
                Options(policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.AuthoritativeRecords)));
        Assert.Equal(StorageErrorCodes.UnsupportedPolicy, authoritative.Code);
    }

    [Fact]
    public void Quarantine_policy_requires_a_backend_with_exact_record_capability()
    {
        RegisterBackend();
        var failure = Assert.Throws<StorageException>(() =>
            _hub.Domain(
                "sample",
                Options(policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords)));
        Assert.Equal(StorageErrorCodes.UnsupportedPolicy, failure.Code);
        Assert.Contains("quarantine capability", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declared_compatible_old_version_reads_with_current_codec_and_write_stamps_current()
    {
        RegisterBackend();
        var domain = _hub.Domain("sample", Options(version: 2, compatible: [1]));

        // 介质上遗留 version 1 记录（旧 schema 写入）。
        await _backend.WriteAsync("domain:sample", new StorageEnvelope(1, Payload(new SampleState("legacy", 7)), string.Empty), null);
        var legacy = await domain.ReadAsync();
        Assert.Equal("legacy", legacy?.Name);

        await domain.PutAsync(new SampleState("fresh", 9));
        var durable = await _backend.ReadAsync("domain:sample");
        Assert.NotNull(durable);
        Assert.Equal(2, durable!.Version);
        Assert.Equal("fresh", durable.Payload.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Undeclared_old_and_new_versions_stay_format_mismatch_without_relabel()
    {
        RegisterBackend();
        var domain = _hub.Domain("sample", Options(version: 2, compatible: [1]));

        await _backend.WriteAsync("domain:sample", new StorageEnvelope(0, Payload(new SampleState("older", 1)), string.Empty), null);
        var older = await Assert.ThrowsAsync<StorageException>(() => domain.ReadAsync().AsTask());
        Assert.Equal(StorageErrorCodes.FormatMismatch, older.Code);

        await _backend.WriteAsync("domain:sample", new StorageEnvelope(3, Payload(new SampleState("newer", 1)), string.Empty), null);
        var newer = await Assert.ThrowsAsync<StorageException>(() => domain.ReadAsync().AsTask());
        Assert.Equal(StorageErrorCodes.FormatMismatch, newer.Code);

        // 拒绝读取绝不迁移或重标：介质记录原样保留。
        var durable = await _backend.ReadAsync("domain:sample");
        Assert.NotNull(durable);
        Assert.Equal(3, durable!.Version);
    }

    [Fact]
    public async Task Record_scoped_domains_keep_a_separate_record_key_space()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "projection-cache",
            Options(backend: "cache", version: 2, compatible: [1], kind: StorageDomainKind.DisposableRecords));

        await domain.PutRecordAsync("session-a", new SampleState("alpha", 1));
        await domain.PutRecordAsync("session-b", new SampleState("beta", 2));
        // declared compatible 旧 version 记录用 current codec 读取；写入 stamp current。
        await backend.WriteAsync(
            "domain:projection-cache/session-c",
            new StorageEnvelope(1, Payload(new SampleState("gamma", 3)), string.Empty),
            null);

        Assert.Equal(["session-a", "session-b", "session-c"], await domain.ListRecordKeysAsync());
        Assert.Equal("alpha", (await domain.ReadRecordAsync("session-a"))?.Name);
        Assert.Equal("gamma", (await domain.ReadRecordAsync("session-c"))?.Name);

        await domain.PutRecordAsync("session-c", new SampleState("gamma2", 4));
        var rewritten = await backend.ReadAsync("domain:projection-cache/session-c");
        Assert.NotNull(rewritten);
        Assert.Equal(2, rewritten!.Version);

        await domain.DeleteRecordAsync("session-b");
        Assert.Null(await domain.ReadRecordAsync("session-b"));
        Assert.Equal(["session-a", "session-c"], await domain.ListRecordKeysAsync());

        // 单值 API 与 record API 互不混用。
        await Assert.ThrowsAsync<InvalidOperationException>(() => domain.PutAsync(new SampleState("x", 0)).AsTask());
        RegisterBackend();
        var single = _hub.Domain("single", Options());
        await Assert.ThrowsAsync<InvalidOperationException>(() => single.ReadRecordAsync("a").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => single.ListRecordKeysAsync().AsTask());
    }

    [Fact]
    public async Task Record_keys_are_validated()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", kind: StorageDomainKind.DisposableRecords));

        await Assert.ThrowsAsync<ArgumentException>(() => domain.ReadRecordAsync("a/b").AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => domain.PutRecordAsync("a b", new SampleState("x", 0)).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => domain.ReadRecordAsync("").AsTask());
    }

    [Fact]
    public async Task Default_policy_fails_the_whole_read_on_an_invalid_record()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", kind: StorageDomainKind.DisposableRecords));

        await backend.WriteAsync(
            "domain:cache-domain/broken",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { wrong = "shape" }), string.Empty),
            null);

        var failure = await Assert.ThrowsAsync<StorageException>(() => domain.ReadRecordAsync("broken").AsTask());
        Assert.Equal(StorageErrorCodes.DecodeFailure, failure.Code);
        Assert.Empty(backend.Quarantined);
        Assert.NotNull(await backend.ReadAsync("domain:cache-domain/broken"));
    }

    [Fact]
    public async Task Quarantine_and_skip_moves_one_record_and_continues_with_diagnostics()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", version: 2, compatible: [1], policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords));

        await domain.PutRecordAsync("sibling", new SampleState("ok", 1));
        await backend.WriteAsync(
            "domain:cache-domain/broken",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { wrong = "shape" }), string.Empty),
            null);
        await backend.WriteAsync(
            "domain:cache-domain/stale",
            new StorageEnvelope(9, Payload(new SampleState("future", 1)), string.Empty),
            null);

        var diagnostics = new List<StorageQuarantineDiagnostic>();
        using var subscription = _hub.Diagnostics.Subscribe(diagnostics.Add);

        // 坏记录按 missing 跳过，siblings 照常可读。
        Assert.Null(await domain.ReadRecordAsync("broken"));
        Assert.Equal("ok", (await domain.ReadRecordAsync("sibling"))?.Name);
        Assert.Equal(["sibling", "stale"], await domain.ListRecordKeysAsync());

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("cache", diagnostic.Backend);
        Assert.Equal("memory", diagnostic.Medium);
        Assert.Equal("cache-domain", diagnostic.Domain);
        Assert.Equal("domain:cache-domain/broken", diagnostic.Key);
        Assert.Equal("broken", diagnostic.RecordKey);
        Assert.Equal(1, diagnostic.StoredVersion);
        Assert.StartsWith("quarantine:", diagnostic.QuarantineLocator, StringComparison.Ordinal);
        Assert.NotNull(diagnostic.Cause);
        Assert.Equal(StorageErrorCodes.DecodeFailure, Assert.IsType<StorageException>(diagnostic.Cause).Code);

        // 只移动了那一条：quarantine namespace 保留其字节，同 key 可 later rebuild。
        var quarantined = Assert.Single(backend.Quarantined);
        Assert.Equal("domain:cache-domain/broken", quarantined.Key);
        await domain.PutRecordAsync("broken", new SampleState("rebuilt", 2));
        Assert.Equal("rebuilt", (await domain.ReadRecordAsync("broken"))?.Name);

        // 未声明 version 绝不 salvage：继续 FORMAT_MISMATCH，介质原样保留。
        var stale = await Assert.ThrowsAsync<StorageException>(() => domain.ReadRecordAsync("stale").AsTask());
        Assert.Equal(StorageErrorCodes.FormatMismatch, stale.Code);
        Assert.NotNull(await backend.ReadAsync("domain:cache-domain/stale"));
        Assert.Single(backend.Quarantined);
        Assert.Single(diagnostics);
    }

    [Fact]
    public async Task Quarantine_failure_fails_the_read_instead_of_skipping()
    {
        var backend = new QuarantineMemoryBackend { FailQuarantine = true };
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords));

        await backend.WriteAsync(
            "domain:cache-domain/broken",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { wrong = "shape" }), string.Empty),
            null);

        var failure = await Assert.ThrowsAsync<IOException>(() => domain.ReadRecordAsync("broken").AsTask());
        // 记录仍在 normal namespace：没有 warn-and-continue，也没有删除。
        Assert.NotNull(await backend.ReadAsync("domain:cache-domain/broken"));
        Assert.Empty(backend.Quarantined);
        Assert.NotNull(failure);
    }

    [Fact]
    public async Task Quarantine_etag_mismatch_fails_the_read()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var domain = _hub.Domain(
            "cache-domain",
            Options(backend: "cache", policy: InvalidRecordPolicy.QuarantineAndSkip, kind: StorageDomainKind.DisposableRecords));

        // 观察之后、隔离之前记录被并发覆盖：陈旧 etag 拒绝移动 replacement。
        await backend.WriteAsync(
            "domain:cache-domain/broken",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { wrong = "shape" }), string.Empty),
            null);
        var current = await backend.ReadAsync("domain:cache-domain/broken");

        var failure = await Assert.ThrowsAsync<StorageException>(
            () => backend.QuarantineRecordAsync("domain:cache-domain/broken", current!.Etag + "-stale").AsTask());
        Assert.Equal(StorageErrorCodes.QuarantineFailure, failure.Code);
        Assert.NotNull(await backend.ReadAsync("domain:cache-domain/broken"));
    }

    [Fact]
    public async Task Quarantine_of_a_missing_record_fails()
    {
        var backend = new QuarantineMemoryBackend();
        _hub.RegisterBackend("cache", backend);
        var failure = await Assert.ThrowsAsync<StorageException>(
            () => backend.QuarantineRecordAsync("domain:cache-domain/ghost", "any").AsTask());
        Assert.Equal(StorageErrorCodes.QuarantineFailure, failure.Code);
    }
}
