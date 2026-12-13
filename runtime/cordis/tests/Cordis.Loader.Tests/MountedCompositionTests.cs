using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Cordis;
using YamlDotNet.Serialization;

namespace Cordis.Loader.Tests;

public class MountedCompositionTests
{
    private sealed record ValueOptions
    {
        [Required(AllowEmptyStrings = false)]
        public string Value { get; init; } = "";

        public bool Fail { get; init; }
    }

    private sealed record IntOptions
    {
        public int Value { get; init; }
    }

    private sealed class WriteOnlyOptions
    {
        private string _effective = "";

        public string Value
        {
            set => _effective = value;
        }

        [YamlIgnore]
        public string Effective => _effective;
    }

    private class BaseEqualityOptions
    {
        public override bool Equals(object? obj) => obj is BaseEqualityOptions;

        public override int GetHashCode() => 0;
    }

    private sealed class InheritedEqualityOptions : BaseEqualityOptions
    {
        public string Value { get; init; } = "";
    }

    private interface IValue
    {
        string Text { get; }
    }

    private sealed record ValueService(string Text) : IValue;

    [Fact]
    public async Task HandlesById_maps_stable_row_ids_to_their_fibers()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - {id: first, name: plain}
              - {id: second, name: plain}
              - {id: off, name: plain, disabled: true}
            """);

        Assert.Equal(["first", "second"], mounted.HandlesById.Keys);
        Assert.Same(mounted[0], mounted.HandlesById["first"]);
        Assert.Same(mounted[1], mounted.HandlesById["second"]);
        Assert.Equal(mounted[0].FiberId, mounted.HandlesById["first"].FiberId);
    }

    [Fact]
    public async Task Replace_preserves_unchanged_handles_and_replaces_changed_rows()
    {
        await using var context = new Context();
        var plainMounts = 0;
        var plainDisposals = 0;
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(pluginContext =>
        {
            plainMounts++;
            pluginContext.Effect(() => plainDisposals++);
        }));
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - {id: plain-main, name: plain}
              - {id: value-main, name: value, config: {value: old}}
            """);
        var oldPlain = mounted[0];
        var oldValue = mounted[1];

        var candidate = loader.Render("""
            plugins:
              - {id: plain-main, name: plain}
              - {id: value-main, name: value, config: {value: new}}
              - {id: spare, name: plain, disabled: true}
            """);
        await mounted.ReplaceAsync(candidate);

        Assert.Equal(3, mounted.Rows.Count);
        Assert.Equal(2, mounted.Count);
        Assert.Same(oldPlain, mounted[0]);
        Assert.NotSame(oldValue, mounted[1]);
        Assert.True(oldValue.IsDisposed);
        Assert.Equal("new", context.Require<IValue>().Text);
        Assert.Equal(1, plainMounts);
        Assert.Equal(0, plainDisposals);
    }

    [Fact]
    public async Task Replace_unmounts_changed_and_removed_rows_in_reverse_old_order()
    {
        await using var context = new Context();
        var disposals = new List<string>();
        var catalog = new PluginCatalog();
        foreach (var id in new[] { "a", "b", "c" })
        {
            catalog.Register(id, () => Plugin.From(pluginContext =>
                pluginContext.Effect(() => disposals.Add(id))));
        }

        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - {id: a, name: a}
              - {id: b, name: b}
              - {id: c, name: c}
            """);

        await mounted.ReplaceAsync(loader.Render("plugins: []"));

        Assert.Equal(["c", "b", "a"], disposals);
        Assert.Empty(mounted);
        Assert.Empty(mounted.Rows);
    }

    [Fact]
    public async Task Failed_candidate_cleans_effects_and_restores_last_good_service()
    {
        await using var context = new Context();
        var activeEffects = 0;
        var applied = new ConcurrentQueue<string>();
        var disposed = new ConcurrentQueue<string>();
        var loader = CreateValueLoader(
            onApply: value =>
            {
                applied.Enqueue(value);
                Interlocked.Increment(ref activeEffects);
            },
            onDispose: value =>
            {
                disposed.Enqueue(value);
                Interlocked.Decrement(ref activeEffects);
            });
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var previous = mounted.Composition;
        var previousHandle = mounted[0];

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render("""
                plugins:
                  - {id: value-main, name: value, config: {value: candidate, fail: true}}
                """)).AsTask());

        Assert.Contains("previous composition was restored", failure.Message);
        Assert.Same(previous, mounted.Composition);
        Assert.NotSame(previousHandle, mounted[0]);
        Assert.True(previousHandle.IsDisposed);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal(1, Volatile.Read(ref activeEffects));
        Assert.Contains("candidate", disposed);
        Assert.Equal(["old", "candidate", "old"], applied);
    }

    [Fact]
    public async Task Later_candidate_failure_removes_published_provider_before_restoring_old_one()
    {
        await using var context = new Context();
        var observations = new ConcurrentQueue<string>();
        var dependentDisposals = 0;
        var external = context.Plugin(
            Plugin.From(pluginContext =>
            {
                observations.Enqueue(pluginContext.Require<IValue>().Text);
                pluginContext.Effect(() => Interlocked.Increment(ref dependentDisposals));
            }, typeof(IValue)));
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("later row failed")));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        await external.AwaitSettledAsync();

        await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render("""
                plugins:
                  - {id: value-main, name: value, config: {value: candidate}}
                  - {id: failing-main, name: failing}
                """)).AsTask());
        await external.AwaitSettledAsync();
        await external.AwaitSettledAsync();

        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Contains("candidate", observations);
        Assert.Equal("old", observations.Last());
        Assert.True(Volatile.Read(ref dependentDisposals) >= 2);
    }

    [Fact]
    public async Task Sibling_failure_cancels_a_blocked_candidate_before_rollback()
    {
        await using var context = new Context();
        var blockedStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        catalog.Register("blocked", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                blockedStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, pluginContext.Scope.Cancellation);
                }
                catch (OperationCanceledException)
                {
                    blockedCancelled.SetResult();
                    throw;
                }
            })));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("sibling failed")));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");

        var replace = mounted.ReplaceAsync(loader.Render("""
            plugins:
              - {id: value-main, name: value, config: {value: candidate}}
              - {id: blocked-main, name: blocked}
              - {id: failing-main, name: failing}
            """)).AsTask();
        await blockedStarted.Task;
        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => replace.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("previous composition was restored", failure.Message);
        await blockedCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("old", context.Require<IValue>().Text);

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: value-main, name: value, config: {value: recovered}}]"));
        Assert.Equal("recovered", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Initial_mount_reports_all_synchronously_failed_rows()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("failure-a", () => Plugin.From(_ =>
            throw new InvalidOperationException("failure-a")));
        catalog.Register("failure-b", () => Plugin.From(_ =>
            throw new InvalidOperationException("failure-b")));
        var loader = new CompositionLoader(catalog);

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => loader.LoadAsync(context, """
                plugins:
                  - {id: failure-a, name: failure-a}
                  - {id: failure-b, name: failure-b}
                """).AsTask());

        var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Equal(2, aggregate.Flatten().InnerExceptions.Count);
    }

    [Fact]
    public async Task Candidate_factory_failure_leaves_old_handles_untouched()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options =>
        {
            if (options.Value == "factory-failure")
            {
                throw new InvalidOperationException("factory failed");
            }

            return Plugin.From(pluginContext =>
                pluginContext.Provide<IValue>(new ValueService(options.Value)));
        });
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var previousHandle = mounted[0];

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render("""
                plugins:
                  - {id: value-main, name: value, config: {value: factory-failure}}
                """)).AsTask());

        Assert.Contains("prepare replacement", failure.Message);
        Assert.Same(previousHandle, mounted[0]);
        Assert.False(previousHandle.IsDisposed);
        Assert.Equal("old", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Candidate_from_another_catalog_is_rejected_before_unmount()
    {
        await using var context = new Context();
        var firstCatalog = new PluginCatalog();
        firstCatalog.Register("value", () => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService("first"))));
        var secondCatalog = new PluginCatalog();
        secondCatalog.Register("value", () => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService("second"))));
        var firstLoader = new CompositionLoader(firstCatalog);
        var secondLoader = new CompositionLoader(secondCatalog);
        const string yaml = "plugins: [{id: value-main, name: value}]";
        var mounted = await firstLoader.LoadAsync(context, yaml);
        var original = mounted[0];

        await Assert.ThrowsAsync<ArgumentException>(
            () => mounted.ReplaceAsync(secondLoader.Render(yaml)).AsTask());

        Assert.Same(original, mounted[0]);
        Assert.Equal("first", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Replacing_a_catalog_registration_replaces_an_unchanged_row()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("value", () => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService("first"))));
        var loader = new CompositionLoader(catalog);
        const string yaml = "plugins: [{id: value-main, name: value}]";
        var mounted = await loader.LoadAsync(context, yaml);
        var original = mounted[0];

        catalog.Register("value", () => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService("second"))));
        await mounted.ReplaceAsync(loader.Render(yaml));

        Assert.NotSame(original, mounted[0]);
        Assert.True(original.IsDisposed);
        Assert.Equal("second", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Replace_recovers_from_a_handle_disposed_before_the_transaction()
    {
        await using var context = new Context();
        var loader = CreateValueLoader();
        const string yaml =
            "plugins: [{id: value-main, name: value, config: {value: stable}}]";
        var mounted = await loader.LoadAsync(context, yaml);
        var disposed = mounted[0];
        await disposed.DisposeAsync();

        await mounted.ReplaceAsync(loader.Render(yaml));

        Assert.NotSame(disposed, mounted[0]);
        Assert.False(mounted[0].IsDisposed);
        Assert.Equal("stable", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Reordering_config_mapping_keys_does_not_replace_the_handle()
    {
        await using var context = new Context();
        var loader = CreateValueLoader();
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: value-main
                name: value
                config: {value: stable, fail: false}
            """);
        var original = mounted[0];

        await mounted.ReplaceAsync(loader.Render("""
            plugins:
              - id: value-main
                name: value
                config: {fail: false, value: stable}
            """));

        Assert.Same(original, mounted[0]);
    }

    [Fact]
    public async Task Scalar_presentation_changes_do_not_replace_the_handle()
    {
        await using var context = new Context();
        var loader = CreateValueLoader();
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: value-main
                name: value
                config:
                  value: &first stable
                  fail: false
            """);
        var original = mounted[0];

        await mounted.ReplaceAsync(loader.Render("""
            plugins:
              - id: value-main
                name: value
                config:
                  fail: !!bool "false"
                  value: &second !!str "stable"
            """));

        Assert.Same(original, mounted[0]);
        Assert.DoesNotContain("&first", mounted.Composition.Yaml);
        Assert.DoesNotContain("&second", mounted.Composition.Yaml);
    }

    [Fact]
    public async Task Equal_bound_scalar_values_retain_the_handle()
    {
        await using var context = new Context();
        var values = new List<int>();
        var catalog = new PluginCatalog();
        catalog.Register<IntOptions>("int", options =>
        {
            values.Add(options.Value);
            return Plugin.From(_ => { });
        });
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: int-main, name: int, config: {value: !!str 12}}]");
        var original = mounted[0];

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: int-main, name: int, config: {value: 12}}]"));

        Assert.Same(original, mounted[0]);
        Assert.Equal([12], values);
    }

    [Fact]
    public async Task Distinct_bound_octal_values_replace_the_handle()
    {
        await using var context = new Context();
        var values = new List<int>();
        var catalog = new PluginCatalog();
        catalog.Register<IntOptions>("int", options =>
        {
            values.Add(options.Value);
            return Plugin.From(_ => { });
        });
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: int-main, name: int, config: {value: !!str 012}}]");
        var original = mounted[0];
        Assert.Contains("!!str 012", mounted.Rows[0].ConfigYaml);

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: int-main, name: int, config: {value: 012}}]"));

        Assert.NotSame(original, mounted[0]);
        Assert.Equal([12, 10], values);
    }

    [Fact]
    public async Task Changed_non_round_trippable_config_replaces_the_handle()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<WriteOnlyOptions>("write-only", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Effective))));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: write-only, config: {value: first}}]");
        var original = mounted[0];

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: main, name: write-only, config: {value: second}}]"));

        Assert.NotSame(original, mounted[0]);
        Assert.True(original.IsDisposed);
        Assert.Equal("second", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Inherited_equality_does_not_hide_changed_derived_config()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<InheritedEqualityOptions>("derived", options => Plugin.From(pluginContext =>
            pluginContext.Provide<IValue>(new ValueService(options.Value))));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: derived, config: {value: first}}]");
        var original = mounted[0];

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: main, name: derived, config: {value: second}}]"));

        Assert.NotSame(original, mounted[0]);
        Assert.True(original.IsDisposed);
        Assert.Equal("second", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Rollback_failure_is_aggregated_and_only_disposal_remains_available()
    {
        await using var context = new Context();
        var failOldRestore = false;
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            if (options.Fail || (options.Value == "old" && failOldRestore))
            {
                throw new InvalidOperationException($"failed {options.Value}");
            }

            pluginContext.Provide<IValue>(new ValueService(options.Value));
        }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var candidate = loader.Render("""
            plugins:
              - {id: value-main, name: value, config: {value: candidate, fail: true}}
            """);
        failOldRestore = true;

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(candidate).AsTask());

        Assert.Contains("and to restore", failure.Message);
        Assert.IsType<AggregateException>(failure.InnerException);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mounted.ReplaceAsync(candidate).AsTask());
        await mounted.DisposeAsync();
    }

    [Fact]
    public async Task Initial_mount_retries_apply_cleanup_residue_without_replaying_successes()
    {
        await using var context = new Context();
        var successfulCleanupRuns = 0;
        var retryableCleanupRuns = 0;
        var catalog = new PluginCatalog();
        catalog.Register("failing", () => Plugin.From(pluginContext =>
        {
            pluginContext.Effect(() => successfulCleanupRuns++);
            pluginContext.Effect(() =>
            {
                if (Interlocked.Increment(ref retryableCleanupRuns) == 1)
                {
                    throw new InvalidOperationException("initial retryable cleanup");
                }
            });
            throw new InvalidOperationException("initial apply failed");
        }));
        var loader = new CompositionLoader(catalog);

        var failure = await Assert.ThrowsAsync<CompositionException>(() => loader.LoadAsync(
            context,
            "plugins: [{id: failing, name: failing}]").AsTask());

        Assert.Contains("initial apply failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(2, retryableCleanupRuns);
        Assert.Empty(context.Registry.SnapshotRuntime().Fibers);
    }

    [Fact]
    public async Task Permanent_initial_mount_cleanup_residue_is_retried_by_parent_final_cleanup()
    {
        var context = new Context();
        var successfulCleanupRuns = 0;
        var failedCleanupRuns = 0;
        var catalog = new PluginCatalog();
        catalog.Register("failing", () => Plugin.From(pluginContext =>
        {
            pluginContext.Effect(() => successfulCleanupRuns++);
            pluginContext.Effect(() =>
            {
                failedCleanupRuns++;
                throw new InvalidOperationException("permanent initial cleanup");
            });
            throw new InvalidOperationException("initial apply failed");
        }));
        var loader = new CompositionLoader(catalog);

        var mountFailure = await Assert.ThrowsAsync<CompositionException>(() => loader.LoadAsync(
            context,
            "plugins: [{id: failing, name: failing}]").AsTask());

        Assert.Contains("permanent initial cleanup", mountFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(2, failedCleanupRuns);
        Assert.Single(
            context.Registry.SnapshotRuntime().Fibers,
            fiber => fiber.Bucket == FiberBucket.Retiring && fiber.Phase == FiberPhase.Disposed);

        var finalFailure = await Assert.ThrowsAsync<AggregateException>(
            () => context.DisposeAsync().AsTask());
        Assert.Contains("permanent initial cleanup", finalFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(3, failedCleanupRuns);
    }

    [Fact]
    public async Task Candidate_cleanup_failure_restores_old_rows_but_allows_only_disposal()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            pluginContext.Provide<IValue>(new ValueService(options.Value));
            if (options.Value == "candidate")
            {
                pluginContext.Effect((Action)(() =>
                    throw new InvalidOperationException("candidate cleanup failed")));
            }
        }));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("later row failed")));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var candidate = loader.Render("""
            plugins:
              - {id: value-main, name: value, config: {value: candidate}}
              - {id: failing-main, name: failing}
            """);

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(candidate).AsTask());

        Assert.Contains("only disposal is available", failure.Message);
        Assert.Equal("old", context.Require<IValue>().Text);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mounted.ReplaceAsync(candidate).AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => mounted.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Candidate_apply_and_cleanup_failure_faults_the_composition_after_rollback()
    {
        var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            pluginContext.Provide<IValue>(new ValueService(options.Value));
            if (options.Value == "candidate")
            {
                pluginContext.Effect((Action)(() =>
                    throw new InvalidOperationException("candidate cleanup failed")));
                throw new InvalidOperationException("candidate apply failed");
            }
        }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var candidate = loader.Render(
            "plugins: [{id: value-main, name: value, config: {value: candidate}}]");

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(candidate).AsTask());

        var transactionFailure = Assert.IsType<AggregateException>(failure.InnerException).Flatten();
        var applyFailure = Assert.Single(transactionFailure.InnerExceptions.OfType<PluginApplyException>());
        Assert.True(applyFailure.CleanupFailed);
        Assert.Contains("candidate apply failed", applyFailure.InnerException!.ToString());
        Assert.Contains("candidate cleanup failed", applyFailure.InnerException.ToString());
        Assert.Contains("only disposal is available", failure.Message);
        Assert.Equal("old", context.Require<IValue>().Text);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mounted.ReplaceAsync(candidate).AsTask());
        var disposalFailure = await Assert.ThrowsAsync<AggregateException>(
            () => mounted.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup failed", disposalFailure.ToString(), StringComparison.Ordinal);
        _ = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Old_row_cleanup_failure_faults_the_composition_after_rollback()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("failing-cleanup", () => Plugin.From(pluginContext =>
            pluginContext.Effect((Action)(() =>
                throw new InvalidOperationException("old cleanup failed")))));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: old, name: failing-cleanup}]");
        var empty = loader.Render("plugins: []");

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(empty).AsTask());

        Assert.Contains("only disposal is available", failure.Message);
        Assert.Single(mounted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mounted.ReplaceAsync(empty).AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => mounted.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Reentrant_replace_from_apply_fails_without_blocking_rollback()
    {
        await using var context = new Context();
        MountedComposition? mounted = null;
        RenderedComposition? nested = null;
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        catalog.Register("reentrant", () => Plugin.From(
            (Func<Context, ValueTask>)(async _ => await mounted!.ReplaceAsync(nested!))));
        var loader = new CompositionLoader(catalog);
        const string originalYaml = "plugins: [{id: main, name: plain}]";
        mounted = await loader.LoadAsync(context, originalYaml);
        nested = loader.Render(originalYaml);

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render(
                "plugins: [{id: main, name: reentrant}]")).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.IsType<PluginApplyException>(failure.InnerException);
        Assert.Equal("plain", mounted.Rows[0].Name);
    }

    [Fact]
    public async Task Reentrant_dispose_from_cleanup_is_requested_without_deadlock()
    {
        await using var context = new Context();
        MountedComposition? mounted = null;
        var catalog = new PluginCatalog();
        catalog.Register("self-disposing", () => Plugin.From(pluginContext =>
            pluginContext.Effect(async () => await mounted!.DisposeAsync())));
        var loader = new CompositionLoader(catalog);
        mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: self-disposing}]");

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => mounted.ReplaceAsync(loader.Render("plugins: []")).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5)));
        await mounted.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(mounted);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => mounted.ReplaceAsync(loader.Render("plugins: []")).AsTask());
    }

    [Fact]
    public async Task Concurrent_replacements_are_serialized_in_call_order()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                if (options.Value == "slow")
                {
                    slowStarted.SetResult();
                    await releaseSlow.Task;
                }

                pluginContext.Provide<IValue>(new ValueService(options.Value));
            })));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value-main, name: value, config: {value: old}}]");
        var slow = loader.Render(
            "plugins: [{id: value-main, name: value, config: {value: slow}}]");
        var fast = loader.Render(
            "plugins: [{id: value-main, name: value, config: {value: fast}}]");

        var first = mounted.ReplaceAsync(slow).AsTask();
        await slowStarted.Task;
        var second = mounted.ReplaceAsync(fast).AsTask();
        Assert.False(second.IsCompleted);

        releaseSlow.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal("fast", context.Require<IValue>().Text);
        Assert.Same(fast, mounted.Composition);
    }

    [Fact]
    public async Task Parent_disposal_waits_for_an_in_flight_replace_and_clears_the_owner()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        catalog.Register("slow", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                using var cancellation = pluginContext.Scope.Cancellation.Register(
                    slowCancelled.SetResult);
                slowStarted.SetResult();
                await releaseSlow.Task;
            })));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: plain}]");

        var replace = mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: main, name: slow}]")).AsTask();
        await slowStarted.Task;
        var parentDisposal = context.DisposeAsync().AsTask();
        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(parentDisposal.IsCompleted);
        releaseSlow.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => replace.WaitAsync(TimeSpan.FromSeconds(5)));
        await parentDisposal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(mounted);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => mounted.ReplaceAsync(loader.Render("plugins: []")).AsTask());
    }

    [Fact]
    public async Task Parent_disposal_does_not_hide_candidate_apply_and_cleanup_failures()
    {
        var context = new Context();
        var applyFailure = new InvalidOperationException("candidate apply failed");
        var cleanupFailure = new InvalidOperationException("candidate cleanup failed");
        var candidateStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCandidate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var parentWalkBlocked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseParentWalk = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        catalog.Register("failing", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                using var cancellation = pluginContext.Scope.Cancellation.Register(
                    candidateCancelled.SetResult);
                pluginContext.Effect((Action)(() => throw cleanupFailure));
                candidateStarted.SetResult();
                await releaseCandidate.Task;
                throw applyFailure;
            })));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: plain}]");

        var replace = mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: main, name: failing}]")).AsTask();
        await candidateStarted.Task;
        var parentWalkBlocker = context.Fork();
        parentWalkBlocker.Effect(async () =>
        {
            parentWalkBlocked.SetResult();
            await releaseParentWalk.Task;
        });
        var parentDisposal = context.DisposeAsync().AsTask();
        await Task.WhenAll(candidateCancelled.Task, parentWalkBlocked.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));
        releaseCandidate.SetResult();

        var replacementFailure = await Record.ExceptionAsync(
            () => replace.WaitAsync(TimeSpan.FromSeconds(5)));
        releaseParentWalk.SetResult();
        var parentFailure = await Record.ExceptionAsync(
            () => parentDisposal.WaitAsync(TimeSpan.FromSeconds(5)));

        var failure = Assert.IsType<CompositionException>(replacementFailure);
        var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Contains(
            aggregate.Flatten().InnerExceptions,
            error => error is PluginApplyException { CleanupFailed: false });
        Assert.Contains(
            aggregate.Flatten().InnerExceptions,
            error => error is ObjectDisposedException);
        Assert.Contains("candidate apply failed", failure.ToString());
        Assert.DoesNotContain("candidate cleanup failed", failure.ToString());
        Assert.NotNull(parentFailure);
        Assert.Contains("candidate cleanup failed", parentFailure.ToString());
        Assert.Empty(mounted);
    }

    [Fact]
    public async Task Failed_rollback_cancels_other_new_rollback_rows_before_returning()
    {
        await using var context = new Context();
        var firstApplications = 0;
        var secondApplications = 0;
        var rollbackStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rollbackCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("first", () => Plugin.From(_ =>
        {
            if (Interlocked.Increment(ref firstApplications) > 1)
            {
                throw new InvalidOperationException("first rollback failed");
            }
        }));
        catalog.Register("second", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                if (Interlocked.Increment(ref secondApplications) == 1)
                {
                    return;
                }

                rollbackStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, pluginContext.Scope.Cancellation);
                }
                catch (OperationCanceledException)
                {
                    rollbackCancelled.SetResult();
                    throw;
                }
            })));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("candidate failed")));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - {id: first, name: first}
              - {id: second, name: second}
            """);

        var failure = await Assert.ThrowsAsync<CompositionException>(
            () => mounted.ReplaceAsync(loader.Render(
                "plugins: [{id: candidate, name: failing}]")).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("and to restore", failure.Message);
        await rollbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rollbackCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(mounted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => mounted.ReplaceAsync(loader.Render("plugins: []")).AsTask());
        await mounted.DisposeAsync();
    }

    [Fact]
    public async Task Parent_disposal_prevents_an_in_flight_initial_mount_from_returning_an_owner()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("slow", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                using var cancellation = pluginContext.Scope.Cancellation.Register(
                    slowCancelled.SetResult);
                slowStarted.SetResult();
                await releaseSlow.Task;
            })));
        var loader = new CompositionLoader(catalog);

        var load = loader.LoadAsync(
            context,
            "plugins: [{id: main, name: slow}]").AsTask();
        await slowStarted.Task;
        var parentDisposal = context.DisposeAsync().AsTask();
        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(parentDisposal.IsCompleted);
        releaseSlow.SetResult();

        await Assert.ThrowsAsync<CompositionException>(
            () => load.WaitAsync(TimeSpan.FromSeconds(5)));
        await parentDisposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Detached_work_does_not_retain_a_completed_lifecycle_frame()
    {
        await using var context = new Context();
        var detachedStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDetached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        MountedComposition? mounted = null;
        RenderedComposition? nested = null;
        Task? detached = null;
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        catalog.Register("detached", () => Plugin.From(_ =>
        {
            detached = Task.Run(async () =>
            {
                detachedStarted.SetResult();
                await releaseDetached.Task;
                await mounted!.ReplaceAsync(nested!);
            });
        }));
        var loader = new CompositionLoader(catalog);
        mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: main, name: plain}]");
        nested = loader.Render("plugins: [{id: main, name: plain}]");

        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: main, name: detached}]"));
        await detachedStarted.Task;
        releaseDetached.SetResult();
        await detached!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("plain", mounted.Rows[0].Name);
    }

    [Fact]
    public async Task Repeated_disposal_observes_the_same_cleanup_failure()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("failing-cleanup", () => Plugin.From(pluginContext =>
            pluginContext.Effect((Action)(() => throw new InvalidOperationException("cleanup failed")))));
        var mounted = await new CompositionLoader(catalog).LoadAsync(
            context,
            "plugins: [{id: cleanup-main, name: failing-cleanup}]");

        var first = mounted.DisposeAsync().AsTask();
        var second = mounted.DisposeAsync().AsTask();

        Assert.Same(first, second);
        await Assert.ThrowsAsync<AggregateException>(() => first);
        await Assert.ThrowsAsync<AggregateException>(() => second);
    }

    [Fact]
    public async Task StoppingToken_is_cancelled_before_any_row_is_disposed_and_not_during_single_row_replace()
    {
        await using var context = new Context();
        var disposedRows = new List<string>();
        var stoppingStatusDuringDispose = new List<bool>();
        MountedComposition? mountedRef = null;

        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            pluginContext.Effect(() =>
            {
                disposedRows.Add(options.Value);
                stoppingStatusDuringDispose.Add(mountedRef?.StoppingToken.IsCancellationRequested ?? false);
            });
        }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: r1, name: value, config: {value: v1}}, {id: r2, name: value, config: {value: v2}}]");
        mountedRef = mounted;

        Assert.False(mounted.StoppingToken.IsCancellationRequested);

        // 1. 单行热重载（ReplaceAsync）：旧行被卸载时，StoppingToken 不得触发。
        await mounted.ReplaceAsync(loader.Render(
            "plugins: [{id: r1, name: value, config: {value: v1-new}}, {id: r2, name: value, config: {value: v2}}]"));

        Assert.Contains("v1", disposedRows);
        Assert.False(stoppingStatusDuringDispose[0]);
        Assert.False(mounted.StoppingToken.IsCancellationRequested);

        // 2. 整棵组合拆解（DisposeAsync）：任何行回收前，StoppingToken 必须已被取消。
        disposedRows.Clear();
        stoppingStatusDuringDispose.Clear();

        await mounted.DisposeAsync();

        Assert.True(mounted.StoppingToken.IsCancellationRequested);
        Assert.NotEmpty(disposedRows);
        Assert.All(stoppingStatusDuringDispose, Assert.True);
    }

    private static CompositionLoader CreateValueLoader(
        Action<string>? onApply = null,
        Action<string>? onDispose = null)
    {
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            onApply?.Invoke(options.Value);
            pluginContext.Effect(() => onDispose?.Invoke(options.Value));
            pluginContext.Provide<IValue>(new ValueService(options.Value));
            if (options.Fail)
            {
                throw new InvalidOperationException($"failed {options.Value}");
            }
        }));
        return new CompositionLoader(catalog);
    }
}
