using Longe.Novel.Core;

namespace Longe.Novel.Production;

/// <summary>
/// 一次业务调用的可信主体：作用域 + 操作者（由可信宿主侧从宿主事实构造，
/// 绝不接受请求体自报）。所有 public 业务操作显式携带；后台执行把本记录
/// 固化进 durable input，写回时以 AI 身份提交，绝不继承 Human 绕 ownership。
/// </summary>
/// <param name="Scope">调用作用域（owner/authority/tenant/workspace）。</param>
/// <param name="Actor">操作者。</param>
public sealed record NovelCaller(NovelScope Scope, NovelActor Actor)
{
    /// <summary>是否人类操作者。</summary>
    public bool IsHuman => Actor.Kind == NovelActorKind.Human;

    /// <summary>本地宿主缺省 owner（测试/本地组合用）。</summary>
    public static NovelCaller LocalOwner(
        string authorityRef = NovelScopeDefaults.DefaultAuthorityRef)
        => new(
            new NovelScope(NovelScopeDefaults.LocalOwnerId, authorityRef),
            new NovelActor(NovelActorKind.Human, NovelScopeDefaults.LocalOwnerId));

    /// <summary>要求人类决策边界：Agent 不得替作者拍板。</summary>
    /// <param name="operation">操作名（诊断用）。</param>
    public void RequireHuman(string operation)
    {
        if (!IsHuman)
        {
            throw new NovelException(
                NovelErrorCodes.Forbidden,
                $"operation '{operation}' requires a human decision actor; got {Actor.Kind}:{Actor.Id}");
        }
    }
}

/// <summary>production/review/export 能力包附加的稳定失败码（core 词汇之外的补充）。</summary>
public static class NovelProductionErrorCodes
{
    /// <summary>组合内没有可用的模型服务（按实际服务在场判定，非静态声明）。</summary>
    public const string LlmUnavailable = "novel/llm-unavailable";

    /// <summary>预算耗尽（模型调用数 / token / 修订轮次）。</summary>
    public const string BudgetExhausted = "novel/budget-exhausted";

    /// <summary>方向关卡：核心身份/命运/主线级改动需要作者显式拍板。</summary>
    public const string GateRequired = "novel/gate-required";

    /// <summary>状态机不允许该迁移。</summary>
    public const string InvalidState = "novel/invalid-state";

    /// <summary>模型输出无法解析为约定信封；拒绝伪装成功。</summary>
    public const string InvalidModelOutput = "novel/invalid-model-output";

    /// <summary>审定门未通过且作者未显式选择工作稿导出。</summary>
    public const string ExportBlocked = "novel/export-blocked";

    /// <summary>
    /// 同源意图冲突未决：两个未清改动集改了同一来源文档且没有作者取代关系。
    /// 冲突账项不能出修稿计划、不能被验证清账；必须由作者选定以哪一方为准（取代）或豁免。
    /// </summary>
    public const string ContinuityConflict = "novel/continuity-conflict";
}

/// <summary>
/// 模型可用性状态：由组合内实际服务在场情况判定（provider 构造时探测，
/// 不以异常类型冒充能力判断）。
/// </summary>
/// <param name="Available">是否有可用模型服务。</param>
/// <param name="Provider">可用时的 provider 标识。</param>
/// <param name="Model">可用时的 model 标识。</param>
/// <param name="Reason">不可用原因（稳定短码，如 <c>llm-client-absent</c>）。</param>
public sealed record NovelModelStatus(
    bool Available,
    string? Provider = null,
    string? Model = null,
    string? Reason = null)
{
    /// <summary>服务缺席时的标准状态。</summary>
    public static NovelModelStatus Unavailable(string reason) => new(false, Reason: reason);

    /// <summary>服务在场时的标准状态。</summary>
    public static NovelModelStatus AvailableOn(string provider, string model) => new(true, provider, model);
}
