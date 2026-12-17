namespace Longe.Novel.Core;

/// <summary>
/// 小说作品的作用域（owner + authority + 可选租户/工作区）。四字段完全一致才视为
/// 同一授权域；作品、分支、文档、档案与 outbox 都绑定在该作用域内。
/// </summary>
/// <remarks>
/// <b>调用方隔离：</b>本记录必须由可信宿主侧（Web 宿主 owner 解析、工具基座经
/// <c>IMediaGenScopeResolver</c> 解析的已验证主体）从宿主事实构造，<b>绝不能</b>
/// 接受请求体、模型参数或浏览器 localStorage 中的自报字段。Agent/ContactId 一律
/// 不是 owner：owner 必须是 <c>human:</c> 主体。
/// </remarks>
/// <param name="OwnerId">人类主体，必须以 <c>human:</c> 开头；本地宿主缺省 <c>human:owner</c>。</param>
/// <param name="AuthorityRef">durable authority 摘要（幂等命名空间的一部分），必填非空。</param>
/// <param name="TenantId">租户 id（可空）。</param>
/// <param name="WorkspaceId">工作区 id（可空）。</param>
public sealed record NovelScope(
    string OwnerId,
    string AuthorityRef,
    string? TenantId = null,
    string? WorkspaceId = null);

/// <summary>操作者种类。</summary>
public enum NovelActorKind
{
    /// <summary>人类操作者（作者）。</summary>
    Human,

    /// <summary>Agent 操作者（exact 会话）。</summary>
    Agent,

    /// <summary>后台任务操作者（durable task / 派发作业，如 <c>task:&lt;id&gt;</c>）：可写 AI 区，永远不能改作者块或替作者做断言决策。</summary>
    Task,
}

/// <summary>
/// 操作者。Human 为 <c>human:&lt;id&gt;</c>，Agent 为 <c>session:&lt;sessionId&gt;</c>，
/// Task 为 <c>task:&lt;taskId&gt;</c>（后台作业）。操作者只表达“谁在写”，不携带任何权限：
/// 写什么由 <see cref="NovelWriteScope"/> 与块 ownership/lock 规则裁决；宿主执行授权
/// （沙箱、审批、预算）另由宿主检查。
/// </summary>
/// <param name="Kind">操作者种类。</param>
/// <param name="Id">操作者 id。</param>
public sealed record NovelActor(NovelActorKind Kind, string Id);

/// <summary>本地宿主的缺省主体与 authority 口径（Web 入口与工具基座共用同一来源）。</summary>
public static class NovelScopeDefaults
{
    /// <summary>本地宿主已认证主人的固定人类主体（与 canvas/rooms 同口径）。</summary>
    public const string LocalOwnerId = "human:owner";

    /// <summary>宿主既未配置 authority、也未提供组合信息时的稳定回退（重启后不变）。</summary>
    public const string DefaultAuthorityRef = "longe.novel/default";
}
