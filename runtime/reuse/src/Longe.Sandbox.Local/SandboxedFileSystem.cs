using Longe.Core;
using Longe.Fs;
using Longe.Fs.Local;

namespace Longe.Sandbox.Local;

internal sealed class SandboxedFileSystem(SessionSandboxState state) : IFileSystem, IWorldBound, IFsIdentityObservationSource
{
    private readonly LocalFileSystem _inner = new();

    public string WorldId => "local";

    public IDisposable Observe(Action<FsIdentityObservation> observer) => _inner.Observe(observer);

    public void Report(FsIdentityObservation observation) => _inner.Report(observation);

    /// <inheritdoc />
    public string? ProcessPathFromHostPath(string hostPath)
        // 与宿主同一 local 世界，映射照搬本地 provider（上游 fs-sandbox 继承 fs-local）；映射只命名
        // 路径、不授予写权限，不过写门。落到接口缺省 null 会让桌面打开与附件执行路径全部失效。
        => _inner.ProcessPathFromHostPath(hostPath);

    public async ValueTask<FsTarget> ResolveAsync(string path, string? cwd = null, CancellationToken cancellation = default)
        // dsh fs-sandbox 原样继承 fs-local 的 resolve：target key 与本地世界同一 realpath 身份，
        // 这里只保留本世界的 cwd 缺省链。
        => await _inner.ResolveAsync(path, cwd ?? (Path.IsPathFullyQualified(path)
            ? state.WorkspaceRoot : await ResolveDefaultCwdAsync(cancellation).ConfigureAwait(false)), cancellation)
            .ConfigureAwait(false);

    public ValueTask<FsTarget> ResolveWithinAsync(string path, string root, CancellationToken cancellation = default)
        => _inner.ResolveWithinAsync(path, root, cancellation);

    public async ValueTask PreflightWriteAsync(FsTarget target, CancellationToken cancellation = default)
        => _ = await WritableAsync(target, cancellation).ConfigureAwait(false);

    public async ValueTask<byte[]> ReadBytesWithinAsync(string path, string root, int maxBytes, CancellationToken cancellation = default)
    {
        var resolved = await _inner.ResolveWithinAsync(path, root, cancellation).ConfigureAwait(false);
        CheckReadScope(resolved);
        return await _inner.ReadBytesAsync(resolved, maxBytes, cancellation).ConfigureAwait(false);
    }

    public ValueTask<FsInfo?> StatAsync(FsTarget target, CancellationToken cancellation = default)
        => _inner.StatAsync(target, cancellation);

    /// <inheritdoc />
    public async ValueTask<FsPathInfo?> LstatAsync(string path, string? cwd = null, CancellationToken cancellation = default)
        // 只读探查不过写门（与 resolve/stat/read 同一放行规则）；cwd 缺省链与 ResolveAsync 一致。
        => await _inner.LstatAsync(path, cwd ?? (Path.IsPathFullyQualified(path)
            ? state.WorkspaceRoot : await ResolveDefaultCwdAsync(cancellation).ConfigureAwait(false)), cancellation)
            .ConfigureAwait(false);

    private async ValueTask<string> ResolveDefaultCwdAsync(CancellationToken cancellation)
    {
        var session = AmbientSession.Current;
        if (session?.WorkingDirectory is { } workingDirectories)
        {
            return (await workingDirectories.ResolveAsync(session, cancellation).ConfigureAwait(false)).Cwd;
        }

        return session is null
            ? state.WorkspaceRoot
            : throw new InvalidOperationException("The live session has no working-directory service.");
    }

    /// <inheritdoc />
    public bool Contains(FsTarget root, FsTarget target)
        // root/target 都是本世界 ResolveAsync 产出的 canonical key，纯字符串前缀判定。
        => _inner.Contains(root, target);

    public ValueTask<IReadOnlyList<FsDirEntry>> ListAsync(FsTarget target, CancellationToken cancellation = default)
    {
        CheckReadScope(target);
        return _inner.ListAsync(target, cancellation);
    }

    public ValueTask<byte[]> ReadBytesAsync(FsTarget target, int maxBytes, CancellationToken cancellation = default)
    {
        CheckReadScope(target);
        return _inner.ReadBytesAsync(target, maxBytes, cancellation);
    }

    public ValueTask<byte[]> ReadByteRangeAsync(FsTarget target, long offset, int length, CancellationToken cancellation = default)
    {
        CheckReadScope(target);
        return _inner.ReadByteRangeAsync(target, offset, length, cancellation);
    }

    public ValueTask<string> ReadTextAsync(FsTarget target, int? maxBytes = null, CancellationToken cancellation = default)
    {
        CheckReadScope(target);
        return _inner.ReadTextAsync(target, maxBytes, cancellation);
    }

    /// <summary>
    /// 收窄域读门：会话登记了 <see cref="SessionSandboxScope"/> 时，canonical target
    /// 必须在任一声明读根之下——与 seatbelt 对外部子进程同一份边界。target key 是
    /// realpath 身份，项目内指向禁区的符号链接在 resolve 处就已失去掩护。
    /// </summary>
    private void CheckReadScope(FsTarget target)
    {
        // 读门只查询收窄域，不走 policy availability：读不受策略影响（只读探查语义），
        // 域不存在 = 无收窄，读照旧放行（dsh 对齐）。
        if (state.TryGetScope(AmbientSession.Current) is not { } scope)
        {
            return;
        }
        ArgumentNullException.ThrowIfNull(target);
        if (!scope.ReadRoots.Any(root => IsUnder(root, target.TargetKey)))
        {
            throw new SandboxException(
                SandboxErrorCodes.ReadDenied,
                "scoped session may only read under the controller-declared read roots");
        }
    }

