using Cordis;

namespace Cordis.Tests;

/// <summary>
/// #155/#169：无人 await 的生命周期路径（嵌套 mount 的自发激活、Request*
/// 系列）失败后必须以稳定 source label + identity 进入 contained
/// internal/error；awaited 路径的异常语义保持不变。
/// </summary>
public class LifecycleAlarmTests
{
    [Theory]
    [InlineData("scope", false)]
    [InlineData("scope", true)]
    [InlineData("dispose", false)]
    [InlineData("dispose", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    [InlineData("service", false)]
    [InlineData("service", true)]
    public async Task Yielded_cleanup_join_reports_identity_without_changing_completion(string operation, bool detached)
    {
        await using var ctx = new Context();
        var alarm = CaptureOneStructuredAlarm(ctx, "cordis/cleanup-self-join");
        var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ValueTask> request = null!;
        async ValueTask Cleanup()
        {
            await Task.Yield();
            void Join() => requested.TrySetResult(request().AsTask());
            if (detached) await Task.Run(Join);
            else Join();
            await release.Task;
        }

        string identity;
        LifecycleIdentityKind kind;
        if (operation == "scope")
        {
            var child = ctx.Fork();
            child.Effect(Cleanup);
            request = child.Scope.DisposeAsync;
            identity = $"scope#{child.Scope.SnapshotDiagnostics().ScopeId}";
            kind = LifecycleIdentityKind.Scope;
        }
        else if (operation == "service")
        {
            var registration = ctx.Provide<AlphaService>(new AlphaService());
            var dependent = ctx.Plugin(Plugin.From(c => c.Effect(Cleanup), typeof(AlphaService)));
            await dependent.Completion;
            request = registration.DisposeAsync;
            identity = $"{typeof(AlphaService).FullName}#scope{ctx.Scope.SnapshotDiagnostics().ScopeId}";
            kind = LifecycleIdentityKind.ServiceRegistration;
        }
        else
        {
            var applies = 0;
            var handle = ctx.Plugin(Plugin.From(c =>
            {
                if (++applies == 1) c.Effect(Cleanup);
            }));
            await handle.Completion;
            request = operation == "restart" ? handle.RestartAsync : handle.DisposeAsync;
            identity = handle.FiberId;
            kind = LifecycleIdentityKind.Fiber;
        }

        var owner = request().AsTask();
        try
        {
            var joined = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(joined.IsCompleted);
            Assert.False(owner.IsCompleted);
            Assert.IsType<InvalidOperationException>(observed.Failure);
            Assert.Contains(operation == "restart" ? "RequestRestart" : "RequestDispose", observed.Failure.Message);
            Assert.Equal(identity, observed.Correlation.Identity);
            Assert.Equal(kind, observed.Correlation.IdentityKind);
            Assert.Equal(operation == "restart" ? LifecycleOperationKind.Restart : LifecycleOperationKind.Dispose,
                observed.Correlation.Operation);
            release.TrySetResult();
            await joined.WaitAsync(TimeSpan.FromSeconds(5));
            await owner.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await owner.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<Exception> CaptureOneAlarm(
        Context ctx, string sourcePrefix, Func<bool>? sourceCheck = null)
    {
        var captured = new TaskCompletionSource<(Exception Failure, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Exception, string>(LifecycleEvents.Error, (failure, source) =>
        {
            if (source.StartsWith(sourcePrefix, StringComparison.Ordinal)
                && (sourceCheck?.Invoke() ?? true))
            {
                captured.TrySetResult((failure, source));
            }
        });
        return (await captured.Task.ConfigureAwait(false)).Failure;
    }

    private static Task<(Exception Failure, string Source, LifecycleCorrelation Correlation)>
        CaptureOneStructuredAlarm(Context ctx, string sourcePrefix)
    {
        var captured = new TaskCompletionSource<(
            Exception Failure,
            string Source,
            LifecycleCorrelation Correlation)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On(
            LifecycleEvents.Error,
            args =>
            {
                var failure = Assert.IsAssignableFrom<Exception>(args[0]);
                var source = Assert.IsType<string>(args[1]);
                var correlation = Assert.IsType<LifecycleCorrelation>(args[2]);
                if (source.StartsWith(sourcePrefix, StringComparison.Ordinal))
                {
                    captured.TrySetResult((failure, source, correlation));
                }

                return new ValueTask<object?>((object?)null);
            });
        return captured.Task;
    }

    // ---- #155：嵌套 ctx.Plugin 的 apply 失败 ----

    [Fact]
    public async Task Nested_plugin_apply_failure_reaches_internal_error()
    {
        await using var ctx = new Context();
        var nestedFailure = new InvalidOperationException("nested apply failed");
        var alarm = CaptureOneAlarm(ctx, "cordis/plugin-activation:");

        // 父委托正常返回也不能掩盖 required child 的失败；
        // 父 Completion 失败与 child 告警同时保留。
        var parent = ctx.Plugin(Plugin.From(nested =>
        {
            nested.Plugin(Plugin.From(_ => throw nestedFailure));
        }));
        await Assert.ThrowsAsync<PluginApplyException>(() => parent.Completion);

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<PluginApplyException>(observed);
        Assert.Same(nestedFailure, Unwrap(observed));
    }

    [Fact]
    public async Task Nested_plugin_failure_leaves_handle_completion_faulted()
    {
        await using var ctx = new Context();
        var nestedFailure = new InvalidOperationException("nested apply failed");

        PluginHandle? nestedHandle = null;
        var parent = ctx.Plugin(Plugin.From(nested =>
        {
            nestedHandle = nested.Plugin(Plugin.From(_ => throw nestedFailure));
        }));
        await Assert.ThrowsAsync<PluginApplyException>(() => parent.Completion);
        var settled = await Task.WhenAny(
            nestedHandle!.Completion,
            Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(nestedHandle.Completion, settled);

        Assert.True(nestedHandle.Completion.IsFaulted);
        Assert.IsType<PluginApplyException>(nestedHandle.Completion.Exception!.InnerException);
    }

    // ---- #169：Request* 路径的后台失败告警 ----

    [Fact]
    public async Task Scope_request_dispose_failure_reaches_internal_error()
    {
        await using var ctx = new Context();
        var fork = ctx.Fork();
        var cleanupFailure = new InvalidOperationException("disposer failed");
        fork.Scope.OnDispose(() => ValueTask.FromException(cleanupFailure));
        var alarm = CaptureOneAlarm(ctx, "cordis/scope-dispose:");

        fork.Scope.RequestDispose();

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(cleanupFailure, Unwrap(observed));
    }

    [Fact]
    public async Task Plugin_request_dispose_failure_reaches_internal_error()
    {
        await using var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("plugin cleanup failed");
        var handle = ctx.Plugin(Plugin.From(pluginContext =>
        {
            pluginContext.OnDispose(() => ValueTask.FromException(cleanupFailure));
        }));
        await handle.Completion;
        var alarm = CaptureOneAlarm(ctx, "cordis/plugin-dispose:");

        handle.RequestDispose();

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(cleanupFailure, Unwrap(observed));
    }

    [Fact]
    public async Task Plugin_request_restart_failure_reaches_internal_error()
    {
        await using var ctx = new Context();
        var applyFailure = new InvalidOperationException("restart apply failed");
        var attempts = 0;
        var handle = ctx.Plugin(Plugin.From(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                throw applyFailure;
            }
        }));
        await handle.Completion;
        var alarm = CaptureOneAlarm(ctx, "cordis/plugin-restart:");

        handle.RequestRestart();

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(applyFailure, Unwrap(observed));
    }

    [Fact]
    public async Task Service_registration_request_dispose_failure_reaches_internal_error()
    {
        var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("dependent cleanup failed");
        ServiceRegistration? registration = null;
        ctx.Plugin(Plugin.From(provider =>
        {
            registration = provider.Provide<AlphaService>(new AlphaService());
        }));
        var dependent = ctx.Plugin(Plugin.From(dependency =>
        {
            dependency.OnDispose(() => ValueTask.FromException(cleanupFailure));
        }, typeof(AlphaService)));
        await dependent.Completion;
        var alarm = CaptureOneAlarm(ctx, "cordis/service-dispose:");

        registration!.RequestDispose();

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(cleanupFailure, Unwrap(observed));
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Request_alarms_include_exact_identity_and_captured_generation_metadata()
    {
        await using var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("plugin cleanup failed");
        var handle = ctx.Plugin(Plugin.From(pluginContext =>
            pluginContext.OnDispose(() => ValueTask.FromException(cleanupFailure))));
        await handle.Completion;
        var terminal = new TaskCompletionSource<FiberStatusFact>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var status = ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            if (fact.Phase == FiberPhase.Disposed && fact.Failure is not null)
            {
                terminal.TrySetResult(fact);
            }
        });
        var alarm = CaptureOneStructuredAlarm(ctx, "cordis/plugin-dispose:");

        handle.RequestDispose();

        var (failure, source, correlation) = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        var terminalFact = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("cordis/plugin-dispose:", source, StringComparison.Ordinal);
        Assert.Same(cleanupFailure, Unwrap(failure));
        Assert.Equal(LifecycleIdentityKind.Fiber, correlation.IdentityKind);
        Assert.Equal(handle.FiberId, correlation.Identity);
        Assert.Equal(1, correlation.Generation);
        Assert.Equal(LifecycleOperationKind.Dispose, correlation.Operation);
        Assert.NotEmpty(correlation.IncidentId);
        Assert.Equal(correlation, terminalFact.Correlation);
        Assert.Equal(correlation.Generation, terminalFact.Generation);
    }

    // ---- awaited 语义不受影响 ----

    [Fact]
    public async Task Awaited_dispose_still_throws_original_failure()
    {
        await using var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("disposer failed");
        var fork = ctx.Fork();
        fork.Scope.OnDispose(() => ValueTask.FromException(cleanupFailure));
        _ = CaptureOneAlarm(ctx, "cordis/scope-dispose:");

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => fork.Scope.DisposeAsync().AsTask());
        Assert.Same(cleanupFailure, Unwrap(failure));
    }

    private sealed class AlphaService;

    private static Exception Unwrap(Exception failure)
        => failure switch
        {
            AggregateException aggregate when aggregate.InnerExceptions.Count == 1
                => Unwrap(aggregate.InnerExceptions[0]),
            PluginApplyException apply when apply.InnerException is not null
                => Unwrap(apply.InnerException),
            _ => failure,
        };
}
