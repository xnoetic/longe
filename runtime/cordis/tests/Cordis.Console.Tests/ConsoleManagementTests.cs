using Cordis.Loader;

namespace Cordis.Console.Tests;

/// <summary>ConsoleManagement：状态投影、patch diff 与事务应用。</summary>
public class ConsoleManagementTests
{
    /// <summary>演示服务缝：provider 提供、consumer 注入。</summary>
    public interface IMarker
    {
    }

    private sealed class MarkerProvider : Plugin
    {
        protected override void Apply(Context context) => context.Provide<IMarker>(new Marker());

        private sealed class Marker : IMarker;
    }

    [Inject(typeof(IMarker))]
    private sealed class MarkerConsumer : Plugin
    {
        public static int Applies;

        protected override void Apply(Context context) => Applies++;
    }

    private static async Task<(Context Context, ConsoleManagement Management, MountedComposition Mounted)> BootAsync(
        string yaml)
    {
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("provider", () => new MarkerProvider());
        catalog.Register("consumer", () => new MarkerConsumer());
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, yaml);
        management.Attach(mounted);
        await context.StartAsync();
        return (context, management, mounted);
    }

    private sealed class SnapshotMarker : IMarker;

    [Fact]
    public async Task State_waits_for_replacement_and_correlates_committed_service_owner()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new PluginCatalog();
        catalog.Register("original", () => Plugin.From(ctx => ctx.Provide<IMarker>(new SnapshotMarker())));
        catalog.Register("replacement", () => Plugin.From((Func<Context, ValueTask>)(async ctx =>
        {
            ctx.Provide<IMarker>(new SnapshotMarker());
            entered.TrySetResult();
            await release.Task;
        })));
        await using var context = new Context();
        var loader = new CompositionLoader(catalog);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        await using var mounted = await loader.LoadAsync(context, "plugins: [{id: value, name: original}]");
        management.Attach(mounted);
        var before = await management.GetStateAsync();
        var oldFiber = Assert.Single(before.Rows).FiberId;
        var update = management.ApplyPatchAsync("patches: [{id: value, replaceName: replacement}]", before.Revision).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var read = management.GetStateAsync().AsTask();
            Assert.False(read.IsCompleted);
            release.TrySetResult();
            var outcome = await update.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(outcome.Completed);
            var state = await read.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(outcome.Revision, state.Revision);
            Assert.Equal(outcome.Generation, state.Generation);
            var row = Assert.Single(state.Rows);
            var fiber = Assert.Single(state.Fibers, fiber => fiber.RowId == row.Id);
            Assert.Equal(row.FiberId, fiber.FiberId);
            Assert.NotEqual(oldFiber, fiber.FiberId);
            Assert.Equal("active", fiber.Phase);
            Assert.Equal(fiber.FiberId, Assert.Single(state.Services, service => service.Key == typeof(IMarker).FullName).OwnerFiberId);
            Assert.DoesNotContain(state.Fibers, fiber => fiber.FiberId == oldFiber);
        }
        finally
        {
            release.TrySetResult();
            await update;
        }
    }

    [Theory]
    [InlineData("disabled: true")]
    [InlineData("replaceName: provider, config: null")]
    [InlineData("config: { rowId: renamed, port: 0 }")]
    public async Task Actual_console_row_is_protected_before_any_teardown(string operation)
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: unrelated, name: consumer }
              - { id: actual-endpoint, name: console, config: { rowId: misleading, port: 0 } }
            """);
        try
        {
            var before = mounted.Snapshot();
            var endpoint = context.Require<IConsoleEndpoint>();
            var facts = new List<CompositionUpdateFact>();
            context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, facts.Add);
            var result = await management.ApplyPatchAsync(
                $"patches: [{{id: unrelated, disabled: true}}, {{id: actual-endpoint, {operation}}}]",
                baseRevision: before.Revision);
            Assert.Equal("rejected", result.Outcome);
            Assert.Same(endpoint, context.Get<IConsoleEndpoint>());
            Assert.Equal(before.Revision, mounted.Revision);
            Assert.Equal(before.FiberIdsByRowId, mounted.Snapshot().FiberIdsByRowId);
            Assert.Equal([CompositionUpdatePhase.Rejected],
                facts.Where(fact => fact.UpdateId == result.UpdateId).Select(fact => fact.Phase));
            Assert.True((await management.ApplyPatchAsync(
                "patches: [{id: unrelated, disabled: true}]", baseRevision: before.Revision)).Completed);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task State_reflects_rows_fibers_and_services()
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        try
        {
            var state = await management.GetStateAsync();
            Assert.Equal(["provider", "consumer"], state.Rows.Select(row => row.Id).ToArray());
            Assert.All(state.Rows, row => Assert.True(row.Enabled));
            Assert.Equal(2, state.Fibers.Count(fiber => fiber.Bucket == "active"));
            Assert.Contains(state.Services, service => service.Key == typeof(IMarker).FullName);
            Assert.Contains(state.Fibers, fiber =>
                fiber.RowId == "consumer" && fiber.Inject.Contains(typeof(IMarker).FullName!));
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Preview_reports_added_changed_removed_and_retained()
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        try
        {
            var preview = await management.PreviewPatchAsync("""
                patches:
                  - { id: consumer, disabled: true }
                  - insert:
                      - { id: extra, name: provider }
                """);

            Assert.True(preview.Valid, preview.Error);
            var byId = preview.Rows.ToDictionary(row => row.Id);
            Assert.Equal("retained", byId["provider"].Change);
            Assert.Equal("changed", byId["consumer"].Change);
            Assert.False(byId["consumer"].Enabled);
            Assert.Equal("added", byId["extra"].Change);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Invalid_patch_is_rejected_without_touching_runtime()
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
            """);
        try
        {
            var preview = await management.PreviewPatchAsync("patches:\n  - { id: ghost, name: nope }");
            Assert.False(preview.Valid);
            Assert.NotNull(preview.Error);

            var result = await management.ApplyPatchAsync("patches:\n  - { id: ghost, name: nope }", mounted.Revision);
            Assert.False(result.Completed);
            Assert.Single((await management.GetStateAsync()).Rows);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Disabling_a_provider_recycles_dependents_to_pending()
    {
        MarkerConsumer.Applies = 0;
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        try
        {
            Assert.Equal(1, MarkerConsumer.Applies);

            var result = await management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: true }", mounted.Revision);
            Assert.True(result.Completed, result.Failure);

            var state = await management.GetStateAsync();
            var consumer = state.Fibers.Single(fiber => fiber.RowId == "consumer");
            Assert.Equal("pending", consumer.Bucket);
            Assert.Contains(typeof(IMarker).FullName, consumer.Missing);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }
    [Fact]
    public async Task Preview_revision_drives_CAS_conflict_and_state_retains_last_outcome()
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        try
        {
            var preview = await management.PreviewPatchAsync(
                "patches:\n  - { id: provider, disabled: true }");
            Assert.True(preview.BaseRevision >= 1);

            var committed = await management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: true }",
                baseRevision: preview.BaseRevision);
            var conflict = await management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: false }",
                baseRevision: preview.BaseRevision);

            Assert.Equal("completed", committed.Outcome);
            Assert.Equal("conflict", conflict.Outcome);
            Assert.False(conflict.Completed);
            var state = await management.GetStateAsync();
            Assert.Equal(committed.Revision, state.Revision);
            Assert.Equal("healthy", state.Health);
            Assert.Equal(conflict.UpdateId, state.LastUpdate?.UpdateId);
            Assert.Equal("conflict", state.LastUpdate?.Outcome);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Concurrent_apply_on_the_same_base_revision_commits_exactly_once()
    {
        var (context, management, mounted) = await BootAsync("""
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        try
        {
            var before = await management.GetStateAsync();
            // 两个 apply 共用同一 lifecycle gate；revision CAS 在门内判定，先到者提交，
            // 后到者必然观察到已前进的 revision——不允许双 completed 的 lost update。
            var first = management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: true }", before.Revision).AsTask();
            var second = management.ApplyPatchAsync(
                "patches:\n  - { id: consumer, disabled: true }", before.Revision).AsTask();
            var results = await Task.WhenAll(first, second);

            var committed = Assert.Single(results, result => result.Outcome == "completed");
            Assert.Single(results, result => result.Outcome == "conflict");
            var state = await management.GetStateAsync();
            Assert.Equal(committed.Revision, state.Revision);
            Assert.Equal(committed.Revision, mounted.Revision);
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task Preview_environment_reports_set_unset_and_fallback_per_variable()
    {
        var catalog = new PluginCatalog();
        catalog.Register("provider", () => new MarkerProvider());
        await using var context = new Context();
        // 受控 resolver：只有 KNOWN 有值，不触碰进程级环境变量，与其他测试零耦合。
        var loader = new CompositionLoader(catalog,
            name => name == "LONGE_TEST_KNOWN" ? "resolved-value" : null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);

        // env 预览不读挂载状态，management 无需 Attach。
        var preview = await management.PreviewEnvironmentAsync("""
            plugins:
              - id: a
                name: provider
                config:
                  set: ${LONGE_TEST_KNOWN}
                  fallback: ${LONGE_TEST_MISSING:-fb}
                  plain: ok
            """);
        Assert.Null(preview.Error);
        Assert.NotNull(preview.ResolvedYaml);
        Assert.Contains("resolved-value", preview.ResolvedYaml);
        Assert.Contains("fb", preview.ResolvedYaml);
        Assert.Contains("plain: ok", preview.ResolvedYaml);
        var byName = preview.Variables.ToDictionary(variable => variable.Name);
        var set = byName["LONGE_TEST_KNOWN"];
        Assert.True(set.IsSet);
        Assert.Null(set.Fallback);
        Assert.Equal("resolved-value", set.Resolved);
        var missing = byName["LONGE_TEST_MISSING"];
        Assert.False(missing.IsSet);
        Assert.Equal("fb", missing.Fallback);
        Assert.Equal("fb", missing.Resolved);

        // 无 fallback 的未设置变量：变量表仍完整列出，ResolvedYaml 为 null，
        // Error 与真实 apply 会遇到的报错一致。
        var failing = await management.PreviewEnvironmentAsync(
            "plugins:\n  - { id: a, name: provider, config: { x: \"${LONGE_TEST_MISSING}\" } }");
        Assert.Null(failing.ResolvedYaml);
        Assert.Contains("not set", failing.Error);
        var entry = Assert.Single(failing.Variables);
        Assert.Equal("LONGE_TEST_MISSING", entry.Name);
        Assert.False(entry.IsSet);
        Assert.Null(entry.Fallback);
        Assert.Null(entry.Resolved);
    }

    [Fact]
    public async Task Fiber_restart_restarts_composition_rows_and_refuses_everything_else()
    {
        var (context, management, mounted) = await BootAsync(
            """
            plugins:
              - { id: console, name: console, config: { port: 0 } }
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        await using var __m = mounted;
        await using var __c = context;
        var state = await management.GetStateAsync();
        var consumer = state.Rows.Single(row => row.Id == "consumer");
        Assert.NotNull(consumer.FiberId);

        // 过期 revision / 未知 fiber / 过期 generation 全部在副作用前拒绝。
        Assert.Equal("conflict", (await management.RestartFiberAsync(consumer.FiberId!, 1, state.Revision + 5)).Outcome);
        // 行归属检查先于 fiber 存在性：不挂在组合行上的 id 一律拒绝。
        Assert.Equal("not-composition-owned", (await management.RestartFiberAsync("no-such-fiber", 1, state.Revision)).Outcome);
        Assert.Equal("stale-generation", (await management.RestartFiberAsync(consumer.FiberId!, 99, state.Revision)).Outcome);

        var before = MarkerConsumer.Applies;
        var restarted = await management.RestartFiberAsync(consumer.FiberId!, 1, state.Revision);
        Assert.Equal("restarted", restarted.Outcome);
        await mounted.HandlesById["consumer"].AwaitSettledAsync();
        Assert.True(MarkerConsumer.Applies > before, "restart must re-apply the plugin");
    }

    [Fact]
    public async Task Fiber_restart_refuses_the_protected_self_row_on_the_server()
    {
        var (context, management, mounted) = await BootAsync(
            """
            plugins:
              - { id: console, name: console, config: { port: 0 } }
            """);
        await using var __m = mounted;
        await using var __c = context;
        var state = await management.GetStateAsync();
        var selfRow = state.Rows.Single(row => row.Id == "console");
        Assert.NotNull(selfRow.FiberId);

        // self-row 的拒绝必须发生在服务端副作用之前，不能只靠浏览器确认框。
        Assert.Equal("protected-row",
            (await management.RestartFiberAsync(selfRow.FiberId!, 1, state.Revision, forbiddenRowId: "console")).Outcome);
    }
}
