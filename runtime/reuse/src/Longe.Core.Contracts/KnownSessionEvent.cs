namespace Longe.Core;

/// <summary>
/// 已知会话事件描述条目（发行版本固化的词汇快照）。
/// 包含事件名称、required-on-read、surface 资格等稳定元数据，
/// 用于判定可收集 ALC 注册的描述符是否属于已知词汇而非外部新增事件。
/// </summary>
public sealed record KnownSessionEvent(
    string Name,
    bool RequiredOnRead,
    bool IsSurfaceEligible,
    string? AssemblyName = null,
    string? DeclaringMember = null,
    string? DataTypeFullName = null,
    bool? RequiresMessageProjection = null)
{
    /// <summary>判定某运行期描述符是否与本已知词汇等价。</summary>
    /// <param name="type">待比对的会话事件描述符。</param>
    /// <returns>若名称、requiredOnRead、surface 资格（以及已知词汇记录了的载荷类型全名与投影要求）一致则为 <see langword="true"/>；否则为 <see langword="false"/>。</returns>
    public bool IsEquivalent(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return string.Equals(Name, type.Name, StringComparison.Ordinal)
            && (DataTypeFullName is null || string.Equals(DataTypeFullName, type.DataType.FullName, StringComparison.Ordinal))
            && RequiredOnRead == type.RequiredOnRead
            && IsSurfaceEligible == type.IsSurfaceEligible
            && (RequiresMessageProjection is null || RequiresMessageProjection.Value == type.RequiresMessageProjection);
    }
}
