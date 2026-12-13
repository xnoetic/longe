namespace Longe.LocalStorage;

/// <summary>
/// Windows 原子替换的有界瞬时重试策略。杀毒软件、索引器或编辑器短暂持有 target 句柄时，
/// Win32 只会以固定几个错误码拒绝替换；这类拒绝是瞬时的，不构成永久失败。
/// 其它错误码、其它平台以及任何 identity 或 freshness 失败仍然首次失败即上抛。
/// </summary>
internal static class AtomicReplaceRetry
{
    /// <summary>首次尝试之后允许的最大重试次数，合计最多 9 次替换尝试。</summary>
    internal const int MaxRetries = 8;

    /// <summary>第一次重试之前的退避时长。</summary>
    internal static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(20);

    /// <summary>退避时长上限；每次退避翻倍并封顶到该上限。</summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(200);

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int Win32FacilityMask = unchecked((int)0xFFFF0000);
    private const int Win32Facility = unchecked((int)0x80070000);
    private const int Win32CodeMask = 0xFFFF;

    /// <summary>
    /// 判断某次替换失败是否只是外部组件短暂持有 target 句柄。
    /// identity、freshness 与非 Win32 失败一律返回 <see langword="false"/> 以便 fail closed。
    /// </summary>
    /// <param name="failure">替换尝试抛出的异常。</param>
    /// <returns>属于可重试的短暂持有时为 <see langword="true"/>。</returns>
    internal static bool IsTransientHold(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (failure is LocalPathSecurityException or AtomicFileExpectationException)
        {
            return false;
        }

        if (failure is not IOException and not UnauthorizedAccessException)
        {
            return false;
        }

        var hresult = failure.HResult;
        return (hresult & Win32FacilityMask) == Win32Facility
            && (hresult & Win32CodeMask) is ErrorAccessDenied
                or ErrorSharingViolation
                or ErrorLockViolation;
    }

    /// <summary>返回第 <paramref name="retry"/> 次重试之前的退避时长。</summary>
    /// <param name="retry">从 1 开始的重试序号，上限为 <see cref="MaxRetries"/>。</param>
    /// <returns>翻倍并封顶到 <see cref="MaxBackoff"/> 的退避时长。</returns>
    internal static TimeSpan BackoffBeforeRetry(int retry)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retry, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retry, MaxRetries);
        var ticks = InitialBackoff.Ticks << (retry - 1);
        return ticks >= MaxBackoff.Ticks ? MaxBackoff : TimeSpan.FromTicks(ticks);
    }

    /// <summary>在下一次重试之前等待退避时长。</summary>
    /// <param name="retry">从 1 开始的重试序号。</param>
    /// <param name="delay">可注入时间源；为 <see langword="null"/> 时使用真实等待。</param>
    internal static void WaitBeforeRetry(int retry, Action<TimeSpan>? delay)
        => (delay ?? Thread.Sleep)(BackoffBeforeRetry(retry));
}
