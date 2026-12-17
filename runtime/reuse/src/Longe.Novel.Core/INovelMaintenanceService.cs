namespace Longe.Novel.Core;

/// <summary>作品作用域句柄（后台维护扫描用；显式携带真实 scope，不猜 owner、不用固定缺省域）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="Scope">作品真实作用域。</param>
/// <param name="Title">书名。</param>
/// <param name="DefaultBranchId">默认分支 id。</param>
/// <param name="Revision">作品级修订号。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
public sealed record NovelBookScopeHandle(
    string BookId,
    NovelScope Scope,
    string Title,
    string DefaultBranchId,
    long Revision,
    DateTimeOffset UpdatedAt);

/// <summary>全局维护事件：带内核校验过的 scope 与分支。</summary>
/// <param name="Scope">作品作用域。</param>
/// <param name="Store">单分支事件。</param>
public sealed record NovelMaintenanceEvent(
    NovelScope Scope,
    NovelStoreEvent Store);

/// <summary>
/// 后台维护 seam（N04 跨重启发现与重放用）。
/// </summary>
/// <remarks>
/// <b>信任边界：</b>只允许宿主内可信后台消费者（如 novel-context 的派生维护）注入本服务；
/// Web 路由、经典入口与模型工具不得依赖它。它不做权限提升：枚举结果只返回已经在内核侧
/// 校验过 identity 的作品及其真实 scope，调用方必须用该 scope 走正常合同读写；
/// 未认证调用方不得据此扫描或猜测 owner。
/// </remarks>
public interface INovelMaintenanceService
{
    /// <summary>枚举本机存在、identity 可校验的作品（含真实 scope），按 BookId 字典序分页。</summary>
    /// <param name="limit">最多返回条数。</param>
    /// <param name="afterBookId">仅返回字典序在该 id 之后的作品。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelBookScopeHandle>> ScanBooksAsync(
        int limit = 200,
        string? afterBookId = null,
        CancellationToken cancellation = default);

    /// <summary>订阅全部作品的提交事件（进程内；跨进程提交在下次扫描/outbox 读取时补齐）。</summary>
    /// <param name="listener">回调；异常被隔离记录，不影响提交。</param>
    IDisposable SubscribeAll(Func<NovelMaintenanceEvent, CancellationToken, ValueTask> listener);
}
