using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Workspace;

/// <summary>workspace 稳定错误码。</summary>
public static class WorkspaceErrorCodes
{
    /// <summary>canonical path 已注册。</summary>
    public const string DuplicateCanonical = "DUPLICATE_CANONICAL";

    /// <summary>注册的目录不存在。</summary>
    public const string MissingDirectory = "MISSING_DIRECTORY";

    /// <summary>路径不是全限定拼写（相对、Windows 盘符相对或当前盘根相对），在任何文件系统访问之前拒绝。</summary>
    public const string PathNotFullyQualified = "PATH_NOT_FULLY_QUALIFIED";

    /// <summary>引用的 workspace 不存在。</summary>
    public const string UnknownWorkspace = "UNKNOWN_WORKSPACE";

    /// <summary>重命名为空白。</summary>
    public const string EmptyTitle = "EMPTY_TITLE";

    /// <summary>显示名与其他 workspace 冲突。</summary>
    public const string NameConflict = "NAME_CONFLICT";

    /// <summary>workspace 视角的 session 缺席；与 Session.Query 的同名码分属不同 owner（#137 去重）。</summary>
    public const string UnknownSession = "WORKSPACE_UNKNOWN_SESSION";

    /// <summary>移动的会话或其 anchor 不在该 workspace 的手工顺序内。</summary>
    public const string MoveInvalid = "MOVE_INVALID";

    /// <summary>会话 header 的 cwd 无法归属于目标 workspace。</summary>
    public const string SessionPathMismatch = "SESSION_PATH_MISMATCH";

    /// <summary>消费者积压超过界限，须重新订阅以取得最新 baseline。</summary>
    public const string FollowOverflow = "FOLLOW_OVERFLOW";

    /// <summary>对已归档会话请求 pin；pin 与 archive 互斥。</summary>
    public const string ArchivedSessionPin = "ARCHIVED_SESSION_PIN";

    /// <summary>不带 stopActivity 归档时 provider 上报了非空 activity，写入被拒绝。</summary>
    public const string ActiveSession = "ACTIVE_SESSION";

    /// <summary>持久化的 order 与 entries 不一致（corruption）。</summary>
    public const string CorruptOrder = "CORRUPT_ORDER";

    /// <summary>bootstrap 恢复失败。</summary>
    public const string RecoveryFailure = "RECOVERY_FAILURE";
}

/// <summary>workspace 领域异常。</summary>
public class WorkspaceException(string code, string message, Exception? inner = null, string? subjectId = null)
    : Exception($"[{code}] {message}", inner), IRemoteMarkedFailure
{
    /// <summary>稳定错误码。</summary>
    public string Code { get; } = code;

    /// <summary>Remote wire 码（#137）：域前缀 + kebab 化的稳定码。</summary>
    string IRemoteMarkedFailure.RemoteCode => Code switch
    {
        WorkspaceErrorCodes.MissingDirectory or WorkspaceErrorCodes.PathNotFullyQualified => "workspace/invalid-path",
        WorkspaceErrorCodes.NameConflict => "workspace/name-conflict",
        WorkspaceErrorCodes.EmptyTitle => "gateway/bad-request",
        WorkspaceErrorCodes.UnknownWorkspace => "workspace/not-found",
        WorkspaceErrorCodes.UnknownSession => "session/not-found",
        WorkspaceErrorCodes.MoveInvalid => "workspace/move-invalid",
        WorkspaceErrorCodes.ArchivedSessionPin => "gateway/bad-request",
        WorkspaceErrorCodes.ActiveSession => "workspace/session-active",
        _ => $"workspace/{RemoteFailures.Kebab(Code)}",
    };

    /// <summary>按码收窄的 Remote details。</summary>
    JsonObject? IRemoteMarkedFailure.RemoteDetails => new JsonObject { ["code"] = Code };

    /// <summary>导致失败的确切 workspace 或 Session id（包括排序 anchor）。</summary>
    public string? SubjectId { get; } = subjectId;
}

