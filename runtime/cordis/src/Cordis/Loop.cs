namespace Cordis;

/// <summary>
/// 常驻循环标准件（#579）：挂在 <see cref="Context"/> 的 <see cref="EffectScope"/> 上，
/// scope 卸载时取消并排空；循环体异常以 contained <c>internal/error</c> 上报并进入
/// <c>Cordis.Supervision</c> 的 incident；可按指数退避重启。
/// </summary>
public interface ILoopHandle
{
    /// <summary>稳定诊断名（进入 source label 与 correlation）。</summary>
    string Name { get; }

    /// <summary>循环彻底结束（正常返回、取消或重试耗尽）即完成；从不因单次失败提前完成。</summary>
    Task Completion { get; }

    /// <summary>请求取消并等待排空；幂等且并发安全——并发/重复调用共享同一终态：
    /// 同一轮取消回调与 body/finally 全部归位后才返回。body 抛出的异常按 contained
    /// 语义路由到 <c>internal/error</c> 而不经本方法传播；取消回调（cleanup）的
    /// fault 属 cleanup failure，排空后以同一终态抛给所有调用方（同时另发一条
    /// <c>internal/error</c> 诊断），scope teardown 与 <see cref="RequestStop"/> 的
    /// 后台调用都观察同一任务。</summary>
    ValueTask StopAsync();
}

/// <summary>常驻循环选项。</summary>
public sealed record LoopOptions
{
    /// <summary>循环体失败后是否按退避重启；默认 <see langword="true"/>。</summary>
    public bool RestartOnFailure { get; init; } = true;

    /// <summary>首次重试前的初始退避；默认 100ms。必须非负；大于 <see cref="MaxDelay"/>
    /// 时按上限收敛——所有实际等待都不超过 <see cref="MaxDelay"/>。</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>退避上限；默认 30s。必须非负，且任意一次重试等待都不超过它。</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>最大重试次数（不含首次执行）；默认 <see langword="null"/> 表示不限，非负。</summary>
    public int? MaxRetries { get; init; }
}

/// <summary><see cref="Context"/> 常驻循环扩展入口。</summary>
public static class ContextLoopExtensions
{
    /// <summary>
    /// 在本 context 的 scope 上启动一个常驻循环（#579）。
    /// scope 卸载时取消 <paramref name="body"/> 并等待其排空；body 抛出的异常按
    /// contained 语义经 <c>internal/error</c> 上报（带 <see cref="LifecycleCorrelation"/>），
    /// 然后按 <paramref name="options"/> 的指数退避重启。
    /// </summary>
    /// <param name="context">宿主 context。</param>
    /// <param name="name">稳定诊断名。</param>
    /// <param name="body">循环体；每次调用是一个 turn，返回即完成（不自动重入），
    /// 异常按 contained 上报后按退避重启。</param>
    /// <param name="options">退避与重试选项。</param>
    /// <returns>可请求停止与观察完成的句柄。</returns>
    /// <remarks>
    /// body 必须观察传入的 <see cref="CancellationToken"/>：scope 回收与 <see cref="ILoopHandle.StopAsync"/>
    /// 只发出取消并等待 body 返回，没有排空超时；忽略取消的 body 会让卸载一直挂起。
    /// </remarks>
    /// <exception cref="OperationCanceledException">当前 exact 插件 activation 尚在启动且 scope 已开始卸载，循环注册被该 scope 拒绝。</exception>
    public static ILoopHandle Loop(
        this Context context,
        string name,
        Func<CancellationToken, ValueTask> body,
        LoopOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);
        options = LoopOptionValidation.ValidateAndClamp(options ?? new LoopOptions());
        var loop = new ScopeLoop(context, name, body, options);
        loop.Start();
        return loop;
    }
}

internal static class LoopOptionValidation
{
    /// <summary>Task.Delay(TimeSpan,…) 接受的非负延时上限：TotalMilliseconds ≤ 4294967294。
    /// <see cref="Timeout.InfiniteTimeSpan"/> 为负值，已被非负检查拒绝。</summary>
    public const long MaxBclDelayTicksValue = 4_294_967_294L * TimeSpan.TicksPerMillisecond;

    /// <summary>校验并把 <see cref="LoopOptions.InitialDelay"/> 收敛到 <see cref="LoopOptions.MaxDelay"/>
    /// 以内；<see cref="LoopOptions.MaxDelay"/> 收敛到 <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
    /// 的合法域。非法配置在循环启动前抛 <see cref="ArgumentOutOfRangeException"/>，让配置错误
    /// 对调用方立即可见，不混进 body failure 的 contained 通道。</summary>
    public static LoopOptions ValidateAndClamp(LoopOptions options)
    {
        if (options.InitialDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.InitialDelay, "InitialDelay must be non-negative.");
        }
        if (options.MaxDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxDelay, "MaxDelay must be non-negative.");
        }
        if (options.MaxRetries is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRetries, "MaxRetries must be non-negative or null.");
        }
        var maxDelay = options.MaxDelay > TimeSpan.FromTicks(MaxBclDelayTicksValue)
            ? TimeSpan.FromTicks(MaxBclDelayTicksValue)
            : options.MaxDelay;
        var initialDelay = options.InitialDelay > maxDelay ? maxDelay : options.InitialDelay;
        return options.InitialDelay == initialDelay && options.MaxDelay == maxDelay
            ? options
            : options with { InitialDelay = initialDelay, MaxDelay = maxDelay };
    }
}

