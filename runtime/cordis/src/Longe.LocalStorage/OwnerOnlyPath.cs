namespace Longe.LocalStorage;

/// <summary>
/// 为敏感本地产物提供 owner、entry type 与创建权限一致的跨平台路径操作。
/// </summary>
public static partial class OwnerOnlyPath
{
    /// <summary>把本地 exact identity 转为可持久化的不可逆摘要。</summary>
    public static string DescribeIdentity(LocalPathIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var entry = identity.Entry;
        var material = string.Join("\0", identity.Kind, entry.Kind, entry.Identity, entry.Owner,
            entry.UnixMode?.ToString() ?? string.Empty, entry.WindowsSecurity ?? string.Empty);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    /// <summary>捕获可选路径的 owner-only exact identity 摘要；稳定缺失返回 null。</summary>
    public static string? CaptureIdentitySummaryIfExists(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var inspected = PathSecurity.Inspect(full);
        return inspected.Kind switch
        {
            LocalEntryKind.Missing => null,
            LocalEntryKind.Directory => DescribeIdentity(CaptureDirectory(full)),
            LocalEntryKind.RegularFile => DescribeIdentity(CaptureFile(full)),
            _ => throw new LocalPathSecurityException(
                LocalPathSecurityFailure.UnexpectedType, $"local identity path is not a regular entry: {full}"),
        };
    }

    /// <summary>比较路径当前 exact identity 与 journal 中保存的摘要。</summary>
    public static bool MatchesIdentitySummary(string path, string expectedSummary)
    {
        if (string.IsNullOrWhiteSpace(expectedSummary) || expectedSummary.Length != 64
            || expectedSummary.Any(c => !char.IsAsciiHexDigit(c)))
            return false;
        var actual = CaptureIdentitySummaryIfExists(path);
        return actual is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actual),
            System.Text.Encoding.ASCII.GetBytes(expectedSummary.ToLowerInvariant()));
    }

    /// <summary>清理调用方拥有的 exact 私有暂存树；不接受链接或非普通条目。</summary>
    /// <param name="path">暂存目录。</param>
    /// <param name="identity">创建暂存目录时捕获的 exact identity。</param>
    public static void DeletePrivateTree(string path, LocalPathIdentity identity)
    {
        var root = Path.GetFullPath(path);
        ValidateDirectory(root, identity);
        var entries = new List<(string Path, LocalPathIdentity Identity, bool Directory)>();
        Visit(root, identity, 0);
        // 先验证整树，再按子到父逐项使用 exact-entry 删除，绝不走裸递归删除。
        foreach (var entry in entries)
        {
            ValidateDirectory(root, identity);
            if (entry.Directory) DeleteDirectory(entry.Path, entry.Identity, OwnerOnlyPathTestHooks.None);
            else DeleteFileStrict(entry.Path, entry.Identity);
        }
        DeleteDirectory(root, identity, OwnerOnlyPathTestHooks.None);
        SyncDirectory(Path.GetDirectoryName(root)!);

        void Visit(string directory, LocalPathIdentity directoryIdentity, int depth)
        {
            if (depth > 32) throw new IOException("Private staging tree exceeds 32 directory levels.");
            ValidateDirectory(directory, directoryIdentity);
            foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(directory))
            {
                if (entries.Count >= 100_000) throw new IOException("Private staging tree exceeds the cleanup entry limit.");
                var inspected = PathSecurity.Inspect(child);
                if (inspected.Kind == LocalEntryKind.Directory)
                {
                    var childIdentity = CaptureDirectory(child);
                    Visit(child, childIdentity, depth + 1);
                    entries.Add((child, childIdentity, true));
                }
                else
                {
                    PathSecurity.Require(inspected, LocalEntryKind.RegularFile, child);
                    entries.Add((child, CaptureFile(child), false));
                }
            }
            ValidateDirectory(directory, directoryIdentity);
        }
    }

    /// <summary>验证普通文件或目录形式的可选边界标记；只有稳定 missing 才返回 false。</summary>
    /// <param name="path">待检查标记路径；不跟随链接，也不修改源权限。</param>
    /// <returns>已验证普通文件/目录时为 true；权限、类型或 identity 错误向上传播。</returns>
    public static bool ValidateFileOrDirectoryIfExists(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full) ?? throw new IOException("Boundary marker has no parent.");
        PathSecurity.RequireOwnerControlledDirectoryChain(parent);
        var before = PathSecurity.Inspect(full);
        if (before.Kind == LocalEntryKind.Missing) return false;
        if (before.Kind == LocalEntryKind.Directory) ValidateDirectory(full, tightenPermissions: false);
        else ValidateFile(full, tightenPermissions: false);
        var after = PathSecurity.Inspect(full);
        if (!before.SameObject(after))
            throw new LocalPathSecurityException(LocalPathSecurityFailure.IdentityChanged, "Boundary marker changed during validation.");
        return true;
    }

    private const string QuarantineRestoreFailureDataKey =
        "Longe.LocalStorage.QuarantineRestoreFailure";
    private const string QuarantineLimboFailureDataKey =
        "Longe.LocalStorage.QuarantineLimboFailure";
    /// <summary>
    /// 延期删除隔离区内的保留命名空间前缀：rollback 失败后被移动的 entry 改名到
    /// <c>.limbo-*</c> 名下永久保留供人工检查；<see cref="CollectDeferredDeletionArea"/>
    /// 跳过该前缀，绝不误删失败迁移留下的未知 entry。
    /// </summary>
    private const string DeferredLimboPrefix = ".limbo-";
    internal const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute;
    internal const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>创建或重开一个仅当前 owner 可访问的普通目录。</summary>
    /// <param name="path">待保护目录的路径。</param>
    public static void EnsureDirectory(string path)
        => EnsureDirectory(path, tightenExisting: true);

    /// <summary>在 exact owner-only 目录中安全枚举普通文件，并忽略经验证的 AtomicFile 暂存目录。</summary>
    /// <param name="directory">要枚举的目录。</param>
    /// <param name="identity">该目录的 exact identity。</param>
    /// <param name="tightenPermissions">false 时仅验证私有权限，不修改任何目录或文件权限。</param>
    /// <param name="allowedDirectoryName">
    /// Optional exact child directory name to validate and skip. All other
    /// child directories remain unexpected and fail closed.
    /// </param>
    /// <returns>经 no-follow 检查并绑定 owner-only 文件 handle 验证的完整路径列表。</returns>
    public static IReadOnlyList<string> EnumerateFilesStrict(
        string directory, LocalPathIdentity identity, bool tightenPermissions = true,
        string? allowedDirectoryName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(identity);
        var root = Path.GetFullPath(directory);
        ValidateDirectory(root, identity, tightenPermissions);
        PathSecurity.Require(PathSecurity.Inspect(root), LocalEntryKind.Directory, root);
        if (!tightenPermissions && !PathSecurity.IsPrivate(PathSecurity.Inspect(root)))
            throw new LocalPathSecurityException(LocalPathSecurityFailure.Permissions, "Owner-only directory is not private.");
        var files = new List<string>();
        var entriesSeen = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (++entriesSeen > 4096)
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.UnexpectedType,
                    "Owner-only directory exceeds the enumeration limit.");
            var inspected = PathSecurity.Inspect(entry);
            if (AtomicFile.IsStagingDirectoryName(Path.GetFileName(entry)))
            {
                PathSecurity.Require(inspected, LocalEntryKind.Directory, entry);
                var stagingIdentity = CaptureDirectory(entry, tightenPermissions);
                ValidateDirectory(entry, stagingIdentity, tightenPermissions);
                if (!tightenPermissions && !PathSecurity.IsPrivate(PathSecurity.Inspect(entry)))
                    throw new LocalPathSecurityException(LocalPathSecurityFailure.Permissions, "Atomic staging directory is not private.");
                continue;
            }
            if (allowedDirectoryName is not null
                && inspected.Kind == LocalEntryKind.Directory
                && string.Equals(Path.GetFileName(entry), allowedDirectoryName, StringComparison.Ordinal))
            {
                var childIdentity = CaptureDirectory(entry, tightenPermissions);
                ValidateDirectory(entry, childIdentity, tightenPermissions);
                continue;
            }
            PathSecurity.Require(inspected, LocalEntryKind.RegularFile, entry);
            using var opened = OpenFileIfExists(entry, tightenPermissions)
                ?? throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    "Owner-only file disappeared during enumeration.");
            ValidateFile(opened.Stream, opened.Identity, tightenPermissions);
            files.Add(entry);
        }
        ValidateDirectory(root, identity, tightenPermissions);
        return files.AsReadOnly();
    }

    /// <summary>
    /// 将 stable trusted directory authority 的已完成目录项变更同步到稳定存储。
    /// Windows 的原子发布使用 write-through rename；此调用仍执行 handle-bound authority 复核。
    /// </summary>
    /// <param name="path">待同步且必须保持 exact identity 的目录。</param>
    public static void SyncDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        PathSecurity.RequireOwnerControlledDirectoryChain(full);
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(before, LocalEntryKind.Directory, full, requireCurrentOwner: false);
        PathSecurity.SyncDirectory(full, before);
        var after = PathSecurity.Inspect(full);
        PathSecurity.Require(after, LocalEntryKind.Directory, full, requireCurrentOwner: false);
        PathSecurity.RequireOwnerControlledDirectoryChain(full);
        if (!before.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local directory changed while it was being synchronized: {full}");
        }
    }

    /// <summary>验证一个 owner-owned regular directory，并按策略决定是否收紧已有权限。</summary>
    /// <param name="path">必须存在的普通目录路径。</param>
    /// <param name="tightenPermissions">敏感目录为 true；只验证 authority 的 parent 为 false。</param>
    public static void ValidateDirectory(string path, bool tightenPermissions = true)
        => ValidateDirectory(path, tightenPermissions, OwnerOnlyPathTestHooks.None);

    internal static void ValidateDirectory(
        string path,
        bool tightenPermissions,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(hooks);
        var full = Path.GetFullPath(path);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            tightenPermissions
                ? Path.GetDirectoryName(full)
                    ?? throw new IOException($"local directory has no parent directory: {full}")
                : full);
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(
            before,
            LocalEntryKind.Directory,
            full,
            requireCurrentOwner: tightenPermissions);
        LocalEntry after;
        if (tightenPermissions)
        {
            hooks.BeforeDirectoryTighten?.Invoke(full);
            after = hooks.BeforeDirectoryTighten is null && PathSecurity.IsPrivate(before)
                ? PathSecurity.Inspect(full)
                : PathSecurity.TightenDirectory(full, before);
        }
        else
        {
            after = PathSecurity.Inspect(full);
        }

        PathSecurity.Require(
            after,
            LocalEntryKind.Directory,
            full,
            requireCurrentOwner: tightenPermissions);
        PathSecurity.RequireOwnerControlledDirectoryChain(full);
        if (!before.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local directory changed while its security boundary was being established: {full}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory is not owner-only after tightening: {full}");
        }
    }

    /// <summary>验证并按策略收紧一个可选的 regular directory；缺失时不创建。</summary>
    /// <param name="path">可选目录路径。</param>
    /// <param name="tightenPermissions">敏感目录为 true；只验证 authority 的 parent 为 false。</param>
    /// <returns>entry 存在且已通过验证时为 <see langword="true"/>。</returns>
    public static bool ValidateDirectoryIfExists(string path, bool tightenPermissions = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            tightenPermissions
                ? Path.GetDirectoryName(full)
                    ?? throw new IOException($"local directory has no parent directory: {full}")
                : full);
        var entry = PathSecurity.Inspect(full);
        if (entry.Kind == LocalEntryKind.Missing)
        {
            return false;
        }

        ValidateDirectory(full, tightenPermissions);
        return true;
    }

    /// <summary>验证目录并捕获可在 rename 前后复核的 opaque filesystem identity。</summary>
    /// <param name="path">必须存在的 regular directory 路径。</param>
    /// <param name="tightenPermissions">是否先收紧为 owner-only。</param>
    /// <returns>只可交回本 helper 复核的 identity token。</returns>
    public static LocalPathIdentity CaptureDirectory(string path, bool tightenPermissions = true)
        => CaptureDirectory(path, tightenPermissions, OwnerOnlyPathTestHooks.None);

    internal static LocalPathIdentity CaptureDirectory(
        string path,
        bool tightenPermissions,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(hooks);
        var full = Path.GetFullPath(path);
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(
            before,
            LocalEntryKind.Directory,
            full,
            requireCurrentOwner: tightenPermissions);
        ValidateDirectory(full, tightenPermissions);
        hooks.AfterIdentityValidation?.Invoke(full);
        var entry = PathSecurity.Inspect(full);
        PathSecurity.Require(
            entry,
            LocalEntryKind.Directory,
            full,
            requireCurrentOwner: tightenPermissions);
        if (!before.SameObject(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local directory changed while its identity was being captured: {full}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory is not owner-only while capturing identity: {full}");
        }

        return new LocalPathIdentity(LocalEntryKind.Directory, entry);
    }

    /// <summary>按已捕获 identity 复核一个 directory，允许 entry 经 rename 到新路径。</summary>
    /// <param name="path">当前应解析到原 entry 的路径。</param>
    /// <param name="identity">由 <see cref="CaptureDirectory"/> 返回的 token。</param>
    /// <param name="tightenPermissions">是否保持 owner-only。</param>
    public static void ValidateDirectory(
        string path,
        LocalPathIdentity identity,
        bool tightenPermissions = true)
        => ValidateIdentity(path, identity, LocalEntryKind.Directory, tightenPermissions);

    /// <summary>验证并在必要时收紧一个已存在的 owner-owned 普通文件。</summary>
    /// <param name="path">必须存在的 regular file 路径。</param>
    public static void ValidateFile(string path)
        => ValidateFile(path, tightenPermissions: true);

    /// <summary>验证一个 owner-owned regular file，并按策略决定是否收紧已有权限。</summary>
    /// <param name="path">必须存在的 regular file 路径。</param>
    /// <param name="tightenPermissions">敏感产物为 true；需保留用户权限的通用文件为 false。</param>
    public static void ValidateFile(string path, bool tightenPermissions)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            Path.GetDirectoryName(full) ?? throw new IOException($"local file has no parent directory: {full}"));
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(before, LocalEntryKind.RegularFile, full);
        LocalEntry after;
        if (tightenPermissions && !PathSecurity.IsPrivate(before))
        {
            after = TightenFile(full, before);
        }
        else
        {
            after = PathSecurity.Inspect(full);
        }

        PathSecurity.Require(after, LocalEntryKind.RegularFile, full);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            Path.GetDirectoryName(full) ?? throw new IOException($"local file has no parent directory: {full}"));
        if (!before.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed while its owner-only boundary was being established: {full}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local file is not owner-only after tightening: {full}");
        }
    }

    /// <summary>验证并收紧一个可选的 regular file；缺失时不创建。</summary>
    /// <param name="path">可选文件路径。</param>
    /// <returns>entry 存在且已通过验证时为 <see langword="true"/>。</returns>
    public static bool ValidateFileIfExists(string path)
        => ValidateFileIfExists(path, tightenPermissions: true);

    /// <summary>验证一个可选的 owner-owned regular file，并按策略决定是否收紧。</summary>
    /// <param name="path">可选文件路径。</param>
    /// <param name="tightenPermissions">是否把已有文件收紧为 owner-only。</param>
    /// <returns>entry 存在且已通过验证时为 <see langword="true"/>。</returns>
    public static bool ValidateFileIfExists(string path, bool tightenPermissions)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            Path.GetDirectoryName(full) ?? throw new IOException($"local file has no parent directory: {full}"));
        var entry = PathSecurity.Inspect(full);
        if (entry.Kind == LocalEntryKind.Missing)
        {
            return false;
        }

        ValidateFile(full, tightenPermissions);
        return true;
    }

    /// <summary>
    /// 收编由 native dependency 在已捕获 private parent 中生成的 regular file，
    /// 并返回其 owner-only identity。
    /// </summary>
    /// <param name="path">必须存在的 generated regular file 路径。</param>
    /// <param name="parentIdentity">由 <see cref="CaptureDirectory"/> 捕获的 exact parent identity。</param>
    /// <returns>只可交回本 helper 复核的 identity token。</returns>
    /// <remarks>
    /// Windows 仅额外接受当前 token default owner 且 DACL 只授权当前 user 的文件，
    /// 随后在同一个 no-follow handle 上把 owner 与 protected DACL 归一到当前 user。
    /// </remarks>
    public static LocalPathIdentity CaptureGeneratedFile(
        string path,
        LocalPathIdentity parentIdentity)
        => CaptureGeneratedFile(path, parentIdentity, OwnerOnlyPathTestHooks.None);

    /// <summary>在文件存在时安全收编 native-generated regular file；缺失时返回 null。</summary>
    /// <param name="path">可选 generated regular file 路径。</param>
    /// <param name="parentIdentity">由 <see cref="CaptureDirectory"/> 捕获的 exact parent identity。</param>
    /// <returns>文件存在时的 owner-only identity，否则为 <see langword="null"/>。</returns>
    public static LocalPathIdentity? CaptureGeneratedFileIfExists(
        string path,
        LocalPathIdentity parentIdentity)
    {
        try
        {
            return CaptureGeneratedFile(path, parentIdentity);
        }
        catch (LocalPathSecurityException ex) when (ex.Failure == LocalPathSecurityFailure.Missing)
        {
            return null;
        }
    }

    /// <summary>
    /// 在 native connection 接管前复核一次 generated file generation；
    /// 已捕获文件允许消失，但不允许被另一 entry 替换，原本缺失的文件也不允许提前出现。
    /// </summary>
    /// <param name="path">待复核的 generated regular file 路径。</param>
    /// <param name="capturedIdentity">接管开始时捕获的 identity；当时缺失则为 null。</param>
    /// <param name="parentIdentity">由 <see cref="CaptureDirectory"/> 捕获的 exact parent identity。</param>
    public static void ValidateGeneratedFileHandoff(
        string path,
        LocalPathIdentity? capturedIdentity,
        LocalPathIdentity parentIdentity)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parentIdentity);
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full)
            ?? throw new IOException($"generated local file has no parent directory: {full}");
        ValidateDirectory(parent, parentIdentity);
        if (capturedIdentity is null)
        {
            if (ValidateFileIfExists(full, tightenPermissions: false))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"generated local file appeared after its handoff fence: {full}");
            }
        }
        else
        {
            try
            {
                ValidateFile(full, capturedIdentity);
            }
            catch (LocalPathSecurityException ex) when (ex.Failure == LocalPathSecurityFailure.Missing)
            {
                if (ValidateFileIfExists(full, tightenPermissions: false))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"generated local file was replaced after disappearing during handoff: {full}");
                }
            }
        }

        ValidateDirectory(parent, parentIdentity);
    }

    internal static LocalPathIdentity CaptureGeneratedFile(
        string path,
        LocalPathIdentity parentIdentity,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parentIdentity);
        ArgumentNullException.ThrowIfNull(hooks);
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full)
            ?? throw new IOException($"generated local file has no parent directory: {full}");
        ValidateDirectory(parent, parentIdentity);
        if (!OperatingSystem.IsWindows())
        {
            var captured = CaptureFile(full);
            ValidateDirectory(parent, parentIdentity);
            return captured;
        }

        using var handle = WindowsPathSecurity.OpenGeneratedFile(full);
        var opened = WindowsPathSecurity.Inspect(handle);
        PathSecurity.RequireKind(opened, LocalEntryKind.RegularFile, full);
        WindowsPathSecurity.RequireGeneratedFileOwnerAndDacl(opened, full);
        if (!WindowsPathSecurity.RefersToPath(handle, full))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"generated local file handle does not resolve to its requested path: {full}");
        }

        hooks.BeforeGeneratedFileAdoption?.Invoke(full);
        ValidateDirectory(parent, parentIdentity);
        var beforeAdoption = WindowsPathSecurity.Inspect(handle);
        PathSecurity.RequireKind(beforeAdoption, LocalEntryKind.RegularFile, full);
        if (!opened.SameObject(beforeAdoption) || !opened.SamePermissions(beforeAdoption))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"generated local file changed before owner-only adoption: {full}");
        }

        WindowsPathSecurity.RequireGeneratedFileOwnerAndDacl(beforeAdoption, full);
        if (!WindowsPathSecurity.RefersToPath(handle, full))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"generated local file path changed before owner-only adoption: {full}");
        }

        WindowsPathSecurity.AdoptGeneratedFile(handle, beforeAdoption);
        var adopted = WindowsPathSecurity.Inspect(handle);
        PathSecurity.Require(adopted, LocalEntryKind.RegularFile, full);
        if (opened.Kind != adopted.Kind
            || !string.Equals(opened.Identity, adopted.Identity, StringComparison.Ordinal))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"generated local file changed during owner-only adoption: {full}");
        }

        if (!PathSecurity.IsPrivate(adopted))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"generated local file is not owner-only after adoption: {full}");
        }

        if (!WindowsPathSecurity.RefersToPath(handle, full))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"generated local file no longer resolves to its adopted handle: {full}");
        }

        ValidateDirectory(parent, parentIdentity);
        return new LocalPathIdentity(LocalEntryKind.RegularFile, adopted);
    }

    /// <summary>验证文件并捕获可在 rename 前后复核的 opaque filesystem identity。</summary>
    /// <param name="path">必须存在的 regular file 路径。</param>
    /// <param name="tightenPermissions">是否先收紧为 owner-only。</param>
    /// <returns>只可交回本 helper 复核的 identity token。</returns>
    public static LocalPathIdentity CaptureFile(string path, bool tightenPermissions = true)
        => CaptureFile(path, tightenPermissions, OwnerOnlyPathTestHooks.None);

    internal static LocalPathIdentity CaptureFile(
        string path,
        bool tightenPermissions,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(hooks);
        var full = Path.GetFullPath(path);
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(before, LocalEntryKind.RegularFile, full);
        ValidateFile(full, tightenPermissions);
        hooks.AfterIdentityValidation?.Invoke(full);
        var entry = PathSecurity.Inspect(full);
        PathSecurity.Require(entry, LocalEntryKind.RegularFile, full);
        if (!before.SameObject(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed while its identity was being captured: {full}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local file is not owner-only while capturing identity: {full}");
        }

        return new LocalPathIdentity(LocalEntryKind.RegularFile, entry);
    }

    /// <summary>从已打开且已绑定路径的 regular file handle 捕获 opaque identity。</summary>
    /// <param name="stream">由 path 打开的、尚未释放的文件流。</param>
    /// <param name="tightenPermissions">是否在捕获 identity 时收紧文件权限。</param>
    /// <returns>只可交回本 helper 复核的 identity token。</returns>
    public static LocalPathIdentity CaptureFile(FileStream stream, bool tightenPermissions = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var entry = PathSecurity.Inspect(stream);
        PathSecurity.Require(entry, LocalEntryKind.RegularFile, stream.Name);
        // 与 ValidateFile 一致：已是 owner-only 时不再重设权限，避免每次打开都推进 ctime/ChangeTime。
        if (tightenPermissions && !PathSecurity.IsPrivate(entry))
            PathSecurity.Tighten(stream, LocalEntryKind.RegularFile);
        var after = PathSecurity.Inspect(stream);
        if (!entry.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"opened local file changed while its identity was captured: {stream.Name}");
        }

        if (!PathSecurity.IsPrivate(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"opened local file is not owner-only after identity capture: {stream.Name}");
        }

        PathSecurity.RequireHandlePath(stream, stream.Name, after);
        return new LocalPathIdentity(LocalEntryKind.RegularFile, after);
    }

    /// <summary>按已捕获 identity 复核一个 regular file，允许 entry 经 rename 到新路径。</summary>
    /// <param name="path">当前应解析到原 entry 的路径。</param>
    /// <param name="identity">由 <see cref="CaptureFile"/> 返回的 token。</param>
    /// <param name="tightenPermissions">是否保持 owner-only。</param>
    public static void ValidateFile(
        string path,
        LocalPathIdentity identity,
        bool tightenPermissions = true)
        => ValidateIdentity(path, identity, LocalEntryKind.RegularFile, tightenPermissions);

    /// <summary>
    /// 在已打开 handle 上捕获内容版本（exact identity + 长度 + 修改时间 + 状态变更时间），
    /// 供读取缓存作失效提示：版本不同即已变化；版本相同不证明内容未变（见 <see cref="LocalFileContentVersion"/>）。
    /// </summary>
    /// <param name="stream">已打开的 regular file。</param>
    /// <returns>可与之后同一路径的捕获结果比较的版本。</returns>
    public static LocalFileContentVersion CaptureContentVersion(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return OperatingSystem.IsWindows()
            ? WindowsPathSecurity.CaptureContentVersion(stream)
            : UnixPathSecurity.CaptureContentVersion(stream.SafeFileHandle);
    }

    /// <summary>按已捕获 identity 复核一个保持打开的 regular file handle。</summary>
    /// <param name="stream">仍绑定原路径的文件流。</param>
    /// <param name="identity">由 <see cref="CaptureFile(FileStream)"/> 返回的 token。</param>
    public static void ValidateFile(FileStream stream, LocalPathIdentity identity)
        => ValidateFile(stream, identity, tightenPermissions: true);

    /// <summary>在已打开 handle 上复核 exact file identity，并按策略决定是否收紧权限。</summary>
    /// <param name="stream">由安全 open 返回且仍保持打开的 regular file stream。</param>
    /// <param name="identity">此前捕获的 exact file identity。</param>
    /// <param name="tightenPermissions">敏感产物为 true；需保留用户权限的通用文件为 false。</param>
    public static void ValidateFile(
        FileStream stream,
        LocalPathIdentity identity,
        bool tightenPermissions)
        => ValidateFileHandleCore(stream, identity, tightenPermissions, requirePath: true);

    /// <summary>
    /// 在已打开 handle 上复核 exact file identity 与权限，但不要求原路径仍指向该 entry；
    /// 适用于允许 concurrent rename/replace 的只读 snapshot。
    /// </summary>
    /// <param name="stream">仍持有 exact entry 的 regular file stream。</param>
    /// <param name="identity">此前从同一 exact entry 捕获的 identity。</param>
    /// <param name="tightenPermissions">是否保持 owner-only。</param>
    public static void ValidateFileHandle(
        FileStream stream,
        LocalPathIdentity identity,
        bool tightenPermissions = true)
        => ValidateFileHandleCore(stream, identity, tightenPermissions, requirePath: false);

    private static void ValidateFileHandleCore(
        FileStream stream,
        LocalPathIdentity identity,
        bool tightenPermissions,
        bool requirePath)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Kind != LocalEntryKind.RegularFile)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        var before = PathSecurity.Inspect(stream);
        PathSecurity.Require(before, LocalEntryKind.RegularFile, stream.Name);
        if (!identity.Entry.SameObject(before))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"opened local file no longer matches its captured identity: {stream.Name}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(before))
        {
            PathSecurity.Tighten(stream, LocalEntryKind.RegularFile);
        }

        var after = PathSecurity.Inspect(stream);
        PathSecurity.Require(after, LocalEntryKind.RegularFile, stream.Name);
        if (!identity.Entry.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"opened local file changed during identity validation: {stream.Name}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"opened local file is not owner-only after identity validation: {stream.Name}");
        }

        if (requirePath)
        {
            PathSecurity.RequireHandlePath(stream, stream.Name, after);
        }
    }

    /// <summary>
    /// 把一个 owner-owned regular file 在其 stable parent 内原子移入随机 quarantine
    /// 名称（no-follow、no-replace），保留字节供检查而不是删除；返回 quarantine 目标路径。
    /// </summary>
    /// <param name="path">必须仍存在且承载 exact identity 的 regular file 路径。</param>
    /// <param name="identity">由本 helper 捕获的原文件 identity；replacement 一律 fail closed。</param>
    /// <returns>quarantine 目标的完整路径（仅诊断用）。</returns>
    /// <remarks>
    /// stable-parent 上的原子 no-replace rename 是线性化点：成功后原路径 missing、
    /// quarantine entry 与原 entry 是同一 filesystem object，并收紧为 owner-only。
    /// 任何失败都不得降级为 copy overwrite、删除或告警后继续。
    /// </remarks>
    public static string QuarantineFileNoReplace(string path, LocalPathIdentity identity)
        => QuarantineFileNoReplace(path, identity, OwnerOnlyPathTestHooks.None);

    internal static string QuarantineFileNoReplace(
        string path,
        LocalPathIdentity identity,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(hooks);
        if (identity.Kind != LocalEntryKind.RegularFile)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        var full = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(full)
            ?? throw new IOException($"local file has no parent directory: {full}");
        var name = Path.GetFileName(full);
        PathSecurity.RequireOwnerControlledDirectoryChain(parentPath);
        var parentEntry = PathSecurity.Inspect(parentPath);
        PathSecurity.Require(parentEntry, LocalEntryKind.Directory, parentPath);
        using var parent = AtomicPublicationDirectory.Open(
            parentPath,
            parentEntry,
            requirePrivate: false);
        var entry = parent.Inspect(name);
        PathSecurity.Require(entry, LocalEntryKind.RegularFile, full);
        if (!identity.Entry.SameObject(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local quarantine refused a replacement entry: {full}");
        }

        parent.ValidatePath();
        hooks.BeforeQuarantineLinearization?.Invoke(full);
        parent.ValidatePath();
        var inspectedAgain = parent.Inspect(name);
        PathSecurity.Require(inspectedAgain, LocalEntryKind.RegularFile, full);
        if (!entry.SameObject(inspectedAgain))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed at the quarantine linearization point: {full}");
        }

        var quarantineName = $".longe-quarantine-{Guid.NewGuid():N}";
        var quarantinePath = Path.Combine(parentPath, quarantineName);
        AtomicPublicationDirectory.QuarantinedEntry quarantined;
        try
        {
            quarantined = parent.QuarantineEntryNoReplace(name, full, quarantineName, quarantinePath)
                ?? throw new IOException($"random local quarantine already exists: {quarantinePath}");
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed at the quarantine rename: {full}",
                ex);
        }

        using (quarantined)
        {
            // 与删除路径同一契约：stable-parent no-replace rename 是线性化点；其后
            // same-euid actor 对随机 quarantine 名称的篡改不在威胁模型内，但返回前
            // 已观察到的 identity 变化仍须 fail closed。quarantine 是保留而不是删除，
            // 因此没有 restore/cleanup 阶段，字节必须原样留在 owner-only 边界内。
            parent.ValidatePath();
            var quarantinedEntry = quarantined.InspectName();
            PathSecurity.Require(quarantinedEntry, LocalEntryKind.RegularFile, quarantinePath);
            var openedQuarantine = quarantined.InspectHandle();
            if (openedQuarantine is not null)
            {
                PathSecurity.Require(openedQuarantine, LocalEntryKind.RegularFile, quarantinePath);
            }

            if ((openedQuarantine is not null && !openedQuarantine.SameObject(quarantinedEntry))
                || !entry.SameObject(quarantinedEntry))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local quarantine moved a replacement entry: {full}");
            }

            hooks.AfterQuarantineMove?.Invoke(full, quarantinePath);
            parent.ValidatePath();
            var afterHook = quarantined.InspectName();
            PathSecurity.Require(afterHook, LocalEntryKind.RegularFile, quarantinePath);
            if (!quarantinedEntry.SameObject(afterHook))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local quarantine entry changed after the atomic move: {quarantinePath}");
            }

            // 被隔离的字节保留供检查：敏感产物在交回诊断前收紧为 owner-only。
            var tightened = TightenFile(quarantinePath, quarantinedEntry);
            if (!quarantinedEntry.SameObject(tightened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local quarantine entry changed while it was being tightened: {quarantinePath}");
            }

            parent.ValidatePath();
            if (parent.Inspect(name).Kind != LocalEntryKind.Missing)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local quarantine target was replaced during the move: {full}");
            }
        }

        return quarantinePath;
    }

    /// <summary>只在 quarantine 线性化点仍指向已捕获 regular file 时移除目标目录项；缺失是 no-op。</summary>
    /// <param name="path">待删除的 regular file 路径。</param>
    /// <param name="identity">由本 helper 捕获的原文件 identity。</param>
    public static void DeleteFile(string path, LocalPathIdentity identity)
        => DeleteFile(path, identity, OwnerOnlyPathTestHooks.None, requirePresent: false);

    /// <summary>
    /// 只在 quarantine 线性化点仍指向已捕获 regular file 时移除目标目录项；
    /// 缺失或 replacement 都 fail closed。
    /// </summary>
    /// <remarks>
    /// 线性化点之前的失败按底层证据分类：能证明目标已被合法竞争者移除 → <see cref="LocalPathSecurityFailure.Missing"/>；
    /// 能证明被外部组件短暂持有（Windows sharing/lock violation）→ 原样上抛该 <see cref="IOException"/>，
    /// 由需要确定性结果的调用方自行有界重试；其余无法归因的打开/rename 失败（含 move 前已观察到
    /// identity 不等或无法验证的失败）与 move 之后的 identity 复核失败一律
    /// <see cref="LocalPathSecurityFailure.IdentityChanged"/> fail closed。
    /// </remarks>
    /// <param name="path">必须仍存在且承载 exact identity 的 regular file 路径。</param>
    /// <param name="identity">由本 helper 捕获的原文件 identity。</param>
    public static void DeleteFileStrict(string path, LocalPathIdentity identity)
        => DeleteFile(path, identity, OwnerOnlyPathTestHooks.None, requirePresent: true);

    internal static void DeleteFile(
        string path,
        LocalPathIdentity identity,
        OwnerOnlyPathTestHooks hooks)
        => DeleteFile(path, identity, hooks, requirePresent: false);

    internal static void DeleteFile(
        string path,
        LocalPathIdentity identity,
        OwnerOnlyPathTestHooks hooks,
        bool requirePresent)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(hooks);
        if (identity.Kind != LocalEntryKind.RegularFile)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        DeleteEntryThroughQuarantine(
            path,
            identity,
            LocalEntryKind.RegularFile,
            hooks,
            requirePresent);
    }

    internal static void DeleteDirectory(
        string path,
        LocalPathIdentity identity,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(hooks);
        if (identity.Kind != LocalEntryKind.Directory)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        DeleteEntryThroughQuarantine(
            path,
            identity,
            LocalEntryKind.Directory,
            hooks,
            requirePresent: false);
    }

    private static void DeleteEntryThroughQuarantine(
        string path,
        LocalPathIdentity identity,
        LocalEntryKind kind,
        OwnerOnlyPathTestHooks hooks,
        bool requirePresent)
    {
        var full = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(full)
            ?? throw new IOException($"local entry has no parent directory: {full}");
        var name = Path.GetFileName(full);
        PathSecurity.RequireOwnerControlledDirectoryChain(parentPath);
        var parentEntry = PathSecurity.Inspect(parentPath);
        PathSecurity.Require(parentEntry, LocalEntryKind.Directory, parentPath);
        using var parent = AtomicPublicationDirectory.Open(
            parentPath,
            parentEntry,
            requirePrivate: false);
        var entry = parent.Inspect(name);
        if (entry.Kind == LocalEntryKind.Missing)
        {
            if (requirePresent)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Missing,
                    $"strict local entry deletion found a missing target: {full}");
            }

            return;
        }

        PathSecurity.Require(entry, kind, full);
        if (!identity.Entry.SameObject(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local entry deletion refused a replacement entry: {full}");
        }

        parent.ValidatePath();
        hooks.BeforeDeleteLinearization?.Invoke(full);
        parent.ValidatePath();

        var quarantineName = $".longe-delete-{Guid.NewGuid():N}";
        var quarantinePath = Path.Combine(parentPath, quarantineName);
        AtomicPublicationDirectory.QuarantinedEntry quarantined;
        try
        {
            quarantined = parent.QuarantineEntryNoReplace(
                    name,
                    full,
                    quarantineName,
                    quarantinePath)
                ?? throw new IOException(
                    $"random local deletion quarantine already exists: {quarantinePath}");
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            // 已经观察到的 owner/type/identity 等安全失败不能被 inner I/O 证据降级。
            if (ex is LocalPathSecurityException)
            {
                throw;
            }

            // 目标在 quarantine 打开前消失：合法竞争者已经完成了同一次删除。
            // 这是 missing，不是 identity 变化（Windows 与 POSIX 都以 ENOENT 表达）。
            if (IsMissingEntryFailure(ex))
            {
                if (requirePresent)
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.Missing,
                        $"strict local entry deletion found a missing target: {full}",
                        ex);
                }

                return;
            }

            // 外部组件（索引器、杀毒软件、编辑器）或并发删除者短暂持有 entry：sharing/lock
            // violation 只说明目标此刻被占用，不构成 identity 变化。原样上抛这条 I/O 证据，
            // 让需要确定性结果的调用方（如撤销）自行有界重试；本 helper 不替调用方等待。
            if (OperatingSystem.IsWindows() && IsOccupiedFailure(ex))
            {
                throw;
            }

            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local entry changed at the quarantine linearization point: {full}",
                ex);
        }

        using (quarantined)
        {
            // POSIX owner-only 的安全主体是 effective UID。上面的 stable-parent
            // no-replace quarantine rename 是目标路径删除的线性化点；其后恶意
            // same-euid actor 对随机 quarantine 名称的篡改不属于本契约。后续
            // identity 检查只对 cleanup 前已经观察到的变化 fail closed，且不
            // 声称 unlinkat 是 expected-inode conditional unlink。
            Exception? primary = null;
            LocalEntry? quarantinedEntry = null;
            try
            {
                parent.ValidatePath();
                quarantinedEntry = quarantined.InspectName();
                PathSecurity.Require(quarantinedEntry, kind, quarantinePath);
                var openedQuarantine = quarantined.InspectHandle();
                if (openedQuarantine is not null)
                {
                    PathSecurity.Require(openedQuarantine, kind, quarantinePath);
                }

                if ((openedQuarantine is not null
                        && !openedQuarantine.SameObject(quarantinedEntry))
                    || !identity.Entry.SameObject(quarantinedEntry))
                {
                    primary = new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"local deletion quarantined a replacement entry: {full}");
                }

                hooks.AfterDeleteQuarantineMove?.Invoke(full, quarantinePath);
                parent.ValidatePath();
                var quarantineAfterHook = quarantined.InspectName();
                PathSecurity.Require(quarantineAfterHook, kind, quarantinePath);
                if (!quarantinedEntry.SameObject(quarantineAfterHook))
                {
                    primary ??= new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"local deletion quarantine changed after the atomic move: {quarantinePath}");
                }

                var targetAfterMove = parent.Inspect(name);
                if (targetAfterMove.Kind != LocalEntryKind.Missing)
                {
                    primary ??= new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"local deletion target was replaced during quarantine: {full}");
                }
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                // move 已提交后的 quarantine 消失是观察到的 identity 变化，
                // 绝不能让撤销调用方把它当成另一合法撤销而返回 false。
                primary = ex is LocalPathSecurityException { Failure: LocalPathSecurityFailure.Missing }
                    ? new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"local deletion quarantine disappeared after the atomic move: {quarantinePath}",
                        ex)
                    : ex;
            }

            if (primary is not null)
            {
                RestoreQuarantinedEntryOrAttach(
                    primary,
                    parent,
                    quarantined,
                    name,
                    full,
                    quarantinedEntry);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            }

            try
            {
                hooks.BeforeDeleteQuarantineCleanup?.Invoke(full, quarantinePath);
                parent.ValidatePath();
                quarantined.Delete(
                    kind,
                    quarantinedEntry
                        ?? throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            $"local deletion has no exact quarantine identity: {quarantinePath}"));
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                RestoreQuarantinedEntryOrAttach(
                    ex,
                    parent,
                    quarantined,
                    name,
                    full,
                    quarantinedEntry);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            }

            parent.ValidatePath();
            if (parent.Inspect(quarantineName).Kind != LocalEntryKind.Missing)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion quarantine was replaced during quarantine cleanup: {quarantinePath}");
            }

            if (parent.Inspect(name).Kind != LocalEntryKind.Missing)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion target was replaced during quarantine cleanup: {full}");
            }
        }
    }

    private static void RestoreQuarantinedEntryOrAttach(
        Exception primary,
        AtomicPublicationDirectory parent,
        AtomicPublicationDirectory.QuarantinedEntry quarantined,
        string targetName,
        string targetPath,
        LocalEntry? quarantinedIdentity,
        AtomicPublicationDirectory? restoreDestination = null)
    {
        try
        {
            if (quarantinedIdentity is null)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion has no captured quarantine identity to restore: {targetPath}");
            }

            // rollback 发生时的前提正是 authority 校验刚刚失败：不能再要求 ValidatePath，
            // 只能要求 stable handle 仍指向捕获时的同一 inode——handle-bound rename 的
            // 安全边界不依赖该目录的当前权限/路径名。
            if (!parent.AuthorityObjectUnchanged())
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion quarantine parent no longer matches its stable authority: {targetPath}");
            }

            var restoreAuthority = restoreDestination ?? parent;
            if (!restoreAuthority.AuthorityObjectUnchanged())
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion restore destination no longer matches its stable authority: {targetPath}");
            }

            var beforeRestore = quarantined.InspectName();
            if (!quarantinedIdentity.SameObject(beforeRestore))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion quarantine changed before no-replace restore: {targetPath}");
            }

            if (!quarantined.RestoreNoReplace(targetName, targetPath, restoreDestination))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local deletion refused to overwrite a new winner while restoring quarantine: {targetPath}");
            }

            var restored = quarantined.InspectName();
            if (!quarantinedIdentity.SameObject(restored))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"restored local deletion quarantine changed identity: {targetPath}");
            }
        }
        catch (Exception restoreFailure) when (!IsFatal(restoreFailure))
        {
            primary.Data[QuarantineRestoreFailureDataKey] = restoreFailure;
        }
    }

    private static bool IsFatal(Exception exception)
        => exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException;

    /// <summary>
    /// 延期删除隔离区：被调用方约定为 owner-only 的目录（经 <see cref="EnsureDirectory(string)"/>
    /// 创建），其中只放经 <see cref="MoveToDeferredDeletionArea"/> 移交的待删条目。
    /// 典型用途：另一进程的映射/锁阻止文件立即删除时，先把整棵安装树的残留同卷隔离，
    /// 让目标目录立即消失；映射释放后由 <see cref="CollectDeferredDeletionArea"/> 收尾。
    /// </summary>
    /// <param name="areaPath">已存在的隔离区目录。</param>
    /// <param name="areaIdentity">创建隔离区时经 <see cref="CaptureDirectory"/> 捕获的 identity。</param>
    /// <param name="path">待移入的 exact entry（文件或目录）。</param>
    /// <param name="identity">由本 helper 之前捕获的源 entry identity；replacement 一律 fail closed。</param>
    /// <returns>隔离区内的最终路径（随机 entry 名，no-replace）。</returns>
    /// <exception cref="LocalPathSecurityException">
    /// parent 链不可信、entry kind 不符、identity 变化或 quarantine 线性化点发现 replacement。
    /// </exception>
    /// <exception cref="IOException">随机隔离名碰撞、跨 filesystem 或源 entry 仍被持有导致 rename 被拒。</exception>
    public static string MoveToDeferredDeletionArea(
        string areaPath,
        LocalPathIdentity areaIdentity,
        string path,
        LocalPathIdentity identity)
        => MoveToDeferredDeletionArea(areaPath, areaIdentity, path, identity, OwnerOnlyPathTestHooks.None);

    internal static string MoveToDeferredDeletionArea(
        string areaPath,
        LocalPathIdentity areaIdentity,
        string path,
        LocalPathIdentity identity,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(areaPath);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(areaIdentity);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(hooks);
        if (areaIdentity.Kind != LocalEntryKind.Directory)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(areaIdentity));
        }

        if (identity.Kind != LocalEntryKind.RegularFile && identity.Kind != LocalEntryKind.Directory)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        var areaFull = Path.GetFullPath(areaPath);
        var full = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(full)
            ?? throw new IOException($"local entry has no parent directory: {full}");
        var name = Path.GetFileName(full);

        // 源与目标 parent 都要可信；隔离区以当前 owner identity 复核并必须 owner-only。
        PathSecurity.RequireOwnerControlledDirectoryChain(parentPath);
        PathSecurity.RequireOwnerControlledDirectoryChain(areaFull);
        var sourceParentEntry = PathSecurity.Inspect(parentPath);
        PathSecurity.Require(sourceParentEntry, LocalEntryKind.Directory, parentPath);
        var areaEntry = PathSecurity.Inspect(areaFull);
        PathSecurity.Require(areaEntry, LocalEntryKind.Directory, areaFull);
        if (!areaIdentity.Entry.SameObject(areaEntry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"deferred deletion area changed since its identity was captured: {areaFull}");
        }

        using var sourceParent = AtomicPublicationDirectory.Open(
            parentPath,
            sourceParentEntry,
            requirePrivate: false);
        using var destination = AtomicPublicationDirectory.Open(
            areaFull,
            areaEntry,
            requirePrivate: true);

        var entry = sourceParent.Inspect(name);
        PathSecurity.Require(entry, identity.Kind, full);
        if (!identity.Entry.SameObject(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"deferred deletion refused a replacement entry: {full}");
        }

        sourceParent.ValidatePath();
        hooks.BeforeQuarantineLinearization?.Invoke(full);
        sourceParent.ValidatePath();
        var inspectedAgain = sourceParent.Inspect(name);
        PathSecurity.Require(inspectedAgain, identity.Kind, full);
        if (!entry.SameObject(inspectedAgain))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local entry changed at the deferred deletion linearization point: {full}");
        }

        var deferredName = $".longe-deferred-{Guid.NewGuid():N}";
        var deferredPath = Path.Combine(areaFull, deferredName);
        AtomicPublicationDirectory.QuarantinedEntry quarantined;
        try
        {
            quarantined = sourceParent.QuarantineEntryNoReplace(
                    name,
                    full,
                    deferredName,
                    deferredPath,
                    destination)
                ?? throw new IOException(
                    $"random deferred deletion entry already exists: {deferredPath}");
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local entry changed at the deferred deletion linearization point: {full}",
                ex);
        }

        using (quarantined)
        {
            // stable-parent no-replace rename 是线性化点；返回前复核被移动的正是捕获的
            // exact entry（文件保留字节供后续清理，不 tighten——隔离区的 owner-only
            // parent 已是权限边界，成员权限沿源 entry 保留）。复核失败必须把已移动的
            // 未知 entry 经 no-replace rename 还原回源路径，保护源位置的 winner——
            // 绝不让 replacement 留在删除区被后续 sweep 删除（与删除路径同一 restore
            // 契约，rollback 失败附加到 primary 错误）。
            Exception? primary = null;
            LocalEntry? movedIdentity = null;
            try
            {
                destination.ValidatePath();
                movedIdentity = quarantined.InspectName();
                PathSecurity.Require(movedIdentity, identity.Kind, deferredPath);
                var opened = quarantined.InspectHandle();
                if (opened is not null)
                {
                    PathSecurity.Require(opened, identity.Kind, deferredPath);
                }

                if ((opened is not null && !opened.SameObject(movedIdentity))
                    || !entry.SameObject(movedIdentity))
                {
                    primary = new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"deferred deletion moved a replacement entry: {full}");
                }

                hooks.AfterQuarantineMove?.Invoke(full, deferredPath);
                destination.ValidatePath();
                var afterHook = quarantined.InspectName();
                PathSecurity.Require(afterHook, identity.Kind, deferredPath);
                if (!movedIdentity.SameObject(afterHook))
                {
                    primary ??= new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"deferred deletion entry changed after the atomic move: {deferredPath}");
                }
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                primary ??= ex;
            }

            if (primary is not null)
            {
                RestoreQuarantinedEntryOrAttach(
                    primary,
                    destination,
                    quarantined,
                    name,
                    full,
                    movedIdentity,
                    sourceParent);

                // restore 失败（如源路径已有 winner）时，entry 仍停在 deferredName 名下，
                // 会被 CollectDeferredDeletionArea 当待删项清掉。把它 no-replace 改名到
                // area 内的保留命名空间（.limbo-*，sweep 跳过）——宁可留下永久残留供
                // 人工检查，也不让失败迁移的未知 entry 被普通 sweep 删除；改名失败
                // 同样附加到 primary 错误，不覆盖 winner。
                if (!string.Equals(quarantined.Name, name, StringComparison.Ordinal))
                {
                    try
                    {
                        var limboName = $"{DeferredLimboPrefix}{Guid.NewGuid():N}";
                        var limboPath = Path.Combine(areaFull, limboName);
                        if (!quarantined.RestoreNoReplace(limboName, limboPath, destination))
                        {
                            throw new LocalPathSecurityException(
                                LocalPathSecurityFailure.IdentityChanged,
                                $"deferred deletion refused to overwrite a limbo entry: {limboPath}");
                        }
                    }
                    catch (Exception limboFailure) when (!IsFatal(limboFailure))
                    {
                        primary.Data[QuarantineLimboFailureDataKey] = limboFailure;
                    }
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            }
        }

        return deferredPath;
    }

    /// <summary>延期删除清扫的一次结果。</summary>
    /// <param name="Deleted">本轮已删除的 entry 绝对路径（按路径排序）。</param>
    /// <param name="Deferred">仍被占用、留待下轮清扫的 entry 绝对路径（按路径排序）。</param>
    public sealed record DeferredDeletionSweep(IReadOnlyList<string> Deleted, IReadOnlyList<string> Deferred);

    /// <summary>
    /// 清扫一个延期删除隔离区：持有隔离区的 stable-parent authority（<see cref="AtomicPublicationDirectory"/>
    /// 绑定的 exact handle），对区内每个顶层 entry 在同 authority 上做 no-follow inspect、
    /// no-replace quarantine rename 与 exact-handle 删除。隔离区路径若被换名/替换，
    /// <c>ValidatePath</c> 复核立即 fail closed，不会转去删替换进来的目录子项。
    /// 安全失败（wrong owner、reparse、identity 变化、权限）一律向上抛出，绝不当作占用
    /// 吞掉；只有证实 Win32 ERROR_SHARING_VIOLATION/ERROR_LOCK_VIOLATION 的失败才计入
    /// <see cref="DeferredDeletionSweep.Deferred"/> 留待下轮。
    /// </summary>
    /// <param name="areaPath">隔离区目录；缺失时返回空结果。</param>
    /// <param name="areaIdentity">隔离区 owner identity；replacement fail closed。</param>
    /// <returns>已删除与仍延期的 entry 清单；区内 entry 删除后隔离区目录本身保留（由调用方约定其生命周期）。</returns>
    public static DeferredDeletionSweep CollectDeferredDeletionArea(
        string areaPath,
        LocalPathIdentity areaIdentity)
    {
        ArgumentException.ThrowIfNullOrEmpty(areaPath);
        ArgumentNullException.ThrowIfNull(areaIdentity);
        if (areaIdentity.Kind != LocalEntryKind.Directory)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(areaIdentity));
        }

        var areaFull = Path.GetFullPath(areaPath);
        PathSecurity.RequireOwnerControlledDirectoryChain(areaFull);
        var areaEntry = PathSecurity.Inspect(areaFull);
        if (areaEntry.Kind == LocalEntryKind.Missing)
        {
            return new DeferredDeletionSweep([], []);
        }

        PathSecurity.Require(areaEntry, LocalEntryKind.Directory, areaFull);
        if (!areaIdentity.Entry.SameObject(areaEntry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"deferred deletion area changed since its identity was captured: {areaFull}");
        }

        // stable-parent authority 贯穿整个 sweep：之后每个 entry 的 inspect/rename/delete
        // 都绑定到该 exact directory handle；areaPath 被换掉时 ValidatePath fail closed。
        using var area = AtomicPublicationDirectory.Open(areaFull, areaEntry, requirePrivate: true);
        var deleted = new List<string>();
        var deferred = new List<string>();
        foreach (var childPath in Directory.EnumerateFileSystemEntries(areaFull).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(childPath);
            area.ValidatePath();
            // .limbo-* 是 rollback 失败的保留条目：永久留待人工检查，sweep 绝不删除。
            if (name.StartsWith(DeferredLimboPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var inspected = area.Inspect(name);
            if (inspected.Kind == LocalEntryKind.Missing)
            {
                continue;
            }

            // 只允许 regular file 或 directory；reparse/other/wrong-owner 一律 fail closed。
            PathSecurity.Require(inspected, inspected.Kind == LocalEntryKind.Directory
                ? LocalEntryKind.Directory
                : LocalEntryKind.RegularFile, childPath);

            try
            {
                DeleteDeferredChild(area, name, childPath, inspected);
                deleted.Add(childPath);
            }
            catch (Exception ex) when (IsOccupiedFailure(ex))
            {
                deferred.Add(childPath);
            }
        }

        return new DeferredDeletionSweep(deleted, deferred);
    }

    /// <summary>
    /// 在持有 area 的 stable-parent authority 上删除一个已 inspect 的顶层 entry：与
    /// <see cref="DeleteEntryThroughQuarantine"/> 同一模式——bound quarantine rename 是线性化点，
    /// 文件按 exact-handle 删除；目录把 exact entry rename 到同区随机名后，再对随机路径
    /// 递归删除（同 same-euid 威胁模型：rename 后对随机名的篡改不在契约内）。
    /// </summary>
    private static void DeleteDeferredChild(
        AtomicPublicationDirectory area,
        string name,
        string childPath,
        LocalEntry inspected)
    {
        var kind = inspected.Kind == LocalEntryKind.Directory
            ? LocalEntryKind.Directory
            : LocalEntryKind.RegularFile;
        var quarantineName = $".longe-deferred-cleanup-{Guid.NewGuid():N}";
        var quarantinePath = Path.Combine(area.Path, quarantineName);
        AtomicPublicationDirectory.QuarantinedEntry quarantined;
        try
        {
            quarantined = area.QuarantineEntryNoReplace(name, childPath, quarantineName, quarantinePath)
                ?? throw new IOException(
                    $"random deferred cleanup entry already exists: {quarantinePath}");
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"deferred area entry changed at the cleanup linearization point: {childPath}",
                ex);
        }

        using (quarantined)
        {
            var quarantinedEntry = quarantined.InspectName();
            PathSecurity.Require(quarantinedEntry, kind, quarantinePath);
            var opened = quarantined.InspectHandle();
            if (opened is not null)
            {
                PathSecurity.Require(opened, kind, quarantinePath);
            }

            if ((opened is not null && !opened.SameObject(quarantinedEntry))
                || !inspected.SameObject(quarantinedEntry))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"deferred cleanup quarantined a replacement entry: {childPath}");
            }

            if (kind == LocalEntryKind.RegularFile)
            {
                quarantined.Delete(kind, quarantinedEntry);
                return;
            }

            // 目录：Windows 的 quarantined._entryHandle 不共享 delete——对同一目录再走
            // path 删除会让 rename 收到自己持有的 handle 拒绝（NEC=32），被误判为外部
            // 占用。先释放 entry handle，再对随机路径走与 DeletePrivateTree 相同的
            // 递归删除（rename 之后 same-euid 篡改不在契约内）。
            quarantined.Dispose();
            DeletePrivateTree(quarantinePath, new LocalPathIdentity(LocalEntryKind.Directory, quarantinedEntry));
        }
    }

    /// <summary>
    /// 识别「entry 仍被另一进程/映射持有」的失败：只认可底层 Win32 证据——inner 链中出现
    /// <see cref="System.ComponentModel.Win32Exception"/> 且 <c>NativeErrorCode</c> 为
    /// ERROR_SHARING_VIOLATION(32) 或 ERROR_LOCK_VIOLATION(33)。映射文件 delete-by-handle
    /// 失败时是纯 <see cref="IOException"/>（inner Win32Exception NEC=32）；无 delete-share
    /// 的打开让 quarantine rename 被拒时包装为 <see cref="LocalPathSecurityException"/>
    /// （inner 链同样含 NEC=32/33）。磁盘/设备/权限等其他 I/O 错误一律返回 false，向上
    /// 传播，不得伪装成占用延期。
    /// </summary>
    private static bool IsOccupiedFailure(Exception exception)
    {
        if (exception is not IOException)
        {
            return false;
        }

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.ComponentModel.Win32Exception win32
                && win32.NativeErrorCode is 32 or 33)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 识别线性化点之前目标已被移除的失败：只认可底层 Win32 证据——inner 链中出现
    /// <see cref="System.ComponentModel.Win32Exception"/> 且 <c>NativeErrorCode</c> 为
    /// ERROR_FILE_NOT_FOUND(2)（Windows 另含 ERROR_PATH_NOT_FOUND(3)）。缺失是合法竞争者
    /// 已完成同一删除，不是 identity 变化；其它 I/O 错误一律返回 false。
    /// </summary>
    private static bool IsMissingEntryFailure(Exception exception)
    {
        if (exception is not IOException)
        {
            return false;
        }

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.ComponentModel.Win32Exception win32
                && (win32.NativeErrorCode == 2
                    || (OperatingSystem.IsWindows() && win32.NativeErrorCode == 3)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>以 owner-only 创建权限预建或收紧一个 regular file。</summary>
    /// <param name="path">待准备文件的路径。</param>
    public static void PrepareFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var stream = OpenFile(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>
    /// 打开 owner-owned regular file；创建时原子应用 0600 或 protected owner DACL，
    /// 重开时在返回 handle 前收紧已有宽权限。
    /// </summary>
    /// <param name="path">文件路径。</param>
    /// <param name="mode">打开或创建模式。</param>
    /// <param name="access">所需数据访问。</param>
    /// <param name="share">
    /// 允许的并发共享；<see cref="FileShare.None"/> 在 POSIX 上取得非阻塞 flock 排他（冲突时抛
    /// <see cref="LocalPathLeaseException"/>），并在 dispose 时于 close 之前显式解锁。
    /// </param>
    /// <param name="options">异步、顺序等文件选项。</param>
    /// <returns>已通过 owner/type/path 复核的文件流。</returns>
    public static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options = FileOptions.None)
        => OpenFile(
            path,
            mode,
            access,
            share,
            options,
            tightenPermissions: true,
            OwnerOnlyPathTestHooks.None);

    /// <summary>
    /// 与 <see cref="OpenFile(string, FileMode, FileAccess, FileShare, FileOptions, bool)"/> 相同，
    /// 但额外要求 entry 的 owner **精确**等于当前进程用户（POSIX effective UID /
    /// Windows <c>WindowsIdentity.User</c>），并且该判定发生在**任何 truncate 之前**。
    /// 既有 authority 策略（允许 token default owner）保持不变；这是给敏感产物写入方的更严一层。
    /// </summary>
    /// <param name="path">文件路径。</param>
    /// <param name="mode">打开或创建模式。</param>
    /// <param name="access">所需数据访问。</param>
    /// <param name="share">允许的并发共享。</param>
    /// <param name="options">文件选项。</param>
    /// <returns>已通过 owner/type/path 复核且 owner 精确等于当前用户的文件流。</returns>
    public static FileStream OpenFileRequiringExactCurrentOwner(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options)
        => OpenFile(
            path,
            mode,
            access,
            share,
            options,
            tightenPermissions: true,
            requireExactCurrentOwner: true,
            OwnerOnlyPathTestHooks.None);

    /// <summary>
    /// 以 no-follow exact handle 打开 owner-owned regular file，并按策略决定是否收紧已有权限。
    /// </summary>
    /// <param name="path">文件路径。</param>
    /// <param name="mode">打开或创建模式。</param>
    /// <param name="access">所需数据访问。</param>
    /// <param name="share">
    /// 允许的并发共享；<see cref="FileShare.None"/> 在 POSIX 上取得非阻塞 flock 排他（冲突时抛
    /// <see cref="LocalPathLeaseException"/>），并在 dispose 时于 close 之前显式解锁。
    /// </param>
    /// <param name="options">异步、顺序等文件选项。</param>
    /// <param name="tightenPermissions">敏感产物为 true；需保留用户权限的通用文件为 false。</param>
    /// <returns>已通过 owner/type/path 复核的文件流。</returns>
    public static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        bool tightenPermissions)
        => OpenFile(
            path,
            mode,
            access,
            share,
            options,
            tightenPermissions,
            OwnerOnlyPathTestHooks.None);

    /// <summary>
    /// 可选地打开一个 owner-only regular file，并从同一 exact handle 捕获 identity；
    /// 只有 stable no-follow missing 返回 <see langword="null"/>。
    /// </summary>
    /// <param name="path">可选 regular file 的权威路径。</param>
    /// <returns>exact open authority；stable missing 时为 <see langword="null"/>。</returns>
    public static OwnerOnlyFileOpen? OpenFileIfExists(string path)
        => OpenFileIfExists(path, tightenPermissions: true);

    /// <summary>以 no-follow identity 读取可选 owner-owned 文件，可禁止收紧现有权限。</summary>
    /// <param name="path">可选 regular file 的权威路径。</param>
    /// <param name="tightenPermissions">是否收紧现有文件权限。</param>
    /// <returns>exact open authority；stable missing 时为 <see langword="null"/>。</returns>
    public static OwnerOnlyFileOpen? OpenFileIfExists(string path, bool tightenPermissions)
        => OpenFileIfExists(path, tightenPermissions, OwnerOnlyPathTestHooks.None);

    internal static OwnerOnlyFileOpen? OpenFileIfExists(
        string path,
        OwnerOnlyPathTestHooks hooks)
        => OpenFileIfExists(path, tightenPermissions: true, hooks);

    private static OwnerOnlyFileOpen? OpenFileIfExists(
        string path,
        bool tightenPermissions,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(hooks);
        var full = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(full)
            ?? throw new IOException($"optional local file has no parent directory: {full}");
        var name = Path.GetFileName(full);
        PathSecurity.RequireOwnerControlledDirectoryChain(parentPath);
        var parentEntry = PathSecurity.Inspect(parentPath);
        PathSecurity.Require(parentEntry, LocalEntryKind.Directory, parentPath);
        using var parent = AtomicPublicationDirectory.Open(
            parentPath,
            parentEntry,
            requirePrivate: false);
        var initial = parent.Inspect(name);
        if (initial.Kind != LocalEntryKind.Missing)
        {
            PathSecurity.Require(initial, LocalEntryKind.RegularFile, full);
        }

        hooks.AfterInitialInspection?.Invoke(full);
        parent.ValidatePath();
        var afterHook = parent.Inspect(name);
        if (initial.Kind == LocalEntryKind.Missing)
        {
            if (afterHook.Kind == LocalEntryKind.Missing)
            {
                parent.ValidatePath();
                if (parent.Inspect(name).Kind != LocalEntryKind.Missing)
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.IdentityChanged,
                        $"optional local file appeared during stable missing validation: {full}");
                }

                hooks.AfterFinalInspection?.Invoke(full);
                parent.ValidatePath();
                return null;
            }

            PathSecurity.Require(afterHook, LocalEntryKind.RegularFile, full);
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"optional local file appeared after its missing observation: {full}");
        }

        PathSecurity.Require(afterHook, LocalEntryKind.RegularFile, full);
        if (!initial.SameObject(afterHook))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"optional local file changed before exact open: {full}");
        }

        FileStream? stream = null;
        try
        {
            stream = OpenFile(
                full,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan,
                tightenPermissions);
            var identity = CaptureFile(stream, tightenPermissions);
            if (!initial.SameObject(identity.Entry))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"optional local file open bound a replacement entry: {full}");
            }

            parent.ValidatePath();
            var atReturn = parent.Inspect(name);
            PathSecurity.Require(atReturn, LocalEntryKind.RegularFile, full);
            if (!identity.Entry.SameObject(atReturn))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"optional local file changed before exact authority return: {full}");
            }

            hooks.AfterFinalInspection?.Invoke(full);
            parent.ValidatePath();
            var result = new OwnerOnlyFileOpen(stream, identity);
            stream = null;
            return result;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>
    /// 创建或重开一个 owner-only lease 文件，并独占其 exact handle；首次创建竞态会稳定归类为 lease contention。
    /// POSIX 的内核锁绑定 inode 而非路径：拿到锁后必须复核被锁对象仍是路径当前条目——锁文件被
    /// unlink 并重建后携带新 inode，锁住孤儿 inode 不构成排他。稳态一次通过；遇到被替换的
    /// 锁文件有界重试（dsh lease.ts 同为三次上限）。Windows 下被独占 handle 持有的文件无法
    /// 换名或删除，循环实际上只在 POSIX 发生。释放点就是 dispose：POSIX 在 descriptor close
    /// 之前显式解锁，任一线程 fork 出、尚未 exec 的子进程继承的 descriptor 副本不会让锁活过该流。
    /// </summary>
    /// <param name="path">lease 文件的权威路径。</param>
    /// <returns>调用方必须在释放 lease 时 dispose 的独占流。</returns>
    /// <exception cref="LocalPathLeaseException">另一个 owner 已持有 lease，或锁目标在有界复核内一直被替换。</exception>
    public static FileStream OpenExclusiveLease(string path)
        => OpenExclusiveLease(path, OwnerOnlyPathTestHooks.None);

    internal static FileStream OpenExclusiveLease(
        string path,
        OwnerOnlyPathTestHooks hooks)
    {
        for (var attempt = 0; ; attempt++)
        {
            FileStream? stream = null;
            try
            {
                stream = OpenFile(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    FileOptions.None,
                    hooks);
            }
            catch (LocalPathSecurityException ex) when (ex.IsSecureCreationRace)
            {
                stream = OpenFile(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }

            var held = PathSecurity.Inspect(stream);
            var current = PathSecurity.Inspect(path);
            if (current.Kind == LocalEntryKind.RegularFile && current.SameObject(held))
            {
                return stream;
            }

            // 被锁 inode 已不是路径上的文件：放弃句柄（同时放掉锁）并对新条目重来。
            stream.Dispose();
            if (attempt == 2)
            {
                throw new LocalPathLeaseException(
                    $"local lease target kept being replaced while it was locked: {path}",
                    new IOException("the locked inode is no longer the file at the lease path"));
            }
        }
    }

    internal static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        OwnerOnlyPathTestHooks hooks)
        => OpenFile(path, mode, access, share, options, tightenPermissions: true, hooks);

    private static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        bool tightenPermissions,
        OwnerOnlyPathTestHooks hooks)
        => OpenFile(path, mode, access, share, options, tightenPermissions, requireExactCurrentOwner: false, hooks);

    private static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        bool tightenPermissions,
        bool requireExactCurrentOwner,
        OwnerOnlyPathTestHooks hooks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(hooks);
        const FileShare supportedShare = FileShare.Read | FileShare.Write | FileShare.Delete;
        if ((share & ~supportedShare) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(share), share, "unsupported secure file share");
        }

        const FileOptions supportedOptions = FileOptions.Asynchronous
            | FileOptions.RandomAccess
            | FileOptions.SequentialScan
            | FileOptions.WriteThrough;
        if ((options & ~supportedOptions) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options, "unsupported secure file option");
        }

        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full)
            ?? throw new IOException($"local file has no parent directory: {full}");
        EnsureDirectory(parent, tightenExisting: tightenPermissions);
        PathSecurity.RequireOwnerControlledDirectoryChain(parent);

        var before = PathSecurity.Inspect(full);
        if (before.Kind != LocalEntryKind.Missing)
        {
            PathSecurity.Require(before, LocalEntryKind.RegularFile, full);
        }

        hooks.AfterInitialInspection?.Invoke(full);

        FileStream? stream = null;
        try
        {
            if (before.Kind == LocalEntryKind.RegularFile && mode == FileMode.CreateNew)
            {
                throw new IOException($"local file already exists: {full}");
            }

            var createExclusively = before.Kind == LocalEntryKind.Missing && CreatesFile(mode);
            var truncateAfterValidation = mode == FileMode.Truncate
                || before.Kind == LocalEntryKind.RegularFile && mode == FileMode.Create;
            var appendAfterValidation = mode == FileMode.Append;
            var effectiveMode = createExclusively
                ? FileMode.CreateNew
                : FileMode.Open;
            try
            {
                stream = PathSecurity.OpenFile(full, effectiveMode, access, share, options);
            }
            catch (IOException ex) when (createExclusively)
            {
                var raced = PathSecurity.Inspect(full);
                if (raced.Kind == LocalEntryKind.Missing)
                {
                    throw;
                }

                PathSecurity.Require(raced, LocalEntryKind.RegularFile, full);
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local file appeared while it was being created securely: {full}",
                    ex,
                    secureCreationRace: true);
            }

            var opened = PathSecurity.Inspect(stream);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, full);
            if (before.Kind == LocalEntryKind.Missing && !createExclusively
                || before.Kind != LocalEntryKind.Missing && !before.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local file changed while it was being opened securely: {full}");
            }

            PathSecurity.RequireHandlePath(stream, full, opened);
            // 更严的 exact-current-user 判定必须在**任何目标权限修改 / truncate / 写入之前**：
            // 既有 authority 策略允许 token default owner（提升/SSH token 可能是 Administrators），
            // 这里不允许；迟到的检查会让默认 owner 对象先被改 DACL 才被拒。
            if (requireExactCurrentOwner && !PathSecurity.IsCurrentOwner(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.WrongOwner,
                    $"local file owner is not the exact current user: {full}");
            }

            if ((tightenPermissions || createExclusively) && !PathSecurity.IsPrivate(opened))
            {
                PathSecurity.Tighten(stream, LocalEntryKind.RegularFile);
            }

            var secured = PathSecurity.Inspect(stream);
            PathSecurity.Require(secured, LocalEntryKind.RegularFile, full);
            if (!opened.SameObject(secured))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local file changed while it was being opened securely: {full}");
            }

            if ((tightenPermissions || createExclusively) && !PathSecurity.IsPrivate(secured))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"local file is not owner-only after secure open: {full}");
            }

            // 后置复核（同 handle）：收紧/校验之后 identity 与 owner 仍必须一致。
            if (requireExactCurrentOwner && !PathSecurity.IsCurrentOwner(secured))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.WrongOwner,
                    $"local file owner changed while it was being opened securely: {full}");
            }

            if (truncateAfterValidation)
            {
                stream.SetLength(0);
            }
            else if (appendAfterValidation)
            {
                stream.Seek(0, SeekOrigin.End);
            }

            PathSecurity.RequireHandlePath(stream, full, secured);

            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    internal static LocalEntry TightenFile(string path, LocalEntry expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(expected);
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full)
            ?? throw new IOException($"local file has no parent directory: {full}");
        PathSecurity.RequireOwnerControlledDirectoryChain(parent);

        using var stream = PathSecurity.OpenFile(
            full,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);
        var opened = PathSecurity.Inspect(stream);
        PathSecurity.Require(opened, LocalEntryKind.RegularFile, full);
        if (!expected.SameObject(opened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed before handle-bound tightening: {full}");
        }

        PathSecurity.RequireHandlePath(stream, full, opened);
        PathSecurity.Tighten(stream, LocalEntryKind.RegularFile);
        var tightened = PathSecurity.Inspect(stream);
        PathSecurity.Require(tightened, LocalEntryKind.RegularFile, full);
        if (!opened.SameObject(tightened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local file changed during handle-bound tightening: {full}");
        }

        if (!PathSecurity.IsPrivate(tightened))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local file is not owner-only after handle-bound tightening: {full}");
        }

        PathSecurity.RequireHandlePath(stream, full, tightened);
        return tightened;
    }

    private static bool CreatesFile(FileMode mode)
        => mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate or FileMode.Append;

    private static void ValidateIdentity(
        string path,
        LocalPathIdentity identity,
        LocalEntryKind expectedKind,
        bool tightenPermissions)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Kind != expectedKind)
        {
            throw new ArgumentException("captured local path identity has the wrong entry kind", nameof(identity));
        }

        var full = Path.GetFullPath(path);
        var directoryBoundary = expectedKind == LocalEntryKind.Directory
            ? tightenPermissions
                ? Path.GetDirectoryName(full)
                    ?? throw new IOException($"local directory has no parent directory: {full}")
                : full
            : Path.GetDirectoryName(full)
                ?? throw new IOException($"local file has no parent directory: {full}");
        PathSecurity.RequireOwnerControlledDirectoryChain(directoryBoundary);
        var before = PathSecurity.Inspect(full);
        PathSecurity.Require(
            before,
            expectedKind,
            full,
            requireCurrentOwner: expectedKind != LocalEntryKind.Directory || tightenPermissions);
        if (!identity.Entry.SameObject(before))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local path no longer resolves to the captured filesystem entry: {full}");
        }

        LocalEntry after;
        if (tightenPermissions && !PathSecurity.IsPrivate(before))
        {
            after = expectedKind == LocalEntryKind.RegularFile
                ? TightenFile(full, before)
                : PathSecurity.TightenDirectory(full, before);
        }
        else
        {
            after = PathSecurity.Inspect(full);
        }

        PathSecurity.Require(
            after,
            expectedKind,
            full,
            requireCurrentOwner: expectedKind != LocalEntryKind.Directory || tightenPermissions);
        PathSecurity.RequireOwnerControlledDirectoryChain(
            expectedKind == LocalEntryKind.Directory ? full : directoryBoundary);
        if (!identity.Entry.SameObject(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"local path changed while its captured identity was being validated: {full}");
        }

        if (tightenPermissions && !PathSecurity.IsPrivate(after))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local path is not owner-only after captured identity validation: {full}");
        }
    }

    internal static LocalEntry EnsureDirectory(
        string path,
        bool tightenExisting,
        OwnerOnlyPathTestHooks? hooks = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        hooks ??= OwnerOnlyPathTestHooks.None;
        var full = Path.GetFullPath(path);
        var initial = PathSecurity.Inspect(full);
        if (initial.Kind != LocalEntryKind.Missing)
        {
            PathSecurity.RequireOwnerControlledDirectoryChain(
                tightenExisting
                    ? Path.GetDirectoryName(full)
                        ?? throw new IOException($"local directory has no parent directory: {full}")
                    : full);
            PathSecurity.Require(initial, LocalEntryKind.Directory, full);
            if (tightenExisting && !PathSecurity.IsPrivate(initial))
            {
                initial = PathSecurity.TightenDirectory(full, initial);
            }

            var reopened = PathSecurity.Inspect(full);
            PathSecurity.Require(reopened, LocalEntryKind.Directory, full);
            PathSecurity.RequireOwnerControlledDirectoryChain(full);
            if (!initial.SameObject(reopened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed while it was being prepared: {full}");
            }

            if (tightenExisting && !PathSecurity.IsPrivate(reopened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"local directory is not owner-only after preparation: {full}");
            }

            return reopened;
        }

        PathSecurity.RequireOwnerControlledDirectoryChain(full);

        var missing = new Stack<string>();
        var current = full;
        LocalEntry ancestor;
        while (true)
        {
            var inspected = PathSecurity.Inspect(current);
            if (inspected.Kind != LocalEntryKind.Missing)
            {
                RequireDirectoryCreationParent(inspected, current);
                ancestor = inspected;
                break;
            }

            missing.Push(current);
            current = Path.GetDirectoryName(current)
                ?? throw new IOException($"local directory has no existing ancestor: {full}");
        }

        while (missing.TryPop(out var next))
        {
            var parentBefore = PathSecurity.Inspect(current);
            RequireDirectoryCreationParent(parentBefore, current);
            if (!ancestor.SameObject(parentBefore))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory parent changed before creation: {current}");
            }

            var createdByHelper = PathSecurity.CreateDirectory(next);
            if (createdByHelper)
            {
                hooks.AfterDirectoryCreate?.Invoke(next);
            }

            var created = PathSecurity.Inspect(next);
            PathSecurity.Require(created, LocalEntryKind.Directory, next);
            PathSecurity.RequireOwnerControlledDirectoryChain(next);
            hooks.BeforeCreatedDirectoryNormalization?.Invoke(next);
            created = PathSecurity.NormalizeCreatedDirectory(
                next,
                created,
                parentBefore,
                createdByHelper,
                hooks.ForceLinuxProcFdChmodFallback);
            if (!PathSecurity.IsPrivate(created))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.Permissions,
                    $"local directory was not private at creation: {next}");
            }

            PathSecurity.RequireOwnerControlledDirectoryChain(next);
            var parentAfter = PathSecurity.Inspect(current);
            RequireDirectoryCreationParent(parentAfter, current);
            if (!parentBefore.SameObject(parentAfter)
                || !parentBefore.SamePermissions(parentAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory parent changed during creation: {current}");
            }

            current = next;
            ancestor = created;
        }

        return ancestor;
    }

    private static void RequireDirectoryCreationParent(LocalEntry entry, string path)
    {
        if (entry.Kind == LocalEntryKind.ReparsePoint)
        {
            PathSecurity.RequireOwnerControlledDirectoryChain(path);
            return;
        }

        PathSecurity.RequireKind(entry, LocalEntryKind.Directory, path);
    }
}

