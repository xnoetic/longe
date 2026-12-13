namespace Cordis;

/// <summary>
/// 一次监听器调用的有界纯数据投影（#196）。不携带 Exception、Context 或参数引用，
/// 常驻消费者不会因此钉住任何可回收对象。
/// </summary>
/// <param name="Event">事件名。</param>
/// <param name="Mode">派发模式：<c>emit</c>/<c>contained</c>/<c>parallel</c>/<c>serial</c>/<c>bail</c>/<c>waterfall</c>。</param>
/// <param name="ListenerIndex">监听器在本次派发里的序号。</param>
/// <param name="ListenerFiberId">监听器注册时所属的 fiber；根监听为空。</param>
/// <param name="ElapsedMicroseconds">调用耗时（微秒）。</param>
/// <param name="Fault">失败消息；正常完成为 <see langword="null"/>。</param>
public readonly record struct EventDispatchTrace(
    string Event,
    string Mode,
    int ListenerIndex,
    string? ListenerFiberId,
    long ElapsedMicroseconds,
    string? Fault);

/// <summary>
/// Opt-in 的事件派发 tracer（#196）：默认关闭，关闭时派发路径零额外分配。
/// tracer 抛出的任何异常都被事件总线吞掉——追踪故障不得改变派发的返回值或异常语义。
/// </summary>
public interface IEventTracer
{
    /// <summary>一次监听器调用结束（正常或失败）时回调。</summary>
    /// <param name="trace">有界纯数据投影。</param>
    void OnDispatch(in EventDispatchTrace trace);
}

/// <summary>一个监听器的只读投影：事件名、owner fiber 与过滤信息。</summary>
/// <param name="Event">事件名。</param>
/// <param name="OwnerFiberId">注册该监听器的 fiber；根作用域注册为空。</param>
/// <param name="Scoped">是否挂在某个 context scope 上（卸载时自动回收）。</param>
/// <param name="Filtered">是否带可见性过滤（dispatch filter）。</param>
public sealed record EventListenerSnapshot(string Event, string? OwnerFiberId, bool Scoped, bool Filtered);
