using System.Collections.Immutable;

namespace Longe.Metaphysics.Contracts;

/// <summary>独立、版本化的本地历法服务；上层禁止自行降级为宿主日期计算。</summary>
public interface IMetaphysicsCalendar
{
    /// <summary>当前 exact service generation 使用的冻结规则。</summary>
    RuleDescriptor Rules { get; }
    /// <summary>规范化并计算历法事实；非法输入返回结构化诊断，不回显输入值。</summary>
    CalendarFacts Calculate(BirthProfile profile, CancellationToken cancellation = default);
}

/// <summary>八字排盘 seam，只产出规则事实。</summary>
public interface IBaziChartService
{
    /// <summary>当前排盘规则。</summary>
    RuleDescriptor Rules { get; }
    /// <summary>通过注入的日历服务计算；未知字段不能由模型或默认值补齐。</summary>
    BaziChart Calculate(BirthProfile profile, CancellationToken cancellation = default);
}

/// <summary>分析 seam；同一 chart/ruleset 的事实不依赖模型。</summary>
public interface IBaziAnalysisService
{
    /// <summary>确定性分析规则，不是模型 prompt 版本。</summary>
    RuleDescriptor Rules { get; }
    /// <summary>只解释已经计算的 chart，不接受出生资料，也不自动调用模型。</summary>
    BaziAnalysis Analyze(BaziChart chart, bool isDemo = false, CancellationToken cancellation = default);
}

/// <summary>紫微排盘 seam，保留私密本地输入与公开盘面的类型边界。</summary>
public interface IZiweiChartService
{
    /// <summary>固定排法及其引擎版本。</summary>
    RuleDescriptor Rules { get; }
    /// <summary>日历依赖缺失时不得由其他实现静默接管。</summary>
    ZiweiCalculation Calculate(BirthProfile profile, CancellationToken cancellation = default);
}

/// <summary>模型仅收到必要事实、版本与解释语言，不收到出生资料或完整 CalendarFacts。</summary>
public sealed record ExplanationRequest(
    RuleDescriptor Rules, ImmutableArray<AnalysisFact> Facts, ImmutableArray<RuleEvidence> Evidence, string Language);

/// <summary>可选解释 provider，调用者负责显式同意、超时和 exact generation 校验。</summary>
public interface IMetaphysicsExplanationProvider
{
    /// <summary>每次 provider 替换生成新身份，不能复用旧请求的解释。</summary>
    string Generation { get; }
    /// <summary>返回待验证的模型 JSON 文本；不执行排盘，不构造模板断语。</summary>
    ValueTask<string> ExplainAsync(ExplanationRequest request, CancellationToken cancellation = default);
}

/// <summary>仅显式页面操作调用的解释 seam；不由 bazi_analyze 自动触发。</summary>
public interface IMetaphysicsExplanationService
{
    /// <summary>模型仅收到既有事实；失败返回独立状态，不覆盖事实。</summary>
    ValueTask<ModelExplanation> ExplainAsync(BaziAnalysis analysis, string language, CancellationToken cancellation = default);
}

/// <summary>Host 创建的可信绑定；Identity 是 exact Session 引用，不来自请求 JSON。</summary>
public sealed record MetaphysicsProfileScope(string SessionId, string WorkspaceId, object Identity);

/// <summary>私密、进程内资料；不能序列化进工具或事件。</summary>
public sealed record MetaphysicsPrivateProfile(BirthProfile Birth, bool IsDemo)
{
    /// <summary>防止默认格式化泄漏。</summary>
    public override string ToString() => "MetaphysicsPrivateProfile { redacted }";
}

/// <summary>私密临时资料库；模型只传不可猜的引用和由 host 绑定的 scope，不能提交出生字段。</summary>
public interface IMetaphysicsProfiles
{
    /// <summary>显式用户提交；返回随机引用，不写持久化事件。</summary>
    string Put(MetaphysicsProfileScope scope, BirthProfile profile, bool isDemo = false);
    /// <summary>必须精确匹配 session、workspace 与 generation；越权与不存在返回相同领域错误。</summary>
    MetaphysicsPrivateProfile Get(MetaphysicsProfileScope scope, string reference);
    /// <summary>用户明确清除单份资料；幂等。</summary>
    void Remove(MetaphysicsProfileScope scope, string reference);
    /// <summary>会话卸载/退出时清除 exact session 的所有资料。</summary>
    void Clear(object identity);
}

/// <summary>当前 metaphysics 浏览器 core 模块的 exact 激活代次。</summary>
public interface IMetaphysicsWebAvailability
{
    /// <summary>每次 core 模块激活都变化的 opaque generation。</summary>
    string Generation { get; }
}

/// <summary>安全领域异常；调用方只能传入不含用户输入的稳定消息。</summary>
public sealed class MetaphysicsException(string code, string message) : Exception(message)
{
    /// <summary>跨面可识别的稳定错误码。</summary>
    public string Code { get; } = code;
}

/// <summary>工具错误只包含稳定领域错误码与安全说明。</summary>
public sealed record MetaphysicsToolError(string Code, string Message);
