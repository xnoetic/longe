namespace Longe.Core;

/// <summary>
/// Host-only fold of one Agent session log's model routing: the route carried by the latest
/// <c>request/header</c> (dsh <c>modelSelection.lastUsed</c>) and a later recorded
/// <c>model/selection</c> not yet used by a matching request (dsh <c>modelSelection.pending</c>).
/// <c>Longe.Core.AgentLoop</c> owns the <c>requestRoute</c> registration; the projection
/// registry checkpoints this state but never publishes a client view. Readers with a safe
/// zero/empty interpretation must treat a missing key or null members as
/// "nothing recorded yet"; a missing projection-registry service is a missing
/// hard dependency, not a missing-key zero value.
/// </summary>
public sealed record RequestRouteProjectionState
{
    /// <summary>The projection key.</summary>
    public const string Key = "requestRoute";

    /// <summary>Creates one validated immutable fold state.</summary>
    /// <param name="route">The provider/model/effort triple the latest committed request used, or null before any header.</param>
    /// <param name="pending">已记录但尚未被匹配 request/header 消费的选择；没有时为 null。</param>
    public RequestRouteProjectionState(ModelSelection? route, ModelSelection? pending = null)
    {
        Route = route;
        Pending = pending;
    }

    /// <summary>Gets the route carried by the latest committed <c>request/header</c>, or null before any request.</summary>
    public ModelSelection? Route { get; }

    /// <summary>
    /// 最近一次 <c>model/selection</c> 记录、且尚未被 provider/model/effort 完全相同的
    /// <c>request/header</c> 消费的选择；不存在时为 null。
    /// </summary>
    public ModelSelection? Pending { get; }

    /// <summary>
    /// durable 记录的选择（dsh <c>pending ?? lastUsed</c>）：它优先于 <c>AgentOptions</c>
    /// 等回退来源；两者都缺席时为 null。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelSelection? Recorded => Pending ?? Route;
}
