namespace Cordis.Loader;

/// <summary>
/// The process slice <see cref="StartupFailLoud.Install"/> needs — injectable so
/// tests exercise the handler without registering on (or exiting) the real
/// process (upstream <c>FailLoudProcess</c>).
/// </summary>
public sealed class FailLoudProcess
{
    /// <summary>Register the unobserved-failure handler.</summary>
    public required Action<EventHandler<UnobservedTaskExceptionEventArgs>> SubscribeUnobserved { get; init; }

    /// <summary>Remove a previously registered unobserved-failure handler.</summary>
    public required Action<EventHandler<UnobservedTaskExceptionEventArgs>> UnsubscribeUnobserved { get; init; }

    /// <summary>Register the uncaught-exception handler (upstream <c>'uncaughtException'</c>).</summary>
    public required Action<UnhandledExceptionEventHandler> SubscribeUnhandled { get; init; }

    /// <summary>Remove a previously registered uncaught-exception handler.</summary>
    public required Action<UnhandledExceptionEventHandler> UnsubscribeUnhandled { get; init; }

    /// <summary>Write one diagnostic chunk to the process error stream.</summary>
    public required Action<string> WriteStderr { get; init; }

    /// <summary>
    /// Terminate the process. Callers treat this as the end of the run, as
    /// <see cref="Environment.Exit(int)"/> is; a fake that returns lets the
    /// caller continue, which only a test observes.
    /// </summary>
    public required Action<int> Exit { get; init; }

    /// <summary>真实进程事件、stderr 与退出操作的不可变适配器；仅封装进程 API，不保存插件或 Context 状态。</summary>
    public static FailLoudProcess Current { get; } = new()
    {
        SubscribeUnobserved = handler => TaskScheduler.UnobservedTaskException += handler,
        UnsubscribeUnobserved = handler => TaskScheduler.UnobservedTaskException -= handler,
        SubscribeUnhandled = handler => AppDomain.CurrentDomain.UnhandledException += handler,
        UnsubscribeUnhandled = handler => AppDomain.CurrentDomain.UnhandledException -= handler,
        WriteStderr = text => Console.Error.Write(text),
        Exit = code => Environment.Exit(code),
    };
}

/// <summary>
/// 将未观察的后台任务失败与未捕获的同步异常各报告一次，等待有界清理后以退出码 1 终止进程。
/// </summary>
/// <remarks>
/// .NET 的 <see cref="TaskScheduler.UnobservedTaskException"/> 依赖故障任务被 GC 回收，
/// 不提供 Node 的即时 event-loop checkpoint 语义。已经 await 的故障任务不会触发该事件；
/// 另一个未观察任务即使复用了相同 Exception 实例，也仍须触发 fatal 退出。
/// <see cref="AppDomain.UnhandledException"/> 对应上游 <c>uncaughtException</c>：CLR 默认
/// 会以崩溃码终止但不跑 release hook（CLI 终端不恢复）、无标签行、退出码也不是 1。
/// </remarks>
public static class StartupFailLoud
{
    /// <summary>How long <see cref="Install"/> waits for its release hook before exiting anyway (upstream <c>FAIL_LOUD_RELEASE_TIMEOUT_MS</c>).</summary>
    public static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Install before boot to turn a late unobserved plugin-init failure or an
    /// uncaught exception into one labelled stderr diagnostic and <c>exit(1)</c>.
    /// The diagnostic is written before <paramref name="release"/> runs so a
    /// hanging or failing disposer cannot swallow the reason; the release is
    /// awaited under <see cref="ReleaseTimeout"/> and its own failure is
    /// swallowed because the pending fatal exit already owns the outcome. A
    /// latch keeps the first failure the reported one and lets later ones fall
    /// through to the pending exit. The returned uninstaller removes both
    /// handlers. 同步异常（<see cref="AppDomain.UnhandledException"/>）的标签为
    /// <c>fatal uncaught exception</c>，未观察任务仍为 <c>fatal load failure</c>。
    /// </summary>
    /// <param name="binName">The diagnostic prefix on the fatal-failure line.</param>
    /// <param name="proc">The process slice to register on; tests inject a fake.</param>
    /// <param name="release">Optional teardown awaited before exit, used by a
    /// terminal-owning surface to restore the terminal.</param>
    /// <param name="reportCrash">Optional bounded synchronous crash-report hook invoked
    /// after the stderr line and before <paramref name="release"/>/exit（上游 reportFatal：
    /// 先写报告再弹框/退出）。 Its own failure is swallowed — the pending fatal exit owns
    /// the outcome.</param>
    /// <returns>取消订阅并提供 fatal 状态与完成信号的注册对象；宿主在正常返回前可 join 已开始的 fatal 退出。</returns>
    public static StartupFailLoudRegistration Install(
        string binName,
        FailLoudProcess? proc = null,
        Func<ValueTask>? release = null,
        Action<string, object?>? reportCrash = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(binName);
        proc ??= FailLoudProcess.Current;
        EventHandler<UnobservedTaskExceptionEventArgs>? unobservedHandler = null;
        UnhandledExceptionEventHandler? unhandledHandler = null;
        var registration = new StartupFailLoudRegistration(() =>
        {
            proc.UnsubscribeUnobserved(unobservedHandler!);
            proc.UnsubscribeUnhandled(unhandledHandler!);
        });
        unobservedHandler = (_, args) =>
        {
            // 每次安装独占自己的退出状态，后续失败由已启动的 fatal 退出收口。
            if (!registration.TryBeginExit())
            {
                args.SetObserved();
                return;
            }

            args.SetObserved();
            Report(proc, binName, "fatal load failure", args.Exception);
            TryReportCrash(reportCrash, "fatal load failure", args.Exception);
            if (release is null)
            {
                Exit(proc, registration);
                return;
            }

            _ = ReleaseAndExitAsync(proc, release, registration);
        };
        unhandledHandler = (_, args) =>
        {
            // 与未观察路径共用同一退出 latch：先到者持有诊断与退出。
            if (!registration.TryBeginExit())
            {
                return;
            }

            Report(proc, binName, "fatal uncaught exception", args.ExceptionObject);
            TryReportCrash(reportCrash, "fatal uncaught exception", args.ExceptionObject);
            if (release is null)
            {
                Exit(proc, registration);
                return;
            }

            ReleaseAndExitSynchronously(proc, release, registration);
        };
        proc.SubscribeUnobserved(unobservedHandler);
        proc.SubscribeUnhandled(unhandledHandler);
        return registration;
    }

