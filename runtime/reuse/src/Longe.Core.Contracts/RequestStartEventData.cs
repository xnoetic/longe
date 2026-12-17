using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>一次实际模型尝试的 durable 输入引用；事件自身 seq 是 attempt identity。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RequestStartEventData
{
    /// <summary>创建尝试记录；引用边界均为同一 Session 中包含该 seq 的位置。</summary>
    public RequestStartEventData(long turn, long step, SessionSeq headerEventSeq, SessionSeq inputEventBoundary)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        if (headerEventSeq > inputEventBoundary)
            throw new ArgumentException("Request header must precede or equal its captured input boundary.");
        Turn = turn;
        Step = step;
        HeaderEventSeq = headerEventSeq;
        InputEventBoundary = inputEventBoundary;
    }

    /// <summary>获取本次尝试所属 turn。</summary>
    public long Turn { get; }
    /// <summary>获取本次尝试所属 step。</summary>
    public long Step { get; }
    /// <summary>获取实际冻结配置对应的 request/header seq。</summary>
    public SessionSeq HeaderEventSeq { get; }
    /// <summary>获取实际捕获输入的 inclusive event boundary。</summary>
    public SessionSeq InputEventBoundary { get; }
}
