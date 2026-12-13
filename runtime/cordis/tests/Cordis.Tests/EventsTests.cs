using Cordis;

namespace Cordis.Tests;

public class EventsTests
{
    [Theory]
    [InlineData("on")]
    [InlineData("once")]
    [InlineData("result")]
    [InlineData("waterfall")]
    public async Task Non_null_incompatible_payload_fails_with_event_argument_and_types(string registration)
    {
        await using var ctx = new Context();
        var called = false;
        const string name = "typed-payload";
        if (registration == "on") ctx.On<string, int>(name, (_, _) => { called = true; });
        else if (registration == "once") ctx.Once<int>(name, _ => { called = true; });
        else if (registration == "result") ctx.On<int, int>(name, value => { called = true; return value; });
        else ctx.OnWaterfall<int, int>(name, (value, _) => { called = true; return ValueTask.FromResult(value); });

        var failure = await Assert.ThrowsAsync<InvalidCastException>(async () =>
        {
            if (registration == "waterfall")
                await ctx.Events.WaterfallAsync(name, () => ValueTask.FromResult(0), "wrong");
            else if (registration == "on") await ctx.EmitAsync(name, "first", "wrong");
            else await ctx.EmitAsync(name, "wrong");
        });
        Assert.False(called);
        Assert.Contains(name, failure.Message);
        Assert.Contains(registration == "on" ? "argument 1" : "argument 0", failure.Message);
        Assert.Contains(typeof(int).FullName!, failure.Message);
        Assert.Contains(typeof(string).FullName!, failure.Message);
    }

