namespace Longe.LocalStorage;

/// <summary>
/// 一个通过 no-follow exact open 获得的 owner-only regular file authority；
/// stream 与 identity 来自同一已验证 handle。
/// </summary>
public sealed class OwnerOnlyFileOpen : IDisposable, IAsyncDisposable
{
    internal OwnerOnlyFileOpen(FileStream stream, LocalPathIdentity identity)
    {
        Stream = stream;
        Identity = identity;
    }

    /// <summary>绑定 exact file identity 的已打开 stream。</summary>
    public FileStream Stream { get; }

    /// <summary>从 <see cref="Stream"/> 同一 handle 捕获的 opaque identity。</summary>
    public LocalPathIdentity Identity { get; }

    /// <inheritdoc />
    public void Dispose() => Stream.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
