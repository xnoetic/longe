using System.Diagnostics;

namespace Longe.LocalStorage;

/// <summary>
/// 把非阻塞 fail-fast 的 <see cref="OwnerOnlyPath.OpenExclusiveLease(string)"/> 转成有界退避的互斥等待：
/// 并发宿主对同一 lease 的短写区间要「串行排队」而非「第二个失败」。预算耗尽时原样重抛最后一次
/// <see cref="LocalPathLeaseException"/>，由调用方映射成各自的领域错误。
/// </summary>
public static class ExclusiveLeaseWait
{
    /// <summary>两次获取尝试之间的轮询间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>在 <paramref name="budget"/> 内异步等待并获取 <paramref name="path"/> 的 exclusive lease。</summary>
    /// <param name="path">lease 文件的权威路径。</param>
    /// <param name="budget">从首次尝试起允许等待的总时长。</param>
    /// <param name="cancellation">取消等待。</param>
    /// <param name="beforeAttempt">每次尝试前执行（例如复核父目录身份）。</param>
    /// <param name="onContended">首次遇到 lease 被他人持有时执行一次。</param>
    /// <returns>调用方必须在释放 lease 时 dispose 的独占流。</returns>
    /// <exception cref="LocalPathLeaseException">预算耗尽时 lease 仍被他人持有。</exception>
    public static async ValueTask<FileStream> AcquireAsync(
        string path,
        TimeSpan budget,
        CancellationToken cancellation = default,
        Action? beforeAttempt = null,
        Action? onContended = null)
    {
        var clock = Stopwatch.StartNew();
        var contended = false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            beforeAttempt?.Invoke();
            try
            {
                return OwnerOnlyPath.OpenExclusiveLease(path);
            }
            catch (LocalPathLeaseException)
            {
                if (!contended)
                {
                    contended = true;
                    onContended?.Invoke();
                }

                if (clock.Elapsed >= budget) throw;
            }

            await Task.Delay(PollInterval, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>在 <paramref name="budget"/> 内同步阻塞等待并获取 <paramref name="path"/> 的 exclusive lease。</summary>
    /// <param name="path">lease 文件的权威路径。</param>
    /// <param name="budget">从首次尝试起允许等待的总时长。</param>
    /// <param name="cancellation">取消等待。</param>
    /// <returns>调用方必须在释放 lease 时 dispose 的独占流。</returns>
    /// <exception cref="LocalPathLeaseException">预算耗尽时 lease 仍被他人持有。</exception>
    public static FileStream Acquire(string path, TimeSpan budget, CancellationToken cancellation = default)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                return OwnerOnlyPath.OpenExclusiveLease(path);
            }
            catch (LocalPathLeaseException) when (clock.Elapsed < budget)
            {
            }

            if (cancellation.WaitHandle.WaitOne(PollInterval)) cancellation.ThrowIfCancellationRequested();
        }
    }
}
