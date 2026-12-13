namespace Longe.Extensions;

/// <summary>
/// 可选的"在线页面"缝（K56/dsh #5409）：web 宿主由 RemoteEventHub 的活
/// <c>$events</c> 订阅实现并提供；headless 等无页面宿主不提供，
/// Inspect 路由缺席时不做在线预检（与上游 <c>gateway !== undefined</c> 分支同构）。
/// </summary>
public interface IRemoteClientPresence
{
    /// <summary>是否存在至少一个未取消的 remote event client（已连接的页面）。</summary>
    bool HasLiveClient { get; }
}
