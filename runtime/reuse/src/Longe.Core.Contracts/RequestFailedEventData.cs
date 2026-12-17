namespace Longe.Core;

/// <summary>
/// <c>request/start</c> 开启的一次模型尝试没有提交 <c>assistant/message</c> 就失败的 durable
/// 结算。上游对应 <c>assistant/attempt</c>，并把整段 attempt 流内嵌为 <c>stream</c>；Longe 的流
/// 本身是一等 durable <c>assistant/chunk</c> 行，本尝试的流就是同 (turn, step) 最近一条
/// <c>request/start</c> 之后、本事件之前的 chunk（非 surface 事件不带
/// <see cref="SessionEvent.SourceEventSeqs"/>）。名字刻意不复用上游的 <c>assistant/attempt</c>：
/// 不认识它的旧宿主会把可选事件原样透传给浏览器，上游已知名字配上没有 <c>stream</c> 的载荷会让
/// 客户端崩溃，Longe 自有名字则被客户端当作未知可选事件忽略。
/// </summary>
public sealed class RequestFailedEventData
{
    /// <summary>创建一次失败尝试的结算。</summary>
    /// <param name="turn">尝试所属 turn。</param>
    /// <param name="step">尝试所属 step。</param>
    /// <param name="failure">使尝试结束的结构化失败事实。</param>
    public RequestFailedEventData(long turn, long step, LlmFailureSnapshot failure)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        Turn = turn;
        Step = step;
        Failure = failure ?? throw new ArgumentNullException(nameof(failure));
    }

    /// <summary>获取尝试所属 turn。</summary>
    public long Turn { get; }

    /// <summary>获取尝试所属 step。</summary>
    public long Step { get; }

    /// <summary>获取使尝试结束的失败事实；调用方取消不是失败，不写本事件。</summary>
    public LlmFailureSnapshot Failure { get; }
}
