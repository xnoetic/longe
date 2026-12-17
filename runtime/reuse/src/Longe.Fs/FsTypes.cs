namespace Longe.Fs;

/// <summary>A path resolved into a stable identity. Consumers must not parse <see cref="TargetKey"/>.</summary>
public sealed class FsTarget
{
    /// <summary>Creates a resolved target.</summary>
    public FsTarget(string targetKey, string displayPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetKey);
        ArgumentException.ThrowIfNullOrEmpty(displayPath);
        TargetKey = targetKey;
        DisplayPath = displayPath;
    }

    /// <summary>Gets the opaque backend key (local: canonical full path).</summary>
    public string TargetKey { get; }

    /// <summary>Gets the model/UI-facing path.</summary>
    public string DisplayPath { get; }
}

/// <summary>Metadata about a target, or absence when <see cref="IFileSystem.StatAsync"/> returns null.</summary>
public sealed class FsInfo
{
    /// <summary>Creates metadata.</summary>
    public FsInfo(string version, FsEntryType type, long? size = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        Version = version;
        Type = type;
        Size = size;
    }

    /// <summary>Gets the opaque freshness token.</summary>
    public string Version { get; }

    /// <summary>Gets whether the target is a file, directory, or other.</summary>
    public FsEntryType Type { get; }

    /// <summary>Gets the byte size of a regular file, when known.</summary>
    public long? Size { get; }
}

/// <summary>Kind of filesystem entry after following the final symlink.</summary>
public enum FsEntryType
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A directory.</summary>
    Directory,

    /// <summary>Anything else, including broken links.</summary>
    Other,
}

/// <summary>
/// Kind of a path entry without following the final component when it is a
/// symbolic link. Unlike <see cref="FsEntryType"/>, this probe-level vocabulary
/// can report <see cref="Symlink"/> so consumers with trust-boundary rules can
/// reject repository-owned links before resolving a target.
/// </summary>
public enum FsPathEntryType
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A directory.</summary>
    Directory,

    /// <summary>The final component is itself a symbolic link or reparse point.</summary>
    Symlink,

    /// <summary>Anything else: fifo, socket, device, or an unclassifiable entry.</summary>
    Other,
}

/// <summary>
/// Metadata about a path probed without following its final component
/// (<see cref="IFileSystem.LstatAsync"/>). <see cref="Version"/> and
/// <see cref="Size"/> describe the entry itself — for a link they are the
/// link's own freshness and size, not the destination's.
/// </summary>
/// <param name="Version">Opaque freshness token of the path entry right now.</param>
/// <param name="Type">What the path entry is.</param>
/// <param name="Size">Byte size of the entry when the backend reports it.</param>
public sealed record FsPathInfo(string? Version, FsPathEntryType Type, long? Size = null);

/// <summary>One direct child of a listed directory.</summary>
public sealed class FsDirEntry
{
    /// <summary>Creates a directory child.</summary>
    public FsDirEntry(string name, FsEntryType type, FsTarget target, string? version = null, long? size = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Type = type;
        Target = target ?? throw new ArgumentNullException(nameof(target));
        Version = version;
        Size = size;
    }

    /// <summary>Gets the basename.</summary>
    public string Name { get; }

    /// <summary>Gets the child type.</summary>
    public FsEntryType Type { get; }

    /// <summary>Gets the resolved child target.</summary>
    public FsTarget Target { get; }

    /// <summary>Gets the freshness token when cheap to report.</summary>
    public string? Version { get; }

    /// <summary>Gets the file size when known.</summary>
    public long? Size { get; }
}

/// <summary>Guarded write intent. Omitting intent means unconditional create-or-overwrite.</summary>
public abstract class FsWriteIntent
{
    private FsWriteIntent()
    {
    }

    /// <summary>Create only if the target is absent.</summary>
    public static FsWriteIntent CreateIfAbsent { get; } = new CreateIfAbsentIntent();

    /// <summary>Replace only if the current version matches.</summary>
    public static FsWriteIntent ReplaceIfVersion(string version) => new ReplaceIfVersionIntent(version);

    /// <summary>Create-if-absent intent.</summary>
    public sealed class CreateIfAbsentIntent : FsWriteIntent
    {
        internal CreateIfAbsentIntent()
        {
        }
    }