    [Fact]
    public async Task Missing_error_correlation_and_explicit_null_payloads_keep_default_semantics()
    {
        await using var ctx = new Context();
        var calls = 0;
        var error = new InvalidOperationException("original");
        ctx.On<Exception, string, LifecycleCorrelation>(LifecycleEvents.Error, (failure, source, correlation) =>
        {
            Assert.Same(error, failure);
            Assert.Equal("origin", source);
            Assert.Null(correlation);
            calls++;
        });
        ctx.On<string?, int?, int>("nulls", (text, nullable, value) =>
        {
            Assert.Null(text);
            Assert.Null(nullable);
            Assert.Equal(0, value);
            calls++;
        });
        await ctx.EmitAsync(LifecycleEvents.Error, error, "origin");
        await ctx.EmitAsync("nulls", null, null, null);
        await ctx.EmitAsync("nulls");
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Event_buckets_preserve_prepend_once_off_and_deterministic_inspector_order()
    {
        await using var ctx = new Context();
        var calls = new List<string>();
        Action listener = () => calls.Add("removed");
        var other = ctx.On("z-other", listener);
        ctx.On("a-event", () => calls.Add("last"));
        var first = ctx.Fork();
        first.On("a-event", () => calls.Add("first"), prepend: true);
        ctx.Once("a-event", () => calls.Add("once"), prepend: true);
        ctx.On("a-event", listener);
        ctx.Off("a-event", listener);
        Assert.Equal(new[] { "a-event", "a-event", "a-event", "z-other" },
            ctx.Events.SnapshotListeners().Select(h => h.Event));
        await ctx.EmitAsync("a-event");
        await first.DisposeAsync();
        await ctx.EmitAsync("a-event");
        await ctx.EmitAsync("z-other");
        Assert.Equal(new[] { "once", "first", "last", "last", "removed" }, calls);
        other.Dispose();
        Assert.False(ctx.Events.HasListeners("z-other"));
        Assert.True(ctx.Events.HasListeners("a-event"));
    }

    [Fact]
    public void Raw_registration_and_boundary_authority_are_not_public_escape_hatches()
    {
        var publicRawRegistrations = typeof(EventService)
            .GetMethods(
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(method => method.Name is "On" or "Once" or "OnWaterfall")
            .ToArray();
        var boundary = typeof(Context).Assembly.GetType(
            "Cordis.ContextRegistrationBoundary",
            throwOnError: true)!;

        Assert.Empty(publicRawRegistrations);
        Assert.False(boundary.IsPublic);
        Assert.Null(typeof(Context).GetProperty(
            "RegistrationBoundary",
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.Instance));
        Assert.Null(typeof(Context).GetMethod(
            "EnterRegistrationAuthority",
            System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.Instance));
    }

    private sealed class RecursiveFormattingException : Exception
    {
        public int Calls;
        public override string ToString()
        {
            if (Interlocked.Increment(ref Calls) < 5) LifecycleFallback.Write("recursive", this);
            return "hostile format";
        }
    }

    private sealed class BlockingErrorWriter(ManualResetEventSlim release, TaskCompletionSource entered) : StringWriter
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public override void WriteLine(string? value)
        {
            Interlocked.Increment(ref _calls);
            entered.TrySetResult();
            release.Wait();
        }
    }

    [Fact]
    public async Task Fallback_does_not_invoke_hostile_exception_formatting_or_block_producer()
    {
        var exception = new RecursiveFormattingException();
        LifecycleFallback.Write("formatting", exception);
        Assert.Equal(0, exception.Calls);
        var original = Console.Error;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = new BlockingErrorWriter(release, entered);
        Console.SetError(writer);
        try
        {
            var producer = Task.Run(() => LifecycleFallback.Write("blocked", "detached failure"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
            for (var i = 0; i < 1000; i++) LifecycleFallback.Write("overflow", "bounded");
            Assert.Equal(1, writer.Calls);
        }
        finally { release.Set(); Console.SetError(original); }
    }

    private sealed class ReentrantErrorWriter : StringWriter
    {
        public readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public override void WriteLine(string? value)
        {
            if (value?.Contains("reentrant-writer", StringComparison.Ordinal) != true) return;
            if (Interlocked.Increment(ref _calls) < 10)
            {
                // 同线程与传播 ExecutionContext 的另一个线程都不能重新排入 fallback。
                LifecycleFallback.Write("reentrant-writer", "nested synchronous");
                Task.Run(() => LifecycleFallback.Write("reentrant-writer", "nested asynchronous"));
            }
            Written.TrySetResult();
        }
    }

    [Fact]
    public async Task Reentrant_stderr_does_not_schedule_recursive_fallback_delivery()
    {
        var original = Console.Error;
        using var writer = new ReentrantErrorWriter();
        Console.SetError(writer);
        try
        {
            LifecycleFallback.Write("reentrant-writer", "original");
            await writer.Written.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Assert.Equal(1, writer.Calls);
        }
        finally { Console.SetError(original); }
    }

    [Fact]
    public async Task Blocked_fallback_does_not_retain_exception_or_producer_execution_context()
    {
        var original = Console.Error;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = new BlockingErrorWriter(release, entered);
        Console.SetError(writer);
        try
        {
            var references = OfferCollectibleFailure();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var attempt = 0; attempt < 100 && references.Any(reference => reference.IsAlive); attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(10);
            }
            Assert.All(references, reference => Assert.False(reference.IsAlive));
        }
        finally { release.Set(); Console.SetError(original); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference[] OfferCollectibleFailure()
    {
        var loadContext = new System.Runtime.Loader.AssemblyLoadContext("fallback-retirement", isCollectible: true);
        var assembly = loadContext.LoadFromAssemblyPath(typeof(EventsTests).Assembly.Location);
        var failure = (Exception)Activator.CreateInstance(assembly.GetType(typeof(RetiredException).FullName!)!)!;
        var producer = new object();
        var ambient = new AsyncLocal<object?> { Value = producer };
        var references = new[] { new WeakReference(loadContext), new WeakReference(failure), new WeakReference(producer) };
        LifecycleFallback.Write("retired-fallback", failure);
        ambient.Value = null;
        loadContext.Unload();
        return references;
    }

    public sealed class RetiredException() : Exception("collectible fallback incident");

    private sealed class HostileErrorWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stderr unavailable");
    }

    [Fact]
    public async Task Hostile_stderr_and_error_listener_cannot_interrupt_contained_dispatch()
    {
        var original = Console.Error;
        using var output = new HostileErrorWriter();
        Console.SetError(output);
        try
        {
            await using var ctx = new Context();
            var later = false;
            ctx.On("hostile-stderr", () => throw new InvalidOperationException("primary"));
            ctx.On("hostile-stderr", () => later = true);
            ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => throw new InvalidOperationException("observer"));
            ctx.Events.EmitContained("hostile-stderr");
            Assert.True(later);
        }
        finally { Console.SetError(original); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contained_failure_reaches_stderr_even_when_error_listener_throws(bool listenerThrows)
    {
        var original = Console.Error;
        using var output = new StringWriter();
        Console.SetError(TextWriter.Synchronized(output));
        try
        {
            await using var ctx = new Context();
            ctx.On("stderr-test", () => throw new InvalidOperationException("primary stderr failure"));
            if (listenerThrows)
                ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) =>
                    throw new InvalidOperationException("secondary stderr failure"));
            ctx.Events.EmitContained("stderr-test");
            for (var attempt = 0; attempt < 100 && !output.ToString().Contains("primary stderr failure", StringComparison.Ordinal); attempt++)
                await Task.Delay(10);
            Assert.Contains("primary stderr failure", output.ToString());
            if (listenerThrows) Assert.Contains("secondary stderr failure", output.ToString());
        }
        finally { Console.SetError(original); }
    }

    [Fact]
    public async Task Emit_runs_listeners_in_registration_order()
    {
        var ctx = new Context();
        var order = new List<string>();
        ctx.On("e", () => { order.Add("a"); return default; });
        ctx.On("e", () => { order.Add("b"); return default; });

        await ctx.EmitAsync("e");

        Assert.Equal(new[] { "a", "b" }, order);
    }

    [Fact]
    public async Task EmitContained_reports_unhandled_failures_and_continues()
    {
        var ctx = new Context();
        var observed = new List<string>();
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On("e", () => throw new InvalidOperationException("failed"));
        ctx.On("e", () => observed.Add("later"));
        ctx.On<Exception, string>(LifecycleEvents.Error, (error, _) => failure.TrySetResult(error));

        ctx.Events.EmitContained("e");

        Assert.Equal(
            "failed",
            Assert.IsType<InvalidOperationException>(await failure.Task.WaitAsync(TimeSpan.FromSeconds(5))).Message);
        Assert.Equal(["later"], observed);
    }

    [Fact]
    public async Task EmitContained_starts_later_listeners_without_waiting_for_a_blocked_one()
    {
        var ctx = new Context();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On("e", async () =>
        {
            firstStarted.SetResult();
            await release.Task;
        });
        ctx.On("e", () => laterStarted.SetResult());

        ctx.Events.EmitContained("e");

        await firstStarted.Task;
        await laterStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
    }

    [Fact]
    public async Task EmitContained_routes_async_rejections_to_internal_error()
    {
        var ctx = new Context();
        var expected = new InvalidOperationException("async failure");
        var captured = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            Assert.Equal("e", source);
            captured.TrySetResult(error);
        });
        ctx.On("e", async () =>
        {
            await Task.Yield();
            throw expected;
        });

        ctx.Events.EmitContained("e");

        Assert.Same(expected, await captured.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EmitContained_observes_scope_bound_plugin_failure_through_apply_and_dispose()
    {
        await using var ctx = new Context();
        var expected = new InvalidOperationException("plugin notification failed");
        var captured = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source == "plugin/notification")
            {
                captured.TrySetResult(error);
            }
        });
        var plugin = ctx.Plugin(Plugin.From(c =>
        {
            c.On("plugin/notification", async () =>
            {
                await Task.Yield();
                throw expected;
            });
        }));
        await plugin.Completion;

