namespace Longe.Skill.Library;

/// <summary>首期固定的项目导出目标。</summary>
public enum SkillExportTarget
{
    /// <summary>项目 .agents/skills。</summary>
    Universal,
    /// <summary>项目 .claude/skills。</summary>
    Claude,
}

/// <summary>本功能负责的完整副本；外部观察不改写此权威记录。</summary>
/// <param name="Id">目标稳定身份。</param>
/// <param name="Project">规范化项目边界。</param>
/// <param name="Target">固定目标规则。</param>
/// <param name="Alias">目标目录名。</param>
/// <param name="SkillIdentity">中央库来源身份。</param>
/// <param name="ContentDigest">导出时的内容 revision。</param>
/// <param name="ArtifactDigest">包含 ownership 文件的完整产物摘要。</param>
/// <param name="Ownership">不可复用的本次副本认领标记。</param>
public sealed record SkillInstallation(string Id, string Project, SkillExportTarget Target, string Alias,
    string SkillIdentity, string ContentDigest, string ArtifactDigest, string Ownership);

/// <summary>需显式恢复的未完成目录操作。</summary>
/// <param name="Project">操作项目。</param>
/// <param name="Alias">目标调用名。</param>
/// <param name="Removing">是否正在移除。</param>
public sealed record PendingSkillExport(string Project, string Alias, bool Removing);

/// <summary>独立导出管理版本；库版本与导出同步状态分别记录。</summary>
/// <param name="Revision">导出管理 CAS 版本。</param>
/// <param name="Installations">已提交安装记录。</param>
/// <param name="Pending">尚未完成的可恢复操作。</param>
public sealed record SkillExportSnapshot(long Revision, IReadOnlyList<SkillInstallation> Installations, PendingSkillExport? Pending);

/// <summary>只读观察；status 不作为写入授权。</summary>
/// <param name="Path">目标目录。</param>
/// <param name="Target">目标规则。</param>
/// <param name="Alias">调用名；空字符串表示整个扫描根无法验证。</param>
/// <param name="Status">current/behind/modified/missing/unmanaged/invalid/orphaned。</param>
/// <param name="Installation">受管理时的权威记录。</param>
public sealed record SkillExportObservation(string Path, SkillExportTarget Target, string Alias, string Status, SkillInstallation? Installation);

/// <summary>显式导出消费者；受控普通目录副本，不执行内容或接管已有外部安装。</summary>
public interface ISkillExports
{
    /// <summary>读取已提交记录和未完成操作，不隐式恢复。</summary>
    ValueTask<SkillExportSnapshot> ReadAsync(CancellationToken cancellation = default);
    /// <summary>按当前库版本导出或显式同步，既有副本必须仍匹配 ownership 和完整摘要。</summary>
    ValueTask<SkillExportSnapshot> ExportAsync(string identity, string alias, SkillExportTarget target, long expectedLibraryRevision, long expectedRevision,
        SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>只移除仍完全匹配的受管理副本。</summary>
    ValueTask<SkillExportSnapshot> RemoveAsync(string installationId, long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>继续此前明确授权而未完成的同项目操作，冲突对象保留不覆盖。</summary>
    ValueTask<SkillExportSnapshot> RecoverAsync(long expectedRevision, SkillManagementIntent intent, CancellationToken cancellation = default);
    /// <summary>观察固定目录规则下的管理副本与外部目录，不写入或接管。</summary>
    ValueTask<IReadOnlyList<SkillExportObservation>> ObserveAsync(SkillManagementIntent intent, CancellationToken cancellation = default);
}
