namespace Longe.LocalStorage;

/// <summary>
/// 记录一次原子文件发布在线性化点落到 target 的 exact filesystem identity。
/// 后续 cleanup、验证或调用方 callback 即使失败，receipt 仍指向当时发布的 entry。
/// </summary>
public sealed class AtomicFilePublicationReceipt
{
    internal AtomicFilePublicationReceipt(string path, LocalPathIdentity identity)
    {
        Path = path;
        Identity = identity;
    }

    /// <summary>发布 target 的规范绝对路径。</summary>
    public string Path { get; }

    /// <summary>在线性化点发布到 target 的 opaque exact identity。</summary>
    public LocalPathIdentity Identity { get; }
}

/// <summary>
/// 调用方提供的一次性 publication receipt 捕获器；即使原子写在 publication 后失败，
/// <see cref="Receipt"/> 仍可用于 exact validation 或 strict cleanup。
/// </summary>
public sealed class AtomicFilePublicationCapture
{
    private AtomicFilePublicationReceipt? _receipt;
    private int _claimed;
    private int _publicationStarted;

    /// <summary>
    /// 已进入最终 publication syscall region 时为 <see langword="true"/>；一旦开始即保持为 true，
    /// 不表示 syscall 成功或 <see cref="Receipt"/> 已取得 exact identity。
    /// </summary>
    public bool PublicationStarted => Volatile.Read(ref _publicationStarted) != 0;

    /// <summary>尚未发生 verified publication 时为 <see langword="null"/>；否则为 exact receipt。</summary>
    public AtomicFilePublicationReceipt? Receipt => Volatile.Read(ref _receipt);

    internal void Claim()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "atomic publication capture can be used by exactly one write invocation");
        }
    }

    internal void StartPublication()
    {
        if (Volatile.Read(ref _claimed) == 0)
        {
            throw new InvalidOperationException("atomic publication capture was not claimed");
        }

        Interlocked.Exchange(ref _publicationStarted, 1);
    }

    internal void Publish(string path, LocalPathIdentity identity)
    {
        if (Volatile.Read(ref _claimed) == 0)
        {
            throw new InvalidOperationException("atomic publication capture was not claimed");
        }

        if (!PublicationStarted)
        {
            throw new InvalidOperationException("atomic publication receipt preceded its syscall region");
        }

        var receipt = new AtomicFilePublicationReceipt(Path.GetFullPath(path), identity);
        if (Interlocked.CompareExchange(ref _receipt, receipt, comparand: null) is not null)
        {
            throw new InvalidOperationException("atomic write attempted to publish more than one receipt");
        }
    }
}