    private static void Report(FailLoudProcess proc, string binName, string label, object? error)
    {
        try
        {
            proc.WriteStderr(
                $"{binName}: {label}: {StartupDiagnostics.FormatActivationError(error)}\n");
        }
        catch
        {
            // stderr 已关闭等报告失败不能阻止退出。
        }
    }

    private static void TryReportCrash(Action<string, object?>? reportCrash, string label, object? error)
    {
        if (reportCrash is null) return;
        try
        {
            reportCrash(label, error);
        }
        catch
        {
            // 崩溃报告失败不得推迟或改变已决定的 fatal 退出。
        }
    }

    private static async Task ReleaseAndExitAsync(
        FailLoudProcess proc, Func<ValueTask> release, StartupFailLoudRegistration registration)
    {
        try
        {
            var timeout = Task.Delay(ReleaseTimeout);
            // release 在首次 await 前也可能同步阻塞，必须独立调度；专用后台线程
            // 避免这一处阻塞占用处理退出计时器的线程池 worker。
            var cleanup = Task.Factory.StartNew(async () =>
            {
                try { await release().ConfigureAwait(false); }
                catch
                {
                    // 即使超时后才失败也必须观察异常，fatal 退出已拥有最终结果。
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            await Task.WhenAny(cleanup, timeout).ConfigureAwait(false);
        }
        finally
        {
            Exit(proc, registration);
        }
    }

    /// <summary>
    /// 崩溃路径上「禁止 sync-over-async」的成文例外（上游 #4919）：
    /// <see cref="AppDomain.UnhandledException"/> 的 handler 返回后 CLR 立即终止
    /// 进程且退出码非 1——异步等待 release 会让 <c>Exit(1)</c> 永远轮不到，
    /// 因此 release 必须在 handler 内以 <see cref="ReleaseTimeout"/> 有界同步等待。
    /// </summary>
    private static void ReleaseAndExitSynchronously(
        FailLoudProcess proc, Func<ValueTask> release, StartupFailLoudRegistration registration)
    {
        try
        {
            var cleanup = Task.Factory.StartNew(async () =>
            {
                try { await release().ConfigureAwait(false); }
                catch
                {
                    // release 自身失败不能改变已决定的 fatal 退出。
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            try
            {
                cleanup.Wait(ReleaseTimeout);
            }
            catch
            {
                // cleanup 的异常已在内部吞掉；Wait 自身只会在取消等罕见路径抛出，
            }
        }
        finally
        {
            Exit(proc, registration);
        }
    }

    private static void Exit(FailLoudProcess proc, StartupFailLoudRegistration registration)
    {
        try { proc.Exit(1); }
        finally { registration.CompleteExit(); }
    }
}

/// <summary>进程失败处理器的注册及退出完成信号。</summary>
public sealed class StartupFailLoudRegistration : IDisposable
{
    private Action? _uninstall;
    private int _exiting;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal StartupFailLoudRegistration(Action uninstall) => _uninstall = uninstall;

    /// <summary>fatal 退出已经开始时为 true。</summary>
    public bool IsExiting => Volatile.Read(ref _exiting) != 0;

    /// <summary>等待 fatal 清理结束并调用进程退出；没有 fatal 时保持 pending。</summary>
    public Task Completion => _completion.Task;

    internal bool TryBeginExit() => Interlocked.CompareExchange(ref _exiting, 1, 0) == 0;

    internal void CompleteExit() => _completion.TrySetResult();

    /// <summary>幂等取消两类事件订阅，不中断已经开始的 fatal 退出。</summary>
    public void Dispose() => Interlocked.Exchange(ref _uninstall, null)?.Invoke();
}
