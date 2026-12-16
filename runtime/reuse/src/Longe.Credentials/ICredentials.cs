namespace Longe.Credentials;

/// <summary>
/// Resolves <see cref="CredentialRef"/> values from layered sources and owns the
/// durable <see cref="CredentialRecord"/> store. Every operation re-resolves from
/// the live sources, so rotation and external edits take effect on the next call.
/// Descriptions never expose secret values.
/// </summary>
public interface ICredentials
{
    /// <summary>Resolves the current value and source for one reference.</summary>
    ValueTask<CredentialResolution> ResolveAsync(CredentialRef reference, CancellationToken cancellation = default);

    /// <summary>Describes the providing source without returning any secret.</summary>
    ValueTask<CredentialDescription> DescribeAsync(CredentialRef reference, CancellationToken cancellation = default);

    /// <summary>
    /// 写入最高优先级的 managed 层；只读环境来源不阻止保存。
    /// </summary>
    ValueTask SetAsync(CredentialRef reference, string value, CancellationToken cancellation = default);

    /// <summary>
    /// 删除 managed 条目，之后解析可回落到只读环境来源。
    /// </summary>
    ValueTask UnsetAsync(CredentialRef reference, CancellationToken cancellation = default);

    /// <summary>读取一条持久 record；缺失返回 <c>null</c>。</summary>
    ValueTask<CredentialRecord?> ReadRecordAsync(CredentialKey key, CancellationToken cancellation = default);

    /// <summary>描述一条 record（仅 kind 与地址，永不返回值）；缺失返回 <c>null</c>。</summary>
    ValueTask<CredentialRecordDescription?> DescribeRecordAsync(
        CredentialKey key, CancellationToken cancellation = default);

    /// <summary>列出全部 record 的 secret-free 描述。</summary>
    ValueTask<IReadOnlyList<CredentialRecordDescription>> ListRecordsAsync(CancellationToken cancellation = default);

    /// <summary>
    /// 唯一写入口：在一个排他区间内执行 read-decide-replace。decide 收到当前
    /// record（缺失为 <c>null</c>），返回替换值（<c>null</c> 表示删除）。返回提交后的
    /// record，删除时返回 <c>null</c>。竞争 writer 使用同一有界 wait contract，
    /// 超时以 <see cref="CredentialRecordErrorCodes.Conflict"/> 失败。
    /// </summary>
    ValueTask<CredentialRecord?> ModifyRecordAsync(
        CredentialKey key,
        Func<CredentialRecord?, CancellationToken, ValueTask<CredentialRecord?>> decide,
        CancellationToken cancellation = default);

    /// <summary>删除一条 record；key 缺失时幂等成功。</summary>
    ValueTask DeleteRecordAsync(CredentialKey key, CancellationToken cancellation = default);

    /// <summary>
    /// 订阅已提交的 reference/record 更新通知；通知只携地址与 kind。普通
    /// observer 失败被 contained，不会把已 durable 的写入报告成失败。
    /// </summary>
    IDisposable WatchChanges(Action<CredentialChange> listener);
}

/// <summary>一次已提交的 credential 变更；只携地址与类别，不含任何值。</summary>
public sealed class CredentialChange
{
    /// <summary>创建一条变更通知。</summary>
    public CredentialChange(CredentialChangeAddressKind addressKind, string address, CredentialChangeKind kind)
    {
        AddressKind = addressKind;
        Address = address;
        Kind = kind;
    }

    /// <summary>Gets 变更对象的类别。</summary>
    public CredentialChangeAddressKind AddressKind { get; }

    /// <summary>Gets 变更地址：ref id 或 record key 全名。</summary>
    public string Address { get; }

    /// <summary>Gets 变更类别。</summary>
    public CredentialChangeKind Kind { get; }
}

/// <summary>变更对象的类别。</summary>
public enum CredentialChangeAddressKind
{
    /// <summary>一个 <see cref="CredentialRef"/> 的 managed 条目。</summary>
    Reference,

    /// <summary>一个 <see cref="CredentialKey"/> 的持久 record。</summary>
    Record,
}

/// <summary>已提交变更的类别。</summary>
public enum CredentialChangeKind
{
    /// <summary>写入或替换。</summary>
    Updated,

    /// <summary>删除。</summary>
    Removed,
}

/// <summary>一条持久 record 的 secret-free 描述。</summary>
public sealed class CredentialRecordDescription
{
    /// <summary>创建一条描述。</summary>
    public CredentialRecordDescription(CredentialKey key, string kind)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        Kind = kind;
    }

    /// <summary>Gets 描述的 record 地址。</summary>
    public CredentialKey Key { get; }

    /// <summary>Gets record 的判别 kind（<c>api-key</c> 或 <c>grant</c>）。</summary>
    public string Kind { get; }
}
