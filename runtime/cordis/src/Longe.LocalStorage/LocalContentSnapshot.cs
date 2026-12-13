using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Longe.LocalStorage;

/// <summary>受路径与大小约束的不可变普通文件内容树，供 Skill 等本地素材复用。</summary>
public sealed class LocalContentSnapshot
{
    /// <summary>排序后的相对文件名。</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary>包含文件名与原始内容的 SHA-256 摘要。</summary>
    public string Digest { get; }

    /// <summary>快照持有的原始文件总字节数。</summary>
    public long TotalBytes => _files.Values.Sum(bytes => (long)bytes.Length);

    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumTotalBytes = 64 * 1024 * 1024;
    private const int MaximumFiles = 1024;
    private readonly Dictionary<string, byte[]> _files;
    private readonly HashSet<string> _executablePaths;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private LocalContentSnapshot(
        Dictionary<string, byte[]> files,
        HashSet<string>? executablePaths = null,
        bool includeExecutableModeInDigest = false)
    {
        _files = files;
        _executablePaths = executablePaths is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(executablePaths, StringComparer.Ordinal);
        Paths = Array.AsReadOnly(files.Keys.Order(StringComparer.Ordinal).ToArray());
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        Span<byte> modeFlag = stackalloc byte[1];
        foreach (var path in Paths)
        {
            var name = Encoding.UTF8.GetBytes(path);
            BinaryPrimitives.WriteInt64LittleEndian(length, name.Length);
            hash.AppendData(length);
            hash.AppendData(name);
            if (includeExecutableModeInDigest)
            {
                modeFlag[0] = _executablePaths.Contains(path) ? (byte)1 : (byte)0;
                hash.AppendData(modeFlag);
            }
            BinaryPrimitives.WriteInt64LittleEndian(length, files[path].Length);
            hash.AppendData(length);
            hash.AppendData(files[path]);
        }
        Digest = Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>返回快照内指定相对路径文件是否带有可执行权限位（POSIX <c>+x</c>）。</summary>
    public bool IsExecutable(string relativePath)
    {
        ValidatePath(relativePath);
        if (!_files.ContainsKey(relativePath))
            throw new FileNotFoundException("Resource is not present in this content revision.", relativePath);
        return _executablePaths.Contains(relativePath);
    }

    /// <summary>安全读取目录，拒绝链接，跳过 Git 元数据并保留来源权限。</summary>
    /// <param name="directory">来源目录。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>完整的不可变快照。</returns>
    public static ValueTask<LocalContentSnapshot> CaptureDirectoryAsync(string directory, CancellationToken cancellation = default)
        => CaptureDirectoryAsync(directory, cancellation, afterRead: null);

    /// <summary>
    /// 安全读取 Skill 目录并计算对可执行位敏感（<c>chmod +x</c> 变化即改变 <see cref="Digest"/>）的整树快照；
    /// 根目录本身若为符号链接（含带尾路径分隔符的拼写）亦立即失败关闭拒绝。
    /// </summary>
    /// <param name="directory">Skill 根目录。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>摘要绑定可执行模式位的不可变快照。</returns>
    public static ValueTask<LocalContentSnapshot> CaptureSkillDirectoryAsync(string directory, CancellationToken cancellation = default)
        => CaptureDirectoryAsync(directory, cancellation, afterRead: null, exactArtifact: false, pruneDirectory: null, includeExecutableModeInDigest: true);

    /// <summary>同 <see cref="CaptureDirectoryAsync(string, CancellationToken)"/>，但遍历时
    /// 对 <paramref name="pruneDirectory"/> 判为真的相对目录整棵跳过——既不读取内容也不做
    /// 链接检查。用于捕获源码树时剔除可再生的构建输出（bin/obj/node_modules/dist）
    /// 等目录：这类目录可能合法包含符号链接（如 pnpm 布局），剔除必须发生在遍历层，
    /// 不能等整树捕获之后再过滤路径。
    /// </summary>
    /// <param name="directory">来源目录。</param>
    /// <param name="pruneDirectory">入参为相对根目录的 '/' 分隔目录路径（不含根本身）；
    /// 返回 <see langword="true"/> 时跳过该子树。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>不含被剔除子树的不可变快照。</returns>
    public static ValueTask<LocalContentSnapshot> CaptureDirectoryAsync(
        string directory, Func<string, bool> pruneDirectory, CancellationToken cancellation = default)
        => CaptureDirectoryAsync(directory, cancellation, afterRead: null, pruneDirectory: pruneDirectory);

    /// <summary>验证已生成的普通文件树，不忽略 Git 元数据，并拒绝无文件的额外目录。</summary>
    /// <param name="directory">已生成产物目录。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>能检测新增元数据或空目录的完整产物快照。</returns>
    public static ValueTask<LocalContentSnapshot> CaptureArtifactDirectoryAsync(string directory, CancellationToken cancellation = default)
        => CaptureDirectoryAsync(directory, cancellation, afterRead: null, exactArtifact: true);

    internal static async ValueTask<LocalContentSnapshot> CaptureDirectoryAsync(
        string directory,
        CancellationToken cancellation,
        Action<string>? afterRead,
        bool exactArtifact = false,
        Func<string, bool>? pruneDirectory = null,
        bool includeExecutableModeInDigest = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellation.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(fullPath) == fullPath
            ? fullPath
            : Path.TrimEndingDirectorySeparator(fullPath);
        PathSecurity.Require(PathSecurity.Inspect(root), LocalEntryKind.Directory, root);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var executablePaths = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        var entryCount = 0;
        var directories = new List<(string Path, LocalPathIdentity Identity, string[] Entries)>();
        var identities = new Dictionary<string, LocalPathIdentity>(StringComparer.Ordinal);
        await VisitAsync(root, 0).ConfigureAwait(false);
        foreach (var (relative, content) in files)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            OwnerOnlyPath.ValidateFile(path, identities[path], tightenPermissions: false);
            var (verified, verifiedExecutable) = await ReadFileWithModeAsync(path, cancellation).ConfigureAwait(false);
            if (!content.AsSpan().SequenceEqual(verified) || executablePaths.Contains(relative) != verifiedExecutable)
                throw new IOException("Content file changed before the tree snapshot was complete.");
        }
        foreach (var (path, identity, entries) in directories)
        {
            cancellation.ThrowIfCancellationRequested();
            OwnerOnlyPath.ValidateDirectory(path, identity, tightenPermissions: false);
            if (!entries.SequenceEqual(EnumerateBounded(path)))
                throw new IOException("Content directory changed before the tree snapshot was complete.");
            if (exactArtifact && path != root && !files.Keys.Any(file => file.StartsWith(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/') + "/", StringComparison.Ordinal)))
                throw new InvalidDataException("Generated artifact contains an unexpected empty directory.");
        }
        return FromFilesCore(files, executablePaths, includeExecutableModeInDigest);

        async ValueTask VisitAsync(string current, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > 32) throw new InvalidDataException("Content tree exceeds 32 directory levels.");
            var identity = OwnerOnlyPath.CaptureDirectory(current, tightenPermissions: false);
            var entries = EnumerateBounded(current);
            entryCount += entries.Length;
            if (entryCount > MaximumFiles) throw new InvalidDataException("Content tree exceeds 1024 entries.");
            directories.Add((current, identity, entries));
            foreach (var entry in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!exactArtifact && Path.GetFileName(entry) == ".git") continue;
                var inspected = PathSecurity.Inspect(entry);
                if (inspected.Kind == LocalEntryKind.Directory)
                {
                    if (pruneDirectory?.Invoke(
                            Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/'))
                        == true)
                    {
                        continue;
                    }
                    await VisitAsync(entry, depth + 1).ConfigureAwait(false);
                    continue;
                }
                PathSecurity.Require(inspected, LocalEntryKind.RegularFile, entry);
                if (files.Count >= MaximumFiles) throw new InvalidDataException("Content tree exceeds 1024 files.");
                var fileIdentity = OwnerOnlyPath.CaptureFile(entry, tightenPermissions: false);
                var (content, isExecutable) = await ReadFileWithModeAsync(entry, cancellation).ConfigureAwait(false);
                OwnerOnlyPath.ValidateFile(entry, fileIdentity, tightenPermissions: false);
                identities.Add(entry, fileIdentity);
                total += content.Length;
                if (total > MaximumTotalBytes) throw new InvalidDataException("Content tree exceeds 64 MiB.");
                var relative = Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/');
                files.Add(relative, content);
                if (isExecutable)
                {
                    executablePaths.Add(relative);
                }
                afterRead?.Invoke(entry);
            }
            OwnerOnlyPath.ValidateDirectory(current, identity, tightenPermissions: false);
            if (!entries.SequenceEqual(EnumerateBounded(current)))
                throw new IOException("Content tree changed while it was being read.");
        }

        string[] EnumerateBounded(string current)
        {
            var entries = new List<string>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                cancellation.ThrowIfCancellationRequested();
                if (entries.Count >= MaximumFiles) throw new InvalidDataException("Content directory exceeds 1024 entries.");
                entries.Add(entry);
            }
            entries.Sort(StringComparer.Ordinal);
            return entries.ToArray();
        }
    }

    /// <summary>安全读取一个文件并为它指定快照内的相对文件名。</summary>
    /// <param name="file">来源文件。</param>
    /// <param name="name">快照内文件名。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>单文件快照。</returns>
    public static async ValueTask<LocalContentSnapshot> CaptureFileAsync(string file, string name, CancellationToken cancellation = default)
        => FromFiles([new(name, await ReadFileAsync(file, cancellation).ConfigureAwait(false))]);

    private static async ValueTask<byte[]> ReadFileAsync(string file, CancellationToken cancellation)
        => (await ReadFileWithModeAsync(file, cancellation).ConfigureAwait(false)).Bytes;

    private static async ValueTask<(byte[] Bytes, bool IsExecutable)> ReadFileWithModeAsync(string file, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var identity = OwnerOnlyPath.CaptureFile(file, tightenPermissions: false);
        await using var stream = OwnerOnlyPath.OpenFile(file, FileMode.Open, FileAccess.Read,
            FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan, tightenPermissions: false);
        OwnerOnlyPath.ValidateFile(stream, identity, tightenPermissions: false);
        var length = stream.Length;
        var writtenAt = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        var isExecutable = IsExecutableHandle(stream.SafeFileHandle);
        if (length > MaximumFileBytes) throw new InvalidDataException("Content file exceeds 8 MiB.");
        using var output = new MemoryStream((int)length);
        var buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > MaximumFileBytes) throw new InvalidDataException("Content file exceeds 8 MiB.");
            output.Write(buffer, 0, count);
        }
        OwnerOnlyPath.ValidateFile(stream, identity, tightenPermissions: false);
        if (length != output.Length
            || length != stream.Length
            || writtenAt != File.GetLastWriteTimeUtc(stream.SafeFileHandle)
            || isExecutable != IsExecutableHandle(stream.SafeFileHandle))
            throw new IOException("Content file changed while it was being read.");
        return (output.ToArray(), isExecutable);
    }

    private static bool IsExecutableHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        const UnixFileMode executeBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(handle) & executeBits) != 0;
    }

    /// <summary>复制文件内容并校验相对路径、大小及跨平台同名冲突。</summary>
    /// <param name="files">相对文件名与内容。</param>
    /// <returns>不受调用者后续修改影响的快照。</returns>
    public static LocalContentSnapshot FromFiles(IEnumerable<KeyValuePair<string, byte[]>> files)
        => FromFilesCore(files, executablePaths: null, includeExecutableModeInDigest: false);

    private static LocalContentSnapshot FromFilesCore(
        IEnumerable<KeyValuePair<string, byte[]>> files,
        HashSet<string>? executablePaths,
        bool includeExecutableModeInDigest)
    {
        ArgumentNullException.ThrowIfNull(files);
        var copy = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var portableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (name, bytes) in files)
        {
            ValidatePath(name);
            ArgumentNullException.ThrowIfNull(bytes);
            if (!portableNames.Add(name)) throw new ArgumentException("Content contains duplicate or case-colliding paths.", nameof(files));
            total += bytes.Length;
            if (bytes.Length > MaximumFileBytes || total > MaximumTotalBytes || copy.Count >= MaximumFiles)
                throw new InvalidDataException("Content exceeds the 8 MiB/file, 64 MiB/tree or 1024 file limit.");
            copy.Add(name, (byte[])bytes.Clone());
        }
        return new LocalContentSnapshot(copy, executablePaths, includeExecutableModeInDigest);
    }

    /// <summary>读取一份可独立修改的资源字节；不接受绝对路径或穿越。</summary>
    /// <param name="relativePath">快照内的相对路径。</param>
    /// <returns>资源内容副本。</returns>
    public byte[] ReadBytes(string relativePath)
    {
        ValidatePath(relativePath);
        return _files.TryGetValue(relativePath, out var bytes)
            ? (byte[])bytes.Clone()
            : throw new FileNotFoundException("Resource is not present in this content revision.", relativePath);
    }

    /// <summary>严格按 UTF-8 读取文本资源；非法编码明确失败。</summary>
    /// <param name="relativePath">快照内的相对路径。</param>
    /// <returns>文本内容。</returns>
    public string ReadText(string relativePath) => StrictUtf8.GetString(ReadBytes(relativePath)).TrimStart('\uFEFF');

    private static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > 1024 || Path.IsPathRooted(path) || path.IndexOfAny(['\\', ':', '\0', '*', '?', '\"', '<', '>', '|']) >= 0
            || path.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new ArgumentException("Resource path must be a portable relative file path.", nameof(path));
    }
}
