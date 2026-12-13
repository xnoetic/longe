namespace Longe.LocalStorage;

/// <summary>完整目录的同文件系统 no-replace 移动；发布与隔离均绑定 exact parent 和内容 freshness。</summary>
public static class AtomicDirectory
{
    /// <summary>移动前后验证同一目录与内容；失败时 no-replace 恢复，绝不覆盖出现的新 winner。</summary>
    /// <param name="sourcePath">待移动普通目录。</param>
    /// <param name="sourceIdentity">捕获的 exact 目录身份。</param>
    /// <param name="destinationPath">同文件系统且必须缺席的目标；不支持跨设备 copy fallback。</param>
    /// <param name="verifyContent">只读完整内容校验，需在原路径和移动后路径使用同一预期；不得改变权限。</param>
    /// <param name="cancellation">取消同样触发安全恢复。</param>
    public static ValueTask MoveVerifiedAsync(string sourcePath, LocalPathIdentity sourceIdentity, string destinationPath,
        Func<string, CancellationToken, ValueTask> verifyContent, CancellationToken cancellation = default)
        => MoveVerifiedAsync(sourcePath, sourceIdentity, destinationPath, verifyContent, cancellation, beforeMove: null);

    /// <summary>
    /// 同文件系统两目录原子交换（POSIX rename exchange）：先验证两侧 exact identity
    /// 与内容，再做单次原子交换并复核两侧，任何一步失败都不留下空窗口或半替换。
    /// 交换线性化点之后由调用方负责回滚语义；此 API 不做目录删除与 copy overwrite。
    /// </summary>
    /// <param name="firstPath">参与交换的第一个目录。</param>
    /// <param name="firstIdentity">first 的 exact 目录身份。</param>
    /// <param name="secondPath">参与交换的第二个目录；与 first 必须同文件系统且不同路径。</param>
    /// <param name="secondIdentity">second 的 exact 目录身份。</param>
    /// <param name="verifyContent">只读完整内容校验，交换前后在各自新路径上对两侧各跑一次。</param>
    /// <param name="cancellation">取消发生在 syscall 前；syscall 后不再自动恢复。</param>
    public static async ValueTask ExchangeVerifiedAsync(
        string firstPath,
        LocalPathIdentity firstIdentity,
        string secondPath,
        LocalPathIdentity secondIdentity,
        Func<string, CancellationToken, ValueTask> verifyContent,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(firstIdentity);
        ArgumentNullException.ThrowIfNull(secondIdentity);
        ArgumentNullException.ThrowIfNull(verifyContent);
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Windows directory exchange is not supported; use the native replace path instead.");
        var first = Path.GetFullPath(firstPath);
        var second = Path.GetFullPath(secondPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(first, second, comparison))
            throw new ArgumentException("Directory exchange paths must differ.");
        var firstParentPath = Path.GetDirectoryName(first)
            ?? throw new ArgumentException("First directory has no parent.");
        var secondParentPath = Path.GetDirectoryName(second)
            ?? throw new ArgumentException("Second directory has no parent.");
        OwnerOnlyPath.ValidateDirectory(first, firstIdentity, tightenPermissions: false);
        OwnerOnlyPath.ValidateDirectory(second, secondIdentity, tightenPermissions: false);
        var firstParentIdentity = OwnerOnlyPath.CaptureDirectory(firstParentPath, tightenPermissions: false);
        var secondParentIdentity = OwnerOnlyPath.CaptureDirectory(secondParentPath, tightenPermissions: false);
        using var firstParent = AtomicPublicationDirectory.Open(firstParentPath, firstParentIdentity.Entry, requirePrivate: false);
        using var secondParent = AtomicPublicationDirectory.Open(secondParentPath, secondParentIdentity.Entry, requirePrivate: false);
        await verifyContent(first, cancellation).ConfigureAwait(false);
        await verifyContent(second, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        OwnerOnlyPath.ValidateDirectory(first, firstIdentity, tightenPermissions: false);
        OwnerOnlyPath.ValidateDirectory(second, secondIdentity, tightenPermissions: false);
        firstParent.ValidatePath();
        secondParent.ValidatePath();
        AtomicPublicationDirectory.Exchange(
            firstParent,
            Path.GetFileName(first),
            first,
            secondParent,
            Path.GetFileName(second),
            second);
        // 线性化点已过：两侧都换到新路径，复核 exact identity 与内容并落盘。
        OwnerOnlyPath.ValidateDirectory(first, secondIdentity, tightenPermissions: false);
        OwnerOnlyPath.ValidateDirectory(second, firstIdentity, tightenPermissions: false);
        await verifyContent(first, cancellation).ConfigureAwait(false);
        await verifyContent(second, cancellation).ConfigureAwait(false);
        firstParent.ValidatePath();
        secondParent.ValidatePath();
        OwnerOnlyPath.SyncDirectory(firstParentPath);
        OwnerOnlyPath.SyncDirectory(secondParentPath);
    }

    internal static async ValueTask MoveVerifiedAsync(string sourcePath, LocalPathIdentity sourceIdentity, string destinationPath,
        Func<string, CancellationToken, ValueTask> verifyContent, CancellationToken cancellation, Action? beforeMove,
        Action? afterMove = null)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        ArgumentNullException.ThrowIfNull(verifyContent);
        var source = Path.GetFullPath(sourcePath); var destination = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(source) ?? throw new ArgumentException("Source has no parent.");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var destinationDirectory = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Destination has no parent.");
        if (string.Equals(source, destination, comparison)) throw new ArgumentException("Directory move paths must differ.");
        OwnerOnlyPath.ValidateDirectory(source, sourceIdentity, tightenPermissions: false);
        var parentIdentity = OwnerOnlyPath.CaptureDirectory(directory, tightenPermissions: false);
        using var parent = AtomicPublicationDirectory.Open(directory, parentIdentity.Entry, requirePrivate: false);
        var destinationIdentity = OwnerOnlyPath.CaptureDirectory(destinationDirectory, tightenPermissions: false);
        using var destinationParent = AtomicPublicationDirectory.Open(destinationDirectory, destinationIdentity.Entry, requirePrivate: false);
        await verifyContent(source, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        OwnerOnlyPath.ValidateDirectory(source, sourceIdentity, tightenPermissions: false);
        parent.ValidatePath();
        destinationParent.ValidatePath();
        beforeMove?.Invoke();
        using var moved = parent.QuarantineEntryNoReplace(Path.GetFileName(source), source, Path.GetFileName(destination), destination, destinationParent)
            ?? throw new IOException("Directory destination is occupied; no entry was replaced.");
        afterMove?.Invoke();
        // 恢复基线的捕获也必须进 try：quarantine 线性化点已过，这里抛错若绕过
        // catch，物理状态是「move 已提交、恢复从未尝试、失败未记录」。
        LocalEntry? actualMoved = null;
        try
        {
            actualMoved = moved.InspectBound();
            if (!sourceIdentity.Entry.SameObject(moved.InspectBound()))
                throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged, "Moved directory differs from the expected source.");
            await verifyContent(destination, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!sourceIdentity.Entry.SameObject(moved.InspectBound()))
                throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged, "Moved directory changed during content verification.");
            parent.ValidatePath();
            destinationParent.ValidatePath();
            OwnerOnlyPath.SyncDirectory(directory);
            OwnerOnlyPath.SyncDirectory(destinationDirectory);
        }
        catch (Exception failure)
        {
            try
            {
                parent.ValidatePath();
                destinationParent.ValidatePath();
                // source 路径的新 winner 必须保留；恢复失败时保留隔离目录供调用方处理。
                // 基线捕获本身失败时 destination 名对象身份不可信：按 no-replace 语义
                // 只能中止恢复，但失败必须落到 DirectoryRestoreFailure 而不是静默跳过。
                if (actualMoved is not { } expected)
                    throw new IOException("Directory rollback could not capture the moved entry baseline.");
                if (!expected.SameObject(moved.InspectBound()) || !moved.RestoreNoReplace(Path.GetFileName(source), source, parent))
                    throw new IOException("Directory rollback could not safely restore the original name.");
                if (!expected.SameObject(moved.InspectBound())) throw new IOException("Restored directory no longer matches the moved object.");
                OwnerOnlyPath.SyncDirectory(directory);
                OwnerOnlyPath.SyncDirectory(destinationDirectory);
            }
            catch (Exception restore) { failure.Data["Longe.LocalStorage.DirectoryRestoreFailure"] = restore; }
            throw;
        }
    }
}
