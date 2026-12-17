namespace Longe.Novel.Core;

/// <summary>
/// 规范字段的基数。这是**录入与展示提示**，不是拒绝依据：同一规范键出现多条
/// （例如两条互相矛盾的动机）是合法的冲突证据，档案必须保留双方。
/// </summary>
public enum StoryFieldCardinality
{
    /// <summary>语义上通常只有一条（冲突时仍保留双方证据）。</summary>
    Single,

    /// <summary>同一实体可以同时有多条。</summary>
    Many,
}

/// <summary>某个种类的一条规范字段：稳定谓词键 + 显示名 + 基数提示。</summary>
/// <param name="Predicate">规范谓词键（断言 <see cref="StoryClaim.Predicate"/> 的取值）。</param>
/// <param name="Label">中文显示名。</param>
/// <param name="Cardinality">基数提示（不参与校验拒绝）。</param>
public sealed record StoryFieldDefinition(
    string Predicate,
    string Label,
    StoryFieldCardinality Cardinality);

/// <summary>
/// 故事档案的按种类规范字段 schema、校验器与版本迁移（N03 / #1045）。
/// </summary>
/// <remarks>
/// <para>
/// 事实仍然只由带来源、带三轴的 <see cref="StoryClaim"/> 承载；schema 只规定每个种类
/// 的**规范谓词键**，不新增字段存储，也不把实体做成插件。所有规范字段都可空缺：
/// 「未填写」既不是「不存在」，也不是「未知」。
/// </para>
/// <para>
/// 校验器只拒绝**明确错误**：规范名为空、谓词/客体为空、未知更高版本。自定义谓词一律合法，
/// 规范键写在未登记它的种类上也只是那个种类的自定义谓词（「沈砚 状态 重伤」是正常断言，
/// 不因为「状态」是道具的规范键就被拒）：题材未知，不许用修仙 schema 卡死现实题材。
/// </para>
/// <para>
/// 版本迁移：档案记录带 <see cref="StoryEntity.SchemaVersion"/> /
/// <see cref="StoryClaim.SchemaVersion"/>。无版本（0）的旧记录按当前版本读入，
/// 当前版本原样通过；比当前更高的未知版本 fail closed（<see cref="NovelErrorCodes.UnsupportedFormat"/>），
/// 绝不当成旧记录猜测解释。版本只单调前进，迁移幂等。
/// </para>
/// </remarks>
public static class NovelArchiveSchema
{
    /// <summary>当前档案记录 schema 版本（新增规范键或语义变化时递增）。</summary>
    public const int CurrentVersion = 1;

    /// <summary>未带版本字段的既有记录（读入时按当前版本处理）。</summary>
    public const int Unversioned = 0;

    private static readonly StoryFieldDefinition[] NoFields = [];

    private static readonly StoryFieldDefinition[] CharacterFields =
    [
        new("经历", "经历", StoryFieldCardinality.Many),
        new("动机", "动机", StoryFieldCardinality.Single),
        new("声音", "声音", StoryFieldCardinality.Single),
        new("弧线", "弧线", StoryFieldCardinality.Single),
    ];

    private static readonly StoryFieldDefinition[] WorldRuleFields =
    [
        new("条件", "条件", StoryFieldCardinality.Many),
        new("例外", "例外", StoryFieldCardinality.Many),
        new("代价", "代价", StoryFieldCardinality.Single),
    ];

    private static readonly StoryFieldDefinition[] ItemFields =
    [
        new("归属", "归属", StoryFieldCardinality.Many),
        new("状态", "状态", StoryFieldCardinality.Many),
    ];

    private static readonly StoryFieldDefinition[] AbilityFields =
    [
        new("边界", "边界", StoryFieldCardinality.Many),
    ];

