using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>
/// #170：composition 管理事务——revision CAS、完整终态、持久 faulted health、
/// cancellation boundary 与同 revision 快照。
/// </summary>
public class CompositionTransactionTests
{
    private interface IValue
    {
        string Text { get; }
    }

    private sealed record ValueService(string Text) : IValue;

    private sealed class ValueOptions
    {
        public string Value { get; set; } = "";
    }

    private static PluginCatalog ValueCatalog(
        TaskCompletionSource? slowStarted = null,
        TaskCompletionSource? releaseSlow = null)
    {
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(
            (Func<Context, ValueTask>)(async context =>
            {
                if (options.Value == "slow" && slowStarted is not null && releaseSlow is not null)
                {
                    slowStarted.TrySetResult();
                    await releaseSlow.Task;
                }

                context.Provide<IValue>(new ValueService(options.Value));
            })));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("candidate failed")));
        return catalog;
    }

    private sealed class ManagementEndpoint : Plugin, ICompositionManagementEndpoint
    {
        protected override void Apply(Context context) { }
    }

    [Fact]
    public async Task Management_cannot_remove_serving_row_from_whole_tree_before_teardown()
    {
        await using var context = new Context();
        var catalog = ValueCatalog();
        catalog.Register("endpoint", () => new ManagementEndpoint());
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: actual-endpoint, name: endpoint}, {id: value, name: value, config: {value: old}}]");
        var before = mounted.Snapshot();
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, facts.Add);
        var result = await mounted.ReplaceFromCurrentAsync(_ => loader.Render("plugins: []"), 1);
        Assert.Equal(CompositionUpdateOutcome.Rejected, result.Outcome);
        Assert.Equal(before.FiberIdsByRowId, mounted.Snapshot().FiberIdsByRowId);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal([CompositionUpdatePhase.Rejected], facts.Select(fact => fact.Phase));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    public async Task Management_requires_positive_revision_before_candidate_factory(long revision)
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, facts.Add);
        var rendered = false;
        var result = await mounted.ReplaceFromCurrentAsync(current =>
        {
            rendered = true;
            return loader.Render("plugins: []");
        }, revision);

        Assert.Equal(CompositionUpdateOutcome.Rejected, result.Outcome);
        Assert.False(rendered);
        Assert.Equal(1, mounted.Revision);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal(result.UpdateId, mounted.LastUpdate?.UpdateId);
        Assert.Equal([CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
    }

    [Fact]
    public async Task Initial_mount_is_revision_one_and_successful_commit_increments_once()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");

        Assert.Equal(1, mounted.Revision);
        Assert.Equal(1, mounted.Generation);
        var result = await mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: new}}]"),
            expectedRevision: 1);

        Assert.Equal(CompositionUpdateOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.BaseRevision);
        Assert.Equal(2, result.Revision);
        Assert.Equal(2, mounted.Revision);
        Assert.Equal(2, result.Generation);
        Assert.Equal(2, mounted.Generation);
        Assert.Equal("new", context.Require<IValue>().Text);
        Assert.Equal(result.UpdateId, mounted.LastUpdate?.UpdateId);
        Assert.Equal(CompositionHealth.Healthy, mounted.Health);
    }

    [Fact]
    public async Task Two_candidates_from_same_revision_allow_one_commit_and_one_conflict()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new CompositionLoader(ValueCatalog(slowStarted, releaseSlow));
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var baseRevision = mounted.Revision;

        var first = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: slow}}]"),
            baseRevision).AsTask();
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: fast}}]"),
            baseRevision).AsTask();
        releaseSlow.TrySetResult();

        var results = await Task.WhenAll(first, second);
        Assert.Single(results, result => result.Outcome == CompositionUpdateOutcome.Completed);
        var conflict = Assert.Single(results, result => result.Outcome == CompositionUpdateOutcome.Conflict);
        Assert.IsType<CompositionRevisionConflictException>(conflict.Failure);
        Assert.Equal(2, mounted.Revision);
        // 不可能两个都成功并静默覆盖；winner 是先取得 gate 的 slow。
        Assert.Equal("slow", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Different_rows_from_same_revision_commit_once_and_preserve_loser_exact_handle_and_effects()
    {
        await using var context = new Context();
        var winnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWinner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new List<string>();
        var disposed = new List<string>();
        var observed = new List<string>();
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("row", options => Plugin.From(
            (Func<Context, ValueTask>)(async plugin =>
            {
                applied.Add(options.Value);
                plugin.OnDispose(() => disposed.Add(options.Value));
                if (options.Value == "a-new")
                {
                    winnerStarted.TrySetResult();
                    await releaseWinner.Task;
                }

                plugin.On("probe", () => observed.Add(options.Value));
            })));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - {id: a, name: row, config: {value: a-old}}
              - {id: b, name: row, config: {value: b-old}}
            """);
        var before = mounted.Snapshot();
        var oldA = mounted.HandlesById["a"];
        var oldB = mounted.HandlesById["b"];
        var oldBFiber = Assert.Single(context.Registry.SnapshotRuntime().Fibers,
            fiber => fiber.FiberId == oldB.FiberId);
        var firstCandidate = loader.Render("""
            plugins:
              - {id: a, name: row, config: {value: a-new}}
              - {id: b, name: row, config: {value: b-old}}
            """);
        var secondCandidate = loader.Render("""
            plugins:
              - {id: a, name: row, config: {value: a-old}}
              - {id: b, name: row, config: {value: b-new}}
            """);
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, facts.Add);

        // a 的 apply 持有事务 gate 时提交只改 b 的旧 revision；不用延时猜测调度顺序。
        var first = mounted.ReplaceAsync(firstCandidate, before.Revision).AsTask();
        Task<CompositionUpdateResult> second;
        try
        {
            await winnerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = mounted.ReplaceAsync(secondCandidate, before.Revision).AsTask();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            releaseWinner.TrySetResult();
        }

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        var winner = Assert.Single(results, result => result.Outcome == CompositionUpdateOutcome.Completed);
        var loser = Assert.Single(results, result => result.Outcome == CompositionUpdateOutcome.Conflict);
        Assert.Same(results[0], winner);
        Assert.Same(results[1], loser);
        var conflict = Assert.IsType<CompositionRevisionConflictException>(loser.Failure);
        Assert.Equal(before.Revision, conflict.ExpectedRevision);
        Assert.Equal(before.Revision + 1, conflict.ActualRevision);
        Assert.All(results, result =>
        {
            Assert.Equal(before.Revision, result.BaseRevision);
            Assert.Equal(before.Revision + 1, result.Revision);
            Assert.Equal(before.Generation + 1, result.Generation);
            Assert.False(result.DisposalRequired);
            Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));
        });
        Assert.Equal(
            [CompositionUpdatePhase.Started, CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.Mounted, CompositionUpdatePhase.Completed],
            facts.Where(fact => fact.UpdateId == winner.UpdateId).Select(fact => fact.Phase));
        Assert.Equal([CompositionUpdatePhase.Conflict],
            facts.Where(fact => fact.UpdateId == loser.UpdateId).Select(fact => fact.Phase));
        Assert.Equal(5, facts.Count);
        Assert.All(facts.Where(fact => IsTerminal(fact.Phase)), fact =>
        {
            Assert.Equal(before.Revision + 1, fact.Revision);
            Assert.Equal(before.Generation + 1, fact.Generation);
        });

        var after = mounted.Snapshot();
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Equal(before.Generation + 1, after.Generation);
        Assert.Equal(CompositionHealth.Healthy, after.Health);
        Assert.False(after.DisposalRequired);
        Assert.Equal(loser.UpdateId, after.LastUpdate?.UpdateId);
        Assert.Equal(CompositionUpdateOutcome.Conflict, after.LastUpdate?.Outcome);
        Assert.Equal(firstCandidate.Yaml, after.Composition.Yaml);
        Assert.Equal(before.Composition.Single(row => row.Id == "b"),
            after.Composition.Single(row => row.Id == "b"));
        Assert.Equal(2, mounted.HandlesById.Count);
        var newA = mounted.HandlesById["a"];
        Assert.NotSame(oldA, newA);
        Assert.True(oldA.IsDisposed);
        Assert.False(oldA.IsActive);
        Assert.Same(oldB, mounted.HandlesById["b"]);
        Assert.Equal(newA.FiberId, after.FiberIdsByRowId["a"]);
        Assert.Equal(oldB.FiberId, after.FiberIdsByRowId["b"]);
        var runtime = context.Registry.SnapshotRuntime();
        Assert.Equal(2, runtime.Fibers.Count);
        Assert.DoesNotContain(runtime.Fibers, fiber => fiber.FiberId == oldA.FiberId);
        foreach (var handle in new[] { newA, oldB })
        {
            Assert.True(handle.IsActive);
            Assert.False(handle.IsDisposed);
            Assert.True(handle.Completion.IsCompletedSuccessfully);
            var fiber = Assert.Single(runtime.Fibers, fiber => fiber.FiberId == handle.FiberId);
            Assert.Equal(FiberBucket.Active, fiber.Bucket);
            Assert.Equal(FiberPhase.Active, fiber.Phase);
            Assert.Equal(fiber.DesiredGeneration, fiber.CurrentGeneration);
            Assert.Null(fiber.Failure);
        }
        var retained = Assert.Single(runtime.Fibers, fiber => fiber.FiberId == oldB.FiberId);
        Assert.Equal(oldBFiber.CurrentGeneration, retained.CurrentGeneration);
        Assert.Equal(oldBFiber.DesiredGeneration, retained.DesiredGeneration);
        Assert.Equal(["a-old", "b-old", "a-new"], applied);
        Assert.Equal(["a-old"], disposed);
        await context.EmitAsync("probe");
        Assert.Equal(["a-new", "b-old"], observed.Order());
    }

    [Fact]
    public async Task Queued_cancellation_does_not_mutate_and_emits_one_aborted_terminal()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new CompositionLoader(ValueCatalog(slowStarted, releaseSlow));
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var first = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: slow}}]"),
            expectedRevision: 1).AsTask();
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var queued = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: never}}]"),
            expectedRevision: 1,
            cancellation.Token).AsTask();
        cancellation.Cancel();
        var aborted = await queued;

        Assert.Equal(CompositionUpdateOutcome.Aborted, aborted.Outcome);
        var abortedFacts = facts.Where(fact => fact.UpdateId == aborted.UpdateId).ToArray();
        Assert.Equal([CompositionUpdatePhase.Aborted], abortedFacts.Select(fact => fact.Phase));
        Assert.Equal(1, mounted.Revision);

        releaseSlow.TrySetResult();
        await first;
        Assert.Equal("slow", context.Require<IValue>().Text);
    }

    [Fact]
    public async Task Caller_cancellation_after_started_does_not_interrupt_commit()
    {
        await using var context = new Context();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new CompositionLoader(ValueCatalog(slowStarted, releaseSlow));
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        using var cancellation = new CancellationTokenSource();

        var replace = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: slow}}]"),
            expectedRevision: 1,
            cancellation.Token).AsTask();
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        releaseSlow.TrySetResult();

        var result = await replace;
        Assert.Equal(CompositionUpdateOutcome.Completed, result.Outcome);
        Assert.Equal("slow", context.Require<IValue>().Text);
        Assert.Equal(2, mounted.Revision);
    }

    [Fact]
    public async Task Wrong_catalog_and_reentrant_exit_have_unique_rejected_terminal_facts()
    {
        await using var context = new Context();
        var catalog = ValueCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var otherCatalog = ValueCatalog();
        var wrong = await mounted.ReplaceAsync(
            new CompositionLoader(otherCatalog).Render(
                "plugins: [{id: value, name: value, config: {value: wrong}}]"),
            expectedRevision: 1);

        Assert.Equal(CompositionUpdateOutcome.Rejected, wrong.Outcome);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(f => f.UpdateId == wrong.UpdateId).Select(f => f.Phase));
        Assert.Single(
            facts,
            f => f.UpdateId == wrong.UpdateId && IsTerminal(f.Phase));
    }

    [Fact]
    public async Task Reentrant_replace_is_rejected_before_started_and_outer_transaction_completes()
    {
        await using var context = new Context();
        var catalog = ValueCatalog();
        MountedComposition? mounted = null;
        RenderedComposition? nestedCandidate = null;
        CompositionUpdateResult? nestedResult = null;
        catalog.Register("reentrant", () => Plugin.From(
            (Func<Context, ValueTask>)(async _ =>
                nestedResult = await mounted!.ReplaceAsync(
                    nestedCandidate!,
                    expectedRevision: mounted.Revision))));
        var loader = new CompositionLoader(catalog);
        mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        nestedCandidate = loader.Render(
            "plugins: [{id: value, name: value, config: {value: nested}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var outer = await mounted.ReplaceAsync(loader.Render("""
            plugins:
              - {id: value, name: value, config: {value: outer}}
              - {id: nested, name: reentrant}
            """), expectedRevision: mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Completed, outer.Outcome);
        Assert.Equal(CompositionUpdateOutcome.Rejected, nestedResult?.Outcome);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == nestedResult!.UpdateId).Select(fact => fact.Phase));
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.Mounted,
                CompositionUpdatePhase.Completed,
            ],
            facts.Where(fact => fact.UpdateId == outer.UpdateId).Select(fact => fact.Phase));
    }

    [Fact]
    public async Task Clean_rollback_preserves_revision_and_persists_last_outcome()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var result = await mounted.ReplaceAsync(loader.Render("""
            plugins:
              - {id: value, name: value, config: {value: candidate}}
              - {id: bad, name: failing}
            """), expectedRevision: 1);

        Assert.Equal(CompositionUpdateOutcome.RolledBack, result.Outcome);
        Assert.Equal(1, result.Revision);
        Assert.Equal(1, mounted.Revision);
        Assert.Equal(2, result.Generation);
        Assert.Equal(2, mounted.Generation);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal(CompositionHealth.Healthy, mounted.Health);
        var snapshot = mounted.Snapshot();
        Assert.Equal(result.UpdateId, snapshot.LastUpdate?.UpdateId);
        Assert.Equal(CompositionUpdateOutcome.RolledBack, snapshot.LastUpdate?.Outcome);
        Assert.False(snapshot.DisposalRequired);
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.RollingBack,
                CompositionUpdatePhase.RolledBack,
            ],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
        Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));
    }

    [Fact]
    public async Task Cancellation_after_factory_but_before_first_dispose_is_aborted_without_started_or_mutation()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));
        using var cancellation = new CancellationTokenSource();

        var result = await mounted.ReplaceFromCurrentAsync(
            current =>
            {
                var candidate = loader.Render(
                    "plugins: [{id: value, name: value, config: {value: new}}]");
                cancellation.Cancel();
                return candidate;
            },
            expectedRevision: mounted.Revision,
            cancellation.Token);

        Assert.Equal(CompositionUpdateOutcome.Aborted, result.Outcome);
        Assert.Equal(1, result.Revision);
        Assert.Equal(1, result.Generation);
        Assert.Equal(1, mounted.Generation);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal(
            [CompositionUpdatePhase.Aborted],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
    }

    [Fact]
    public async Task Null_candidate_factory_result_is_unique_rejected_terminal_without_started()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var result = await mounted.ReplaceFromCurrentAsync(
            _ => null!,
            expectedRevision: mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Rejected, result.Outcome);
        Assert.IsType<InvalidOperationException>(result.Failure);
        Assert.Equal("old", context.Require<IValue>().Text);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
    }

    [Fact]
    public async Task Reentrant_snapshot_from_candidate_apply_fails_loud_and_update_has_unique_terminal()
    {
        await using var context = new Context();
        var catalog = ValueCatalog();
        MountedComposition? mounted = null;
        Exception? snapshotFailure = null;
        catalog.Register("observe", () => Plugin.From(async context =>
        {
            try
            {
                _ = context;
                _ = await mounted!.ReadSnapshotAsync(snapshot => snapshot);
            }
            catch (Exception failure)
            {
                snapshotFailure = failure;
            }
        }));
        var loader = new CompositionLoader(catalog);
        mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var update = mounted.ReplaceAsync(loader.Render("""
            plugins:
              - {id: value, name: value, config: {value: old}}
              - {id: observer, name: observe}
            """), expectedRevision: mounted.Revision).AsTask();
        var result = await update.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Completed, result.Failure?.ToString());
        Assert.IsType<InvalidOperationException>(snapshotFailure);
        Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));
    }

    [Fact]
    public async Task Reentrant_snapshot_from_old_cleanup_fails_loud_and_update_has_unique_terminal()
    {
        await using var context = new Context();
        var catalog = ValueCatalog();
        MountedComposition? mounted = null;
        Exception? snapshotFailure = null;
        catalog.Register("observe-cleanup", () => Plugin.From(plugin =>
            plugin.OnDispose(async () =>
            {
                try
                {
                    _ = await mounted!.ReadSnapshotAsync(snapshot => snapshot);
                }
                catch (Exception failure)
                {
                    snapshotFailure = failure;
                }
            })));
        var loader = new CompositionLoader(catalog);
        mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: observer, name: observe-cleanup}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var update = mounted.ReplaceAsync(
            loader.Render("plugins: []"),
            expectedRevision: mounted.Revision).AsTask();
        var result = await update.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Completed, result.Failure?.ToString());
        Assert.IsType<InvalidOperationException>(snapshotFailure);
        Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));
    }

    [Fact]
    public async Task Throwing_factory_and_disposed_composition_are_rejected_without_started()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var factory = await mounted.ReplaceFromCurrentAsync(
            _ => throw new InvalidOperationException("factory failed"),
            expectedRevision: mounted.Revision);
        Assert.Equal(CompositionUpdateOutcome.Rejected, factory.Outcome);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == factory.UpdateId).Select(fact => fact.Phase));

        await mounted.DisposeAsync();
        var disposed = await mounted.ReplaceAsync(
            loader.Render("plugins: []"),
            expectedRevision: mounted.Revision);
        Assert.Equal(CompositionUpdateOutcome.Rejected, disposed.Outcome);
        Assert.IsType<ObjectDisposedException>(disposed.Failure);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == disposed.UpdateId).Select(fact => fact.Phase));
    }

    [Fact]
    public async Task Rollback_failure_has_fixed_terminal_sequence_and_persistent_faulted_health()
    {
        await using var context = new Context();
        var failOldRestore = false;
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            if (options.Value == "candidate" || (options.Value == "old" && failOldRestore))
            {
                throw new InvalidOperationException($"failed {options.Value}");
            }

            pluginContext.Provide<IValue>(new ValueService(options.Value));
        }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));
        failOldRestore = true;

        var result = await mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: candidate}}]"),
            expectedRevision: mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.RollbackFailed, result.Outcome);
        Assert.True(result.DisposalRequired);
        Assert.Equal(CompositionHealth.Faulted, mounted.Health);
        Assert.True(mounted.DisposalRequired);
        Assert.Equal(result.UpdateId, mounted.LastUpdate?.UpdateId);
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.RollingBack,
                CompositionUpdatePhase.RollbackFailed,
            ],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
        Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));
    }

    [Fact]
    public async Task Rollback_failure_keeps_both_failures_in_causal_order_and_publishes_nothing()
    {
        await using var context = new Context();
        var failOldRestore = false;
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(pluginContext =>
        {
            if (options.Value == "candidate" || (options.Value == "old" && failOldRestore))
            {
                throw new InvalidOperationException($"failed {options.Value}");
            }

            pluginContext.Provide<IValue>(new ValueService(options.Value));
        }));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));
        failOldRestore = true;

        var result = await mounted.ReplaceAsync(
            loader.Render("plugins: [{id: value, name: value, config: {value: candidate}}]"),
            expectedRevision: mounted.Revision);

        // 候选失败与补偿失败都必须留在同一条更新记录里，且候选错误在前、补偿错误在后。
        Assert.Equal(CompositionUpdateOutcome.RollbackFailed, result.Outcome);
        var transaction = Assert.IsType<AggregateException>(result.Failure?.InnerException);
        Assert.Collection(
            transaction.InnerExceptions,
            primary => Assert.Contains("failed candidate", primary.ToString(), StringComparison.Ordinal),
            compensation => Assert.Contains(
                "failed old", compensation.ToString(), StringComparison.Ordinal));

        // 没有发布新组合：revision 不变、旧行仍是权威行，也不存在 Completed 阶段。
        Assert.Equal(1, result.Revision);
        Assert.Equal(1, mounted.Revision);
        Assert.Contains("value: old", Assert.Single(mounted.Rows).ConfigYaml, StringComparison.Ordinal);
        Assert.DoesNotContain(
            facts,
            fact => fact.UpdateId == result.UpdateId && fact.Phase == CompositionUpdatePhase.Completed);
        Assert.Equal(CompositionUpdateOutcome.RollbackFailed, mounted.Snapshot().LastUpdate?.Outcome);
    }

    [Fact]
    public async Task Parent_disposal_after_started_emits_rollback_failed_not_rejected()
    {
        var context = new Context();
        var candidateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCandidate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("plain", () => Plugin.From(_ => { }));
        catalog.Register("slow", () => Plugin.From(
            (Func<Context, ValueTask>)(async pluginContext =>
            {
                using var cancellation = pluginContext.Scope.Cancellation.Register(candidateCancelled.SetResult);
                candidateStarted.SetResult();
                await releaseCandidate.Task;
            })));
        var loader = new CompositionLoader(catalog);
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));
        var mounted = await loader.LoadAsync(context, "plugins: [{id: main, name: plain}]");

        var replace = mounted.ReplaceAsync(
            loader.Render("plugins: [{id: main, name: slow}]"),
            expectedRevision: mounted.Revision).AsTask();
        await candidateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var parentDisposal = context.DisposeAsync().AsTask();
        await candidateCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseCandidate.SetResult();

        var result = await replace.WaitAsync(TimeSpan.FromSeconds(5));
        await parentDisposal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CompositionUpdateOutcome.RollbackFailed, result.Outcome);
        Assert.True(result.DisposalRequired);
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.Mounted,
                CompositionUpdatePhase.RollbackFailed,
            ],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
        Assert.DoesNotContain(
            facts,
            fact => fact.UpdateId == result.UpdateId && fact.Phase == CompositionUpdatePhase.Rejected);
    }

    [Fact]
    public async Task Persistent_update_snapshot_is_detached_from_live_exception_graph()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: value, name: value, config: {value: old}}]");

        var result = await mounted.ReplaceAsync(
            loader.Render("plugins: [{id: bad, name: failing}]"),
            expectedRevision: mounted.Revision);
        var snapshot = mounted.Snapshot();

        Assert.NotNull(result.Failure);
        Assert.NotNull(snapshot.LastUpdate?.Failure);
        Assert.IsNotType<Exception>(snapshot.LastUpdate!.Failure);
        Assert.Contains("candidate failed", snapshot.LastUpdate.Failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            typeof(MountedCompositionSnapshot).GetProperties(),
            property => property.PropertyType == typeof(PluginHandle)
                || property.PropertyType.GenericTypeArguments.Contains(typeof(PluginHandle)));
        Assert.All(snapshot.FiberIdsByRowId.Values, fiberId => Assert.NotEmpty(fiberId));
    }

    [Fact]
    public async Task Mounted_snapshot_has_no_nested_runtime_graph_and_collections_are_read_only()
    {
        await using var context = new Context();
        var loader = new CompositionLoader(ValueCatalog());
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: value, name: value, config: {value: old}}]");
        var snapshot = mounted.Snapshot();
        AssertDetachedGraph(snapshot, new HashSet<object>(ReferenceEqualityComparer.Instance));
        var fibers = Assert.IsAssignableFrom<IDictionary<string, string>>(snapshot.FiberIdsByRowId);
        Assert.Throws<NotSupportedException>(() => fibers.Add("intruder", "fake"));
        await mounted.ReplaceAsync(loader.Render("plugins: []"));
        Assert.Single(snapshot.Composition);
        Assert.Single(snapshot.FiberIdsByRowId);
        Assert.Equal(1, snapshot.Revision);
    }

    private static void AssertDetachedGraph(object? value, HashSet<object> visited)
    {
        if (value is null || !visited.Add(value)) return;
        var type = value.GetType();
        Assert.False(type.Assembly.IsCollectible, type.FullName);
        Assert.False(value is Delegate or Type or Exception or PluginHandle or Context
            or EffectScope or PluginCatalog or RenderedComposition, type.FullName);
        if (type.IsPrimitive || type.IsEnum || value is string or decimal or Guid or DateTimeOffset) return;
        if (value is System.Collections.IEnumerable items)
        {
            foreach (var item in items) AssertDetachedGraph(item, visited);
        }
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var field in current.GetFields(System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.DeclaredOnly))
                AssertDetachedGraph(field.GetValue(value), visited);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retained_snapshot_does_not_pin_collectible_plugin_config_or_catalog(bool retainSnapshot)
    {
        var ordinary = new CollectibleOptions();
        Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            ordinary, new System.ComponentModel.DataAnnotations.ValidationContext(ordinary), [], true));
        var (snapshot, assembly, catalog) = await MountCollectibleSnapshotAsync(retainSnapshot);
        for (var attempt = 0; attempt < 30 && (assembly.IsAlive || catalog.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }
        Assert.False(catalog.IsAlive, "snapshot retained the catalog factory closure");
        Assert.False(assembly.IsAlive, "snapshot retained collectible plugin/config types");
        if (retainSnapshot) Assert.Single(Assert.IsType<MountedCompositionSnapshot>(snapshot).Composition);
        else Assert.Null(snapshot);
        GC.KeepAlive(snapshot);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(MountedCompositionSnapshot? Snapshot, WeakReference Assembly, WeakReference Catalog)>
        MountCollectibleSnapshotAsync(bool retainSnapshot)
    {
        var loadContext = new System.Runtime.Loader.AssemblyLoadContext("snapshot-probe", isCollectible: true);
        var assembly = loadContext.LoadFromAssemblyPath(typeof(CompositionTransactionTests).Assembly.Location);
        var configType = assembly.GetType(typeof(CollectibleOptions).FullName!)!;
        var pluginType = assembly.GetType(typeof(CollectibleProbe).FullName!)!;
        var catalog = (PluginCatalog)typeof(CompositionTransactionTests)
            .GetMethod(nameof(CollectibleCatalog), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .MakeGenericMethod(configType).Invoke(null, [pluginType])!;
        var weakAssembly = new WeakReference(loadContext);
        var weakCatalog = new WeakReference(catalog);
        await using var context = new Context();
        Assert.Throws<CompositionException>(() => new CompositionLoader(catalog).Render(
            "plugins: [{id: invalid, name: probe, config: {}}]"));
        foreach (var config in new[]
        {
            "value: invalid", "value: property-invalid", "value: type-invalid", "value: retained, count: 0",
            "value: retained, multiple: base-invalid", "value: retained, multiple: derived-invalid",
            "value: retained, single: single-invalid",
        })
        {
            Assert.Throws<CompositionException>(() => new CompositionLoader(catalog).Render(
                "plugins: [{id: invalid, name: probe, config: {" + config + "}}]"));
        }
        var mounted = await new CompositionLoader(catalog).LoadAsync(context,
            "plugins: [{id: probe, name: probe, config: {value: retained}}]");
        var snapshot = mounted.Snapshot();
        await mounted.DisposeAsync();
        loadContext.Unload();
        return (retainSnapshot ? snapshot : null, weakAssembly, weakCatalog);
    }

    public class CollectibleOptionsBase
    {
        [System.ComponentModel.DataAnnotations.Required]
        [CollectiblePropertyValidation]
        public virtual string? Value { get; set; }

        [NonInheritedValidation]
        public virtual string? NonInherited { get; set; }

        [SingleValidation("base-invalid")]
        public virtual string? Single { get; set; }

        [MultipleValidation("base-invalid")]
        public virtual string? Multiple { get; set; }
    }

    [CollectibleTypeValidation]
    public sealed class CollectibleOptions : CollectibleOptionsBase, System.ComponentModel.DataAnnotations.IValidatableObject
    {
        public override string? Value { get; set; }
        public override string? NonInherited { get; set; }

        [SingleValidation("single-invalid")]
        public override string? Single { get; set; } = "base-invalid";

        [MultipleValidation("derived-invalid")]
        public override string? Multiple { get; set; }

        [System.ComponentModel.DataAnnotations.Range(1, 10)]
        public int Count { get; set; } = 1;

        public IEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> Validate(
            System.ComponentModel.DataAnnotations.ValidationContext validationContext)
        {
            if (Value is null or "property-invalid" or "type-invalid" || Count is < 1 or > 10)
                throw new InvalidOperationException("IValidatableObject ran before attribute errors settled");
            if (Value == "invalid") yield return new("invalid config", [nameof(Value)]);
        }
    }

    [AttributeUsage(AttributeTargets.Property, Inherited = false)]
    public sealed class NonInheritedValidationAttribute : System.ComponentModel.DataAnnotations.ValidationAttribute
    {
        public override bool IsValid(object? value) => false;
    }

    [AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    public sealed class SingleValidationAttribute(string rejected) : System.ComponentModel.DataAnnotations.ValidationAttribute
    {
        public override bool IsValid(object? value) => !Equals(value, rejected);
    }

    [AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = true)]
    public sealed class MultipleValidationAttribute(string rejected) : System.ComponentModel.DataAnnotations.ValidationAttribute
    {
        public override bool IsValid(object? value) => !Equals(value, rejected);
    }

    public sealed class CollectiblePropertyValidationAttribute : System.ComponentModel.DataAnnotations.ValidationAttribute
    {
        public override bool IsValid(object? value)
        {
            if (value is null) throw new InvalidOperationException("custom property validation preceded Required");
            return value is not "property-invalid";
        }
    }

    public sealed class CollectibleTypeValidationAttribute : System.ComponentModel.DataAnnotations.ValidationAttribute
    {
        public override bool IsValid(object? value)
        {
            var config = (CollectibleOptions)value!;
            if (config.Value is null or "property-invalid" || config.Count is < 1 or > 10)
                throw new InvalidOperationException("type validation preceded property errors");
            return config.Value != "type-invalid";
        }
    }

    public sealed class CollectibleProbe : Plugin
    {
        protected override void Apply(Context context) { }
    }

    private static PluginCatalog CollectibleCatalog<TConfig>(Type pluginType) where TConfig : class, new()
    {
        var catalog = new PluginCatalog();
        catalog.Register<TConfig>("probe", _ => (IPlugin)Activator.CreateInstance(pluginType)!);
        return catalog;
    }

    [Fact]
    public async Task Final_disposal_cleanup_success_and_failure_are_queryable_and_failure_is_emitted()
    {
        await using var context = new Context();
        var failures = new List<(Exception Failure, string Source)>();
        context.On<Exception, string>(LifecycleEvents.Error,
            (failure, source) => failures.Add((failure, source)));
        var catalog = new PluginCatalog();
        catalog.Register("clean", () => Plugin.From(_ => { }));
        catalog.Register("bad", () => Plugin.From(plugin =>
            plugin.OnDispose(() => throw new InvalidOperationException("final cleanup failed"))));
        var loader = new CompositionLoader(catalog);

        var clean = await loader.LoadAsync(context, "plugins: [{id: clean, name: clean}]");
        await clean.DisposeAsync();
        Assert.Equal(CompositionFinalCleanupOutcome.Completed, clean.FinalCleanup?.Outcome);
        Assert.Null(clean.FinalCleanup?.Failure);

        var bad = await loader.LoadAsync(context, "plugins: [{id: bad, name: bad}]");
        await Assert.ThrowsAsync<AggregateException>(() => bad.DisposeAsync().AsTask());
        Assert.Equal(CompositionFinalCleanupOutcome.Failed, bad.FinalCleanup?.Outcome);
        Assert.IsNotType<Exception>(bad.FinalCleanup?.Failure);
        Assert.Contains("final cleanup failed", bad.FinalCleanup?.Failure?.Message);
        Assert.Contains(failures, item =>
            item.Source.Contains("cordis/composition-dispose:", StringComparison.Ordinal)
            && item.Source.Contains(bad.Composition.Source, StringComparison.Ordinal)
            && item.Failure.ToString().Contains("final cleanup failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Final_disposal_retries_only_failed_cleanup_residue()
    {
        await using var context = new Context();
        var cleanupRuns = new List<int>();
        var catalog = new PluginCatalog();
        catalog.Register("flaky-cleanup", () =>
        {
            var instance = cleanupRuns.Count;
            cleanupRuns.Add(0);
            return Plugin.From(plugin =>
                plugin.OnDispose(() =>
                {
                    var attempt = ++cleanupRuns[instance];
                    if (instance == 0 && attempt == 1)
                    {
                        throw new InvalidOperationException("first cleanup attempt failed");
                    }
                }));
        });
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: old, name: flaky-cleanup}]");

        var update = await mounted.ReplaceAsync(
            loader.Render("plugins: []"),
            expectedRevision: mounted.Revision);
        Assert.Equal(CompositionUpdateOutcome.CleanupIntegrityFailed, update.Outcome);
        Assert.Equal([1, 0], cleanupRuns);

        await mounted.DisposeAsync();

        Assert.Equal([2, 1], cleanupRuns);
        Assert.Equal(CompositionFinalCleanupOutcome.Completed, mounted.FinalCleanup?.Outcome);
        Assert.Null(mounted.FinalCleanup?.Failure);
    }

    [Fact]
    public async Task Cleanup_integrity_failure_persists_faulted_disposal_required_health()
    {
        await using var context = new Context();
        var catalog = new PluginCatalog();
        catalog.Register("bad-cleanup", () => Plugin.From(plugin =>
            plugin.OnDispose(() => throw new InvalidOperationException("cleanup integrity lost"))));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(
            context,
            "plugins: [{id: old, name: bad-cleanup}]");
        var facts = new List<CompositionUpdateFact>();
        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact => facts.Add(fact));

        var result = await mounted.ReplaceAsync(
            loader.Render("plugins: []"),
            expectedRevision: 1);

        Assert.Equal(CompositionUpdateOutcome.CleanupIntegrityFailed, result.Outcome);
        Assert.True(result.DisposalRequired);
        var lateSnapshot = mounted.Snapshot();
        Assert.Equal(CompositionHealth.Faulted, lateSnapshot.Health);
        Assert.True(lateSnapshot.DisposalRequired);
        Assert.Equal(result.UpdateId, lateSnapshot.LastUpdate?.UpdateId);
        Assert.Equal(
            [
                CompositionUpdatePhase.Started,
                CompositionUpdatePhase.Retained,
                CompositionUpdatePhase.RollingBack,
                CompositionUpdatePhase.CleanupIntegrityFailed,
            ],
            facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
        Assert.Single(facts, fact => fact.UpdateId == result.UpdateId && IsTerminal(fact.Phase));

        var afterFault = await mounted.ReplaceAsync(
            loader.Render("plugins: []"),
            expectedRevision: mounted.Revision);
        Assert.Equal(CompositionUpdateOutcome.Rejected, afterFault.Outcome);
        Assert.IsType<InvalidOperationException>(afterFault.Failure);
        Assert.Equal(
            [CompositionUpdatePhase.Rejected],
            facts.Where(fact => fact.UpdateId == afterFault.UpdateId).Select(fact => fact.Phase));
        await Assert.ThrowsAsync<AggregateException>(() => mounted.DisposeAsync().AsTask());
    }

    private static bool IsTerminal(CompositionUpdatePhase phase)
        => phase is CompositionUpdatePhase.Completed
            or CompositionUpdatePhase.RolledBack
            or CompositionUpdatePhase.RollbackFailed
            or CompositionUpdatePhase.Conflict
            or CompositionUpdatePhase.Rejected
            or CompositionUpdatePhase.Aborted
            or CompositionUpdatePhase.CleanupIntegrityFailed;
}
