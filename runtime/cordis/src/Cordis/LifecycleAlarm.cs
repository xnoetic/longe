namespace Cordis;

/// <summary>
/// 后台生命周期失败的统一观察缝。无人 await 的 <c>Request*</c> 路径与
/// fire-and-forget 激活此前只把 <see cref="Task.Exception"/> 读取后丢弃：
/// 失败既无日志也不进 <see cref="LifecycleEvents.Error"/>，客户端断线或
/// 未挂监听时完全不可见。本 helper 把这类失败以 contained
/// <c>internal/error</c>（携带稳定 source label 与 fiber/service identity）
/// 暴露给监督者；awaited 路径的事务结果不受影响——监督是补充，不是替代。
/// </summary>
internal static class LifecycleAlarm
{
    internal static void ReportCleanupJoin(
        EventService events,
        LifecycleCorrelation correlation)
    {
        var request = correlation.Operation == LifecycleOperationKind.Restart
            ? "RequestRestart" : "RequestDispose";
        var failure = new InvalidOperationException(
            $"Yielded cleanup for '{correlation.Identity}' requested {correlation.Operation}Async. "
            + $"Awaiting it may wait on its own cleanup; use {request} instead. "
            + "Detached callers still join the real lifecycle completion.");
        // 诊断监听器不是 cleanup 的延续，避免其生命周期请求递归触发同一告警。
        _ = EffectScope.RunOutsideCleanup(() =>
        {
            events.EmitContained(LifecycleEvents.Error, failure, "cordis/cleanup-self-join", correlation);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// 观察 <paramref name="task"/>：失败（除预期的取消）以 contained
    /// <c>internal/error</c> 上报，source label 为 <paramref name="source"/>。
    /// </summary>
    public static void Observe(
        EventService events,
        Task task,
        string source,
        LifecycleCorrelation? correlation = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(task);
        _ = ObserveAsync(events, task, source, correlation);
    }

    private static async Task ObserveAsync(
        EventService events,
        Task task,
        string source,
        LifecycleCorrelation? correlation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 预期取消是正常生命周期结果，不是事故。
        }
        catch (Exception failure)
        {
            events.EmitContained(
                LifecycleEvents.Error,
                failure,
                source,
                correlation ?? new LifecycleCorrelation(
                    $"alarm:{Guid.NewGuid():N}",
                    LifecycleIdentityKind.Runtime,
                    source,
                    0,
                    LifecycleOperationKind.Observer));
        }
    }
}