/// <summary>
/// 不带 <see cref="ArchiveSessionOptions.StopActivity"/> 归档时的 activity 拒绝
/// （dsh <c>WorkspaceActiveSessionError</c>）：写入未发生，消息列出上报的 kind。
/// </summary>
public sealed class WorkspaceActiveSessionError : WorkspaceException
{
    /// <summary>以完整 provider 上报构造。</summary>
    /// <param name="sessionId">被拒绝归档的 Session 身份。</param>
    /// <param name="activity">registry provider 上报的非空 activity 集。</param>
    public WorkspaceActiveSessionError(string sessionId, IReadOnlyList<SessionActivity> activity)
        : base(
            WorkspaceErrorCodes.ActiveSession,
            $"cannot archive session '{sessionId}': the session is active "
                + $"({string.Join(", ", activity.Select(entry => entry.Kind))})",
            subjectId: sessionId)
    {
        Activity = activity;
    }

    /// <summary>registry provider 上报的完整 activity 集（wire details 的 <c>activity</c>）。</summary>
    public IReadOnlyList<SessionActivity> Activity { get; }
}

/// <summary><see cref="IWorkspaceRegistry.ArchiveSessionAsync"/> 的调用方选项。</summary>
/// <param name="StopActivity">
/// true：跳过 activity 询问直接 durable 归档，再经 <c>workspace/session-stop</c>
/// 并行派发各家 provider 的停止请求；false：非空 activity 以
/// <see cref="WorkspaceActiveSessionError"/> 拒绝且不写 durable。
/// </param>
public sealed record ArchiveSessionOptions(bool StopActivity = false);

/// <summary>workspace 稳定 id。</summary>
public readonly record struct WorkspaceId(string Value)
{
    /// <summary>生成一个新 id。</summary>
    public static WorkspaceId Create() => new($"ws_{Guid.NewGuid():N}");
}

/// <summary>一条 workspace 注册。</summary>
/// <param name="Title">用户给的显示名（dsh workspace title）；null = 从 canonical path 派生。</param>
public sealed record WorkspaceEntry(
    string Id,
    string CanonicalPath,
    long CreatedAt,
    bool Archived,
    string? Title = null)
{
    /// <summary>显式归属的会话手工顺序；不会按 cwd 统计自动补入。</summary>
    [JsonRequired]
    public ImmutableArray<string> SessionIds { get; init; } = [];

    /// <summary>最后一次行修改的 Unix 毫秒时间；整体排序和会话归档不改变它。</summary>
    [JsonRequired]
    public long UpdatedAt { get; init; } = CreatedAt;

    /// <summary>有效显示名：显式 title 优先，否则 canonical path 的末段（dsh 默认行为）。</summary>
    [JsonIgnore]
    public string EffectiveTitle =>
        Title ?? (Path.TrimEndingDirectorySeparator(CanonicalPath) is { } trimmed
            && trimmed.Length > 0
            && Path.GetFileName(trimmed) is { Length: > 0 } name
            ? name
            : CanonicalPath);

    /// <summary>按持久化字段与会话顺序比较，JSON 往返不会改变相等关系。</summary>
    public bool Equals(WorkspaceEntry? other)
        => other is not null && Id == other.Id && CanonicalPath == other.CanonicalPath
            && CreatedAt == other.CreatedAt && Archived == other.Archived && Title == other.Title
            && UpdatedAt == other.UpdatedAt && SessionIds.AsSpan().SequenceEqual(other.SessionIds.AsSpan());

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id); hash.Add(CanonicalPath); hash.Add(CreatedAt);
        hash.Add(Archived); hash.Add(Title); hash.Add(UpdatedAt);
        foreach (var id in SessionIds) hash.Add(id);
        return hash.ToHashCode();
    }
}