internal sealed class OwnerOnlyPathTestHooks
{
    internal static readonly OwnerOnlyPathTestHooks None = new();

    internal Action<string>? AfterInitialInspection { get; init; }

    internal Action<string>? AfterFinalInspection { get; init; }

    internal Action<string>? BeforeDirectoryTighten { get; init; }

    internal Action<string>? AfterDirectoryCreate { get; init; }

    internal Action<string>? BeforeCreatedDirectoryNormalization { get; init; }

    internal bool ForceLinuxProcFdChmodFallback { get; init; }

    internal Action<string>? AfterIdentityValidation { get; init; }

    internal Action<string>? BeforeGeneratedFileAdoption { get; init; }

    internal Action<string>? BeforeDeleteLinearization { get; init; }

    internal Action<string, string>? AfterDeleteQuarantineMove { get; init; }

    // Runs before cleanup validation, not after the final POSIX identity check.
    internal Action<string, string>? BeforeDeleteQuarantineCleanup { get; init; }

    internal Action<string>? BeforeQuarantineLinearization { get; init; }

    internal Action<string, string>? AfterQuarantineMove { get; init; }
}

internal enum LocalEntryKind
{
    Missing,
    RegularFile,
    Directory,
    ReparsePoint,
    Other,
}

internal sealed record LocalEntry(
    LocalEntryKind Kind,
    string Identity,
    string Owner,
    UnixFileMode? UnixMode,
    string? WindowsSecurity)
{
    internal static readonly LocalEntry Missing = new(LocalEntryKind.Missing, "", "", null, null);

    internal bool SameObject(LocalEntry other)
        => Kind == other.Kind
            && string.Equals(Identity, other.Identity, StringComparison.Ordinal)
            && string.Equals(Owner, other.Owner, StringComparison.Ordinal);

    internal bool SamePermissions(LocalEntry other)
        => UnixMode == other.UnixMode
            && WindowsPathSecurity.HaveEquivalentPermissions(WindowsSecurity, other.WindowsSecurity);
}

