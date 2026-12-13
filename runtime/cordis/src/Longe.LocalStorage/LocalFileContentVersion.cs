namespace Longe.LocalStorage;

/// <summary>
/// 已打开 regular file 的内容版本：exact identity + 长度 + 修改时间 + 状态变更时间（POSIX <c>ctime</c>，
/// Windows <c>ChangeTime</c>）。版本不同说明文件已变；版本相同<b>不</b>证明内容未变，只能作失效提示：
/// Windows 上持有 <c>FILE_WRITE_ATTRIBUTES</c> 的调用方可经 <c>SetFileInformationByHandle(FileBasicInfo)</c>
/// 直接设置 <c>ChangeTime</c>，或对 handle 设 -1 让后续 I/O 不再更新它（见 Microsoft Learn
/// <c>FILE_BASIC_INFORMATION</c>）；时间戳粒度、是否推进 ctime（如 FAT 的 ctime 跟随 mtime）由文件系统决定，
/// 取值来自可回拨的系统时钟或远端服务器时钟。内容完整性须由调用方另行以内容哈希等校验确认。
/// </summary>
public sealed class LocalFileContentVersion : IEquatable<LocalFileContentVersion>
{
    internal LocalFileContentVersion(string identity, long length, long lastWriteNanoseconds, long changeNanoseconds)
    {
        Identity = identity;
        Length = length;
        LastWriteNanoseconds = lastWriteNanoseconds;
        ChangeNanoseconds = changeNanoseconds;
    }

    internal string Identity { get; }

    /// <summary>捕获时的文件长度（字节）。</summary>
    public long Length { get; }

    internal long LastWriteNanoseconds { get; }

    internal long ChangeNanoseconds { get; }

    /// <inheritdoc />
    public bool Equals(LocalFileContentVersion? other)
        => other is not null
            && string.Equals(Identity, other.Identity, StringComparison.Ordinal)
            && Length == other.Length
            && LastWriteNanoseconds == other.LastWriteNanoseconds
            && ChangeNanoseconds == other.ChangeNanoseconds;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as LocalFileContentVersion);

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(Identity, Length, LastWriteNanoseconds, ChangeNanoseconds);
}
