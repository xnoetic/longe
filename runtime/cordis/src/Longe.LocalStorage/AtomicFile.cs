using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Longe.LocalStorage;

/// <summary>选择原子发布后 target 的权限策略。</summary>
public enum AtomicFilePermissions
{
    /// <summary>新旧 target 都归一为 owner-only。</summary>
    OwnerOnly,

    /// <summary>替换既有普通用户文件时保留其 mode 或 DACL；新文件仍为 owner-only。</summary>
    PreserveExisting,
}

/// <summary>在同一 filesystem 内以 private staging 和原子 rename/replace 发布 regular file。</summary>
public static class AtomicFile
{
    private const string CleanupFailureDataKey = "Longe.LocalStorage.StagingCleanupFailure";
    private const string RollbackFailureDataKey = "Longe.LocalStorage.ReplaceRollbackFailure";
    private const string StagingMarker = ".staging-";
    private const int StagingTokenLength = 32;

    /// <summary>
    /// 判别一个路径分量是否是 <see cref="AtomicFile"/> 自己的未发布 staging 目录名
    /// （<c>.{targetName}.staging-{32 hex}</c>）。这只是命名空间识别，不验证 owner、
    /// type 或 no-follow——调用者仍需用 LocalStorage 目录 helper 对 entry 本身
    /// fail closed；合法 staging 只应作为非权威暂存忽略，绝不读取其 payload。
    /// </summary>
    /// <param name="name">
    /// 单个路径分量（不是完整路径）；含目录分隔符的输入一律拒绝。
    /// target 名本身允许含 <c>.staging-</c> 片段——判别永远按最后一个 marker 之后的
    /// 32 位小写 hex token 收尾，不按首个 marker 提前截断；前导点与 marker 之间
    /// 必须至少一个 target 字符（<c>..staging-{hex}</c> 形式的空 target 不合法）。
    /// </param>
    /// <returns>符合保留 staging 命名形式时为 <see langword="true"/>。</returns>
    public static bool IsStagingDirectoryName(string name)
    {
        if (string.IsNullOrEmpty(name)
            || name[0] != '.'
            || name.IndexOfAny('/', '\\') >= 0)
        {
            return false;
        }

        var markerIndex = name.LastIndexOf(
            StagingMarker, StringComparison.Ordinal);
        if (markerIndex <= 1)
        {
            return false;
        }

        var token = name.AsSpan(markerIndex + StagingMarker.Length);
        if (token.Length != StagingTokenLength)
        {
            return false;
        }

        foreach (var digit in token)
        {
            if (!char.IsAsciiHexDigitLower(digit))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 将已落盘的 staging regular file 原子发布到缺失 target，绝不替换竞态出现的 entry。
    /// </summary>
    /// <param name="stagingPath">待发布 staging file 路径。</param>
    /// <param name="stagingIdentity">由 <see cref="OwnerOnlyPath.CaptureFile(string, bool)"/> 捕获的 staging identity。</param>
    /// <param name="targetPath">仅在仍缺失时才接收 staging 的 target 路径。</param>
    /// <returns>成功移动 staging 时为 <see langword="true"/>；已有 owner-owned regular winner 时为 <see langword="false"/>。</returns>
    public static bool TryPublishNewFile(
        string stagingPath,
        LocalPathIdentity stagingIdentity,
        string targetPath)
        => TryPublishNewFile(stagingPath, stagingIdentity, targetPath, AtomicFileTestHooks.None);

    /// <summary>将已封为 owner-only 只读的 staging 原子发布到缺失 target，保留原 no-replace 与 rollback 合同。</summary>
    public static bool TryPublishNewReadOnlyFile(string stagingPath, LocalPathIdentity stagingIdentity, string targetPath)
        => TryPublishNewFile(stagingPath, stagingIdentity, targetPath, AtomicFileTestHooks.None, readOnly: true);

    internal static bool TryPublishNewFile(
        string stagingPath,
        LocalPathIdentity stagingIdentity,
        string targetPath,
        AtomicFileTestHooks hooks,
        AtomicFilePublicationCapture? publicationCapture = null,
        bool readOnly = false)
    {
        bool IsProtected(LocalEntry entry) => readOnly ? PathSecurity.IsPrivateReadOnly(entry) : PathSecurity.IsPrivate(entry);

        ArgumentException.ThrowIfNullOrEmpty(stagingPath);
        ArgumentNullException.ThrowIfNull(stagingIdentity);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);
        ArgumentNullException.ThrowIfNull(hooks);
        var staging = Path.GetFullPath(stagingPath);
        var target = Path.GetFullPath(targetPath);
        var stagingParent = Path.GetDirectoryName(staging)
            ?? throw new IOException($"atomic staging file has no parent directory: {staging}");
        var targetParent = Path.GetDirectoryName(target)
            ?? throw new IOException($"atomic target has no parent directory: {target}");
        PathSecurity.RequireOwnerControlledDirectoryChain(stagingParent);
        PathSecurity.RequireOwnerControlledDirectoryChain(targetParent);
        var stagingParentBefore = PathSecurity.Inspect(stagingParent);
        PathSecurity.Require(stagingParentBefore, LocalEntryKind.Directory, stagingParent);
        var targetParentBefore = PathSecurity.Inspect(targetParent);
        PathSecurity.Require(targetParentBefore, LocalEntryKind.Directory, targetParent);
        var stagingBefore = PathSecurity.Inspect(staging);
        PathSecurity.Require(stagingBefore, LocalEntryKind.RegularFile, staging);
        if (!stagingIdentity.Entry.SameObject(stagingBefore))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic no-replace staging file changed before publication: {staging}");
        }

        if (!IsProtected(stagingBefore))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic no-replace staging file is not owner-only: {staging}");
        }

        var targetBefore = PathSecurity.Inspect(target);
        if (targetBefore.Kind != LocalEntryKind.Missing)
        {
            PathSecurity.Require(targetBefore, LocalEntryKind.RegularFile, target);
            return false;
        }