        ctx.Events.EmitContained("plugin/notification");

        Assert.Same(expected, await captured.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await plugin.DisposeAsync();
        Assert.False(ctx.Events.HasListeners("plugin/notification"));
    }

    [Fact]
    public async Task Prepend_inserts_before_existing_listeners()
    {
        var ctx = new Context();
        var order = new List<string>();
        ctx.On("e", () => { order.Add("a"); return default; });
        ctx.On("e", () => { order.Add("b"); return default; }, prepend: true);

        await ctx.EmitAsync("e");

        Assert.Equal(new[] { "b", "a" }, order);
    }

    [Fact]
    public async Task Once_runs_listener_a_single_time()
    {
        var ctx = new Context();
        var count = 0;
        ctx.Once("e", () => { count++; return default; });

        await ctx.EmitAsync("e");
        await ctx.EmitAsync("e");

        Assert.Equal(1, count);
    }

    // F001：两个 dispatch 都在 once hook 被摘除前完成 snapshot。前置 gate 监听器
    // 等两个 dispatch 都越过 snapshot 后才放行，使竞态确定复现。
    private static Func<ValueTask> ConcurrentSnapshotGate(int dispatches)
    {
        var arrived = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return async () =>
        {
            if (Interlocked.Increment(ref arrived) == dispatches)
            {
                release.SetResult();
            }

            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
        };
    }