internal static class PathSecurity
{
    internal static LocalEntry Inspect(string path)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.Inspect(path)
            : UnixPathSecurity.Inspect(path);

    internal static void Require(
        LocalEntry entry,
        LocalEntryKind expected,
        string path,
        bool requireCurrentOwner = true)
    {
        RequireKind(entry, expected, path);
        if (!requireCurrentOwner)
        {
            return;
        }

        // 与 directory chain 同一 authority 模型：文件 owner 是当前主体（POSIX euid /
        // Windows 用户或 token 默认 owner）或其 trusted authority——POSIX root、
        // Windows Administrators/SYSTEM/TrustedInstaller——比如安装器写入的 bundled
        // 内容就落在后者。普通其他主体仍然 fail closed。
        var currentAuthority = OperatingSystem.IsWindows()
            ? WindowsPathSecurity.IsCurrentAuthorityOwner(entry.Owner)
                || entry.Owner is { } windowsOwner && WindowsPathSecurity.IsTrustedAuthority(windowsOwner)
            : string.Equals(entry.Owner, UnixPathSecurity.CurrentOwner, StringComparison.Ordinal)
                || string.Equals(entry.Owner, "0", StringComparison.Ordinal);
        if (!currentAuthority)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.WrongOwner,
                $"local path is owned by a different principal: {path}");
        }
    }

    internal static void RequireKind(LocalEntry entry, LocalEntryKind expected, string path)
    {
        if (entry.Kind == LocalEntryKind.Missing)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Missing,
                $"required local path is missing: {path}");
        }

        if (entry.Kind == LocalEntryKind.ReparsePoint)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.ReparsePoint,
                $"local path is a symlink or reparse point: {path}");
        }

        if (entry.Kind != expected)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.UnexpectedType,
                $"local path has an unexpected entry type: {path}");
        }
    }

    internal static bool IsPrivateReadOnly(LocalEntry entry)
        => entry.Kind == LocalEntryKind.RegularFile && (OperatingSystem.IsWindows()
            ? WindowsPathSecurity.IsPrivateReadOnly(entry)
            : entry.UnixMode == UnixFileMode.UserRead);

    internal static void TightenReadOnly(FileStream stream)
    {
        if (OperatingSystem.IsWindows()) WindowsPathSecurity.TightenReadOnly(stream);
        else UnixPathSecurity.ApplyPermissions(stream.SafeFileHandle, UnixFileMode.UserRead);
    }

    /// <summary>
    /// 该 entry 的 owner 是否就是**可信后端认定的当前主体**（POSIX effective UID /
    /// Windows current owner SID）。验收脚本不得用“owner 非空”或“所有 allow SID 都等于自报 owner”
    /// 代替这条判定。
    /// </summary>
    internal static bool IsCurrentOwner(LocalEntry entry)
        => OperatingSystem.IsWindows()
            // **精确**当前用户：`WindowsIdentity.GetCurrent().User`。不使用 authority 策略里的
            // `CurrentTokenOwner`（提升/SSH token 可能是 Administrators），那回答的是另一个问题。
            ? WindowsPathSecurity.IsExactCurrentUserOwner(entry.Owner)
            : string.Equals(entry.Owner, UnixPathSecurity.CurrentOwner, StringComparison.Ordinal);

    internal static bool IsPrivate(LocalEntry entry)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.IsPrivate(entry)
            : entry.Kind switch
            {
                LocalEntryKind.Directory => entry.UnixMode == OwnerOnlyPath.PrivateDirectoryMode,
                LocalEntryKind.RegularFile => entry.UnixMode == OwnerOnlyPath.PrivateFileMode,
                _ => false,
            };

    internal static LocalEntry TightenDirectory(string path, LocalEntry expected)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = WindowsPathSecurity.LockDirectory(path);
            var opened = WindowsPathSecurity.Inspect(handle);
            Require(opened, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed before handle-bound tightening: {path}");
            }

            WindowsPathSecurity.Tighten(handle, LocalEntryKind.Directory);
            var tightened = WindowsPathSecurity.Inspect(handle);
            Require(tightened, LocalEntryKind.Directory, path);
            if (!opened.SameObject(tightened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed during handle-bound tightening: {path}");
            }

            var atPath = WindowsPathSecurity.Inspect(path);
            Require(atPath, LocalEntryKind.Directory, path);
            if (!tightened.SameObject(atPath))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory no longer matches its tightened handle: {path}");
            }

            return tightened;
        }

        using (var handle = UnixPathSecurity.OpenDirectory(path))
        {
            var opened = UnixPathSecurity.Inspect(handle);
            Require(opened, LocalEntryKind.Directory, path);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed before handle-bound tightening: {path}");
            }

            UnixPathSecurity.Tighten(handle, LocalEntryKind.Directory);
            var tightened = UnixPathSecurity.Inspect(handle);
            Require(tightened, LocalEntryKind.Directory, path);
            if (!opened.SameObject(tightened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed during handle-bound tightening: {path}");
            }

            var atPath = UnixPathSecurity.Inspect(path);
            Require(atPath, LocalEntryKind.Directory, path);
            if (!tightened.SameObject(atPath))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory no longer matches its tightened handle: {path}");
            }

            return tightened;
        }
    }

    internal static void SyncDirectory(string path, LocalEntry expected)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = WindowsPathSecurity.LockDirectory(path);
            var opened = WindowsPathSecurity.Inspect(handle);
            Require(opened, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed before synchronization: {path}");
            }

            var atPath = WindowsPathSecurity.Inspect(path);
            Require(atPath, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!opened.SameObject(atPath))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory no longer matches its synchronization handle: {path}");
            }

            return;
        }

        using (var handle = UnixPathSecurity.OpenDirectory(path))
        {
            var opened = UnixPathSecurity.Inspect(handle);
            Require(opened, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!expected.SameObject(opened))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed before synchronization: {path}");
            }

            UnixPathSecurity.Sync(handle);
            var synced = UnixPathSecurity.Inspect(handle);
            Require(synced, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!opened.SameObject(synced))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory changed during synchronization: {path}");
            }

            var atPath = UnixPathSecurity.Inspect(path);
            Require(atPath, LocalEntryKind.Directory, path, requireCurrentOwner: false);
            if (!synced.SameObject(atPath))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"local directory no longer matches its synchronized handle: {path}");
            }
        }
    }

    internal static bool CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsPathSecurity.CreateDirectory(path);
            return true;
        }

        return UnixPathSecurity.CreateDirectory(path);
    }

    internal static LocalEntry NormalizeCreatedDirectory(
        string path,
        LocalEntry created,
        LocalEntry expectedParent,
        bool createdByHelper,
        bool forceLinuxProcFdChmodFallback)
    {
        if (OperatingSystem.IsWindows())
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(path))
                ?? throw new IOException($"newly created local directory has no parent directory: {path}");
            var reobservedParent = Inspect(parent);
            Require(reobservedParent, LocalEntryKind.Directory, parent, requireCurrentOwner: false);
            WindowsPathSecurity.RequireStableDirectoryAuthority(reobservedParent, parent);
            if (!expectedParent.SameObject(reobservedParent)
                || !expectedParent.SamePermissions(reobservedParent))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"newly created local directory parent changed before its security boundary was verified: {parent}");
            }

            RequireOwnerControlledDirectoryChain(parent);
            var reobserved = Inspect(path);
            Require(reobserved, LocalEntryKind.Directory, path);
            if (!created.SameObject(reobserved))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"newly created local directory changed before its security boundary was verified: {path}");
            }

            var parentAfter = Inspect(parent);
            Require(parentAfter, LocalEntryKind.Directory, parent, requireCurrentOwner: false);
            WindowsPathSecurity.RequireStableDirectoryAuthority(parentAfter, parent);
            if (!reobservedParent.SameObject(parentAfter)
                || !reobservedParent.SamePermissions(parentAfter))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"newly created local directory parent changed while its security boundary was verified: {parent}");
            }

            RequireOwnerControlledDirectoryChain(path);
            return reobserved;
        }

        // umask 只能移除权限位；比 0700 更宽或带特殊位的 entry 不是 umask 掩码结果，
        // 保持原样交回调用方的 privacy 检查 fail closed。
        var mode = created.UnixMode;
        if (mode is null || (mode.Value & ~OwnerOnlyPath.PrivateDirectoryMode) != 0)
        {
            return created;
        }

        return UnixPathSecurity.NormalizeCreatedDirectoryMode(
            path,
            created,
            expectedParent,
            createdByHelper,
            forceLinuxProcFdChmodFallback);
    }

    internal static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.OpenFile(path, mode, access, share, options)
            : UnixPathSecurity.OpenFile(path, mode, access, share, options);

    internal static string Identity(FileStream stream)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.Identity(stream.SafeFileHandle)
            : UnixPathSecurity.Identity(stream.SafeFileHandle);

    internal static LocalEntry Inspect(FileStream stream)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.Inspect(stream)
            : UnixPathSecurity.Inspect(stream.SafeFileHandle);

    internal static void RequireHandlePath(FileStream stream, string path, LocalEntry opened)
    {
        RequireOwnerControlledDirectoryChain(
            Path.GetDirectoryName(Path.GetFullPath(path))
                ?? throw new IOException($"local file has no parent directory: {path}"));
        if (OperatingSystem.IsWindows())
        {
            if (!WindowsPathSecurity.RefersToPath(stream, path))
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.IdentityChanged,
                    $"opened handle does not resolve to the requested local path: {path}");
            }

            return;
        }

        var atPath = UnixPathSecurity.Inspect(path);
        Require(atPath, LocalEntryKind.RegularFile, path);
        if (!opened.SameObject(atPath))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.IdentityChanged,
                $"opened handle does not match the validated local path: {path}");
        }
    }

    internal static void RequireOwnerControlledDirectoryChain(string path)
        => RequireOwnerControlledDirectoryChain(
            path,
            new HashSet<string>(StringComparer.Ordinal));

    private static void RequireOwnerControlledDirectoryChain(
        string path,
        HashSet<string> resolvedLinks)
    {
        var current = Path.GetFullPath(path);
        while (true)
        {
            var entry = Inspect(current);
            if (entry.Kind == LocalEntryKind.Missing)
            {
                current = Path.GetDirectoryName(current)
                    ?? throw new IOException($"local path has no existing directory ancestor: {path}");
                continue;
            }

            if (entry.Kind == LocalEntryKind.ReparsePoint)
            {
                if (OperatingSystem.IsWindows()
                    || !string.Equals(entry.Owner, "0", StringComparison.Ordinal))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.ReparsePoint,
                        $"local directory chain contains a symlink or reparse point: {current}");
                }

                if (!resolvedLinks.Add(entry.Identity))
                {
                    throw new LocalPathSecurityException(
                        LocalPathSecurityFailure.ReparsePoint,
                        $"trusted local symlink chain contains a cycle: {current}");
                }

                try
                {
                    var rawTarget = UnixPathSecurity.ResolveLinkTarget(current);
                    var linkParent = Path.GetDirectoryName(current)
                        ?? throw new IOException($"trusted local symlink has no parent directory: {current}");
                    var resolvedTarget = Path.GetFullPath(
                        Path.IsPathFullyQualified(rawTarget)
                            ? rawTarget
                            : Path.Combine(linkParent, rawTarget));
                    RequireOwnerControlledDirectoryChain(resolvedTarget, resolvedLinks);
                    var afterResolution = Inspect(current);
                    if (!entry.SameObject(afterResolution))
                    {
                        throw new LocalPathSecurityException(
                            LocalPathSecurityFailure.IdentityChanged,
                            $"trusted local symlink changed while its target authority was validated: {current}");
                    }
                }
                finally
                {
                    resolvedLinks.Remove(entry.Identity);
                }
            }
            else if (entry.Kind != LocalEntryKind.Directory)
            {
                throw new LocalPathSecurityException(
                    LocalPathSecurityFailure.UnexpectedType,
                    $"local directory chain contains a non-directory entry: {current}");
            }
            else if (OperatingSystem.IsWindows())
            {
                WindowsPathSecurity.RequireStableDirectoryAuthority(entry, current);
            }
            else
            {
                UnixPathSecurity.RequireStableDirectoryAuthority(entry, current);
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.Ordinal))
            {
                return;
            }

            current = parent;
        }
    }

    internal static void Tighten(FileStream stream, LocalEntryKind kind)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsPathSecurity.Tighten(stream, kind);
        }
        else
        {
            UnixPathSecurity.Tighten(stream, kind);
        }
    }

    internal static void ApplyPermissions(FileStream stream, LocalEntry permissions)
    {
        if (OperatingSystem.IsWindows())
        {
            if (permissions.WindowsSecurity is null)
            {
                throw new IOException("missing captured Windows security descriptor");
            }

            var security = new System.Security.AccessControl.FileSecurity();
            security.SetSecurityDescriptorSddlForm(
                permissions.WindowsSecurity,
                System.Security.AccessControl.AccessControlSections.Access);
            stream.SetAccessControl(security);
            return;
        }

        UnixPathSecurity.ApplyPermissions(
            stream.SafeFileHandle,
            permissions.UnixMode ?? throw new IOException("missing captured Unix mode"));
    }

    internal static void Exchange(string first, string second)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Windows atomic replacement must use the native replace operation");
        }

        UnixPathSecurity.Exchange(first, second);
    }

    internal static bool MoveFileNoReplace(string source, string target)
        => OperatingSystem.IsWindows()
            ? WindowsPathSecurity.MoveFileNoReplace(source, target)
            : UnixPathSecurity.MoveFileNoReplace(source, target);
}
