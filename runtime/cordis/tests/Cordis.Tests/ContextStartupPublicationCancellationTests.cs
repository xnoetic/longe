using Cordis;

namespace Cordis.Tests;

/// <summary>真实 reactive activation 的异步启动在服务卸载时取消；普通已回收 context 与其他 owner 错误仍须可见。</summary>
public sealed class ContextStartupPublicationCancellationTests
{
    private interface IStartupDependency { }
    private sealed class StartupDependency : IStartupDependency { }
    private interface IPostStartSink { }
    private sealed class PostStartSink : IPostStartSink { }

    [Fact]
    public async Task Loop_success_before_cancel_still_requires_post_await_publication_fence()
    {
        var context = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task? removing = null;
        Exception? primary = null;
        try
        {
            var dependency = context.Provide<IStartupDependency>(new StartupDependency());
            await dependency.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            context.Inject([typeof(IStartupDependency)], async child =>
            {
                using var registration = child.Scope.Cancellation.Register(() => cancelled.TrySetResult());
                child.Loop("successful-before-publication", _ =>
                {
                    Interlocked.Increment(ref calls);
                    return ValueTask.CompletedTask;
                });
                entered.TrySetResult();
                await release.Task;
                Assert.True(child.Scope.Cancellation.IsCancellationRequested);
                child.Provide<IPostStartSink>(new PostStartSink());
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            removing = dependency.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(removing.IsCompleted, "service removal must await still-entered apply");
            release.TrySetResult();
            var failure = await Record.ExceptionAsync(() => removing.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(failure);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Null(context.Get<IPostStartSink>());
            Assert.Null(context.Get<IStartupDependency>());
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            release.TrySetResult();
            try
            {
                if (removing is { IsCompleted: false }) await removing.WaitAsync(TimeSpan.FromSeconds(5));
                var cleanup = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                if (cleanup is not null)
                {
                    if (primary is not null) primary.Data["LoopStartupTestCleanupFailure"] = cleanup;
                    else throw cleanup;
                }
            }
            catch (Exception cleanup)
            {
                if (primary is null) throw;
                primary.Data["LoopStartupTestCleanupFailure"] = cleanup;
            }
        }
    }

    [Fact]
    public async Task Ordinary_disposed_provide_keeps_scope_rejection()
    {
        var context = new Context();
        await context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => context.Provide<IPostStartSink>(new PostStartSink()));
    }

    [Fact]
    public async Task Publisher_owner_failure_remains_same_exception_even_when_it_cancels_pending_scope()
    {
        var context = new Context();
        var expected = new ObjectDisposedException(typeof(EffectScope).FullName, "publisher owner failure");
        try
        {
            var plugin = context.Plugin(Plugin.From(child =>
            {
                var key = new ThrowingKey(typeof(IPostStartSink), () =>
                {
                    child.Scope.RequestDispose();
                    Assert.True(child.Scope.Cancellation.IsCancellationRequested);
                    throw expected;
                });
                child.Provide(key, new PostStartSink());
            }));
            var failure = await Record.ExceptionAsync(() => plugin.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(ContainsExact(failure, expected), "publisher entered errors must never become startup cancellation");
            Assert.Null(context.Get<IPostStartSink>());
        }
        finally
        {
            var cleanup = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            if (cleanup is not null) Assert.True(ContainsExact(cleanup, expected));
        }
    }

    [Fact]
    public async Task Bounded_context_service_guard_precedes_even_disposed_scope_registration()
    {
        var context = new Context();
        try
        {
            // 使用真实内部边界，不扩大 production 的公开权限入口。
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var boundaryType = typeof(Context).Assembly.GetType("Cordis.ContextRegistrationBoundary", throwOnError: true)!;
            var constructor = Assert.Single(boundaryType.GetConstructors(flags));
            var boundary = constructor.Invoke([new object(), null]);
            var fork = typeof(Context).GetMethod("Fork", flags, [boundaryType])!;
            var bounded = (Context)fork.Invoke(context, [boundary])!;
            await bounded.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var failure = Assert.Throws<InvalidOperationException>(() => bounded.Provide<IPostStartSink>(new PostStartSink()));
            Assert.Contains("bounded context", failure.Message, StringComparison.Ordinal);
            Assert.Null(context.Get<IPostStartSink>());
        }
        finally { await context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Label_owner_failure_remains_same_exception_when_getter_cancels_pending_scope()
    {
        var context = new Context();
        var expected = new ObjectDisposedException(typeof(EffectScope).FullName, "label owner failure");
        try
        {
            var plugin = context.Plugin(Plugin.From(child =>
            {
                var key = new ThrowingFullNameKey(typeof(IPostStartSink), () =>
                {
                    child.Scope.RequestDispose();
                    Assert.True(child.Scope.Cancellation.IsCancellationRequested);
                    throw expected;
                });
                child.Provide(key, new PostStartSink());
            }));
            var failure = await Record.ExceptionAsync(() => plugin.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(ContainsExact(failure, expected), "label evaluation owner error must remain an apply failure, not expected cancellation");
            Assert.Null(context.Get<IPostStartSink>());
        }
        finally
        {
            var cleanup = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            if (cleanup is not null) Assert.True(ContainsExact(cleanup, expected));
        }
    }

    private sealed class ThrowingFullNameKey(Type type, Action readName) : System.Reflection.TypeDelegator(type)
    {
        public override string? FullName { get { readName(); return base.FullName; } }
    }

    private sealed class ThrowingKey(Type type, Action validate) : System.Reflection.TypeDelegator(type)
    {
        public override bool IsInstanceOfType(object? instance) { validate(); return base.IsInstanceOfType(instance); }
    }

    private static bool ContainsExact(Exception? failure, Exception expected)
        => ReferenceEquals(failure, expected)
            || failure is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => ContainsExact(inner, expected))
            || failure?.InnerException is { } inner && ContainsExact(inner, expected);
}