        hooks.BeforeNoReplaceMove?.Invoke(staging, target);
        ValidatePublicationParent(stagingParent, stagingParentBefore, requirePrivate: false);
        ValidatePublicationParent(targetParent, targetParentBefore, requirePrivate: false);
        var stagingAtMove = PathSecurity.Inspect(staging);
        PathSecurity.Require(stagingAtMove, LocalEntryKind.RegularFile, staging);
        if (!stagingIdentity.Entry.SameObject(stagingAtMove))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic no-replace staging file changed before the move: {staging}");
        }

        if (!IsProtected(stagingAtMove))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic no-replace staging file permissions changed before the move: {staging}");
        }

        var stagingName = Path.GetFileName(staging);
        var targetName = Path.GetFileName(target);
        using var stagingParentAuthority = AtomicPublicationDirectory.Open(
            stagingParent,
            stagingParentBefore,
            requirePrivate: false);
        using var targetParentAuthority = AtomicPublicationDirectory.Open(
            targetParent,
            targetParentBefore,
            requirePrivate: false);
        hooks.BeforePublicationSyscall?.Invoke(staging, target);
        publicationCapture?.StartPublication();
        var published = AtomicPublicationDirectory.MoveFileNoReplace(
            stagingParentAuthority,
            stagingName,
            staging,
            targetParentAuthority,
            targetName,
            target);
        hooks.AfterPublicationSyscallBeforeReceipt?.Invoke(staging, target);
        if (published)
        {
            var targetAfterSyscall = targetParentAuthority.Inspect(targetName);
            PathSecurity.Require(targetAfterSyscall, LocalEntryKind.RegularFile, target);
            if (!stagingIdentity.Entry.SameObject(targetAfterSyscall))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic no-replace syscall published an unexpected target entry: {target}");
            }

            if (!IsProtected(targetAfterSyscall))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic no-replace syscall published a non-private target: {target}");
            }

            publicationCapture?.Publish(
                target,
                new LocalPathIdentity(LocalEntryKind.RegularFile, targetAfterSyscall));
        }

        try
        {
            stagingParentAuthority.ValidatePath();
            targetParentAuthority.ValidatePath();
        }
        catch (Exception parentFailure) when (!IsFatal(parentFailure))
        {
            if (published)
            {
                try
                {
                    var stagingAfterMove = stagingParentAuthority.Inspect(stagingName);
                    var targetAfterMove = targetParentAuthority.Inspect(targetName);
                    if (stagingAfterMove.Kind != LocalEntryKind.Missing
                        || !stagingIdentity.Entry.SameObject(targetAfterMove)
                        || !IsProtected(targetAfterMove)
                        || !AtomicPublicationDirectory.MoveFileNoReplace(
                            targetParentAuthority,
                            targetName,
                            target,
                            stagingParentAuthority,
                            stagingName,
                            staging))
                    {
                        throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            "atomic no-replace parent-swap rollback refused changed entries");
                    }

                    var restoredStaging = stagingParentAuthority.Inspect(stagingName);
                    var restoredTarget = targetParentAuthority.Inspect(targetName);
                    if (!stagingIdentity.Entry.SameObject(restoredStaging)
                        || restoredTarget.Kind != LocalEntryKind.Missing)
                    {
                        throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            "atomic no-replace parent-swap rollback did not restore the staged entry");
                    }
                }
                catch (Exception rollbackFailure) when (!IsFatal(rollbackFailure))
                {
                    parentFailure.Data[RollbackFailureDataKey] = rollbackFailure;
                }
            }

            ExceptionDispatchInfo.Capture(parentFailure).Throw();
        }

        if (!published)
        {
            var stagingAfterFailure = PathSecurity.Inspect(staging);
            PathSecurity.Require(stagingAfterFailure, LocalEntryKind.RegularFile, staging);
            if (!stagingIdentity.Entry.SameObject(stagingAfterFailure))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic no-replace staging changed after a competing target won: {staging}");
            }

            var winner = PathSecurity.Inspect(target);
            PathSecurity.Require(winner, LocalEntryKind.RegularFile, target);
            return false;
        }

        var stagingAfter = PathSecurity.Inspect(staging);
        if (stagingAfter.Kind != LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic no-replace staging still exists after publication: {staging}");
        }

        var targetAfter = PathSecurity.Inspect(target);
        PathSecurity.Require(targetAfter, LocalEntryKind.RegularFile, target);
        if (!stagingIdentity.Entry.SameObject(targetAfter))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic no-replace target does not match the staged file: {target}");
        }

        if (!IsProtected(targetAfter))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic no-replace target is not owner-only after publication: {target}");
        }

        return true;
    }

    /// <summary>写入 private staging，并在 target/parent 复核后原子发布。</summary>
    /// <param name="path">最终 regular file 路径。</param>
    /// <param name="writer">只写 staging stream 的 callback。</param>
    /// <param name="permissions">新旧 target 的权限策略。</param>
    /// <param name="cancellation">取消 token。</param>
    public static ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions = AtomicFilePermissions.OwnerOnly,
        CancellationToken cancellation = default)
        => WriteAsync(path, writer, permissions, AtomicFileTargetExpectation.Any, cancellation);

    /// <summary>写入 private staging，并在显式前置期望约束到 publication 线性化点后原子发布。</summary>
    /// <param name="path">最终 regular file 路径。</param>
    /// <param name="writer">只写 staging stream 的 callback。</param>
    /// <param name="permissions">新旧 target 的权限策略。</param>
    /// <param name="expectation">调用方已验证的 target 前置期望；为 <see langword="null"/> 时不做期望。</param>
    /// <param name="cancellation">取消 token。</param>
    /// <exception cref="AtomicFileExpectationException">前置期望在发布前被竞态打破；winner 保持原样。</exception>
    public static ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions,
        AtomicFileTargetExpectation? expectation,
        CancellationToken cancellation = default)
        => WriteAsync(
            path,
            writer,
            permissions,
            expectation ?? AtomicFileTargetExpectation.Any,
            publicationCapture: null,
            AtomicFileTestHooks.None,
            cancellation);

    /// <summary>
    /// 写入 private staging，并在显式前置期望约束到 publication 线性化点后原子发布；
    /// publication 发生时把 exact target identity 写入调用方 capture。
    /// </summary>
    /// <param name="path">最终 regular file 路径。</param>
    /// <param name="writer">只写 staging stream 的 callback。</param>
    /// <param name="permissions">新旧 target 的权限策略。</param>
    /// <param name="expectation">调用方已验证的 target 前置期望。</param>
    /// <param name="publicationCapture">一次性 exact publication receipt 捕获器。</param>
    /// <param name="cancellation">取消 token。</param>
    public static ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions,
        AtomicFileTargetExpectation? expectation,
        AtomicFilePublicationCapture publicationCapture,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(publicationCapture);
        return WriteAsync(
            path,
            writer,
            permissions,
            expectation ?? AtomicFileTargetExpectation.Any,
            publicationCapture,
            AtomicFileTestHooks.None,
            cancellation);
    }

    internal static ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions,
        AtomicFileTestHooks hooks,
        CancellationToken cancellation = default)
        => WriteAsync(
            path,
            writer,
            permissions,
            AtomicFileTargetExpectation.Any,
            publicationCapture: null,
            hooks,
            cancellation);

    internal static ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions,
        AtomicFileTargetExpectation expectation,
        AtomicFileTestHooks hooks,
        CancellationToken cancellation = default)
        => WriteAsync(
            path,
            writer,
            permissions,
            expectation,
            publicationCapture: null,
            hooks,
            cancellation);

    internal static async ValueTask WriteAsync(
        string path,
        Func<FileStream, CancellationToken, ValueTask> writer,
        AtomicFilePermissions permissions,
        AtomicFileTargetExpectation expectation,
        AtomicFilePublicationCapture? publicationCapture,
        AtomicFileTestHooks hooks,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(expectation);
        ArgumentNullException.ThrowIfNull(hooks);
        publicationCapture?.Claim();
        cancellation.ThrowIfCancellationRequested();
        var target = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(target)
            ?? throw new IOException($"atomic target has no parent directory: {target}");
        var parentBefore = OwnerOnlyPath.EnsureDirectory(
            parent,
            tightenExisting: permissions == AtomicFilePermissions.OwnerOnly);
        var targetBefore = PathSecurity.Inspect(target);
        if (targetBefore.Kind != LocalEntryKind.Missing)
        {
            PathSecurity.Require(targetBefore, LocalEntryKind.RegularFile, target);
        }

        if (expectation is AtomicFileTargetExpectation.MissingExpectation
            && targetBefore.Kind != LocalEntryKind.Missing)
        {
            throw new AtomicFileExpectationException(
                AtomicFileExpectationKind.Missing,
                $"atomic guarded create found an existing target: {target}");
        }

        Exception? initialFreshnessFailure = null;
        if (expectation is AtomicFileTargetExpectation.ExistingExpectation existingExpectation
            && (targetBefore.Kind == LocalEntryKind.Missing
                || !MatchesExistingExpectation(
                    existingExpectation,
                    target,
                    targetBefore,
                    out initialFreshnessFailure)))
        {
            throw new AtomicFileExpectationException(
                AtomicFileExpectationKind.Existing,
                $"atomic guarded target no longer matches the validated expectation: {target}",
                initialFreshnessFailure);
        }

        if (targetBefore.Kind != LocalEntryKind.Missing)
        {
            hooks.AfterTargetInspection?.Invoke(target);
            if (permissions == AtomicFilePermissions.OwnerOnly)
            {
                PathSecurity.RequireOwnerControlledDirectoryChain(parent);
                var targetAtTighten = PathSecurity.Inspect(target);
                PathSecurity.Require(targetAtTighten, LocalEntryKind.RegularFile, target);
                if (!targetBefore.SameObject(targetAtTighten))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic replace target changed before owner-only tightening: {target}");
                }

                hooks.BeforeTargetTighten?.Invoke(target);
                var tightenedTarget = OwnerOnlyPath.TightenFile(target, targetBefore);
                PathSecurity.Require(tightenedTarget, LocalEntryKind.RegularFile, target);
                if (!targetBefore.SameObject(tightenedTarget))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic replace target changed during owner-only tightening: {target}");
                }

                if (!PathSecurity.IsPrivate(tightenedTarget))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.Permissions,
                        $"atomic replace target is not owner-only after tightening: {target}");
                }

                targetBefore = tightenedTarget;
            }
        }

        var fileName = Path.GetFileName(target);
        var stagingDirectory = Path.Combine(
            parent,
            $".{fileName}.staging-{Guid.NewGuid():N}");
        var staging = Path.Combine(stagingDirectory, "payload");
        var displaced = Path.Combine(stagingDirectory, "displaced");
        var published = false;
        // 发布后 target 当前实际 DACL 的预期（#1249）。Windows 的 replace syscall 会改写
        // 被替换文件的 DACL，失败回滚时的 syscall-gap 复核必须拿「我们最后亲自写定并复核过的
        // DACL」当预期，而不是 displaced 条目的 DACL。
        LocalEntry? publishedPermissions = null;
        Exception? operationFailure = null;
        LocalPathIdentity? stagingDirectoryIdentity = null;
        LocalPathIdentity? stagingIdentity = null;
        LocalPathIdentity? displacedIdentity = null;
        AtomicFileContentSnapshot? stagingSnapshot = null;
        FileStream? stagingAuthority = null;
        FileStream? preservedWinnerAuthority = null;
        LocalPathIdentity? preservedWinnerIdentity = null;
        AtomicFileContentSnapshot? preservedWinnerSnapshot = null;
        AtomicPublicationDirectory? targetParentAuthority = null;
        AtomicPublicationDirectory? stagingDirectoryAuthority = null;
        string? displacedPath = null;
        var publishedContentChanged = false;
        var cleanupExpectedDisplacedAfterFailure = false;
        var applyExistingPermissionsToStaging = ShouldApplyExistingPermissionsToStaging(
            permissions,
            targetBefore.Kind == LocalEntryKind.RegularFile,
            OperatingSystem.IsWindows());
        try
        {
            OwnerOnlyPath.EnsureDirectory(stagingDirectory);
            stagingDirectoryIdentity = OwnerOnlyPath.CaptureDirectory(stagingDirectory);
            stagingAuthority = OwnerOnlyPath.OpenFile(
                staging,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            stagingIdentity = OwnerOnlyPath.CaptureFile(stagingAuthority);
            await writer(stagingAuthority, cancellation).ConfigureAwait(false);
            await stagingAuthority.FlushAsync(cancellation).ConfigureAwait(false);
            stagingAuthority.Flush(flushToDisk: true);
            stagingSnapshot = CaptureContentSnapshot(
                stagingAuthority,
                staging,
                stagingIdentity.Entry);
            if (applyExistingPermissionsToStaging)
            {
                hooks.BeforePreservedPermissions?.Invoke(staging);
                PathSecurity.ApplyPermissions(stagingAuthority, targetBefore);
                var permitted = PathSecurity.Inspect(stagingAuthority);
                PathSecurity.Require(permitted, LocalEntryKind.RegularFile, staging);
                if (!stagingIdentity.Entry.SameObject(permitted)
                    || !targetBefore.SamePermissions(permitted))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic staging file changed while applying preserved permissions: {staging}");
                }

                PathSecurity.RequireHandlePath(stagingAuthority, staging, permitted);
            }

            OwnerOnlyPath.ValidateFile(
                staging,
                stagingIdentity,
                tightenPermissions: !applyExistingPermissionsToStaging);
            var staged = PathSecurity.Inspect(staging);
            PathSecurity.Require(staged, LocalEntryKind.RegularFile, staging);
            var stagedPermissionsAreExpected = applyExistingPermissionsToStaging
                ? targetBefore.SamePermissions(staged)
                : PathSecurity.IsPrivate(staged);
            if (!stagedPermissionsAreExpected)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic staging file permissions do not match the publication policy: {staging}");
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    stagingAuthority.Dispose();
                }
                finally
                {
                    stagingAuthority = null;
                }
            }

            hooks.BeforeFinalValidation?.Invoke(staging, target);
            cancellation.ThrowIfCancellationRequested();
            PathSecurity.RequireOwnerControlledDirectoryChain(parent);
            PathSecurity.RequireOwnerControlledDirectoryChain(stagingDirectory);

            var stagingAtPublish = PathSecurity.Inspect(staging);
            PathSecurity.Require(stagingAtPublish, LocalEntryKind.RegularFile, staging);
            if (!staged.SameObject(stagingAtPublish))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic staging file changed before publication: {staging}");
            }

            var expectedStagingPermissions = applyExistingPermissionsToStaging
                    ? targetBefore.SamePermissions(stagingAtPublish)
                    : PathSecurity.IsPrivate(stagingAtPublish);
            if (!expectedStagingPermissions)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic staging file permissions changed before publication: {staging}");
            }

            if (OperatingSystem.IsWindows())
            {
                RequireContentSnapshotAtPath(
                    staging,
                    stagingAtPublish,
                    stagingSnapshot);
            }
            else
            {
                RequireContentSnapshot(
                    stagingAuthority
                        ?? throw new IOException(
                            "atomic publication has no exact staging content authority"),
                    staging,
                    stagingAtPublish,
                    stagingSnapshot);
            }

            var parentAtPublish = PathSecurity.Inspect(parent);
            PathSecurity.Require(parentAtPublish, LocalEntryKind.Directory, parent);
            if (!parentBefore.SameObject(parentAtPublish))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic target parent changed before publication: {parent}");
            }

            if (permissions == AtomicFilePermissions.OwnerOnly
                && !PathSecurity.IsPrivate(parentAtPublish))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic target parent is not owner-only before publication: {parent}");
            }

            var targetAtPublish = PathSecurity.Inspect(target);
            hooks.BeforePublication?.Invoke(staging, target);
            if (targetBefore.Kind == LocalEntryKind.Missing)
            {
                if (targetAtPublish.Kind != LocalEntryKind.Missing)
                {
                    PathSecurity.Require(targetAtPublish, LocalEntryKind.RegularFile, target);
                    if (expectation is AtomicFileTargetExpectation.MissingExpectation)
                    {
                        throw new AtomicFileExpectationException(
                            AtomicFileExpectationKind.Missing,
                            $"atomic guarded create raced with another path entry: {target}");
                    }

                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic create raced with another path entry: {target}");
                }

                if (!TryPublishNewFile(
                        staging,
                        stagingIdentity,
                        target,
                        hooks,
                        publicationCapture))
                {
                    if (expectation is AtomicFileTargetExpectation.MissingExpectation)
                    {
                        throw new AtomicFileExpectationException(
                            AtomicFileExpectationKind.Missing,
                            $"atomic guarded create raced with another regular file: {target}");
                    }

                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic create raced with another regular file: {target}");
                }

                published = true;
            }
            else
            {
                PathSecurity.Require(targetAtPublish, LocalEntryKind.RegularFile, target);
                if (!targetBefore.SameObject(targetAtPublish)
                    || !targetBefore.SamePermissions(targetAtPublish))
                {
                    if (expectation is AtomicFileTargetExpectation.ExistingExpectation)
                    {
                        throw new AtomicFileExpectationException(
                            AtomicFileExpectationKind.Existing,
                            $"atomic guarded target changed before publication: {target}");
                    }

                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic replace target changed before publication: {target}");
                }

                Exception? publishFreshnessFailure = null;
                if (expectation is AtomicFileTargetExpectation.ExistingExpectation existingAtPublish
                    && !MatchesExistingExpectation(
                        existingAtPublish,
                        target,
                        targetAtPublish,
                        out publishFreshnessFailure))
                {
                    throw new AtomicFileExpectationException(
                        AtomicFileExpectationKind.Existing,
                        $"atomic guarded target version changed before publication: {target}",
                        publishFreshnessFailure);
                }

                try
                {
                    hooks.BeforeReplaceOperation?.Invoke(staging, target);
                    ValidatePublicationParent(
                        parent,
                        parentBefore,
                        requirePrivate: permissions == AtomicFilePermissions.OwnerOnly);
                    OwnerOnlyPath.ValidateDirectory(stagingDirectory, stagingDirectoryIdentity);
                    targetParentAuthority = AtomicPublicationDirectory.Open(
                        parent,
                        parentBefore,
                        requirePrivate: permissions == AtomicFilePermissions.OwnerOnly);
                    stagingDirectoryAuthority = AtomicPublicationDirectory.Open(
                        stagingDirectory,
                        stagingDirectoryIdentity.Entry,
                        requirePrivate: true);
                    hooks.BeforePublicationSyscall?.Invoke(staging, target);
                    if (OperatingSystem.IsWindows())
                    {
                        var stagingBeforeSyscall = stagingDirectoryAuthority.Inspect(
                            Path.GetFileName(staging));
                        PathSecurity.Require(
                            stagingBeforeSyscall,
                            LocalEntryKind.RegularFile,
                            staging);
                        if (!stagingAtPublish.SameObject(stagingBeforeSyscall)
                            || !stagingAtPublish.SamePermissions(stagingBeforeSyscall))
                        {
                            throw new LocalPathSecurityException(
                                LocalPathSecurityFailure.IdentityChanged,
                                $"atomic staging file changed in the publication syscall gap: {staging}");
                        }

                        RequireContentSnapshotAtPath(
                            staging,
                            stagingBeforeSyscall,
                            stagingSnapshot);
                    }

                    publicationCapture?.StartPublication();
                    displacedPath = ReplaceExisting(
                        staging,
                        target,
                        displaced,
                        stagingDirectoryAuthority,
                        targetParentAuthority,
                        stagingAtPublish,
                        hooks,
                        out var publishedAtSyscall);
                    published = true;
                    publishedPermissions = publishedAtSyscall;
                    hooks.AfterPublicationSyscallBeforeReceipt?.Invoke(staging, target);
                    var targetAfterSyscall = targetParentAuthority.Inspect(fileName);
                    PathSecurity.Require(targetAfterSyscall, LocalEntryKind.RegularFile, target);
                    if (!stagingAtPublish.SameObject(targetAfterSyscall))
                    {
                        throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            $"atomic replace syscall published an unexpected target entry: {target}");
                    }

                    publishedPermissions = targetAfterSyscall;
                    if (OperatingSystem.IsWindows()
                        && permissions == AtomicFilePermissions.PreserveExisting
                        && !targetBefore.SamePermissions(targetAfterSyscall))
                    {
                        // #1249：Windows File.Replace 不保留被替换文件的 DACL，PreserveExisting 的
                        // 权威是原目标，所以 syscall 之后把发布前已验证的 DACL 写回 target 并复核。
                        targetAfterSyscall = RestorePreservedTargetPermissions(
                            target,
                            targetBefore,
                            targetAfterSyscall,
                            targetParentAuthority);
                        publishedPermissions = targetAfterSyscall;
                    }

                    var receiptPermissionsMatch = permissions == AtomicFilePermissions.OwnerOnly
                        ? PathSecurity.IsPrivate(targetAfterSyscall)
                        : targetBefore.SamePermissions(targetAfterSyscall);
                    if (!receiptPermissionsMatch)
                    {
                        throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.Permissions,
                            $"atomic replace syscall published unexpected target permissions: {target}");
                    }

                    publicationCapture?.Publish(
                        target,
                        new LocalPathIdentity(LocalEntryKind.RegularFile, targetAfterSyscall));
                    hooks.AfterPublicationSyscall?.Invoke(staging, target);
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            stagingAuthority = OpenContentAuthority(
                                target,
                                stagingAtPublish);
                        }

                        if (OperatingSystem.IsWindows()
                            || expectation is AtomicFileTargetExpectation.ExistingExpectation)
                        {
                            var publishedAuthority = stagingAuthority
                                ?? throw new IOException(
                                    "atomic publication has no exact published content authority");
                            RequireContentSnapshot(
                                publishedAuthority,
                                target,
                                stagingAtPublish,
                                stagingSnapshot,
                                requirePath: true);
                        }
                    }
                    catch (LocalPathSecurityException)
                        when (expectation is AtomicFileTargetExpectation.ExistingExpectation)
                    {
                        publishedContentChanged = true;
                        throw;
                    }

                    hooks.AfterReplaceOperation?.Invoke(staging, target);
                    targetParentAuthority.ValidatePath();
                    stagingDirectoryAuthority.ValidatePath();
                }
                catch (Exception replaceFailure) when (!IsFatal(replaceFailure))
                {
                    var displacedCandidates = displacedPath is null
                        ? new[] { displaced, staging }
                        : new[] { displacedPath };
                    var actualDisplacedPath = displacedCandidates[0];
                    var actualDisplacedName = Path.GetFileName(actualDisplacedPath);
                    LocalEntry targetAfterFailure;
                    LocalEntry displacedAfterFailure;
                    try
                    {
                        targetAfterFailure = InspectPublicationEntry(
                            targetParentAuthority,
                            fileName,
                            target);
                        displacedAfterFailure = LocalEntry.Missing;
                        foreach (var candidatePath in displacedCandidates)
                        {
                            var candidateName = Path.GetFileName(candidatePath);
                            var candidate = InspectPublicationEntry(
                                stagingDirectoryAuthority,
                                candidateName,
                                candidatePath);
                            if (targetBefore.SameObject(candidate))
                            {
                                actualDisplacedPath = candidatePath;
                                actualDisplacedName = candidateName;
                                displacedAfterFailure = candidate;
                                break;
                            }

                            if (string.Equals(candidatePath, displacedCandidates[0], StringComparison.Ordinal))
                            {
                                displacedAfterFailure = candidate;
                            }
                        }
                    }
                    catch (Exception stateFailure) when (!IsFatal(stateFailure))
                    {
                        if (expectation is AtomicFileTargetExpectation.ExistingExpectation)
                        {
                            var expectationFailure = new AtomicFileExpectationException(
                                AtomicFileExpectationKind.Existing,
                                $"atomic guarded target state could not be verified after publication failed: {target}",
                                replaceFailure);
                            expectationFailure.Data[RollbackFailureDataKey] = stateFailure;
                            throw expectationFailure;
                        }

                        throw;
                    }

                    Exception? freshnessExceptionAfterReplaceFailure = null;
                    var freshnessFailedAfterReplaceFailure =
                        expectation is AtomicFileTargetExpectation.ExistingExpectation existingAfterFailure
                        && targetAfterFailure.Kind == LocalEntryKind.RegularFile
                        && existingAfterFailure.Identity.Entry.SameObject(targetAfterFailure)
                        && !MatchesExistingExpectation(
                            existingAfterFailure,
                            target,
                            targetAfterFailure,
                            out freshnessExceptionAfterReplaceFailure);
                    var targetRemainsExpected = targetBefore.SameObject(targetAfterFailure)
                        && targetBefore.SamePermissions(targetAfterFailure)
                        && !freshnessFailedAfterReplaceFailure;
                    if (targetRemainsExpected && !published)
                    {
                        ExceptionDispatchInfo.Capture(replaceFailure).Throw();
                    }

                    Exception? displacedFreshnessAfterFailure = null;
                    var displacedIsExpected = targetBefore.SameObject(displacedAfterFailure)
                        && targetBefore.SamePermissions(displacedAfterFailure)
                        && (expectation is not AtomicFileTargetExpectation.ExistingExpectation existingDisplaced
                            || MatchesExistingExpectation(
                                existingDisplaced,
                                actualDisplacedPath,
                                displacedAfterFailure,
                                out displacedFreshnessAfterFailure));
                    Exception? contentAuthorityRecoveryFailure = null;
                    if (stagingAuthority is null
                        && stagingAtPublish.SameObject(targetAfterFailure))
                    {
                        try
                        {
                            stagingAuthority = OpenContentAuthority(
                                target,
                                targetAfterFailure,
                                stagingSnapshot);
                        }
                        catch (Exception authorityFailure) when (!IsFatal(authorityFailure))
                        {
                            contentAuthorityRecoveryFailure = authorityFailure;
                        }
                    }

                    var identityFailure = expectation is AtomicFileTargetExpectation.ExistingExpectation
                        ? new AtomicFileExpectationException(
                            AtomicFileExpectationKind.Existing,
                            $"atomic guarded target changed in the publication syscall gap: {target}",
                            freshnessExceptionAfterReplaceFailure
                                ?? displacedFreshnessAfterFailure
                                ?? replaceFailure)
                        : replaceFailure is LocalPathSecurityException
                            ? replaceFailure
                            : new LocalPathSecurityException(
                                LocalPathSecurityFailure.IdentityChanged,
                                $"atomic replace target changed in the publication syscall gap: {target}",
                                replaceFailure);
                    try
                    {
                        if (publishedContentChanged
                            && expectation is AtomicFileTargetExpectation.ExistingExpectation
                            && displacedIsExpected)
                        {
                            preservedWinnerAuthority = OpenObservedContentAuthority(
                                target,
                                targetAfterFailure,
                                out preservedWinnerIdentity,
                                out preservedWinnerSnapshot);
                            displacedPath = actualDisplacedPath;
                            displacedIdentity = new LocalPathIdentity(
                                LocalEntryKind.RegularFile,
                                displacedAfterFailure);
                            cleanupExpectedDisplacedAfterFailure = true;
                        }
                        else if (stagingAtPublish.SameObject(targetAfterFailure)
                            && displacedIsExpected)
                        {
                            if (stagingAuthority is null)
                            {
                                throw contentAuthorityRecoveryFailure
                                    ?? new IOException(
                                        "atomic rollback could not recover exact published content authority");
                            }

                            if (stagingDirectoryAuthority is null
                                || targetParentAuthority is null)
                            {
                                throw new IOException(
                                    "atomic rollback has no stable publication directory authority");
                            }

                            RollBackReplacement(
                                target,
                                staging,
                                stagingAtPublish,
                                actualDisplacedPath,
                                displacedAfterFailure,
                                ref stagingAuthority,
                                stagingSnapshot,
                                hooks,
                                targetParentAuthority,
                                stagingDirectoryAuthority,
                                publishedPermissions);
                            published = false;
                        }
                        else if (stagingDirectoryAuthority is not null
                            && targetParentAuthority is not null
                            && targetAfterFailure.Kind == LocalEntryKind.Missing
                            && displacedIsExpected)
                        {
                            RestoreDisplacedTarget(
                                target,
                                targetBefore,
                                actualDisplacedPath,
                                displacedAfterFailure,
                                targetParentAuthority,
                                stagingDirectoryAuthority);
                            published = false;
                        }
                        else if (published)
                        {
                            throw new LocalPathSecurityException(
                                LocalPathSecurityFailure.IdentityChanged,
                                "atomic replace could not safely roll back changed publication entries");
                        }
                    }
                    catch (Exception rollbackFailure) when (!IsFatal(rollbackFailure))
                    {
                        identityFailure.Data[RollbackFailureDataKey] = rollbackFailure;
                    }

                    ExceptionDispatchInfo.Capture(identityFailure).Throw();
                }
                var displacedAfterReplace = stagingDirectoryAuthority.Inspect(Path.GetFileName(displacedPath));
                Exception? displacedFreshnessFailure = null;
                var freshnessFailedAfterReplace =
                    expectation is AtomicFileTargetExpectation.ExistingExpectation existingAfterReplace
                    && displacedAfterReplace.Kind == LocalEntryKind.RegularFile
                    && existingAfterReplace.Identity.Entry.SameObject(displacedAfterReplace)
                    && !MatchesExistingExpectation(
                        existingAfterReplace,
                        displacedPath,
                        displacedAfterReplace,
                        out displacedFreshnessFailure);
                if (!targetBefore.SameObject(displacedAfterReplace)
                    || !targetBefore.SamePermissions(displacedAfterReplace)
                    || freshnessFailedAfterReplace)
                {
                    var identityFailure = expectation is AtomicFileTargetExpectation.ExistingExpectation
                        ? new AtomicFileExpectationException(
                            AtomicFileExpectationKind.Existing,
                            $"atomic guarded publication displaced a different target than the validated entry: {target}",
                            displacedFreshnessFailure)
                        : (IOException)new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            $"atomic replace displaced a different target than the validated entry: {target}");
                    try
                    {
                        RollBackReplacement(
                            target,
                            staging,
                            stagingAtPublish,
                            displacedPath,
                            displacedAfterReplace,
                            ref stagingAuthority,
                            stagingSnapshot,
                            hooks,
                            targetParentAuthority,
                            stagingDirectoryAuthority,
                            publishedPermissions);
                        published = false;
                    }
                    catch (Exception rollbackFailure)
                    {
                        identityFailure.Data[RollbackFailureDataKey] = rollbackFailure;
                    }

                    throw identityFailure;
                }

                displacedIdentity = new LocalPathIdentity(LocalEntryKind.RegularFile, displacedAfterReplace);
            }

            hooks.AfterPublication?.Invoke(staging, target);
            targetParentAuthority?.ValidatePath();
            stagingDirectoryAuthority?.ValidatePath();
            PathSecurity.RequireOwnerControlledDirectoryChain(parent);
            var parentAfter = PathSecurity.Inspect(parent);
            PathSecurity.Require(parentAfter, LocalEntryKind.Directory, parent);
            if (!parentBefore.SameObject(parentAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic target parent changed during publication: {parent}");
            }

            if (permissions == AtomicFilePermissions.OwnerOnly
                && !PathSecurity.IsPrivate(parentAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic target parent is not owner-only after publication: {parent}");
            }

            var targetAfter = PathSecurity.Inspect(target);
            PathSecurity.Require(targetAfter, LocalEntryKind.RegularFile, target);
            if (!stagingAtPublish.SameObject(targetAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"published target changed before post-publication validation: {target}");
            }
            if (permissions == AtomicFilePermissions.OwnerOnly)
            {
                if (!PathSecurity.IsPrivate(targetAfter))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.Permissions,
                        $"published target is not owner-only: {target}");
                }
            }
            else if (targetBefore.Kind == LocalEntryKind.RegularFile
                && !targetBefore.SamePermissions(targetAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"published target did not preserve its permissions: {target}");
            }
        }
        catch (Exception ex)
        {
            operationFailure = ex;
        }

        Exception? cleanupFailure = null;
        try
        {
            stagingDirectoryAuthority?.Dispose();
            targetParentAuthority?.Dispose();
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            cleanupFailure = ex;
        }

        try
        {
            hooks.BeforeCleanup?.Invoke();
            if (!published)
            {
                DeleteFileIfOwned(
                    staging,
                    stagingIdentity,
                    stagingSnapshot,
                    stagingAuthority);
            }

            if (displacedPath is not null)
            {
                if (operationFailure is null)
                {
                    DeleteFileIfOwned(displacedPath, displacedIdentity);
                }
                else if (cleanupExpectedDisplacedAfterFailure)
                {
                    RequireObservedContentAuthority(
                        preservedWinnerAuthority
                            ?? throw new IOException(
                                $"atomic cleanup has no authority for preserved winner: {target}"),
                        target,
                        preservedWinnerIdentity
                            ?? throw new IOException(
                                $"atomic cleanup has no identity for preserved winner: {target}"),
                        preservedWinnerSnapshot
                            ?? throw new IOException(
                                $"atomic cleanup has no snapshot for preserved winner: {target}"));
                    DeleteExpectedDisplacedFile(
                        displacedPath,
                        displacedIdentity
                            ?? throw new IOException(
                                $"atomic cleanup has no identity for displaced file: {displacedPath}"),
                        expectation as AtomicFileTargetExpectation.ExistingExpectation);
                    RequireObservedContentAuthority(
                        preservedWinnerAuthority,
                        target,
                        preservedWinnerIdentity,
                        preservedWinnerSnapshot);
                }
            }

        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            cleanupFailure = ex;
        }

        try
        {
            preservedWinnerAuthority?.Dispose();
            stagingAuthority?.Dispose();
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            cleanupFailure ??= ex;
        }

        try
        {
            DeleteDirectoryIfOwned(stagingDirectory, stagingDirectoryIdentity, hooks);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            cleanupFailure ??= ex;
        }

        if (operationFailure is not null)
        {
            if (cleanupFailure is not null)
            {
                operationFailure.Data[CleanupFailureDataKey] = cleanupFailure;
            }

            ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }

        if (cleanupFailure is not null)
        {
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    /// <summary>POSIX 回滚交换槽位被持续抢占时允许的额外换回次数上限。</summary>
    private const int MaxRollbackExchangeRecovery = 4;

    /// <summary>
    /// 把一个已在发布前验证过的 DACL 重新写回已被 replace syscall 改写的 target（#1249）。
    /// </summary>
    /// <remarks>
    /// Windows 的 <c>File.Replace</c>（<c>ReplaceFileW</c>）<b>不</b>保留被替换文件的 DACL：
    /// 它取「被替换条目的非继承 ACE + 替换条目当前所在目录的继承 ACE」，并用替换条目
    /// 所在目录（即私有 staging 目录）的 ACL 重新继承。目标 DACL 全部来自父目录继承时
    /// （git 检出的普通文件就是这种），发布后只剩下 staging 目录那条 owner-only ACE——
    /// 于是 receipt 复核如实报出权限不一致，而回滚的 syscall-gap 比对同样失配，结果
    /// 就是“发布已经发生、错误被报出、<c>.staging-*</c> 与 displaced 留在用户仓库里”。
    /// <para>
    /// 因此这里在 syscall 之后把发布前已验证的 DACL 原样写回。写入前后都以
    /// <c>READ_CONTROL | WRITE_DAC</c> handle 复核 identity，写完要求与预期 DACL
    /// 语义等价；打开、写入或复核任一失败均 fail closed（抛错后由调用方的回滚/清理
    /// 路径处理，回滚期望由调用方另外维护）。
    /// </para>
    /// </remarks>
    /// <param name="target">发布后的 target 路径。</param>
    /// <param name="expected">要求恢复成的 entry（携带已验证的 Windows DACL）。</param>
    /// <param name="published">本次 replace syscall 产出的 target entry。</param>
    /// <param name="targetParentAuthority">target 的 stable parent authority。</param>
    /// <returns>DACL 写回并复核后的 target entry。</returns>
    private static LocalEntry RestorePreservedTargetPermissions(
        string target,
        LocalEntry expected,
        LocalEntry published,
        AtomicPublicationDirectory targetParentAuthority)
    {
        using (var authority = WindowsPathSecurity.OpenDaclAuthority(target))
        {
            var opened = WindowsPathSecurity.Inspect(authority);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, target);
            if (!published.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic DACL restore opened an unexpected target entry: {target}");
            }

            WindowsPathSecurity.RestoreDacl(
                authority,
                expected.WindowsSecurity
                    ?? throw new IOException(
                        $"atomic DACL restore has no captured Windows DACL: {target}"));

            var restored = WindowsPathSecurity.Inspect(authority);
            PathSecurity.Require(restored, LocalEntryKind.RegularFile, target);
            if (!opened.SameObject(restored) || !expected.SamePermissions(restored))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic DACL restore did not reproduce the expected target permissions: {target}");
            }
        }

        var after = targetParentAuthority.Inspect(Path.GetFileName(target));
        PathSecurity.Require(after, LocalEntryKind.RegularFile, target);
        if (!published.SameObject(after) || !expected.SamePermissions(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic DACL restore changed the published target entry: {target}");
        }

        return after;
    }

    private static void RollBackReplacement(
        string target,
        string publishedPath,
        LocalEntry publishedEntry,
        string displaced,
        LocalEntry displacedEntry,
        ref FileStream? publishedAuthority,
        AtomicFileContentSnapshot publishedSnapshot,
        AtomicFileTestHooks hooks,
        AtomicPublicationDirectory targetParentAuthority,
        AtomicPublicationDirectory displacedParentAuthority,
        LocalEntry? publishedPermissions)
    {
        var targetName = Path.GetFileName(target);
        var publishedName = Path.GetFileName(publishedPath);
        var displacedName = Path.GetFileName(displaced);
        var targetBeforeRollback = targetParentAuthority.Inspect(targetName);
        PathSecurity.Require(targetBeforeRollback, LocalEntryKind.RegularFile, target);
        if (!publishedEntry.SameObject(targetBeforeRollback))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic replace target changed before rollback: {target}");
        }

        var displacedBeforeRollback = displacedParentAuthority.Inspect(displacedName);
        if (displacedBeforeRollback.Kind == LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Missing,
                $"atomic displaced target is missing before rollback: {displaced}");
        }

        if (!displacedEntry.SameObject(displacedBeforeRollback))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic displaced target changed before rollback: {displaced}");
        }

        var authority = publishedAuthority
            ?? throw new IOException("atomic rollback has no exact published content authority");
        if (OperatingSystem.IsWindows())
        {
            RequireContentSnapshot(
                authority,
                target,
                targetBeforeRollback,
                publishedSnapshot,
                requirePath: true);
            authority.Dispose();
            publishedAuthority = null;
        }

        hooks.BeforeRollback?.Invoke(target, displaced);
        var publishedAtRollback = targetParentAuthority.Inspect(targetName);
        PathSecurity.Require(publishedAtRollback, LocalEntryKind.RegularFile, target);
        // 预期 DACL 是调用方最后亲自写定并复核过的那个（#1249）：Windows 的 replace syscall
        // 不保留被替换文件的 DACL，拿 displaced 条目的 DACL 当预期会在回滚前就失配，
        // 把一个可用的回滚拒掉、把用户的原始内容留在 .staging-* 里。
        var expectedPublishedPermissions = publishedPermissions ?? publishedEntry;
        if (!publishedEntry.SameObject(publishedAtRollback)
            || !expectedPublishedPermissions.SamePermissions(publishedAtRollback))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic published target changed in the rollback syscall gap: {target}");
        }

        if (OperatingSystem.IsWindows())
        {
            RequireContentSnapshotAtPath(
                target,
                publishedAtRollback,
                publishedSnapshot);
        }
        else
        {
            RequireContentSnapshot(
                authority,
                target,
                publishedAtRollback,
                publishedSnapshot,
                requirePath: false);
        }
        var displacedAtRollback = displacedParentAuthority.Inspect(displacedName);
        if (!displacedEntry.SameObject(displacedAtRollback)
            || !displacedEntry.SamePermissions(displacedAtRollback))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic displaced target changed in the rollback syscall gap: {displaced}");
        }

        if (OperatingSystem.IsWindows())
        {
            var rollbackBackup = Path.Combine(
                Path.GetDirectoryName(displaced)
                    ?? throw new IOException($"atomic displaced target has no parent directory: {displaced}"),
                $"rollback-{Guid.NewGuid():N}.backup");
            var rollbackBackupName = Path.GetFileName(rollbackBackup);
            File.Replace(displaced, target, rollbackBackup);
            var restoredTarget = targetParentAuthority.Inspect(targetName);
            if (!displacedEntry.SameObject(restoredTarget))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic Windows rollback did not restore the displaced target: {target}");
            }

            if (!displacedEntry.SamePermissions(restoredTarget))
            {
                // 同一次 syscall 也改写了恢复回来的 DACL（#1249）：把 displaced 条目的 DACL
                // 原样写回，用户的原文件不能因为一次失败写入而静默丢掉继承来的授权。
                RestorePreservedTargetPermissions(
                    target,
                    displacedEntry,
                    restoredTarget,
                    targetParentAuthority);
            }

            var rollbackPreserved = displacedParentAuthority.Inspect(rollbackBackupName);
            PathSecurity.Require(rollbackPreserved, LocalEntryKind.RegularFile, rollbackBackup);
            if (!publishedEntry.SameObject(rollbackPreserved))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic Windows rollback preserved an unexpected target instead of the published entry: {rollbackBackup}");
            }

            if (!AtomicPublicationDirectory.MoveFileNoReplace(
                    displacedParentAuthority,
                    rollbackBackupName,
                    rollbackBackup,
                    displacedParentAuthority,
                    publishedName,
                    publishedPath))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic Windows rollback staging path raced with recovery: {publishedPath}");
            }

            var restoredPublished = displacedParentAuthority.Inspect(publishedName);
            if (!publishedEntry.SameObject(restoredPublished))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic Windows rollback did not preserve the published entry for cleanup: {publishedPath}");
            }

            publishedAuthority = OpenContentAuthority(
                publishedPath,
                restoredPublished,
                publishedSnapshot);
        }
        else
        {
            // POSIX 用第二次 RENAME_EXCHANGE 把两个名字换回（staging 槽位落回发布
            // entry、target 恢复为 displaced entry）。renameat2 没有 expected-inode
            // 条件形式，上面的复核与 Exchange 之间存在 syscall gap：same-euid 竞争
            // 者若把已提交的 winner rename 到 target，无条件交换会把 winner 挤进
            // 私有 staging 槽位、静默撤销它在 target 上的已提交公开名。
            // 缓解：每次交换后立即复核 staging 槽位——槽位装回发布 entry 即回滚
            // 到位；槽位里是 displaced entry 说明上一轮交换已把竞争者的文件放回
            // target（winner 保留），按回滚失败如实上报；槽位里是其它 inode 时把
            // 槽位内容再换回 target，保住竞争者的已提交公开名。交换有界，耗尽或
            // 槽位被掏空即 fail closed。
            for (var exchangeRecovery = 0; ; exchangeRecovery++)
            {
                hooks.BeforeRollbackExchange?.Invoke(displaced, target);
                AtomicPublicationDirectory.Exchange(
                    displacedParentAuthority,
                    displacedName,
                    displaced,
                    targetParentAuthority,
                    targetName,
                    target);

                var slotAfterExchange = displacedParentAuthority.Inspect(displacedName);
                if (publishedEntry.SameObject(slotAfterExchange))
                {
                    break;
                }

                if (displacedEntry.SameObject(slotAfterExchange))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic replace rollback preserved a competing publication: {target}");
                }

                if (exchangeRecovery >= MaxRollbackExchangeRecovery)
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"atomic replace rollback could not restore a competing target entry: {target}");
                }
            }
        }

        var restored = targetParentAuthority.Inspect(targetName);
        if (!displacedEntry.SameObject(restored)
            || !displacedEntry.SamePermissions(restored))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic replace rollback did not restore the displaced target: {target}");
        }
    }

    private static bool MatchesExistingExpectation(
        AtomicFileTargetExpectation.ExistingExpectation expectation,
        string candidatePath,
        LocalEntry observed,
        out Exception? freshnessFailure)
    {
        freshnessFailure = null;
        if (observed.Kind != LocalEntryKind.RegularFile
            || !expectation.Identity.Entry.SameObject(observed))
        {
            return false;
        }

        if (expectation.Freshness is not null)
        {
            try
            {
                if (!expectation.Freshness(candidatePath))
                {
                    return false;
                }
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                freshnessFailure = ex;
                return false;
            }
        }

        var afterFreshness = PathSecurity.Inspect(candidatePath);
        return observed.SameObject(afterFreshness)
            && expectation.Identity.Entry.SameObject(afterFreshness);
    }

    private static void ValidatePublicationParent(
        string path,
        LocalEntry expected,
        bool requirePrivate)
    {
        PathSecurity.RequireOwnerControlledDirectoryChain(path);
        var current = PathSecurity.Inspect(path);
        PathSecurity.Require(current, LocalEntryKind.Directory, path);
        if (!expected.SameObject(current))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic publication parent changed in the syscall gap: {path}");
        }

        if (requirePrivate && !PathSecurity.IsPrivate(current))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic publication parent permissions changed in the syscall gap: {path}");
        }
    }

    private static bool IsFatal(Exception exception)
        => exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException;

    private static AtomicFileContentSnapshot CaptureContentSnapshot(
        FileStream authority,
        string path,
        LocalEntry expected,
        bool requirePath = true)
    {
        var opened = PathSecurity.Inspect(authority);
        PathSecurity.Require(opened, LocalEntryKind.RegularFile, path);
        if (!expected.SameObject(opened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic content snapshot opened a replacement file: {path}");
        }

        if (requirePath)
        {
            PathSecurity.RequireHandlePath(authority, path, opened);
        }
        var length = authority.Length;
        var originalPosition = authority.Position;
        authority.Position = 0;
        var digest = SHA256.HashData(authority);
        authority.Position = originalPosition;
        var after = PathSecurity.Inspect(authority);
        PathSecurity.Require(after, LocalEntryKind.RegularFile, path);
        if (requirePath)
        {
            PathSecurity.RequireHandlePath(authority, path, after);
        }
        if (!opened.SameObject(after)
            || authority.Length != length)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic file changed while its content snapshot was captured: {path}");
        }

        return new AtomicFileContentSnapshot(length, digest);
    }

    private static FileStream OpenContentAuthority(
        string path,
        LocalEntry expected)
    {
        FileStream? authority = null;
        try
        {
            authority = OwnerOnlyPath.OpenFile(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.SequentialScan,
                tightenPermissions: false);
            var opened = PathSecurity.Inspect(authority);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, path);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic content authority reopened a replacement file: {path}");
            }

            var result = authority;
            authority = null;
            return result;
        }
        finally
        {
            authority?.Dispose();
        }
    }

    private static FileStream OpenContentAuthority(
        string path,
        LocalEntry expected,
        AtomicFileContentSnapshot snapshot)
    {
        var authority = OpenContentAuthority(path, expected);
        try
        {
            RequireContentSnapshot(authority, path, expected, snapshot);
            return authority;
        }
        catch
        {
            authority.Dispose();
            throw;
        }
    }

    private static FileStream OpenObservedContentAuthority(
        string path,
        LocalEntry expected,
        out LocalPathIdentity identity,
        out AtomicFileContentSnapshot snapshot)
    {
        var authority = OpenContentAuthority(path, expected);
        try
        {
            var opened = PathSecurity.Inspect(authority);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, path);
            if (!expected.SamePermissions(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"atomic preserved winner permissions changed while authority was captured: {path}");
            }

            snapshot = CaptureContentSnapshot(authority, path, opened);
            var after = PathSecurity.Inspect(authority);
            PathSecurity.Require(after, LocalEntryKind.RegularFile, path);
            if (!opened.SameObject(after) || !opened.SamePermissions(after))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic preserved winner changed while authority was captured: {path}");
            }

            PathSecurity.RequireHandlePath(authority, path, after);
            identity = new LocalPathIdentity(LocalEntryKind.RegularFile, after);
            return authority;
        }
        catch
        {
            authority.Dispose();
            throw;
        }
    }

    private static void RequireContentSnapshotAtPath(
        string path,
        LocalEntry expected,
        AtomicFileContentSnapshot snapshot)
    {
        using var authority = OpenContentAuthority(path, expected);
        var opened = PathSecurity.Inspect(authority);
        PathSecurity.Require(opened, LocalEntryKind.RegularFile, path);
        if (!expected.SamePermissions(opened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic content permissions changed before short-lived validation: {path}");
        }

        RequireContentSnapshot(authority, path, opened, snapshot);
        var after = PathSecurity.Inspect(authority);
        PathSecurity.Require(after, LocalEntryKind.RegularFile, path);
        if (!opened.SameObject(after) || !opened.SamePermissions(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic content changed during short-lived validation: {path}");
        }

        PathSecurity.RequireHandlePath(authority, path, after);
    }

    private static void RequireObservedContentAuthority(
        FileStream authority,
        string path,
        LocalPathIdentity identity,
        AtomicFileContentSnapshot snapshot)
    {
        var before = PathSecurity.Inspect(authority);
        PathSecurity.Require(before, LocalEntryKind.RegularFile, path);
        if (!identity.Entry.SameObject(before) || !identity.Entry.SamePermissions(before))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic preserved winner changed before displaced cleanup: {path}");
        }

        RequireContentSnapshot(authority, path, before, snapshot);
        var after = PathSecurity.Inspect(authority);
        PathSecurity.Require(after, LocalEntryKind.RegularFile, path);
        if (!identity.Entry.SameObject(after) || !identity.Entry.SamePermissions(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic preserved winner changed during displaced cleanup: {path}");
        }

        PathSecurity.RequireHandlePath(authority, path, after);
    }

    private static void RequireContentSnapshot(
        FileStream authority,
        string path,
        LocalEntry expected,
        AtomicFileContentSnapshot snapshot,
        bool requirePath = true)
    {
        var current = CaptureContentSnapshot(authority, path, expected, requirePath);
        if (current.Length != snapshot.Length
            || !CryptographicOperations.FixedTimeEquals(current.Digest, snapshot.Digest))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic published file contents changed before identity-bound cleanup: {path}");
        }
    }

    private static string ReplaceExisting(
        string staging,
        string target,
        string displaced,
        AtomicPublicationDirectory stagingParentAuthority,
        AtomicPublicationDirectory targetParentAuthority,
        LocalEntry stagingAtPublish,
        AtomicFileTestHooks hooks,
        out LocalEntry publishedEntry)
    {
        var isWindows = OperatingSystem.IsWindows();
        var targetName = Path.GetFileName(target);
        // 只有 Windows 会被外部组件短暂持有的 target 句柄拒绝替换；其它平台首次失败即上抛。
        var retryTransientHolds = isWindows || hooks.ForceTransientReplaceRetry;
        for (var attempt = 1; ; attempt++)
        {
            Exception transientHold;
            try
            {
                hooks.BeforeReplaceSyscallAttempt?.Invoke(staging, target);
                if (isWindows)
                {
                    File.Replace(staging, target, displaced);
                    // syscall 自己的产物在这里就地捕获（#1249）：发布后的 DACL 只有这一刻
                    // 还没被任何 hook 或失败处理动过，失败回滚的 syscall-gap 复核需要它。
                    publishedEntry = targetParentAuthority.Inspect(targetName);
                    return displaced;
                }

                AtomicPublicationDirectory.Exchange(
                    stagingParentAuthority,
                    Path.GetFileName(staging),
                    staging,
                    targetParentAuthority,
                    targetName,
                    target);
                publishedEntry = targetParentAuthority.Inspect(targetName);
                return staging;
            }
            catch (Exception failure)
                when (retryTransientHolds
                    && attempt <= AtomicReplaceRetry.MaxRetries
                    && AtomicReplaceRetry.IsTransientHold(failure))
            {
                transientHold = failure;
            }

            RequireStableReplacementSource(
                staging,
                displaced,
                stagingAtPublish,
                stagingParentAuthority,
                transientHold);
            AtomicReplaceRetry.WaitBeforeRetry(attempt, hooks.ReplaceRetryDelay);
        }
    }

    // 重试窗口内既不重写也不重开 staging：只用已持有的 stable parent authority 复核
    // identity 与 permissions，让替换源始终是同一个 pre-syscall 已验证的 sibling。
    private static void RequireStableReplacementSource(
        string staging,
        string displaced,
        LocalEntry stagingAtPublish,
        AtomicPublicationDirectory stagingParentAuthority,
        Exception transientHold)
    {
        var stagingBetweenRetries = stagingParentAuthority.Inspect(Path.GetFileName(staging));
        PathSecurity.Require(stagingBetweenRetries, LocalEntryKind.RegularFile, staging);
        if (!stagingAtPublish.SameObject(stagingBetweenRetries)
            || !stagingAtPublish.SamePermissions(stagingBetweenRetries))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic staging file changed between bounded replace retries: {staging}",
                transientHold);
        }

        if (stagingParentAuthority.Inspect(Path.GetFileName(displaced)).Kind != LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic displaced sibling appeared between bounded replace retries: {displaced}",
                transientHold);
        }
    }

    private static void RestoreDisplacedTarget(
        string target,
        LocalEntry targetEntry,
        string displaced,
        LocalEntry displacedEntry,
        AtomicPublicationDirectory targetParentAuthority,
        AtomicPublicationDirectory displacedParentAuthority)
    {
        var targetName = Path.GetFileName(target);
        var displacedName = Path.GetFileName(displaced);
        var targetBeforeRestore = targetParentAuthority.Inspect(targetName);
        if (targetBeforeRestore.Kind != LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic replace target reappeared before partial-failure recovery: {target}");
        }

        var displacedBeforeRestore = displacedParentAuthority.Inspect(displacedName);
        PathSecurity.Require(displacedBeforeRestore, LocalEntryKind.RegularFile, displaced);
        if (!displacedEntry.SameObject(displacedBeforeRestore)
            || !displacedEntry.SamePermissions(displacedBeforeRestore))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic displaced target changed before partial-failure recovery: {displaced}");
        }

        if (!AtomicPublicationDirectory.MoveFileNoReplace(
                displacedParentAuthority,
                displacedName,
                displaced,
                targetParentAuthority,
                targetName,
                target))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic replace target raced with partial-failure recovery: {target}");
        }

        var restored = targetParentAuthority.Inspect(targetName);
        PathSecurity.Require(restored, LocalEntryKind.RegularFile, target);
        if (!targetEntry.SameObject(restored)
            || !targetEntry.SamePermissions(restored)
            || displacedParentAuthority.Inspect(displacedName).Kind != LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic partial-failure recovery did not restore the displaced target: {target}");
        }

    }

    private static LocalEntry InspectPublicationEntry(
        AtomicPublicationDirectory? authority,
        string name,
        string path)
        => authority is null ? PathSecurity.Inspect(path) : authority.Inspect(name);

    internal static bool ShouldApplyExistingPermissionsToStaging(
        AtomicFilePermissions permissions,
        bool targetExists,
        bool isWindows)
        => permissions == AtomicFilePermissions.PreserveExisting
            && targetExists
            && !isWindows;

    private static void DeleteFileIfOwned(
        string path,
        LocalPathIdentity? identity,
        AtomicFileContentSnapshot? snapshot = null,
        FileStream? authority = null)
    {
        if (identity is null)
        {
            var entry = PathSecurity.Inspect(path);
            if (entry.Kind != LocalEntryKind.Missing)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic cleanup has no identity for an existing staging file: {path}");
            }

            return;
        }

        if (snapshot is not null)
        {
            var entry = PathSecurity.Inspect(path);
            if (entry.Kind == LocalEntryKind.Missing)
            {
                return;
            }

            PathSecurity.Require(entry, LocalEntryKind.RegularFile, path);
            if (!identity.Entry.SameObject(entry))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"atomic cleanup refused a replacement staging file: {path}");
            }

            FileStream? reopenedAuthority = null;
            try
            {
                if (authority is null)
                {
                    reopenedAuthority = OpenContentAuthority(path, entry, snapshot);
                    authority = reopenedAuthority;
                }
                else
                {
                    RequireContentSnapshot(authority, path, entry, snapshot);
                }

                OwnerOnlyPath.DeleteFile(path, identity);
                return;
            }
            finally
            {
                reopenedAuthority?.Dispose();
            }
        }

        OwnerOnlyPath.DeleteFile(path, identity);
    }

    private static void DeleteExpectedDisplacedFile(
        string path,
        LocalPathIdentity identity,
        AtomicFileTargetExpectation.ExistingExpectation? expectation)
    {
        using var authority = OpenContentAuthority(path, identity.Entry);
        var opened = PathSecurity.Inspect(authority);
        PathSecurity.Require(opened, LocalEntryKind.RegularFile, path);
        if (!identity.Entry.SamePermissions(opened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"atomic displaced cleanup permissions changed before deletion: {path}");
        }

        var snapshot = CaptureContentSnapshot(authority, path, opened);
        if (expectation is not null
            && !MatchesExistingExpectation(
                expectation,
                path,
                opened,
                out var freshnessFailure))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic displaced cleanup refused a stale replacement: {path}",
                freshnessFailure);
        }

        DeleteFileIfOwned(path, identity, snapshot, authority);
    }

    private static void DeleteDirectoryIfOwned(
        string path,
        LocalPathIdentity? identity,
        AtomicFileTestHooks hooks)
    {
        if (identity is null)
        {
            PathSecurity.RequireOwnerControlledDirectoryChain(path);
            if (PathSecurity.Inspect(path).Kind == LocalEntryKind.Missing)
            {
                return;
            }

            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"atomic cleanup has no identity for an existing staging directory: {path}");
        }

        OwnerOnlyPath.DeleteDirectory(
            path,
            identity,
            new OwnerOnlyPathTestHooks
            {
                BeforeDeleteLinearization = hooks.BeforeDirectoryDeleteLinearization,
                AfterDeleteQuarantineMove = hooks.AfterDirectoryDeleteQuarantineMove,
                BeforeDeleteQuarantineCleanup = hooks.BeforeDirectoryDeleteQuarantineCleanup,
            });
    }
}

