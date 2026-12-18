using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Skill;

/// <summary>Stable machine-routable skill failure codes (upstream <c>SkillErrorCode</c>).</summary>
public static class SkillErrorCodes
{
    /// <summary>No visible skill matches the requested id, or its resource is missing/expired.</summary>
    public const string NotFound = "SKILL_NOT_FOUND";

    /// <summary>The skill exists, but its invocation policy forbids model calls.</summary>
    public const string NotModelInvocable = "SKILL_NOT_MODEL_INVOCABLE";

    /// <summary>A provider returned an invalid candidate, definition, or catalog observation.</summary>
    public const string InvalidDefinition = "SKILL_INVALID_DEFINITION";

    /// <summary>Reading a skill or supporting resource failed for a reason other than absence.</summary>
    public const string ReadFailed = "SKILL_READ_FAILED";
}

/// <summary>Typed skill failure carrying a <see cref="SkillErrorCodes"/> code (upstream <c>SkillError</c>).</summary>
public sealed class SkillException(string code, string message, Exception? inner = null)
    : HarnessException(code, message, inner)
{
    /// <inheritdoc />
    public override string ErrorName => "SkillError";
}

/// <summary>技能调用策略；catalog、tool 与直接手势三条路径共用同一判定。</summary>
public enum SkillInvocationPolicy
{
    /// <summary>仅模型可调用。</summary>
    ModelOnly,

    /// <summary>仅用户可调用。</summary>
    UserOnly,

    /// <summary>模型与用户都可调用。</summary>
    Both,

    /// <summary>禁用（发现但不可调用）。</summary>
    Disabled,
}

/// <summary>catalog 可见的技能摘要；不暴露路径或正文。</summary>
public sealed record SkillSummary
{
    /// <summary>创建摘要。</summary>
    /// <param name="id">稳定 id（文件名或目录名）。</param>
    /// <param name="title">标题。</param>
    /// <param name="description">描述。</param>
    /// <param name="rank">同层排序 rank，小者靠前。</param>
    /// <param name="provider">提供者名。</param>
    /// <param name="policy">调用策略。</param>
    [JsonConstructor]
    public SkillSummary(
        string id,
        string title,
        string description,
        int rank,
        string provider,
        SkillInvocationPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        Id = id;
        Title = title;
        Description = description;
        Rank = rank;
        Provider = provider;
        Policy = policy;
    }

    /// <summary>稳定 id。</summary>
    public string Id { get; }

    /// <summary>标题。</summary>
    public string Title { get; }

    /// <summary>描述。</summary>
    public string Description { get; }

    /// <summary>同层排序 rank。</summary>
    public int Rank { get; }

    /// <summary>提供者名。</summary>
    public string Provider { get; }

    /// <summary>调用策略。</summary>
    public SkillInvocationPolicy Policy { get; }
}

/// <summary>提供者的不可变发现结果；locator 仅由该 exact provider 解释，不进入公开 catalog。</summary>
public sealed record SkillCandidate
{
    /// <summary>创建绑定来源和版本的候选。</summary>
    /// <param name="summary">公开摘要。</param>
    /// <param name="sourceKey">同一 provider 内稳定的具体来源身份。</param>
    /// <param name="revision">完整内容 digest；显式 ISkillSourceRevisionProvider 可使用受验证的不可变 source revision。</param>
    /// <param name="locator">提供者私有的 exact 来源句柄。</param>
    public SkillCandidate(SkillSummary summary, string sourceKey, string revision, object locator)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(locator);
        Summary = summary;
        SourceKey = sourceKey;
        Revision = revision;
        Locator = locator;
    }
    /// <summary>公开摘要。</summary>
    public SkillSummary Summary { get; }
    /// <summary>具体来源身份，不使用展示名称代替。</summary>
    public string SourceKey { get; }
    /// <summary>完整内容 digest 或显式按需 provider 的不可变 source revision。</summary>
    public string Revision { get; }
    /// <summary>只有创建它的 provider 能解释的来源句柄。</summary>
    public object Locator { get; }
}

/// <summary>一次 scoped 观察结果。</summary>
public sealed record SkillObservation
{
    /// <summary>创建观察结果。</summary>
    /// <param name="complete">该 scope 是否完整枚举成功。</param>
    /// <param name="candidates">带来源与版本的候选。</param>
    /// <param name="generation">观察时的代数（供失效判断）。</param>
    public SkillObservation(bool complete, IReadOnlyList<SkillCandidate> candidates, long generation)
    {
        Complete = complete;
        Candidates = candidates.ToArray();
        Skills = candidates.Select(candidate => candidate.Summary).ToArray();
        Generation = generation;
    }