    [Fact]
    public async Task Once_runs_a_single_time_under_concurrent_dispatches()
    {
        var ctx = new Context();
        var count = 0;
        ctx.On("e", ConcurrentSnapshotGate(2));
        ctx.Once("e", () => { Interlocked.Increment(ref count); return default; });

        await Task.WhenAll(ctx.EmitAsync("e").AsTask(), ctx.EmitAsync("e").AsTask());

        Assert.Equal(1, count);
        Assert.Equal(1, ctx.Events.SnapshotListeners().Count(l => l.Event == "e"));
    }

    [Fact]
    public async Task Once_losing_a_concurrent_bail_behaves_as_an_absent_listener()
    {
        var ctx = new Context();
        var count = 0;
        ctx.On("e", ConcurrentSnapshotGate(2));
        ctx.Once("e", _ =>
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult<object?>("once");
        });
        ctx.On("e", () => new ValueTask<string>("fallback"));

        var results = await Task.WhenAll(ctx.BailAsync("e").AsTask(), ctx.BailAsync("e").AsTask());

        Assert.Equal(1, count);
        Assert.Equal(new object?[] { "fallback", "once" }, results.OrderBy(r => (string?)r));
    }

    [Fact]
    public async Task Once_losing_a_concurrent_waterfall_passes_through_to_the_terminal()
    {
        var ctx = new Context();
        var count = 0;
        var gate = ConcurrentSnapshotGate(2);
        ctx.On("e", async args =>
        {
            await gate();
            return await ((Func<ValueTask<object?>>)args[^1]!)();
        });
        ctx.Once("e", _ =>
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult<object?>("once");
        });

        var results = await Task.WhenAll(
            ctx.WaterfallAsync("e", () => ValueTask.FromResult("terminal")).AsTask(),
            ctx.WaterfallAsync("e", () => ValueTask.FromResult("terminal")).AsTask());

        Assert.Equal(1, count);
        Assert.Equal(new[] { "once", "terminal" }, results.Order());
    }

    [Fact]
    public async Task Subscription_dispose_removes_listener_and_is_idempotent()
    {
        var ctx = new Context();
        var count = 0;
        var sub = ctx.On("e", () => { count++; return default; });

        await ctx.EmitAsync("e");
        sub.Dispose();
        sub.Dispose();
        await ctx.EmitAsync("e");

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Off_cannot_remove_another_scopes_registration()
    {
        // #1077：Off 只撤销调用方 scope 子树的注册，不能跨 owner 摘除。
        await using var ctx = new Context();
        var count = 0;
        Action listener = () => count++;
        var owner = ctx.Fork();
        var stranger = ctx.Fork();
        owner.On("e", listener);

        stranger.Off("e", listener);
        await ctx.EmitAsync("e");
        Assert.Equal(1, count);

        ctx.Off("e", listener);
        await ctx.EmitAsync("e");
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Off_leaves_scope_disposal_idempotent()
    {
        await using var ctx = new Context();
        var count = 0;
        Action listener = () => count++;
        var owner = ctx.Fork();
        owner.Once("e", listener);

        owner.Off("e", listener);
        await owner.Scope.DisposeAsync();
        await ctx.EmitAsync("e");

        Assert.Equal(0, count);
        Assert.DoesNotContain(ctx.Events.SnapshotListeners(), hook => hook.Event == "e");
    }

    [Fact]
    public async Task Off_removes_registrations_by_delegate_identity()
    {
        var ctx = new Context();
        var count = 0;
        Action listener = () => count++;
        ctx.On("e", listener);

        ctx.Off("e", listener);
        await ctx.EmitAsync("e");

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Emit_passes_typed_arguments()
    {
        var ctx = new Context();
        var seen = 0;
        ctx.On<int>("add", x => seen += x);

        await ctx.EmitAsync("add", 41);
        await ctx.EmitAsync("add", 1);

        Assert.Equal(42, seen);
    }

    [Fact]
    public async Task Parallel_awaits_all_listeners_concurrently()
    {
        var ctx = new Context();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        // Each listener can only complete if the other has started.
        ctx.On("p", async () =>
        {
            first.SetResult();
            await second.Task;
        });
        ctx.On("p", async () =>
        {
            second.SetResult();
            await first.Task;
        });

        var emit = ctx.ParallelAsync("p").AsTask();
        var finished = await Task.WhenAny(emit, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(emit, finished);
    }

    [Fact]
    public async Task Parallel_waits_for_every_listener_and_aggregates_every_failure()
    {
        var ctx = new Context();
        var synchronousFailure = new InvalidOperationException("sync failure");
        var asynchronousFailure = new ArgumentException("async failure");
        var asynchronousStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAsynchronous = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var successfulListenerRan = false;
        var routedErrors = 0;
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => routedErrors++);
        ctx.On("p", () => throw synchronousFailure);
        ctx.On("p", async () =>
        {
            asynchronousStarted.SetResult();
            await releaseAsynchronous.Task;
            throw asynchronousFailure;
        });
        ctx.On("p", () => successfulListenerRan = true);

        var dispatch = ctx.ParallelAsync("p").AsTask();
        await asynchronousStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(successfulListenerRan);
        Assert.False(dispatch.IsCompleted);
        releaseAsynchronous.SetResult();

        var failure = await Assert.ThrowsAsync<AggregateException>(() => dispatch);
        Assert.Collection(
            failure.InnerExceptions,
            error => Assert.Same(synchronousFailure, error),
            error => Assert.Same(asynchronousFailure, error));
        // Cordis 4.0.0-rc.12（dsh #7917，v0.48 Q8 #1166）：消息写出事件名。
        Assert.StartsWith("one or more listeners of event \"p\" failed", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, routedErrors);
    }

    [Fact]
    public async Task Serial_stops_at_first_bailed_value_and_returns_it()
    {
        var ctx = new Context();
        var ran = new List<string>();
        ctx.On<object?>("s", () => { ran.Add("a"); return ValueTask.FromResult<object?>(false); });
        ctx.On<object?>("s", () => { ran.Add("b"); return ValueTask.FromResult<object?>("stop"); });
        ctx.On<object?>("s", () => { ran.Add("c"); return ValueTask.FromResult<object?>("late"); });

        var result = await ctx.SerialAsync("s");

        Assert.Equal("stop", result);
        Assert.Equal(new[] { "a", "b" }, ran);
    }

    [Fact]
    public async Task Serial_failure_propagates_without_error_routing_and_stops_later_listeners()
    {
        var ctx = new Context();
        var expected = new InvalidOperationException("serial failure");
        var laterRan = false;
        var routedErrors = 0;
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => routedErrors++);
        ctx.On<object?>("s", () => ValueTask.FromException<object?>(expected));
        ctx.On<object?>("s", () =>
        {
            laterRan = true;
            return ValueTask.FromResult<object?>("late");
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.SerialAsync("s").AsTask());

        Assert.Same(expected, failure);
        Assert.False(laterRan);
        Assert.Equal(0, routedErrors);
    }

    [Fact]
    public async Task Bail_skips_false_and_null_results()
    {
        var ctx = new Context();
        ctx.On<string?>("b", () => ValueTask.FromResult<string?>(null));
        ctx.On<object?>("b", () => ValueTask.FromResult<object?>(false));
        ctx.On<string?>("b", () => ValueTask.FromResult<string?>("hit"));

        var result = await ctx.BailAsync<string>("b");

        Assert.Equal("hit", result);
    }

    [Fact]
    public async Task Bail_failure_propagates_without_error_routing_and_stops_later_listeners()
    {
        var ctx = new Context();
        var expected = new InvalidOperationException("bail failure");
        var laterRan = false;
        var routedErrors = 0;
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => routedErrors++);
        ctx.On<object?>("b", () => throw expected);
        ctx.On<object?>("b", () =>
        {
            laterRan = true;
            return ValueTask.FromResult<object?>("late");
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.BailAsync("b").AsTask());

        Assert.Same(expected, failure);
        Assert.False(laterRan);
        Assert.Equal(0, routedErrors);
    }

    [Fact]
    public async Task Waterfall_nests_listeners_around_the_terminal()
    {
        var ctx = new Context();
        var order = new List<string>();
        ctx.OnWaterfall<int, int>("wf", async (value, next) =>
        {
            order.Add($"outer-before:{value}");
            var result = await next();
            order.Add("outer-after");
            return result + 1;
        });
        ctx.OnWaterfall<int, int>("wf", async (value, next) =>
        {
            order.Add($"inner-before:{value}");
            await Task.Yield();
            var result = await next();
            order.Add("inner-after");
            return result * 10;
        });

        var result = await ctx.Events.WaterfallAsync(
            "wf",
            () =>
            {
                order.Add("terminal");
                return ValueTask.FromResult(4);
            },
            3);

        Assert.Equal(41, result);
        Assert.Equal(
            ["outer-before:3", "inner-before:3", "terminal", "inner-after", "outer-after"],
            order);
    }

    [Fact]
    public async Task Waterfall_second_next_call_fails_and_terminal_runs_once()
    {
        // #1077 红绿：旧实现共享 Interlocked 索引，第二次 next() 越过链尾再跑一次 terminal。
        var ctx = new Context();
        var terminalRuns = 0;
        Exception? secondCall = null;
        ctx.OnWaterfall<int>("wf", async next =>
        {
            var first = await next();
            try
            {
                await next();
            }
            catch (InvalidOperationException ex)
            {
                secondCall = ex;
            }

            return first;
        });

        var result = await ctx.Events.WaterfallAsync("wf", () =>
        {
            terminalRuns++;
            return ValueTask.FromResult(7);
        });

        Assert.Equal(7, result);
        Assert.Equal(1, terminalRuns);
        Assert.NotNull(secondCall);
    }

    [Fact]
    public async Task Waterfall_second_next_call_never_skips_the_downstream_listener()
    {
        var ctx = new Context();
        var inner = 0;
        var terminalRuns = 0;
        ctx.OnWaterfall<int>("wf", async next =>
        {
            var first = await next();
            await Assert.ThrowsAsync<InvalidOperationException>(() => next().AsTask());
            return first;
        });
        ctx.OnWaterfall<int>("wf", async next =>
        {
            inner++;
            return await next() + 100;
        });

        var result = await ctx.Events.WaterfallAsync("wf", () =>
        {
            terminalRuns++;
            return ValueTask.FromResult(1);
        });

        Assert.Equal(101, result);
        Assert.Equal(1, inner);
        Assert.Equal(1, terminalRuns);
    }

    [Fact]
    public async Task Concurrent_double_next_runs_terminal_exactly_once()
    {
        var ctx = new Context();
        var terminalRuns = 0;
        var failures = 0;
        ctx.OnWaterfall<int>("wf", async next =>
        {
            var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                try
                {
                    return await next();
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Increment(ref failures);
                    return -1;
                }
            }));
            var results = await Task.WhenAll(calls);
            return results.Max();
        });

        var result = await ctx.Events.WaterfallAsync("wf", () =>
        {
            Interlocked.Increment(ref terminalRuns);
            return ValueTask.FromResult(3);
        });

        Assert.Equal(3, result);
        Assert.Equal(1, Volatile.Read(ref terminalRuns));
        Assert.Equal(7, Volatile.Read(ref failures));
    }

    [Fact]
    public async Task Waterfall_listener_can_short_circuit_the_chain()
    {
        var ctx = new Context();
        var innerRan = false;
        var terminalRan = false;
        ctx.OnWaterfall<int, int>("wf", (value, _) => ValueTask.FromResult(value + 1));
        ctx.OnWaterfall<int, int>("wf", async (_, next) =>
        {
            innerRan = true;
            return await next();
        });

        var result = await ctx.Events.WaterfallAsync(
            "wf",
            () =>
            {
                terminalRan = true;
                return ValueTask.FromResult(0);
            },
            6);

        Assert.Equal(7, result);
        Assert.False(innerRan);
        Assert.False(terminalRan);
    }

    [Fact]
    public async Task Waterfall_prepend_listener_becomes_the_outermost_wrapper()
    {
        var ctx = new Context();
        var order = new List<string>();
        ctx.OnWaterfall<int>("wf", async next =>
        {
            order.Add("registered-before");
            var result = await next();
            order.Add("registered-after");
            return result;
        });
        ctx.OnWaterfall<int>("wf", async next =>
        {
            order.Add("prepended-before");
            var result = await next();
            order.Add("prepended-after");
            return result;
        }, prepend: true);

        var result = await ctx.Events.WaterfallAsync("wf", () => ValueTask.FromResult(5));

        Assert.Equal(5, result);
        Assert.Equal(
            ["prepended-before", "registered-before", "registered-after", "prepended-after"],
            order);
    }

    [Fact]
    public async Task Waterfall_passes_multiple_arguments_to_each_listener()
    {
        var ctx = new Context();
        ctx.OnWaterfall<int, string, string>("wf", async (count, label, next) =>
            $"{label}:{count}:{await next()}");

        var result = await ctx.Events.WaterfallAsync(
            "wf",
            () => ValueTask.FromResult("terminal"),
            2,
            "items");

        Assert.Equal("items:2:terminal", result);
    }

    [Fact]
    public async Task Waterfall_outer_listener_can_recover_from_inner_failure()
    {
        var ctx = new Context();
        var errors = 0;
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => errors++);
        ctx.OnWaterfall<int>("wf", async next =>
        {
            try
            {
                return await next();
            }
            catch (InvalidOperationException)
            {
                return 42;
            }
        });
        ctx.OnWaterfall<int>(
            "wf",
            _ => ValueTask.FromException<int>(new InvalidOperationException("bad")));

        var result = await ctx.Events.WaterfallAsync("wf", () => ValueTask.FromResult(0));

        Assert.Equal(42, result);
        Assert.Equal(0, errors);
    }

    [Fact]
    public async Task Waterfall_unhandled_failure_propagates_without_error_routing()
    {
        var ctx = new Context();
        var error = new InvalidOperationException("bad");
        var captured = new List<(Exception Error, string Source)>();
        ctx.On<Exception, string>(LifecycleEvents.Error, (ex, source) => captured.Add((ex, source)));
        ctx.OnWaterfall<int>("wf", async next => await next());
        ctx.OnWaterfall<int>("wf", _ => ValueTask.FromException<int>(error));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.Events.WaterfallAsync("wf", () => ValueTask.FromResult(0)).AsTask());

        Assert.Same(error, thrown);
        Assert.Empty(captured);
    }

    [Fact]
    public async Task Waterfall_once_listener_is_removed_before_invocation()
    {
        var ctx = new Context();
        var calls = 0;
        var remainedRegisteredDuringCall = true;
        ctx.Once(
            "wf",
            (object?[] _) =>
            {
                calls++;
                remainedRegisteredDuringCall = ctx.Events.HasListeners("wf");
                return ValueTask.FromResult<object?>(7);
            });

        var first = await ctx.Events.WaterfallAsync("wf", () => ValueTask.FromResult(1));
        var second = await ctx.Events.WaterfallAsync("wf", () => ValueTask.FromResult(2));

        Assert.Equal(7, first);
        Assert.Equal(2, second);
        Assert.Equal(1, calls);
        Assert.False(remainedRegisteredDuringCall);
    }

    [Fact]
    public async Task Emit_failure_propagates_without_error_routing_and_stops_later_listeners()
    {
        var ctx = new Context();
        var expected = new InvalidOperationException("bad");
        var routedErrors = 0;
        var laterRan = false;
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => routedErrors++);
        ctx.On("boom", async () =>
        {
            await Task.Yield();
            throw expected;
        });
        ctx.On("boom", () => laterRan = true);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.EmitAsync("boom").AsTask());

        Assert.Same(expected, failure);
        Assert.False(laterRan);
        Assert.Equal(0, routedErrors);
    }

    [Fact]
    public async Task Listener_exceptions_propagate_without_error_listeners()
    {
        var ctx = new Context();
        ctx.On("boom", () => throw new InvalidOperationException("bad"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.EmitAsync("boom").AsTask());
    }
    private sealed class RecordingTracer : IEventTracer
    {
        public List<EventDispatchTrace> Traces { get; } = [];
        public bool Throw { get; set; }
        public void OnDispatch(in EventDispatchTrace trace)
        {
            if (Throw) throw new InvalidOperationException("tracer failure");
            Traces.Add(trace);
        }
    }

    private sealed class ListeningPlugin : Plugin
    {
        public static IDisposable? Registration;

        protected override void Apply(Context context)
            => Registration = context.On("plugin-event", () => { });
    }

    [Fact]
    public async Task SnapshotListeners_reports_events_owner_fibers_and_filters()
    {
        var ctx = new Context();
        await using var __ = ctx;
        ctx.On("root-event", () => { });
        var child = ctx.Fork();
        child.On("child-event", () => { });
        child.On("filtered", () => { }, filter: DispatchFilter.From((target, owner) => true));
        // owner fiber 只有挂载的插件 fiber 才稳定携带（裸 Fork 的 scope 未必有 FiberId）。
        var plugin = await ctx.Plugin(new ListeningPlugin()).AwaitSettledAsync();

        var snapshot = ctx.Events.SnapshotListeners();

        var rootRow = Assert.Single(snapshot, row => row.Event == "root-event");
        Assert.True(rootRow.Scoped);
        Assert.False(rootRow.Filtered);
        var childRow = Assert.Single(snapshot, row => row.Event == "child-event");
        Assert.True(childRow.Scoped);
        var pluginRow = Assert.Single(snapshot, row => row.Event == "plugin-event");
        Assert.False(string.IsNullOrEmpty(pluginRow.OwnerFiberId));
        Assert.True(Assert.Single(snapshot, row => row.Event == "filtered").Filtered);
        ListeningPlugin.Registration?.Dispose();
    }

    [Fact]
    public async Task Tracer_records_all_five_dispatch_modes_without_changing_semantics()
    {
        var ctx = new Context();
        ctx.On("e", () => ValueTask.FromResult<object?>("hit"));
        ctx.On("e", () => throw new InvalidOperationException("listener fault"));
        var tracer = new RecordingTracer();
        ctx.Events.Tracer = tracer;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.EmitAsync("e").AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => ctx.ParallelAsync("e").AsTask());
        await ctx.SerialAsync("e");
        await ctx.BailAsync("e");
        await ctx.WaterfallAsync<object?>("e", () => ValueTask.FromResult<object?>(null));

        // 第二个监听器抛出：emit 的追踪记录失败消息，异常仍原样传播。
        Assert.Contains(tracer.Traces, trace => trace.Mode == "emit" && trace.Fault == "listener fault");
        Assert.Contains(tracer.Traces, trace => trace.Mode == "parallel");
        Assert.Contains(tracer.Traces, trace => trace.Mode == "serial");
        Assert.Contains(tracer.Traces, trace => trace.Mode == "bail");
        Assert.Contains(tracer.Traces, trace => trace.Mode == "waterfall" && trace.Fault is null);
        Assert.All(tracer.Traces, trace => Assert.Equal("e", trace.Event));
        Assert.All(tracer.Traces, trace => Assert.True(trace.ElapsedMicroseconds >= 0));
        Assert.All(tracer.Traces, trace => Assert.InRange(trace.ListenerIndex, 0, 1));
    }

    [Fact]
    public async Task Tracer_failures_never_change_dispatch_results()
    {
        var ctx = new Context();
        var traced = 0;
        ctx.On("serial", () => ValueTask.FromResult<object?>("first"));
        ctx.On("serial", () => ValueTask.FromResult<object?>(null));
        var tracer = new RecordingTracer { Throw = true };
        ctx.Events.Tracer = tracer;

        // tracer 每次回调都抛：serial 的 bail 值与 waterfall 的结果都不受影响。
        Assert.Equal("first", await ctx.SerialAsync("serial"));
        Assert.Equal(5, await ctx.WaterfallAsync("wf", () => ValueTask.FromResult(5)));
        ctx.Events.Tracer = null;
        Assert.Empty(tracer.Traces);
        _ = traced;
    }

    [Fact]
    public async Task Disabled_tracer_costs_far_less_than_the_traced_path()
    {
        var ctx = new Context();
        ctx.On("alloc", () => { });
        for (var warm = 0; warm < 100; warm++) _ = ctx.EmitAsync("alloc");

        // 相对基线验收：关闭时的派发开销必须显著低于开启（tracer 的状态机与记录体），
        // 未启用的检查本身只是一次 volatile 读 + 分支。
        var tracer = new RecordingTracer();
        ctx.Events.Tracer = tracer;
        var enabledStart = System.GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 1000; index++) _ = ctx.EmitAsync("alloc");
        var enabledBytes = System.GC.GetAllocatedBytesForCurrentThread() - enabledStart;

        ctx.Events.Tracer = null;
        var disabledStart = System.GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 1000; index++) _ = ctx.EmitAsync("alloc");
        var disabledBytes = System.GC.GetAllocatedBytesForCurrentThread() - disabledStart;

        // 开启路径必须付出结构性的额外分配（每调用一个异步状态机 + 追踪记录，观察
        // 下限约 100B/调用）；关闭路径只付派发自身的基线。用远低于结构下限的每调用
        // 地板（20B）断言差值，避免绝对分配量随 runtime/GC/tiering 波动的 flake。
        Assert.True(enabledBytes - disabledBytes > 20_000,
            $"tracer-on path must allocate structurally more: enabled {enabledBytes} vs disabled {disabledBytes} for 1000 dispatches");
        Assert.True(enabledBytes > disabledBytes,
            $"disabled path must not be more expensive: {disabledBytes} vs {enabledBytes}");
    }
}