    /// <summary>Version-guarded replace.</summary>
    public sealed class ReplaceIfVersionIntent : FsWriteIntent
    {
        /// <summary>Creates a version-guarded replace.</summary>
        public ReplaceIfVersionIntent(string version)
        {
            ArgumentException.ThrowIfNullOrEmpty(version);
            Version = version;
        }

        /// <summary>Gets the required current version.</summary>
        public string Version { get; }
    }
}

/// <summary>二进制写回的创建状态和新版本。回执不保留调用者的缓冲区。</summary>
public readonly record struct FsBytesWriteOutcome(bool Created, string Version);

/// <summary>Outcome of a full-file write.</summary>
public sealed class FsWriteOutcome
{
    /// <summary>Creates a write outcome.</summary>
    public FsWriteOutcome(bool created, string version, string? before, string after)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        Created = created;
        Version = version;
        Before = before;
        After = after ?? throw new ArgumentNullException(nameof(after));
    }

    /// <summary>Gets whether the write created a new file.</summary>
    public bool Created { get; }

    /// <summary>Gets the version after the write.</summary>
    public string Version { get; }

    /// <summary>Gets prior UTF-8 text, or null on create / non-text prior content.</summary>
    public string? Before { get; }

    /// <summary>Gets the file content after the write.</summary>
    public string After { get; }
}

/// <summary>A literal-replacement edit request.</summary>
public sealed class FsEditRequest
{
    /// <summary>Creates an edit request.</summary>
    public FsEditRequest(string oldString, string newString, bool replaceAll = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(oldString);
        ArgumentNullException.ThrowIfNull(newString);
        OldString = oldString;
        NewString = newString;
        ReplaceAll = replaceAll;
    }

    /// <summary>Gets the literal text to replace.</summary>
    public string OldString { get; }

    /// <summary>Gets the replacement text.</summary>
    public string NewString { get; }

    /// <summary>Gets whether every match is replaced.</summary>
    public bool ReplaceAll { get; }
}

/// <summary>Outcome of a literal edit.</summary>
/// <summary>Result of deleting one regular file.</summary>
public sealed class FsDeleteOutcome
{
    /// <summary>Creates a deletion result.</summary>
    /// <param name="before">LF text the deleted file held, or <see langword="null"/> when it was not UTF-8 text.</param>
    public FsDeleteOutcome(string? before)
    {
        Before = before;
    }

    /// <summary>LF text the deleted file held; <see langword="null"/> when it was not UTF-8 text.</summary>
    public string? Before { get; }
}

public sealed class FsEditOutcome
{
    /// <summary>Creates an edit outcome.</summary>
    public FsEditOutcome(string version, string before, string after)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        Version = version;
        Before = before ?? throw new ArgumentNullException(nameof(before));
        After = after ?? throw new ArgumentNullException(nameof(after));
    }

    /// <summary>Gets the version after the edit.</summary>
    public string Version { get; }

    /// <summary>Gets the file content before the edit.</summary>
    public string Before { get; }

    /// <summary>Gets the file content after the edit.</summary>
    public string After { get; }
}

/// <summary>Stable filesystem failure codes.</summary>
public static class FsErrorCodes
{
    /// <summary>The target does not exist.</summary>
    public const string NotFound = "FS_NOT_FOUND";

    /// <summary>A directory was required.</summary>
    public const string NotDirectory = "FS_NOT_DIRECTORY";

    /// <summary>The file is not UTF-8 text.</summary>
    public const string NotText = "FS_NOT_TEXT";

    /// <summary>A regular file was required.</summary>
    public const string NotRegularFile = "FS_NOT_REGULAR_FILE";

    /// <summary>The file exceeds the caller bound.</summary>
    public const string TooLarge = "FS_TOO_LARGE";

    /// <summary>The OS denied the operation.</summary>
    public const string PermissionDenied = "FS_PERMISSION_DENIED";

    /// <summary>A backend I/O failure.</summary>
    public const string IoError = "FS_IO_ERROR";

    /// <summary>The version guard did not match.</summary>
    public const string StaleVersion = "FS_STALE_VERSION";

    /// <summary>createIfAbsent found an existing target.</summary>
    public const string NotObserved = "FS_NOT_OBSERVED";

    /// <summary>An edit matched more than once without replaceAll.</summary>
    public const string AmbiguousEdit = "FS_AMBIGUOUS_EDIT";

