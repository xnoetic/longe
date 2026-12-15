using Cordis;
using Xunit;

namespace Longe.Host.Tests;

// S-5, A-33 item 4. The same input as the "cross-end input per dispatch mode" pair in
// runtime/cordis/web/scripts/behavior.test.mjs: in registration order, listener A throws, the
// second records, listener B throws. The legacy .NET contract is kept: EmitAsync awaits in order
// and stops at the first failure. Pinned DSH emit delivers to all and aggregates at the end, so it
// has no exact .NET counterpart. These cases record each mode instead of claiming parity.
public sealed class CrossEndEventTests
{
    private sealed record Outcome(string[] Seen, string? Failure, string[] Inner, string[] Routed);

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static async Task<Outcome> RunAsync(string mode, bool asynchronous = false)
    {
        await using var root = new Context();
        var name = "custom/cross-end-" + mode;
        var seen = new List<string>();
        var routed = new List<string>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedReports = asynchronous ? 1 : 2;
        root.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            Assert.Equal(name, source);
            lock (routed)
            {
                routed.Add(error.Message);
                if (routed.Count == expectedReports) reported.TrySetResult();
            }
        });
        if (asynchronous)
        {
            root.On(name, (Func<ValueTask>)(async () =>
            {
                lock (seen) seen.Add("A");
                await Task.Yield();
                throw new InvalidOperationException("A");
            }));
            root.On(name, () => { lock (seen) seen.Add("second"); });
            root.On(name, () => { lock (seen) seen.Add("third"); });
        }
        else
        {
            root.On(name, (Action)(() => { lock (seen) seen.Add("A"); throw new InvalidOperationException("A"); }));
            root.On(name, () => { lock (seen) seen.Add("second"); });
            root.On(name, (Action)(() => { lock (seen) seen.Add("B"); throw new InvalidOperationException("B"); }));
        }

        Exception? failure = null;
        try
        {
            switch (mode)
            {
                case "emit": await root.EmitAsync(name); break;
                case "parallel": await root.Events.ParallelAsync(name); break;
                case "serial": await root.Events.SerialAsync(name); break;
                case "bail": await root.BailAsync(name); break;
                case "contained":
                    root.Events.EmitContained(name);
                    await reported.Task.WaitAsync(Wait);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }
        catch (Exception error) { failure = error; }

        var inner = failure is AggregateException aggregate ?
            aggregate.InnerExceptions.Select(e => e.Message).ToArray() : [];
        string[] observed, reports;
        lock (seen) observed = [.. seen];
        lock (routed) reports = [.. routed];
        return new Outcome(observed, failure == null ? null : failure.GetType().Name + ":" + failure.Message,
            inner, reports);
    }

    [Fact]
    public async Task EmitAsync_stops_at_the_first_failure_and_rethrows_it_unwrapped()
    {
        // DSH ctx.emit on the same input: seen A, second, B, then AggregateError [A, B].
        var outcome = await RunAsync("emit");
        Assert.Equal(["A"], outcome.Seen);
        Assert.Equal("InvalidOperationException:A", outcome.Failure);
        Assert.Empty(outcome.Inner);
        Assert.Empty(outcome.Routed);
    }

    [Fact]
    public async Task Serial_and_bail_match_DSH_serial_and_bail_on_the_same_input()
    {
        foreach (var mode in new[] { "serial", "bail" })
        {
            var outcome = await RunAsync(mode);
            Assert.Equal(["A"], outcome.Seen);
            Assert.Equal("InvalidOperationException:A", outcome.Failure);
            Assert.Empty(outcome.Routed);
        }
    }

    [Fact]
    public async Task Parallel_delivers_to_all_and_aggregates_with_the_DSH_message()
    {
        var outcome = await RunAsync("parallel");
        Assert.Equal(["A", "B", "second"], outcome.Seen.Order(StringComparer.Ordinal));
        Assert.Equal(
            "AggregateException:one or more listeners of event \"custom/cross-end-parallel\" failed (A) (B)",
            outcome.Failure);
        Assert.Equal(["A", "B"], outcome.Inner);
        Assert.Empty(outcome.Routed);
    }

    [Fact]
    public async Task Contained_delivers_to_all_never_throws_and_routes_each_failure()
    {
        // DSH ctx.emit also delivers to all, but throws one AggregateError to its caller.
        var outcome = await RunAsync("contained");
        Assert.Equal(["A", "second", "B"], outcome.Seen);
        Assert.Null(outcome.Failure);
        Assert.Equal(["A", "B"], outcome.Routed);
    }

    [Fact]
    public async Task An_asynchronous_failure_stops_EmitAsync_but_only_reaches_the_error_sink_when_contained()
    {
        // DSH ctx.emit does not await: a rejected listener is logged and later listeners still run.
        var awaited = await RunAsync("emit", asynchronous: true);
        Assert.Equal(["A"], awaited.Seen);
        Assert.Equal("InvalidOperationException:A", awaited.Failure);
        Assert.Empty(awaited.Routed);

        var contained = await RunAsync("contained", asynchronous: true);
        Assert.Equal(["A", "second", "third"], contained.Seen);
        Assert.Null(contained.Failure);
        Assert.Equal(["A"], contained.Routed);
    }
}
