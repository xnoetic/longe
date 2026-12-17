namespace Longe.Storage.Gc;

/// <summary>受管对象根的类型。</summary>
public enum StorageGcRootKind
{
    /// <summary>spill 文本根（<c>spill-local.root</c>）。</summary>
    Spill,

    /// <summary>附件对象根（<c>attachment-local.root</c>）。</summary>
    Attachments,
}

/// <summary>一个受管对象的物理身份；<see cref="RelativePath"/> 相对 provider 的 Root。</summary>
public sealed record StorageObjectKey(StorageGcRootKind RootKind, string Root, string RelativePath)
{
    /// <summary>用于诊断与报告的比较键（root + 相对路径）。</summary>
    public string CompareKey => Root + "|" + RelativePath;
}

/// <summary>跨越 save → event append 的引用发布租约。</summary>
public interface IReferencePublicationLease : IAsyncDisposable
{
    /// <summary>租约 id（诊断用）。</summary>
    string LeaseId { get; }

    /// <summary>
    /// 登记一个受保护引用 token：spill locator 原文，或附件对象 id（图片摘要 /
    /// <c>sha256:&lt;hex&gt;</c>）。必须在对象可见前或保存后立即调用。
    /// </summary>
    ValueTask ProtectAsync(string reference, CancellationToken cancellation = default);

    /// <summary>续期到创建时的 lifetime。</summary>
    ValueTask RefreshAsync(CancellationToken cancellation = default);

    /// <summary>立即撤销租约（不等待 mark 覆盖）。</summary>
    ValueTask ReleaseAsync(CancellationToken cancellation = default);

    /// <summary>释放调用方句柄但保留租约文件到 expiresAt，由下一次 mark 观测后清除。</summary>
    ValueTask DetachAsync(CancellationToken cancellation = default);
}

/// <summary>引用发布租约工厂。</summary>
public interface IStorageGcPublications
{
    /// <summary>为一个受管根创建发布租约。</summary>
    ValueTask<IReferencePublicationLease> AcquireAsync(
        StorageGcRootKind rootKind,
        string root,
        TimeSpan lifetime,
        CancellationToken cancellation = default);
}

/// <summary>barrier 观测到的一份发布租约快照。</summary>
public sealed record StorageGcLeaseSnapshot(
    string LeaseId,
    StorageGcRootKind RootKind,
    string Root,
    IReadOnlyList<string> References,
    DateTimeOffset ExpiresAtUtc);

/// <summary>独占 GC barrier。</summary>
public interface IStorageGcBarrier : IAsyncDisposable
{
    /// <summary>本次 mark 的代次 token（进入报告与 planId）。</summary>
    string Epoch { get; }
}

/// <summary>跨进程 lease/barrier 协调器。</summary>
public interface IStorageGcCoordinator
{
    /// <summary>取得某根的独占 barrier；超时抛 <see cref="StorageGcBarrierTimeoutException"/>。</summary>
    ValueTask<IStorageGcBarrier> AcquireBarrierAsync(
        StorageGcRootKind rootKind,
        string root,
        TimeSpan timeout,
        CancellationToken cancellation = default);

    /// <summary>读取某根当前的全部 lease 快照。</summary>
    ValueTask<IReadOnlyList<StorageGcLeaseSnapshot>> ReadLeasesAsync(
        StorageGcRootKind rootKind,
        string root,
        CancellationToken cancellation = default);

    /// <summary>删除已被 mark 观测覆盖的 lease 文件（幂等）。</summary>
    ValueTask DeleteLeaseAsync(string leaseId, CancellationToken cancellation = default);
}

/// <summary>barrier 超时：本次不删除任何对象。</summary>
public sealed class StorageGcBarrierTimeoutException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>发布/回收的默认时间常量。</summary>
public static class StorageGcDefaults
{
    /// <summary>未提交上传的保留上界（客户端尚未发消息）。</summary>
    public static TimeSpan UnreferencedUploadRetention { get; } = TimeSpan.FromDays(7);

    /// <summary>发送路径的短租约（admission → durable append）。</summary>
    public static TimeSpan SendLeaseLifetime { get; } = TimeSpan.FromMinutes(30);

    /// <summary>spill 回合内落盘窗口的租约。</summary>
    public static TimeSpan SpillLeaseLifetime { get; } = TimeSpan.FromMinutes(30);
}