/// <summary>registry 的持久化形态。</summary>
/// <param name="ArchivedSessionIds">dsh 同名概念：已归档会话的全局集合（只影响列表展示，不碰运行与日志）。</param>
/// <param name="PinnedSessionIds">registry 全局 pin 集合：pin 顺序（最近 pin 在前）。与
/// upstream 的 <c>.default([])</c> 同语义——缺省字段读为空，SchemaVersion 不递增
/// （pre-release stance：可选追加属于 same-version 差分）。pin 与 archive 互斥，
/// archive 在同一次 durable 写里丢弃该会话的 pin。</param>
public sealed record WorkspaceRegistryState(
    int SchemaVersion,
    IReadOnlyList<string> Order,
    IReadOnlyList<WorkspaceEntry> Entries,
    IReadOnlyList<string>? ArchivedSessionIds = null,
    IReadOnlyList<string>? PinnedSessionIds = null)
{
    /// <summary>归档会话集合（null 与空等价）。</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ArchivedSessions => ArchivedSessionIds ?? [];

    /// <summary>pin 会话集合（null 与空等价）。</summary>
    [JsonIgnore]
    public IReadOnlyList<string> PinnedSessions => PinnedSessionIds ?? [];
}

/// <summary>同一次 registry 提交的不可变有序快照；供订阅者生成增量。</summary>
public sealed record WorkspaceRegistrySnapshot(
    ImmutableArray<WorkspaceEntry> Entries,
    ImmutableArray<string> ArchivedSessionIds,
    ImmutableArray<string> PinnedSessionIds);

/// <summary>一个 workspace 的会话统计（只读 SessionHeader 推得）。</summary>
public sealed record WorkspaceAccounting(string WorkspaceId, int SessionCount, long? LastSessionCreatedAt);

/// <summary>
/// durable Workspace registry：create/list/reorder/archive/delete-registration、
/// canonical path identity、session accounting 与启动 bootstrap。
/// 删除只移除注册，永不删除目录、Session 或日志。
/// </summary>
public interface IWorkspaceRegistry
{
    /// <summary>
    /// 注册一个 workspace 目录；非全限定拼写（含空串）在访问文件系统之前失败，canonical duplicate 与 missing directory 均失败。
    /// </summary>
    ValueTask<WorkspaceEntry> CreateAsync(string path, CancellationToken cancellation = default);

    /// <summary>按声明顺序列出全部注册。</summary>
    ValueTask<IReadOnlyList<WorkspaceEntry>> ListAsync(CancellationToken cancellation = default);

    /// <summary>整体替换顺序；必须恰好覆盖全部注册。</summary>
    ValueTask ReorderAsync(IReadOnlyList<string> order, CancellationToken cancellation = default);

    /// <summary>原子移动一个 workspace；null anchor 表示末尾，self-anchor 幂等。</summary>
    ValueTask<IReadOnlyList<string>> InsertBeforeAsync(string id, string? beforeId = null, CancellationToken cancellation = default);

    /// <summary>从同一个写入锁取得首次快照并订阅后续提交；慢消费者或权威丢失会使流失败。</summary>
    IAsyncEnumerable<WorkspaceRegistrySnapshot> FollowAsync(CancellationToken cancellation = default);

    /// <summary>核对权威 SessionHeader 的 cwd 后前插会话，重复 attach 保持原位置。</summary>
    ValueTask<WorkspaceEntry> AttachSessionAsync(string id, string sessionId, CancellationToken cancellation = default);

    /// <summary>移除显式归属，保留会话本身；缺席时幂等。</summary>
    ValueTask<WorkspaceEntry> DetachSessionAsync(string id, string sessionId, CancellationToken cancellation = default);

    /// <summary>原子修改 workspace 内已有会话的手工顺序；缺席的 moved 或 anchor 均拒绝。</summary>
    ValueTask<WorkspaceEntry> InsertSessionBeforeAsync(string id, string sessionId, string? beforeSessionId = null, CancellationToken cancellation = default);

    /// <summary>归档/取消归档。</summary>
    ValueTask<WorkspaceEntry> ArchiveAsync(string id, bool archived, CancellationToken cancellation = default);

    /// <summary>重命名显示名（dsh workspace.rename：空白拒绝、与其他 workspace 的有效名冲突拒绝）。</summary>
    ValueTask<WorkspaceEntry> RenameAsync(string id, string title, CancellationToken cancellation = default);

