using Longe.LocalStorage;

namespace Longe.Skill.Library;

/// <summary>可信管理消费者传入的明确用户手势；模型工具不拥有此入口。</summary>
public enum SkillManagementChannel
{
    /// <summary>直接用户命令。</summary>
    DirectUserCommand = 1,
    /// <summary>已通过浏览器认证和同源检查的管理请求。</summary>
    AuthenticatedWeb = 2,
}

/// <summary>管理调用上下文；工作目录来自 initiating Session 或已认证的明确项目选择。</summary>
/// <param name="Channel">可信入口。</param>
/// <param name="Cwd">本次操作的绝对工作目录。</param>
public sealed record SkillManagementIntent(SkillManagementChannel Channel, string Cwd);

/// <summary>内容来源；每次 Git 获取记录 resolved commit，禁止隐式外部安装器。</summary>
public enum SkillSourceKind
{
    /// <summary>本地普通目录。</summary>
    Local,
    /// <summary>明确仓库、ref 与子目录的 Git 来源。</summary>
    Git,
    /// <summary>用户确认的工作台草稿。以内容摘要为来源，无外部目录。</summary>
    Workbench,
}

/// <summary>来源身份；名称不作为来源的替代。</summary>
/// <param name="Kind">来源类型。</param>
/// <param name="Location">本地绝对目录、Git 仓库地址或工作台草稿的内容摘要。</param>
/// <param name="Subdirectory">Git 仓库内的相对技能目录。</param>
/// <param name="RequestedRef">Git 的明确 branch/tag/commit。</param>
public sealed record SkillSource(SkillSourceKind Kind, string Location, string Subdirectory = "", string? RequestedRef = null);

/// <summary>一次已验证的不可变内容发布。</summary>
/// <param name="Digest">完整内容树摘要。</param>
/// <param name="StorageId">内部内容目录身份。</param>
/// <param name="AcquiredAt">取得时间。</param>
/// <param name="ResolvedCommit">Git resolved commit；本地为空。</param>
public sealed record SkillRevision(string Digest, string StorageId, DateTimeOffset AcquiredAt, string? ResolvedCommit);

/// <summary>库条目；当前与上一版本独立保留，更新不改历史内容。</summary>
/// <param name="Identity">由来源计算的稳定身份。</param>
/// <param name="Name">缺省项目 alias。</param>
/// <param name="Source">明确来源。</param>
/// <param name="Current">当前发布。</param>
/// <param name="Previous">可回退的上一发布。</param>
/// <param name="Removed">用户移出了它：内容、两版和启用记录都留着，恢复以后和移出前一样（技能库 R-3）。</param>
public sealed record LibraryEntry(string Identity, string Name, SkillSource Source, SkillRevision Current, SkillRevision? Previous,
    bool Removed = false);

/// <summary>显式启用记录；Project 为 null 仅表示显式用户级启用。</summary>
/// <param name="Project">规范化项目边界或用户级 null。</param>
/// <param name="Alias">项目内调用名称。</param>
/// <param name="Identity">库条目身份。</param>
public sealed record ProjectActivation(string? Project, string Alias, string Identity);

/// <summary>单一 durable 管理权威的完整快照。</summary>
/// <param name="Revision">跨进程、重启单调递增的管理版本。</param>
/// <param name="Entries">库条目。</param>
/// <param name="Activations">显式启用记录。</param>
public sealed record SkillLibrarySnapshot(long Revision, IReadOnlyList<LibraryEntry> Entries, IReadOnlyList<ProjectActivation> Activations);

/// <summary>只读更新预览；更新时必须再次验证管理版本与候选内容摘要。</summary>
/// <param name="Identity">目标条目。</param>
/// <param name="ExpectedRevision">预览时管理版本。</param>
/// <param name="CurrentDigest">当前发布摘要。</param>
/// <param name="CandidateDigest">检查取得的候选摘要。</param>
/// <param name="ResolvedCommit">候选的 Git commit。</param>
/// <param name="AffectedProjects">受影响的显式项目；用户级用星号表示。</param>
public sealed record SkillUpdatePreview(string Identity, long ExpectedRevision, string CurrentDigest, string CandidateDigest,
    string? ResolvedCommit, IReadOnlyList<string> AffectedProjects);

/// <summary>管理冲突；调用者刷新预览后才能重试。</summary>
public sealed class SkillLibraryConflictException(string message) : InvalidOperationException(message);

/// <summary>中央 Skill 库管理服务；所有修改均显式意图、expected revision 和原子提交。</summary>
public interface ISkillLibrary
{
    /// <summary>只读扫描已知全局安装目录；发现不导入、不启用，来源问题随结果返回。</summary>
    ValueTask<SkillDiscoverySnapshot> DiscoverAsync(CancellationToken cancellation = default);
    /// <summary>按当前发现的来源身份预览正文；拒绝任意文件路径，不需要项目或修改意图。</summary>
    ValueTask<SkillDocumentPreview> PreviewDiscoveredAsync(string identity, CancellationToken cancellation = default);
    /// <summary>读取当前 durable 管理记录；损坏不得伪装为空库。</summary>
    ValueTask<SkillLibrarySnapshot> ReadAsync(CancellationToken cancellation = default);
    /// <summary>导入完整目录；相同来源/内容幂等，入库不启用。</summary>
    ValueTask<SkillLibrarySnapshot> ImportAsync(SkillSource source, string name, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>在当前项目启用；用户级必须显式选择 userLevel。</summary>
    ValueTask<SkillLibrarySnapshot> EnableAsync(string identity, string alias, bool userLevel, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>停用指定 scope 的 alias；不删除来源内容。</summary>
    ValueTask<SkillLibrarySnapshot> DisableAsync(string alias, bool userLevel, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>识别项目边界；Git worktree 独立，无 Git 时复用已登记的最近项目祖先。</summary>
    ValueTask<string> ResolveProjectAsync(string cwd, CancellationToken cancellation = default);
    /// <summary>检查来源变化，不发布、不自动执行任何内容。</summary>
    ValueTask<SkillUpdatePreview> CheckAsync(string identity, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>应用已预览内容；来源再次变化时拒绝静默发布未预览版本。</summary>
    ValueTask<SkillLibrarySnapshot> UpdateAsync(string identity, string expectedDigest, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>回退到保留的上一版本。</summary>
    ValueTask<SkillLibrarySnapshot> RollbackAsync(string identity, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>移除无启用引用的库条目；已加载快照与历史修订仍保留。</summary>
    ValueTask<SkillLibrarySnapshot> RemoveAsync(string identity, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>读取 exact 内容版本并验证摘要；不通过展示名称定位路径。</summary>
    ValueTask<LocalContentSnapshot> ReadContentAsync(string identity, string digest, CancellationToken cancellation = default);
    /// <summary>订阅本服务提交后的管理版本；订阅句柄须挂消费者 scope。</summary>
    IDisposable Watch(Action<long> changed);
}
