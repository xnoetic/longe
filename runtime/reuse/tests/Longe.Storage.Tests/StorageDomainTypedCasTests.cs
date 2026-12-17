using Longe.Storage;

namespace Longe.Storage.Tests;

/// <summary>
/// Typed record-CAS 面（#652）：<see cref="StorageDomain{T}.PutRecordAsync(string, T, StorageExpectation?, CancellationToken)"/>
/// 与 <see cref="StorageDomain{T}.ReadTypedRecordAsync"/> 的 create-only / compare-and-swap /
/// conflict 语义——durable-tasks 的全部并发纪律建立在这两个重载之上。
/// </summary>
public sealed class StorageDomainTypedCasTests : IDisposable
{
    private readonly MemoryBackend _backend = new();
    private readonly StorageHub _hub = new();

    public void Dispose() => _hub.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private StorageDomain<SampleState> Domain(Action<SampleState>? validateDecoded = null)
    {
        _hub.RegisterBackend("main", _backend);
        return _hub.Domain(
            "cas",
            new StorageDomainOptions<SampleState>(
                "main",
                SampleJsonContext.Default.SampleState,
                version: 1,
                compatibleVersions: null,
                invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
                kind: StorageDomainKind.AuthoritativeRecords,
                validateDecoded: validateDecoded));
    }

    [Fact]
    public async Task Decoded_read_reuses_value_only_while_payload_and_etag_are_unchanged()
    {
        var decodes = 0;
        var domain = Domain(_ => decodes++);
        await domain.PutRecordAsync("t1", new SampleState("a", 1), new StorageExpectation(null));

        var first = await domain.ReadDecodedRecordAsync("t1", null);
        Assert.Equal(1, decodes);
        var again = await domain.ReadDecodedRecordAsync("t1", first);
        Assert.Same(first, again);
        Assert.Equal(1, decodes);

        // previous 属于别的键：不复用。
        await domain.PutRecordAsync("t2", new SampleState("a", 1), new StorageExpectation(null));
        var other = await domain.ReadDecodedRecordAsync("t2", first);
        Assert.NotSame(first, other);
        Assert.Equal("t2", other!.Record.RecordKey);
        Assert.Equal(2, decodes);

        var rewritten = await domain.PutRecordAsync("t1", new SampleState("b", 2), new StorageExpectation(first!.Record.Etag));
        var changed = await domain.ReadDecodedRecordAsync("t1", first);
        Assert.Equal("b", changed!.Record.Value.Name);
        Assert.Equal(rewritten.Etag, changed.Record.Etag);
        Assert.Equal(3, decodes);

        await domain.DeleteRecordAsync("t1");
        Assert.Null(await domain.ReadDecodedRecordAsync("t1", changed));
        await domain.PutRecordAsync("t1", new SampleState("c", 3), new StorageExpectation(null));
        var recreated = await domain.ReadDecodedRecordAsync("t1", changed);
        Assert.Equal("c", recreated!.Record.Value.Name);
        Assert.Equal(4, decodes);
    }

    [Fact]
    public async Task Create_only_expectation_conflicts_on_existing_record()
    {
        var domain = Domain();
        var written = await domain.PutRecordAsync(
            "t1", new SampleState("a", 1), new StorageExpectation(null));
        Assert.Equal("t1", written.RecordKey);
        Assert.Equal("a", written.Value.Name);
        Assert.False(string.IsNullOrEmpty(written.Etag));
        Assert.Equal(1, written.Version);

        var conflict = await Assert.ThrowsAsync<StorageException>(
            () => domain.PutRecordAsync(
                "t1", new SampleState("b", 2), new StorageExpectation(null)).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);
        // 冲突不改写既有记录。
        Assert.Equal("a", (await domain.ReadTypedRecordAsync("t1"))!.Value.Name);
    }

    [Fact]
    public async Task Compare_and_swap_succeeds_on_matching_etag_and_rejects_stale()
    {
        var domain = Domain();
        var first = await domain.PutRecordAsync(
            "t2", new SampleState("a", 1), new StorageExpectation(null));

        var second = await domain.PutRecordAsync(
            "t2", new SampleState("b", 2), new StorageExpectation(first.Etag));
        Assert.NotEqual(first.Etag, second.Etag);

        var stale = await Assert.ThrowsAsync<StorageException>(
            () => domain.PutRecordAsync(
                "t2", new SampleState("c", 3), new StorageExpectation(first.Etag)).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, stale.Code);
        Assert.Equal("b", (await domain.ReadTypedRecordAsync("t2"))!.Value.Name);
    }

    [Fact]
    public async Task Typed_read_roundtrips_value_etag_version_and_missing_is_null()
    {
        var domain = Domain();
        Assert.Null(await domain.ReadTypedRecordAsync("absent"));

        var written = await domain.PutRecordAsync(
            "t3", new SampleState("x", 7), expectation: null);
        var read = await domain.ReadTypedRecordAsync("t3");
        Assert.NotNull(read);
        Assert.Equal("t3", read!.RecordKey);
        Assert.Equal(new SampleState("x", 7), read.Value);
        Assert.Equal(written.Etag, read.Etag);
        Assert.Equal(1, read.Version);

        // null expectation = 无条件写（与旧签名等价）。
        var unconditional = await domain.PutRecordAsync("t3", new SampleState("y", 8), expectation: null);
        Assert.NotEqual(written.Etag, unconditional.Etag);
        Assert.Equal(new SampleState("y", 8), (await domain.ReadTypedRecordAsync("t3"))!.Value);
    }
}