    public async ValueTask<FsBytesWriteOutcome> WriteBytesAsync(
        FsTarget target, ReadOnlyMemory<byte> content, FsWriteIntent? intent = null, CancellationToken cancellation = default)
    {
        var session = AmbientSession.Current;
        var gate = session is null ? null : SessionPolicyGate.For(session);
        if (gate is not null) await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var checkedTarget = await WritableAsync(target, cancellation).ConfigureAwait(false);
            return await _inner.WriteBytesAsync(checkedTarget, content, intent, cancellation).ConfigureAwait(false);
        }
        finally
        {
            gate?.Release();
        }
    }

    public async ValueTask<FsWriteOutcome> WriteTextAsync(
        FsTarget target, string content, FsWriteIntent? intent = null, CancellationToken cancellation = default)
    {
        var session = AmbientSession.Current;
        var gate = session is null ? null : SessionPolicyGate.For(session);
        if (gate is not null) await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var checkedTarget = await WritableAsync(target, cancellation).ConfigureAwait(false);
            return await _inner.WriteTextAsync(checkedTarget, content, intent, cancellation).ConfigureAwait(false);
        }
        finally
        {
            gate?.Release();
        }
    }

    public async ValueTask<FsDeleteOutcome> DeleteFileAsync(
        FsTarget target, string? expectedVersion = null, CancellationToken cancellation = default)
    {
        var session = AmbientSession.Current;
        var gate = session is null ? null : SessionPolicyGate.For(session);
        if (gate is not null) await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var checkedTarget = await WritableAsync(target, cancellation).ConfigureAwait(false);
            return await _inner.DeleteFileAsync(checkedTarget, expectedVersion, cancellation).ConfigureAwait(false);
        }
        finally
        {
            gate?.Release();
        }
    }

    public async ValueTask<FsEditOutcome> EditTextAsync(
        FsTarget target, FsEditRequest edit, string? expectedVersion = null, CancellationToken cancellation = default)
    {
        var session = AmbientSession.Current;
        var gate = session is null ? null : SessionPolicyGate.For(session);
        if (gate is not null) await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var checkedTarget = await WritableAsync(target, cancellation).ConfigureAwait(false);
            return await _inner.EditTextAsync(checkedTarget, edit, expectedVersion, cancellation).ConfigureAwait(false);
        }
        finally
        {
            gate?.Release();
        }
    }

    public ValueTask<IFileSystemWatch> WatchAsync(
        FsTarget target, FsWatchOptions? options = null, CancellationToken cancellation = default)
        => throw new NotSupportedException(
            "文件监视目前只由本地文件系统 provider（Longe.Fs.Local）实现；沙箱执行世界"
            + "尚未支持 watch，远程执行世界必须自行暴露一个本地缝来消费变化。");

    public ValueTask<IAsyncDisposable> WatchTargetAsync(
        FsTarget target, Action<Exception?> changed, CancellationToken cancellation = default)
        => throw new NotSupportedException(
            "单目标失效监视目前只由本地文件系统 provider（Longe.Fs.Local）实现；沙箱执行世界"
            + "尚未支持 watch，远程执行世界必须自行暴露一个本地缝来消费变化。");

    private async ValueTask<FsTarget> WritableAsync(FsTarget target, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellation.ThrowIfCancellationRequested();
        var snapshot = state.Snapshot(AmbientSession.Current);
        if (snapshot.Policy == SandboxPolicy.ReadOnly)
            throw new SandboxException(SandboxErrorCodes.WriteDenied, "read-only sessions cannot modify files");
        var resolved = await ResolveAsync(target.DisplayPath, snapshot.WorkspaceRoot, cancellation).ConfigureAwait(false);
        if (!string.Equals(resolved.TargetKey, target.TargetKey, StringComparison.Ordinal))
            throw new SandboxException(SandboxErrorCodes.WriteDenied, "file target changed after resolution");
        // 可写根与 seatbelt profile 同一份：收窄域在场时取「会话自身允许面 ∩ scope 写根」
        // （收窄域只收窄：read-only 时上一步已拒，danger-full-access 时以 scope 为上界）；
        // 否则用 workspace-write 的缺省集（workspace + 显式额外目录 + 平台临时区）。
        var writeRoots = snapshot.Scope is { } scope
            ? SandboxWritableRoots.ScopedFor(snapshot.Policy, snapshot.WorkspaceRoot, scope.WriteRoots)
            : snapshot.Policy == SandboxPolicy.WorkspaceWrite
                ? SandboxWritableRoots.For(
                    snapshot.Policy, snapshot.WorkspaceRoot, snapshot.AdditionalWritableRoots)
                : null;
        if (writeRoots is not null && !writeRoots.Any(root => IsUnder(root, resolved.TargetKey)))
        {
            throw new SandboxException(SandboxErrorCodes.WriteDenied,
                "file writes are confined to the session workspace, the additional writable directories, and the platform temp areas");
        }

        return new FsTarget(resolved.TargetKey, resolved.TargetKey);
    }

    /// <summary>canonical 词法前缀判定：root 自身与子路径都视为之下；与 SessionSandboxState 的收窄域校验共用。</summary>
    internal static bool IsUnder(string root, string targetKey)
    {
        var relative = Path.GetRelativePath(root, targetKey);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