    private static readonly IReadOnlyDictionary<StoryEntityKind, IReadOnlyList<StoryFieldDefinition>> Table =
        new Dictionary<StoryEntityKind, IReadOnlyList<StoryFieldDefinition>>
        {
            // 地点/组织/概念/自定义没有规范字段：这些种类的档案靠自由谓词与关系表达，
            // 「没有规范字段」不等于「不能建档」。
            [StoryEntityKind.Character] = CharacterFields,
            [StoryEntityKind.WorldRule] = WorldRuleFields,
            [StoryEntityKind.Item] = ItemFields,
            [StoryEntityKind.Ability] = AbilityFields,
            [StoryEntityKind.Location] = NoFields,
            [StoryEntityKind.Organization] = NoFields,
            [StoryEntityKind.Concept] = NoFields,
            [StoryEntityKind.Custom] = NoFields,
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<StoryEntityKind>> Owners = Table
        .SelectMany(pair => pair.Value.Select(field => (field.Predicate, pair.Key)))
        .GroupBy(entry => entry.Predicate, StringComparer.Ordinal)
        .ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<StoryEntityKind>)group.Select(entry => entry.Key).ToList(),
            StringComparer.Ordinal);

    /// <summary>某种类的规范字段（可能为空；空表示该种类没有规范字段限制）。</summary>
    /// <param name="kind">实体种类。</param>
    public static IReadOnlyList<StoryFieldDefinition> Fields(StoryEntityKind kind)
        => Table.TryGetValue(kind, out var fields) ? fields : NoFields;

    /// <summary>
    /// 某个谓词是否是规范键，以及它在哪些种类上是规范字段（空 = 未登记的自定义谓词）。
    /// 这是录入与展示口径，不是拒绝依据：谓词在未登记它的种类上就是该种类的自定义谓词。
    /// </summary>
    /// <param name="predicate">谓词（按 ordinal 精确比较，不做同义归并）。</param>
    public static IReadOnlyList<StoryEntityKind> KindsFor(string predicate)
        => predicate is not null && Owners.TryGetValue(predicate, out var kinds) ? kinds : [];

    /// <summary>谓词是否为某个种类的规范键。</summary>
    /// <param name="predicate">谓词。</param>
    public static bool IsCanonicalPredicate(string predicate) => KindsFor(predicate).Count > 0;

    /// <summary>规范键的中文显示名；自定义谓词返回 <see langword="null"/>。</summary>
    /// <param name="predicate">谓词。</param>
    public static string? LabelFor(string predicate)
    {
        if (predicate is null)
        {
            return null;
        }

        foreach (var fields in Table.Values)
        {
            foreach (var field in fields)
            {
                if (string.Equals(field.Predicate, predicate, StringComparison.Ordinal))
                {
                    return field.Label;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 读路径迁移：无版本记录按当前版本读入；更高未知版本 fail closed。
    /// 幂等（同一记录迁移两次结果相同）且版本单调（永不降低）。
    /// </summary>
    /// <param name="entity">来自持久层的实体记录。</param>
    public static StoryEntity Migrate(StoryEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var version = MigrateVersion(entity.SchemaVersion, $"实体 {entity.EntityId}");
        return version == entity.SchemaVersion ? entity : entity with { SchemaVersion = version };
    }

    /// <summary>读路径迁移：断言记录（规则同 <see cref="Migrate(StoryEntity)"/>）。</summary>
    /// <param name="claim">来自持久层的断言记录。</param>
    public static StoryClaim Migrate(StoryClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var version = MigrateVersion(claim.SchemaVersion, $"断言 {claim.ClaimId}");
        return version == claim.SchemaVersion ? claim : claim with { SchemaVersion = version };
    }

    /// <summary>写路径校验：实体种类、规范名与别名形状，以及 schema 版本范围。</summary>
    /// <param name="entity">待写入实体。</param>
    /// <exception cref="NovelException">形状非法（<see cref="NovelErrorCodes.InvalidRequest"/>）或版本过高（<see cref="NovelErrorCodes.UnsupportedFormat"/>）。</exception>
    public static void Validate(StoryEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!Enum.IsDefined(entity.Kind))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "未知实体种类");
        }

        if (string.IsNullOrWhiteSpace(entity.CanonicalName) || entity.CanonicalName.Length > 512)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "实体规范名必须为 1–512 字符");
        }

        foreach (var alias in entity.Aliases ?? [])
        {
            if (string.IsNullOrWhiteSpace(alias) || alias.Length > 512)
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "实体别名必须为 1–512 字符");
            }
        }

        _ = MigrateVersion(entity.SchemaVersion, $"实体 {entity.EntityId}");
    }

    /// <summary>
    /// 写路径校验：断言谓词/客体形状与 schema 版本范围。**与主体种类无关**——谓词只要非空就合法，
    /// 规范键写在未登记它的种类上就是那个种类的自定义谓词（「沈砚 状态 重伤」「沈砚 归属 青云门」
    /// 都是正常断言），所以这里不读取主体种类。
    /// </summary>
    /// <param name="claim">待写入断言。</param>
    /// <exception cref="NovelException">谓词/客体为空（<see cref="NovelErrorCodes.InvalidRequest"/>）或版本过高（<see cref="NovelErrorCodes.UnsupportedFormat"/>）。</exception>
    public static void Validate(StoryClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (string.IsNullOrWhiteSpace(claim.Predicate))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "断言谓词不能为空");
        }

        if (string.IsNullOrWhiteSpace(claim.ObjectText))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "断言客体不能为空");
        }

        _ = MigrateVersion(claim.SchemaVersion, $"断言 {claim.ClaimId}");
    }

    private static int MigrateVersion(int version, string subject)
    {
        if (version == CurrentVersion)
        {
            return version;
        }

        if (version == Unversioned)
        {
            return CurrentVersion;
        }

        throw new NovelException(
            NovelErrorCodes.UnsupportedFormat,
            $"{subject} 的档案 schema 版本 {version} 不受支持（当前 {CurrentVersion}）");
    }
}