internal sealed record AtomicFileContentSnapshot(long Length, byte[] Digest);

internal sealed class AtomicFileTestHooks
{
    internal static readonly AtomicFileTestHooks None = new();

    internal Action<string, string>? BeforeFinalValidation { get; init; }

    internal Action<string, string>? AfterPublication { get; init; }

    internal Action<string>? AfterTargetInspection { get; init; }

    internal Action<string>? BeforeTargetTighten { get; init; }

    internal Action<string>? BeforePreservedPermissions { get; init; }

    internal Action<string, string>? BeforePublication { get; init; }

    internal Action<string, string>? BeforeReplaceOperation { get; init; }

    internal Action<string, string>? BeforeRollback { get; init; }

    internal Action? BeforeCleanup { get; init; }

    internal Action<string, string>? BeforeNoReplaceMove { get; init; }

    internal Action<string, string>? BeforePublicationSyscall { get; init; }

    // Runs inside the bounded replace loop, once per replacement attempt.
    internal Action<string, string>? BeforeReplaceSyscallAttempt { get; init; }

    // Injectable backoff clock for the bounded replace retry; real waiting when null.
    internal Action<TimeSpan>? ReplaceRetryDelay { get; init; }

    // Exercises the Windows-only bounded replace retry on other hosts.
    internal bool ForceTransientReplaceRetry { get; init; }

    internal Action<string, string>? AfterPublicationSyscallBeforeReceipt { get; init; }

    internal Action<string, string>? AfterPublicationSyscall { get; init; }

    internal Action<string, string>? AfterReplaceOperation { get; init; }

    // POSIX 回滚：在有界交换循环里、每次 staging↔target Exchange 之前运行一次
    // （check→Exchange 的 syscall gap）。
    internal Action<string, string>? BeforeRollbackExchange { get; init; }

    internal Action<string>? BeforeDirectoryDeleteLinearization { get; init; }

    internal Action<string, string>? AfterDirectoryDeleteQuarantineMove { get; init; }

    // Runs before cleanup validation, not after the final POSIX identity check.
    internal Action<string, string>? BeforeDirectoryDeleteQuarantineCleanup { get; init; }
}