    /// <summary>
    /// 归档一个会话（dsh workspace.archiveSession）：id 加入全局 archivedSessionIds，
    /// 列表默认隐藏；不影响运行中与日志。不带 <see cref="ArchiveSessionOptions.StopActivity"/>
    /// 时先经 <c>workspace/session-activity</c> waterfall 询问各家 provider，非空上报以
    /// <see cref="WorkspaceActiveSessionError"/> 拒绝且不写 durable；
    /// <c>StopActivity=true</c> 时跳过询问、先完成 durable 归档写（含丢弃 pin），再经
    /// <c>workspace/session-stop</c> 并行派发停止请求——派发自身完成即返回，不等待
    /// 运行中的工作 settle，个别 listener 失败记为 contained error 不回滚归档。
    /// </summary>
    ValueTask<IReadOnlyList<string>> ArchiveSessionAsync(string sessionId, ArchiveSessionOptions? options = null, CancellationToken cancellation = default);

    /// <summary>
    /// 取消归档一个会话（dsh workspace.unarchiveSession）：同一操作链上以一次 durable
    /// setState 从 archivedSessionIds 移除；幂等（未归档的 id 是 no-op），且刻意不探测
    /// 会话存在——与 archive 的 unknown-session 校验不对称是上游既定语义。
    /// </summary>
    ValueTask<IReadOnlyList<string>> UnarchiveSessionAsync(string sessionId, CancellationToken cancellation = default);

    /// <summary>当前已归档的会话 id 集合。</summary>
    ValueTask<IReadOnlyList<string>> ArchivedSessionsAsync(CancellationToken cancellation = default);

    /// <summary>
    /// 归档/取消归档之外的独立 pin 面：id 前插入 registry 全局 pin 集合并返回
    /// 完整集合（最近 pin 在前）。已 pin 的 id 幂等（不重排、不写 durable——
    /// upstream pinSession 的 early return）；已归档 id 抛
    /// <see cref="WorkspaceErrorCodes.ArchivedSessionPin"/>（pin 与 archive
    /// 互斥）；未知 id 抛 <see cref="WorkspaceErrorCodes.UnknownSession"/>。
    /// </summary>
    ValueTask<IReadOnlyList<string>> PinSessionAsync(string sessionId, CancellationToken cancellation = default);

    /// <summary>
    /// 从 pin 集合移除 id 并返回完整集合。幂等、不探测会话存在——移除一个不
    /// 存在的 id 不可能引入未知会话（与 unarchive 的同一条不对称语义）。
    /// </summary>
    ValueTask<IReadOnlyList<string>> UnpinSessionAsync(string sessionId, CancellationToken cancellation = default);

    /// <summary>删除注册（保留目录与 Session/日志）。</summary>
    ValueTask DeleteRegistrationAsync(string id, CancellationToken cancellation = default);

    /// <summary>
    /// 首次使用的默认 Workspace 懒初始化（dsh <c>workspaceRegistry.initializeDefault</c>，
    /// #4681）：默认条目（保留 id <c>ws_default</c>）已存在 → 幂等返回该条目；
    /// 任一 workspace / 已归档会话 / 已持久化 SessionHeader 在位 → 返回 <c>null</c>
    /// （无资格，不创建任何 Session 或消息）；否则经 <paramref name="resolveDirectory"/>
    /// 惰性解析候选路径，目录必须全限定（解析后再次核对 header 竞速窗口），
    /// 标题按上游 <c>defaultWorkspaceTitle</c> 取解析路径的末段（根路径则取整段拼写），
    /// 随后在同一提交点上创建默认条目。
    /// </summary>
    /// <param name="resolveDirectory">惰性解析候选目录的回调（宿主侧 Documents 定位）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<WorkspaceEntry?> InitializeDefaultAsync(
        Func<CancellationToken, ValueTask<string>> resolveDirectory,
        CancellationToken cancellation = default);

    /// <summary>统计该 workspace 下的 Session（按 header cwd 归属）。</summary>
    ValueTask<WorkspaceAccounting> AccountAsync(string id, CancellationToken cancellation = default);
}