    /// <summary>该 scope 是否完整枚举成功。</summary>
    public bool Complete { get; }

    /// <summary>带 exact 来源句柄的候选，只用于运行时选择。</summary>
    public IReadOnlyList<SkillCandidate> Candidates { get; }

    /// <summary>观察到的摘要。</summary>
    public IReadOnlyList<SkillSummary> Skills { get; }

    /// <summary>观察时的代数。</summary>
    public long Generation { get; }
}

/// <summary>一个 scope 的技能提供者。</summary>
public interface ISkillProvider
{
    /// <summary>提供者名（同层排序键之一）。</summary>
    string Name { get; }

    /// <summary>枚举该 cwd 可见的技能摘要。</summary>
    /// <param name="cwd">工作目录。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>观察结果；失败抛出，不静默。</returns>
    ValueTask<SkillObservation> ObserveAsync(string cwd, CancellationToken cancellation = default);

    /// <summary>读取选中的 exact candidate；版本或来源变化必须失败，不重新按 id 搜索。</summary>
    /// <param name="cwd">工作目录。</param>
    /// <param name="candidate">本提供者此前观察得到的候选。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>正文与全部配套资源的不可变快照。</returns>
    ValueTask<SkillContent> LoadAsync(string cwd, SkillCandidate candidate, CancellationToken cancellation = default);
}

/// <summary>支持按需正文的显式来源版本校验缝；普通 provider 仍必须使用完整内容树 digest。</summary>
/// <remarks>Revision 必须绑定可验证的不可变来源（例如 exact CLI binary digest 与 captured metadata），不能只用展示版本号。
/// Load 返回的 SkillContent.Revision 仍是完整内容 digest；此缝返回经过前后核对的 source revision，Registry 再与 candidate 比对。</remarks>
public interface ISkillSourceRevisionProvider : ISkillProvider
{
    /// <summary>验证此 exact candidate 与内容来自本 provider 的同一不可变来源；来源变化、内容替换或 I/O 失败必须向上抛出。</summary>
    ValueTask<string> ValidateSourceRevisionAsync(string cwd, SkillCandidate candidate, SkillContent content,
        CancellationToken cancellation = default);
}

/// <summary>
/// <c>skill/catalog</c> payload：一次 catalog view 的 durable whole replacement。
/// 可选 <see cref="Incomplete"/>（same-version，<c>2026-10-25-skill-catalog-incomplete</c>）标记发现不完整，
/// 缺席即完整；旧读者忽略该字段。
/// </summary>
public sealed class SkillCatalogEventData
{
    /// <summary>创建 catalog 事件。</summary>
    /// <param name="cwd">观察时的工作目录。</param>
    /// <param name="skills">可见摘要（合并后）；不完整时只含已确认技能。</param>
    /// <param name="incomplete">本次发现是否不完整；<see langword="false"/> 时不写出该字段。</param>
    [JsonConstructor]
    public SkillCatalogEventData(string cwd, IReadOnlyList<SkillSummary> skills, bool incomplete = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cwd);
        ArgumentNullException.ThrowIfNull(skills);
        Cwd = cwd;
        Skills = skills;
        Incomplete = incomplete;
    }

    /// <summary>观察时的工作目录。</summary>
    public string Cwd { get; }

    /// <summary>可见摘要（合并后）；不完整时只含本次已确认的技能。</summary>
    public IReadOnlyList<SkillSummary> Skills { get; }

    /// <summary>
    /// 本次发现不完整（某些技能根不可读）。只写出 <see langword="true"/>；缺席表示完整。
    /// 完整性参与 catalog 摘要：条目相同但完整性恢复时会重新发布。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Incomplete { get; }
}

/// <summary>skill 事件 vocabulary。</summary>
public static class SkillEvents
{
    /// <summary>记录一次 complete catalog view（whole replacement）。</summary>
    public static SessionEventType<SkillCatalogEventData> Catalog { get; } = new(
        "skill/catalog",
        Utf16Json.CreateCodec(SkillJsonContext.Default.SkillCatalogEventData),
        data => ArgumentNullException.ThrowIfNull(data));
}

/// <summary>skill payload 的 JSON metadata。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SkillCatalogEventData))]
[JsonSerializable(typeof(SkillSummary))]
internal sealed partial class SkillJsonContext : JsonSerializerContext;
