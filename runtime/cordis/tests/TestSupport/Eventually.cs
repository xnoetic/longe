using System.Diagnostics;

namespace Longe.TestSupport;

/// <summary>
/// 测试侧唯一的有界等待原语（#1081/#1083）：轮询条件或等待可观测信号，超时即以
/// 带描述的 <see cref="TimeoutException"/> 失败——绝不无界挂起，也不靠固定 sleep
/// 猜测后台动作已落地。按项目以 <c>&lt;UseEventually&gt;true&lt;/UseEventually&gt;</c>
/// opt-in（根 <c>Directory.Build.targets</c> 注入源码并 <c>using static</c>）。
/// 截止时间用单调时钟（<see cref="Stopwatch"/>），不受系统时间调整影响。
/// </summary>
internal static class Eventually
{
    /// <summary>未显式给出时的等待上限：远大于正常落地时间，只在真正卡死时触发。</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>轮询间隔缺省值。</summary>
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// 轮询 <paramref name="condition"/> 直到为真；超过 <paramref name="timeout"/>
    /// （缺省 <see cref="DefaultTimeout"/>）仍不成立则以描述 <paramref name="because"/> 失败。
    /// 条件在超时前至少会被求值一次，超时后还会再求值一次以避开轮询间隔的边界竞态。
    /// </summary>
    internal static async Task EventuallyAsync(
        Func<bool> condition,
        string because,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? DefaultTimeout;
        var interval = pollInterval ?? DefaultPollInterval;
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed >= limit)
            {
                if (condition())
                {
                    return;
                }

                throw new TimeoutException($"Timed out after {limit.TotalMilliseconds:0} ms waiting for: {because}");
            }

            await Task.Delay(interval).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 异步条件版本：轮询 <paramref name="condition"/> 直到为真，语义同同步重载。
    /// </summary>
    internal static async Task EventuallyAsync(
        Func<ValueTask<bool>> condition,
        string because,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var limit = timeout ?? DefaultTimeout;
        var interval = pollInterval ?? DefaultPollInterval;
        var clock = Stopwatch.StartNew();
        while (!await condition().ConfigureAwait(false))
        {
            if (clock.Elapsed >= limit)
            {
                if (await condition().ConfigureAwait(false))
                {
                    return;
                }

                throw new TimeoutException($"Timed out after {limit.TotalMilliseconds:0} ms waiting for: {because}");
            }

            await Task.Delay(interval).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 有界等待一个可观测信号（完成源、事件任务）。信号在上限内完成则返回其结果；
    /// 否则以描述失败。替代裸 <c>await signal</c>（无界）与「sleep 后检查」（hope-based）。
    /// </summary>
    internal static async Task<T> SignalAsync<T>(Task<T> signal, string because, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var limit = timeout ?? DefaultTimeout;
        try
        {
            return await signal.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!signal.IsCompleted)
        {
            throw new TimeoutException($"Timed out after {limit.TotalMilliseconds:0} ms waiting for: {because}");
        }
    }

    /// <summary>无结果信号的有界等待，语义同泛型重载。</summary>
    internal static async Task SignalAsync(Task signal, string because, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var limit = timeout ?? DefaultTimeout;
        try
        {
            await signal.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!signal.IsCompleted)
        {
            throw new TimeoutException($"Timed out after {limit.TotalMilliseconds:0} ms waiting for: {because}");
        }
    }
}