internal sealed class ScopeLoop : ILoopHandle
{
    private Context? _context;
    private Func<CancellationToken, ValueTask>? _body;
    // root 共享事件总线：settle 后仍需为 stop 阶段的 cleanup fault 发诊断，
    // 但不得继续持有 fork context（owner/agent 引用随 _context 释放）。
    private readonly EventService _events;
    private readonly LoopOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _settled;
    private int _stopStarted;

    public ScopeLoop(Context context, string name, Func<CancellationToken, ValueTask> body, LoopOptions options)
    {
        _context = context;
        _events = context.Events;
        Name = name;
        _body = body;
        _options = options;
    }

    public string Name { get; }

    public Task Completion => _completion.Task;

    /// <summary>注册 scope 回收点并启动循环，保证取消与排空属于调用方 scope。</summary>
    public void Start()
    {
        var context = _context!;
        try
        {
            context.Effect(StopAsync, $"loop:{Name}");
        }
        catch (Exception failure)
        {
            var cancellation = context.Scope.Cancellation;
            var cancelledActivation = failure is ObjectDisposedException disposed
                && disposed.ObjectName == typeof(EffectScope).FullName
                && context.Scope.IsDisposed
                && context.Activation is { } activation
                && ReferenceEquals(activation.Scope, context.Scope)
                && !activation.ApplyFinished.Task.IsCompleted;
            // body 尚未启动，不能调用会等待 Completion 的 StopAsync；未注册的资源须立即释放。
            _stop.Dispose();
            Settle();
            _stopped.TrySetResult();
            if (cancelledActivation)
                throw new OperationCanceledException("插件启动期间循环所属 scope 已开始卸载。", failure, cancellation);
            throw;
        }
        _ = RunAsync();
    }

    /// <summary>取消并等待同一终态：首次进入者执行取消+排空；并发/重复调用等待
    /// 同一 <c>_stopped</c> 任务。取消回调（cleanup）的 fault 属 cleanup failure——
    /// 排空后仍向所有调用方传播（同时另发 <c>internal/error</c> 诊断），body 的
    /// contained failure 不在此通道。body 完成后释放 <c>_body</c>/<c>_context</c>，
    /// 让已 settle 的 loop 不再常驻持有 owner/agent 引用。</summary>
    public ValueTask StopAsync()
    {
        if (Interlocked.Exchange(ref _stopStarted, 1) == 0)
        {
            _ = DrainAsync();
        }

        return new ValueTask(_stopped.Task);
    }

    private async Task DrainAsync()
    {
        Exception? fault = null;
        try
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception cancelFault)
            {
                fault = cancelFault;
            }

            await _completion.Task.ConfigureAwait(false);
            _stop.Dispose();
        }
        catch (Exception drainFault)
        {
            fault = drainFault;
        }

        if (fault is not null)
        {
            // 不经 _context：body 先于 stop 正常结束时 loop 已 settle 并释放 context，
            // 诊断仍须发出（形式化：Cordis/Loop.lean stop_fault_always_reported）。
            _events.EmitContained(
                LifecycleEvents.Error,
                fault,
                $"cordis/loop:{Name}:stop",
                new LifecycleCorrelation(
                    $"loop:{Name}:{Guid.NewGuid():N}",
                    LifecycleIdentityKind.Scope,
                    Name,
                    0,
                    LifecycleOperationKind.Dispose));
        }

        if (fault is not null)
        {
            _stopped.TrySetException(fault);
        }
        else
        {
            _stopped.TrySetResult();
        }
    }

    /// <summary>循环终结点：完成 <c>Completion</c> 并释放 body/context 引用。
    /// 幂等——并发/重复路径共享同一终态。</summary>
    private void Settle()
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        _body = null;
        _context = null;
        _completion.TrySetResult();
    }

    private async Task RunAsync()
    {
        var retries = 0;
        var delay = _options.InitialDelay;
        try
        {
            while (true)
            {
                _stop.Token.ThrowIfCancellationRequested();
                var body = _body;
                if (body is null)
                {
                    return;
                }

                try
                {
                    await body(_stop.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception failure)
                {
                    ReportFailure(failure);
                    if (!_options.RestartOnFailure
                        || (_options.MaxRetries is { } max && retries >= max))
                    {
                        return;
                    }
                    retries++;
                    try
                    {
                        // ForceYielding：零退避时 Task.Delay 同步完成，若不强制让出，
                        // 同步失败的 body 会在 Loop() 调用线程上无限自旋、Loop() 永不返回
                        // （findings/cordis-loop-zero-backoff-sync-spin.md）。
                        await Task.Delay(delay, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                    {
                        return;
                    }
                    delay = TimeSpan.FromTicks(Math.Min(
                        delay.Ticks > LoopOptionValidation.MaxBclDelayTicksValue / 2
                            ? LoopOptionValidation.MaxBclDelayTicksValue
                            : delay.Ticks * 2,
                        _options.MaxDelay.Ticks));
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception unexpected)
        {
            ReportFailure(unexpected);
        }
        finally
        {
            Settle();
        }
    }

    private void ReportFailure(Exception failure)
    {
        _context?.Events.EmitContained(
            LifecycleEvents.Error,
            failure,
            $"cordis/loop:{Name}",
            new LifecycleCorrelation(
                $"loop:{Name}:{Guid.NewGuid():N}",
                LifecycleIdentityKind.Scope,
                Name,
                0,
                LifecycleOperationKind.Observer));
    }
}
