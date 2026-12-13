namespace Longe.LocalStorage;

public static partial class OwnerOnlyPath
{
    /// <summary>打开已有 owner-owned 普通文件，在返回前将其保护为只读；不创建文件，也不授予数据写权限。</summary>
    public static FileStream OpenReadOnlyFile(string path, FileShare share = FileShare.Read,
        FileOptions options = FileOptions.None)
    {
        var stream = OpenFile(path, FileMode.Open, FileAccess.Read, share, options, tightenPermissions: false);
        try
        {
            var entry = PathSecurity.Inspect(stream);
            PathSecurity.Require(entry, LocalEntryKind.RegularFile, stream.Name);
            var identity = new LocalPathIdentity(LocalEntryKind.RegularFile, entry);
            ValidateFile(stream, identity, tightenPermissions: false);
            if (!PathSecurity.IsPrivateReadOnly(entry)) PathSecurity.TightenReadOnly(stream);
            // 已有文件的每次暴露都重新建立权限；Windows 读句柄不能执行 FlushFileBuffers。
            ValidateReadOnlyFile(stream, identity);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>保护已有只读文件并捕获 opaque identity，供之后的严格复核使用。</summary>
    public static LocalPathIdentity CaptureReadOnlyFile(string path)
    {
        using var stream = OpenReadOnlyFile(path);
        var entry = PathSecurity.Inspect(stream);
        var identity = new LocalPathIdentity(LocalEntryKind.RegularFile, entry);
        ValidateReadOnlyFile(stream, identity);
        return identity;
    }

    /// <summary>
    /// 在保持打开的只读 regular file handle 上捕获 opaque identity。
    /// 与 <see cref="CaptureFile(FileStream)"/> 的区别：只读 artifact 的 identity
    /// 捕获绝不授予数据写权限——需要收紧时归一到 owner-only 只读而非 0600。
    /// </summary>
    /// <param name="stream">由 <see cref="OpenReadOnlyFile"/> 返回、仍绑定原路径的文件流。</param>
    /// <returns>只可交回 <see cref="ValidateReadOnlyFile(FileStream, LocalPathIdentity)"/> 复核的 identity token。</returns>
    public static LocalPathIdentity CaptureReadOnlyFile(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var entry = PathSecurity.Inspect(stream);
        PathSecurity.Require(entry, LocalEntryKind.RegularFile, stream.Name);
        if (!PathSecurity.IsPrivateReadOnly(entry)) PathSecurity.TightenReadOnly(stream);
        var tightened = PathSecurity.Inspect(stream);
        if (!entry.SameObject(tightened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"opened read-only local file changed while its identity was captured: {stream.Name}");
        }

        if (!PathSecurity.IsPrivateReadOnly(tightened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"opened local file is not owner-only read-only after identity capture: {stream.Name}");
        }

        PathSecurity.RequireHandlePath(stream, stream.Name, tightened);
        return new LocalPathIdentity(LocalEntryKind.RegularFile, tightened);
    }

    /// <summary>在 staging 的原写句柄上封闭数据写权限并刷盘；必须在任何路径暴露或原子发布之前调用。</summary>
    public static void SealReadOnlyFile(FileStream stream, LocalPathIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite) throw new ArgumentException("sealing requires the original writable staging handle", nameof(stream));
        ValidateFile(stream, identity, tightenPermissions: false);
        PathSecurity.TightenReadOnly(stream);
        stream.Flush(flushToDisk: true);
        ValidateReadOnlyFile(stream, identity);
    }

    /// <summary>严格复核已捕获文件的 identity 与只读保护；权限变化失败，不重新收紧来掩盖竞态。</summary>
    public static void ValidateReadOnlyFile(string path, LocalPathIdentity identity)
    {
        using var stream = OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            FileOptions.None, tightenPermissions: false);
        ValidateReadOnlyFile(stream, identity);
    }

    /// <summary>严格复核 exact handle、原路径与只读保护，保持当前权限不变。</summary>
    public static void ValidateReadOnlyFile(FileStream stream, LocalPathIdentity identity)
    {
        ValidateFile(stream, identity, tightenPermissions: false);
        var entry = PathSecurity.Inspect(stream);
        if (!identity.Entry.SameObject(entry))
            throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged,
                "read-only local file changed during validation");
        if (!PathSecurity.IsPrivateReadOnly(entry))
            throw new LocalPathSecurityException(LocalPathSecurityFailure.Permissions,
                "local file no longer has owner-only read-only protection");
        PathSecurity.RequireHandlePath(stream, stream.Name, entry);
    }
}
