using System.Collections.Immutable;

namespace Longe.Metaphysics.Contracts;

/// <summary>完整性与错误是事实的一部分，不可由模型文本覆盖。</summary>
public enum CalculationStatus
{
    /// <summary>当前规则所需输入齐全。</summary>
    Complete,
    /// <summary>保留可知事实，缺失字段明确为空。</summary>
    Incomplete,
    /// <summary>输入无效或依赖不满足，无有效计算结果。</summary>
    Invalid,
}

/// <summary>诊断等级。</summary>
public enum DiagnosticSeverity
{
    /// <summary>不影响已给出事实的使用限制。</summary>
    Warning,
    /// <summary>相关字段不可计算。</summary>
    Error,
}

/// <summary>消息不得包含输入值或内部异常；Field 是稳定字段路径，Recovery 是恢复动作。</summary>
public sealed record MetaphysicsDiagnostic(
    string Code, string Field, DiagnosticSeverity Severity, string Message, string Recovery);

/// <summary>可审阅的规则版本；算法或冻结数据变化必须改变版本。</summary>
public sealed record RuleDescriptor(
    string RulesetId, string EngineVersion, ImmutableArray<string> Sources, ImmutableArray<string> Conventions);

/// <summary>证据只引用规则与结果字段，不包含私密出生输入。</summary>
public sealed record RuleEvidence(string Id, string RuleId, ImmutableArray<string> Fields, string Summary);

/// <summary>所有结果携带同一 envelope；输入无效时 Hash/CacheKey 为 null，不生成伪身份。
/// 公开的八字、紫微命盘与八字分析离开私密边界时一律置空这两项，只有历法的私密结果保留（#126）。</summary>
public sealed record ResultMetadata(
    CalculationStatus Status,
    RuleDescriptor Rules,
    string? CanonicalInputHash,
    string? CacheKey,
    ImmutableArray<MetaphysicsDiagnostic> Diagnostics,
    ImmutableArray<RuleEvidence> RuleEvidence);

/// <summary>农历日期；Month 始终为 1–12，闰月通过布尔字段表达。</summary>
public sealed record LunarDate(int Year, int Month, int Day, bool IsLeapMonth);

/// <summary>干支索引从甲/子起零基；名称冗余以供无算法客户端展示。</summary>
public sealed record StemBranch(int StemIndex, int BranchIndex, string Stem, string Branch);

/// <summary>节气时刻为绝对 UTC；不与当地太阳钟面混淆。</summary>
public sealed record SolarTerm(string Name, DateTimeOffset Instant, bool IsMonthBoundary);

/// <summary>私密历法事实，不是 session event 或模型工具响应。</summary>
public sealed record CalendarFacts(
    ResultMetadata Metadata,
    NormalizedBirthProfile? Birth,
    LunarDate? LunarDate,
    LunarDate? ChartLunarDate,
    StemBranch? YearPillar,
    StemBranch? MonthPillar,
    StemBranch? DayPillar,
    StemBranch? HourPillar,
    ImmutableArray<StemBranch> DayAlternatives,
    ImmutableArray<SolarTerm> SolarTerms)
{
    /// <summary>禁止意外插值整个私密结果。</summary>
    public override string ToString() => "CalendarFacts { redacted }";
}

/// <summary>藏干及相对日主的十神；未知日主时 TenGod 为空。</summary>
public sealed record HiddenStem(string Stem, string Element, string? TenGod);

/// <summary>单柱事实，不承载人格或吉凶判断。</summary>
public sealed record BaziPillar(
    string Position, StemBranch GanZhi, string StemElement, string BranchElement,
    string? TenGod, ImmutableArray<HiddenStem> HiddenStems);

/// <summary>具名计数；统计口径由 evidence 明示，不把藏干重复算作显性五行。</summary>
public sealed record FactCount(string Name, int Count);

/// <summary>公开八字事实；无出生日期、时区或经度。缺失柱不补算。</summary>
public sealed record BaziChart(
    ResultMetadata Metadata,
    ImmutableArray<BaziPillar> Pillars,
    string? DayMaster,
    ImmutableArray<StemBranch> DayCandidates,
    ImmutableArray<FactCount> FiveElements,
    ImmutableArray<FactCount> TenGods);

/// <summary>确定性规则结论；所有结论必须能回指存在的证据。</summary>
public sealed record AnalysisFact(string Id, string Label, string Value, ImmutableArray<string> EvidenceIds);

/// <summary>模型解释状态与计算状态独立，失败时仍保留事实。</summary>
public enum ExplanationStatus
{
    /// <summary>未明确请求，不调用模型。</summary>
    NotRequested,
    /// <summary>结构与证据引用校验通过；不代表模型内容具有预测效力。</summary>
    Available,
    /// <summary>模型服务未安装或未配置。</summary>
    Unavailable,
    /// <summary>超出解释请求时限。</summary>
    TimedOut,
    /// <summary>模型明确拒答。</summary>
    Refused,
    /// <summary>模型返回不符合固定 JSON 形状。</summary>
    Malformed,
    /// <summary>缺少证据或引用不存在的证据。</summary>
    Unverified,
    /// <summary>用户或能力生命周期取消。</summary>
    Cancelled,
    /// <summary>请求期间 provider generation 被替换。</summary>
    ProviderChanged,
}

/// <summary>模型段落必须引用确定性事实的 evidence id。</summary>
public sealed record ExplanationParagraph(string Text, ImmutableArray<string> EvidenceIds);

/// <summary>失败消息为安全的领域消息，不带 provider 原始错误或用户资料。</summary>
public sealed record ModelExplanation(
    ExplanationStatus Status, ImmutableArray<ExplanationParagraph> Paragraphs, string? Message);

/// <summary>确定性分析与模型文本结构分离；模型只能解释事实，不能计算命盘。</summary>
public sealed record BaziAnalysis(
    ResultMetadata Metadata, ImmutableArray<AnalysisFact> Facts, ModelExplanation Explanation, bool IsDemo);

/// <summary>星曜及生年四化，名称与文字标记供无算法客户端使用。</summary>
public sealed record ZiweiStar(string Id, string Name, string? Transformation);

/// <summary>十二宫按地支子起固定索引排列；宫名独立描述相对命宫的轮转。</summary>
public sealed record ZiweiPalace(
    int BranchIndex, string Branch, string Stem, string Name, bool IsLife, bool IsBody,
    ImmutableArray<ZiweiStar> Stars);

/// <summary>公开紫微盘；不把私密农历出生日期放入模型工具响应。</summary>
public sealed record ZiweiChart(
    ResultMetadata Metadata, int? LifePalace, int? BodyPalace, int? FiveElementBureau,
    ImmutableArray<ZiweiPalace> Palaces);

/// <summary>本地紫微计算的完整结果；LunarInput 只供认证页面/本地服务，不进入工具或事件。</summary>
public sealed record ZiweiCalculation(ZiweiChart Chart, LunarDate? LunarInput)
{
    /// <summary>避免默认 record 格式输出农历出生资料。</summary>
    public override string ToString() => "ZiweiCalculation { redacted }";
}
