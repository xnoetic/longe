using System.Text.Json;

namespace Longe.Storage;

/// <summary>后端写入时的 CAS 期望：<see langword="null"/> Etag 表示记录必须尚不存在。</summary>
public sealed record StorageExpectation(string? Etag = null);

/// <summary>介质上的一条持久记录：domain schema 版本、payload 与后端分配的 opaque etag。</summary>
public sealed record StorageEnvelope(int Version, JsonElement Payload, string Etag);

/// <summary>
/// 非会话数据的物理介质后端。实现保证写入在返回前已经 durable，
/// etag 由后端分配并在并发覆盖时单调变化。
/// </summary>
public interface IStorageBackend : IAsyncDisposable
{
    /// <summary>介质标识（json / sqlite），用于诊断与 format 校验。</summary>
    string Medium { get; }

    /// <summary>读取一条记录；missing 不是错误，返回 <see langword="null"/>。</summary>
    ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default);

    /// <summary>写入一条记录并返回分配了新 etag 的信封；<paramref name="expectation"/> 不满足时抛 <see cref="StorageException"/>（CONFLICT）。</summary>
    ValueTask<StorageEnvelope> WriteAsync(string key, StorageEnvelope envelope, StorageExpectation? expectation, CancellationToken cancellation = default);

    /// <summary>删除一条记录；missing 是 no-op。</summary>
    ValueTask DeleteAsync(string key, CancellationToken cancellation = default);

    /// <summary>列出介质上全部 key（未定义顺序）。</summary>
    ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default);
}

/// <summary>
/// backend 可选能力：按 ordinal 前缀列出 key，结果必须恰好等于
/// <see cref="IStorageBackend.ListAsync"/> 中以该前缀开头的 key 集合（顺序未定义）。
/// 有序索引介质（例如 SQLite 主键）借此只扫描前缀区间而不是全表；没有等价索引的介质
/// 不实现本接口，调用方回退到全列表过滤，语义不变。
/// </summary>
public interface IStoragePrefixListing
{
    /// <summary>列出以 <paramref name="prefix"/> 开头（ordinal）的全部 key；与全列表过滤同一集合。</summary>
    ValueTask<IReadOnlyList<string>> ListByPrefixAsync(string prefix, CancellationToken cancellation = default);
}

/// <summary>
/// backend 可选能力：把一条 exact record 原子移出 normal namespace，保留字节供检查。
/// 介质没有安全等价的 per-record artifact 隔离（例如行式数据库的 DELETE 不保留字节）
/// 时不得实现本接口；调用方会因此拒绝声明 quarantine-and-skip 策略，而不是得到伪装的删除。
/// </summary>
public interface IStorageRecordQuarantine
{
    /// <summary>
    /// 把 key 上 etag 仍为 <paramref name="expectedEtag"/> 的 exact record 移入随机
    /// quarantine namespace（stable parent、no-follow、owner-only、atomic no-replace）。
    /// 记录 missing、etag 变化或任何安全边界失败都整体失败，禁止降级为 copy overwrite、
    /// 删除或告警后继续。
    /// </summary>
    /// <returns>opaque quarantine locator（仅诊断用，不含 payload）。</returns>
    ValueTask<string> QuarantineRecordAsync(string key, string expectedEtag, CancellationToken cancellation = default);
}