    /// <summary>An edit found no match.</summary>
    public const string EditNotFound = "FS_EDIT_NOT_FOUND";

    /// <summary>Policy denied the observation or mutation.</summary>
    public const string Denied = "FS_DENIED";

    /// <summary>A patch hunk's anchor or old lines did not match the current text (<c>apply_patch</c>).</summary>
    public const string PatchMismatch = "FS_PATCH_MISMATCH";

    /// <summary>A move named the same resolved target as source and destination.</summary>
    public const string SameTarget = "FS_SAME_TARGET";
}

/// <summary>
/// 监视选项：<paramref name="QuietWindow"/> 是聚合窗口——最后一次变化后静默该时长才把
/// 累积的变化作为一批发出；<paramref name="MaxBatchChanges"/> 是单批变化数上限——超出的
/// 变化被丢弃，并在该批 <see cref="FsChangeSet.Overflowed"/> 置位；<paramref name="MaxBatchWindow"/>
/// 是自批内首条变化起的最大聚合时长——持续变化会不断推后静默窗口，该上限保证批量最迟在其
/// 之内发出，不会因持续写入而饿死（对齐 JobCompletionRouter 的 quiet window + max delay 双限）。
/// 三者为 <see langword="null"/> 时由 provider 选取默认值。
/// </summary>
/// <param name="QuietWindow">聚合窗口时长；<see langword="null"/> 用 provider 默认。</param>
/// <param name="MaxBatchChanges">单批变化数上限；<see langword="null"/> 用 provider 默认。</param>
/// <param name="MaxBatchWindow">单批最大聚合时长；<see langword="null"/> 用 provider 默认（quiet window 的 5 倍）。</param>
public sealed record FsWatchOptions(
    TimeSpan? QuietWindow = null,
    int? MaxBatchChanges = null,
    TimeSpan? MaxBatchWindow = null);

/// <summary>一条文件变化的类型。</summary>
public enum FsChangeKind
{
    /// <summary>新建。</summary>
    Created,

    /// <summary>内容或元数据修改。</summary>
    Modified,

    /// <summary>删除。</summary>
    Deleted,

    /// <summary>改名（<see cref="FsChange.OldRelativePath"/> 为原路径）。</summary>
    Renamed,
}

/// <summary>一条文件变化。路径相对监视根，POSIX '/' 分隔。</summary>
/// <param name="RelativePath">变化目标相对监视根的路径（改名为新路径）。</param>
/// <param name="Kind">变化类型。</param>
/// <param name="OldRelativePath">改名时的原相对路径；其他类型为 <see langword="null"/>。</param>
public sealed record FsChange(string RelativePath, FsChangeKind Kind, string? OldRelativePath = null);

/// <summary>
/// 一批聚合后的文件变化。<see cref="Overflowed"/> 为 <see langword="true"/> 表示缓冲或单批
/// 上限溢出：本批可能不完整（甚至为空），消费者应把它当作「发生了大量变化、需重新全量核对」
/// 的信号而非精确增量。
/// </summary>
/// <param name="Changes">本批变化（可能为空，尤其在溢出时）。</param>
/// <param name="Overflowed">是否发生缓冲/上限溢出。</param>
public sealed record FsChangeSet(IReadOnlyList<FsChange> Changes, bool Overflowed);

/// <summary>
/// 一个活动的文件监视流。枚举它以按批消费 <see cref="FsChangeSet"/>；
/// <see cref="IDisposable.Dispose"/> 停止底层监视与缓冲，并使正在进行的枚举正常结束。
/// </summary>
public interface IFileSystemWatch : IAsyncEnumerable<FsChangeSet>, IDisposable;

/// <summary>Structured filesystem failure.</summary>
public sealed class FsException : Exception
{
    /// <summary>Creates a structured failure.</summary>
    public FsException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>Gets the stable failure code.</summary>
    public string Code { get; }

    /// <summary>Gets the canonical durable error name for <c>tool/result.error.name</c>.</summary>
    public string ErrorName => Code switch
    {
        _ when Code.StartsWith("PATCH_", StringComparison.Ordinal) => "PatchToolError",
        _ when Code.StartsWith("SANDBOX_", StringComparison.Ordinal) => "SandboxError",
        _ when Code.StartsWith("PATHZONE_", StringComparison.Ordinal) => "PathZoneError",
        _ => "FsError",
    };
}
