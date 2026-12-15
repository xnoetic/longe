using System.Collections.Concurrent;
using Cordis;
using Cordis.Scripting;
using Cordis.Supervision;
using Xunit;

namespace Cordis.Scripting.Tests;

/// <summary>测试可见的服务契约（编译脚本引用本程序集类型）。</summary>
public interface IProbeValue
{
    int Value { get; }
}

/// <summary>永远不会被提供的注入键（制造 pending）。</summary>
public interface INeverProvided;

/// <summary>测试 pending handle 后续激活/回退的注入键。</summary>
public interface IDynamicActivationGate;

/// <summary>让动态脚本在确定时点制造 cleanup failure。</summary>
public static class DynamicCleanupGate
{
    public static bool ThrowOnCleanup { get; set; }
}

/// <summary>统计动态测试插件宿主侧 dispose 回调的执行次数（exactly-once 断言）。</summary>
public static class DynamicDisposeProbe
{
    public static int Count;

    public static void Reset() => Volatile.Write(ref Count, 0);
}

/// <summary>
/// #168：动态包事务化——last-good 恢复、并发线性化、ALC ownership、
/// Faulted 双重失败与 client-half authoritative commit。
/// </summary>
public class DynamicPackageRegistryTests
{
    private static string ServiceSource(string typeName, int value) => $$"""
        using Cordis.Scripting.Tests;

        public sealed class {{typeName}} : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.Provide<IProbeValue>(new Val({{value}}));

            private sealed class Val(int value) : IProbeValue
            {
                public int Value => value;
            }
        }
        """;

    private static string EmptySource(string typeName) => $$"""
        public sealed class {{typeName}} : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context) { }
        }
        """;

    private const string SyncFailSource = """
        public sealed class Failing : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context) => throw new System.InvalidOperationException("apply boom");
        }
        """;

    private const string AsyncFailSource = """
        public sealed class SlowFailing : Cordis.IPlugin
        {
            public System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context) => FailAsync();

            private static async System.Threading.Tasks.ValueTask FailAsync()
            {
                await System.Threading.Tasks.Task.Yield();
                await System.Threading.Tasks.Task.Delay(30);
                throw new System.InvalidOperationException("async apply boom");
            }
        }
        """;

    private const string PendingSource = """
        public sealed class PendingPlugin : Cordis.IPlugin
        {
            public System.Collections.Generic.IReadOnlyList<System.Type> Inject
                => new System.Collections.Generic.List<System.Type>
                {
                    typeof(Cordis.Scripting.Tests.INeverProvided),
                };

            public System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context)
                => System.Threading.Tasks.ValueTask.CompletedTask;
        }
        """;

    private const string DynamicPendingSource = """
        public sealed class DynamicPendingPlugin : Cordis.IPlugin
        {
            public System.Collections.Generic.IReadOnlyList<System.Type> Inject
                => new System.Collections.Generic.List<System.Type>
                {
                    typeof(Cordis.Scripting.Tests.IDynamicActivationGate),
                };

            public System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context)
                => System.Threading.Tasks.ValueTask.CompletedTask;
        }
        """;

    private const string ClientSource = "export function activate(scope) { scope.provide('dynamic-probe', true); }";

    private static string CountingServiceSource(int value) => $$"""
        using Cordis.Scripting.Tests;

        public sealed class Counting : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
            {
                context.Provide<IProbeValue>(new Val({{value}}));
                context.OnDispose(() => System.Threading.Interlocked.Increment(ref DynamicDisposeProbe.Count));
            }

            private sealed class Val(int value) : IProbeValue
            {
                public int Value => value;
            }
        }
        """;

    private const string FailingCleanupSource = """
        public sealed class BadCleanup : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.OnDispose(() => throw new System.InvalidOperationException("cleanup integrity lost"));
        }
        """;

    private const string ControlledFailingCleanupSource = """
        public sealed class ControlledBadCleanup : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.OnDispose(() =>
                {
                    if (Cordis.Scripting.Tests.DynamicCleanupGate.ThrowOnCleanup)
                    {
                        throw new System.InvalidOperationException("controlled cleanup integrity lost");
                    }
                });
        }
        """;

    private sealed class PublicationParticipant : IDynamicPackagePublicationParticipant
    {
        private readonly Func<DynamicPackagePublication, ValueTask> _prepare;
        private readonly Func<DynamicPackagePublication, ValueTask> _commit;
        private readonly Func<DynamicPackagePublication, ValueTask> _rollback;

        public PublicationParticipant(
            Func<DynamicPackagePublication, ValueTask>? prepare = null,
            Func<DynamicPackagePublication, ValueTask>? commit = null,
            Func<DynamicPackagePublication, ValueTask>? rollback = null)
        {
            _prepare = prepare ?? (_ => ValueTask.CompletedTask);
            _commit = commit ?? (_ => ValueTask.CompletedTask);
            _rollback = rollback ?? (_ => ValueTask.CompletedTask);
        }

        public ValueTask PrepareAsync(DynamicPackagePublication publication)
            => _prepare(publication);

        public ValueTask CommitAsync(DynamicPackagePublication publication)
            => _commit(publication);

        public ValueTask RollbackAsync(DynamicPackagePublication publication)
            => _rollback(publication);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Context Context { get; } = new();

        public ConcurrentDictionary<string, WeakReference> LoadContexts { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, WeakReference<PluginHandle>> Handles { get; } = new(StringComparer.Ordinal);

        public List<Exception> Alarms { get; } = [];

        public List<DynamicPackagePublication> Publications { get; } = [];

        public DynamicPackageRegistry Registry { get; }

        public Harness()
        {
            Registry = new DynamicPackageRegistry(
                (pluginId, compiled) =>
                {
                    LoadContexts[$"{pluginId}:{Guid.NewGuid():N}"] = new WeakReference(compiled.LoadContext);
                    var handle = Context.Plugin(compiled.CreatePlugin());
                    Handles[pluginId] = new WeakReference<PluginHandle>(handle);
                    return ValueTask.FromResult(handle);
                },
                subscribeStatus: listener => Context.On(FiberLifecycleEvents.Status, listener),
                lifecycleAlarm: (failure, source, correlation) =>
                {
                    Add(Alarms, failure);
                    Context.Events.EmitContained(LifecycleEvents.Error, failure, source, correlation);
                });
            Registry.PublicationChanged += publication =>
            {
                Add(Publications, publication);
                return ValueTask.CompletedTask;
            };
        }

        private static void Add<T>(List<T> list, T item)
        {
            lock (list)
            {
                list.Add(item);
            }
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    [Fact]
    public async Task Define_rejects_appending_to_a_package_owned_by_another_caller()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner-a");

        Assert.Throws<UnauthorizedAccessException>(
            () => harness.Registry.Define("probe", ServiceSource("P2", 2), "owner-b"));
        // agentId 与 ownerKey 一起构成所有权边界：会话身份不同同样拒绝。
        Assert.Throws<UnauthorizedAccessException>(
            () => harness.Registry.Define("probe", ServiceSource("P2", 2), "owner-a", "session-b"));

        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(1, state.Next?.Version);
    }

    [Fact]
    public async Task Host_only_package_never_emits_a_client_publication()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");

        await harness.Registry.RunAsync("probe");
        await harness.Registry.StopAsync("probe");

        Assert.Empty(harness.Publications);
    }

    [Fact]
    public async Task Client_publication_uses_only_the_explicit_client_source()
    {
        await using var harness = new Harness();
        const string clientSource = "export function activate(scope) { scope.provide('probe', 1); }";
        harness.Registry.Define(
            "probe",
            ServiceSource("P1", 1),
            "owner",
            clientSource: clientSource);

        await harness.Registry.RunAsync("probe");

        var publication = Assert.Single(harness.Publications);
        Assert.True(publication.Published);
        Assert.Equal(clientSource, publication.ClientSource);
        Assert.DoesNotContain("Cordis.Plugin", publication.ClientSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Lifecycle_api_shape_matches_the_console_contract()
    {
        // ConsoleApi/产品层调用形状（merge 决议）：owner 边界保留在 Define/Undefine，
        // 其余生命周期入口按 stable plugin id 操作；所有权由 Define/Undefine 的
        // UnauthorizedAccessException 强制（见上方 Define_rejects_* 用例）。
        Assert.NotNull(typeof(DynamicPackageRegistry).GetMethod(
            nameof(DynamicPackageRegistry.Define),
            [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string)]));
        Assert.NotNull(typeof(DynamicPackageRegistry).GetMethod(
            nameof(DynamicPackageRegistry.RunAsync),
            [typeof(string), typeof(CancellationToken)]));
        Assert.NotNull(typeof(DynamicPackageRegistry).GetMethod(
            nameof(DynamicPackageRegistry.RollbackAsync),
            [typeof(string), typeof(CancellationToken)]));
        Assert.NotNull(typeof(DynamicPackageRegistry).GetMethod(
            nameof(DynamicPackageRegistry.StopAsync),
            [typeof(string), typeof(CancellationToken)]));
        Assert.NotNull(typeof(DynamicPackageRegistry).GetMethod(
            nameof(DynamicPackageRegistry.UndefineAsync),
            [typeof(string), typeof(string), typeof(CancellationToken)]));
    }

    [Fact]
    public async Task Undefine_rejects_a_foreign_owner_key()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Registry.UndefineAsync("probe", "owner-b").AsTask());
        Assert.Single(harness.Registry.List());
    }

    [Fact]
    public async Task V2_sync_failure_restores_exact_v1()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await harness.Registry.RunAsync("probe");
        Assert.Equal(DynamicPackagePhase.Active, Assert.Single(harness.Registry.List()).Phase);
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);

        harness.Registry.Define("probe", SyncFailSource, "owner");
        await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, state.Phase);
        Assert.True(state.Running);
        Assert.NotNull(state.LastFailure);
        Assert.Equal(1, state.CurrentVersion);
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);
    }

    [Fact]
    public async Task V2_async_failure_does_not_report_success_and_restores_v1()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await harness.Registry.RunAsync("probe");

        harness.Registry.Define("probe", AsyncFailSource, "owner");
        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("async apply boom", failure.ToString(), StringComparison.Ordinal);
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, state.Phase);
        Assert.True(state.Running);
        Assert.NotNull(state.LastFailure);
        Assert.Equal(1, state.CurrentVersion);
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);
    }

    [Fact]
    public async Task Rollback_failure_restores_v2_and_double_failure_faults()
    {
        await using var harness = new Harness();
        // v1 apply 必失败：rollback 到它构成双重失败场景的前半。
        harness.Registry.Define("probe", SyncFailSource, "owner");
        await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        harness.Registry.Define("probe", ServiceSource("P2", 2), "owner");
        await harness.Registry.RunAsync("probe");
        Assert.Equal(2, harness.Context.Require<IProbeValue>().Value);

        // rollback 目标 v1 失败 → v2 自动恢复，状态仍指向 v2。
        await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RollbackAsync("probe").AsTask());
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, state.Phase);
        Assert.True(state.Running);
        Assert.NotNull(state.LastFailure);
        Assert.Equal(2, state.CurrentVersion);
        Assert.Equal(2, harness.Context.Require<IProbeValue>().Value);

        // cleanup integrity 失败：v3 挂载成功但卸载必失败 → undefine 进入 Faulted。
        harness.Registry.Define("probe", FailingCleanupSource, "owner");
        await harness.Registry.RunAsync("probe");
        await Assert.ThrowsAnyAsync<AggregateException>(
            () => harness.Registry.UndefineAsync("probe", "owner").AsTask());

        var faulted = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Faulted, faulted.Phase);
        Assert.NotNull(faulted.LastFailure);
        Assert.NotEmpty(harness.Alarms);

        // Faulted 后 Run/Rollback fail fast。
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RollbackAsync("probe").AsTask());
    }

    [Fact]
    public async Task Failed_cleanup_keeps_script_owned_and_does_not_request_unload()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", FailingCleanupSource, "owner");
        await harness.Registry.RunAsync("probe");
        await Assert.ThrowsAnyAsync<AggregateException>(() => harness.Registry.StopAsync("probe").AsTask());
        Assert.Equal(DynamicPackagePhase.Faulted, Assert.Single(harness.Registry.List()).Phase);
        // 只有 validation retired；active script 仍由 faulted exact owner 持有。
        Assert.Single(harness.Registry.RetiredAssemblies);
    }

    [Fact]
    public async Task First_run_candidate_cleanup_failure_faults_and_blocks_next_generation()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", FailingCleanupSource, "owner", clientSource: ClientSource);
        var failPublication = true;
        harness.Registry.PublicationChanged += publication =>
        {
            if (publication.Published && failPublication)
            {
                throw new InvalidOperationException("candidate publication failed");
            }

            return ValueTask.CompletedTask;
        };

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("candidate publication failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("cleanup integrity lost", failure.ToString(), StringComparison.Ordinal);
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.Equal(failure.Message, state.LastFailure?.Message);
        failPublication = false;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());
    }

    [Fact]
    public async Task Candidate_cleanup_failure_faults_even_when_old_version_restores()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        harness.Registry.Define("probe", FailingCleanupSource, "owner", clientSource: ClientSource);
        var failV2 = true;
        harness.Registry.PublicationChanged += publication =>
        {
            if (publication.Published && publication.Version == 2 && failV2)
            {
                throw new InvalidOperationException("candidate publication failed");
            }

            return ValueTask.CompletedTask;
        };

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("candidate publication failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("cleanup integrity lost", failure.ToString(), StringComparison.Ordinal);
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.Equal(2, state.CurrentVersion);
        failV2 = false;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());
    }

    [Fact]
    public async Task Restore_candidate_disposal_failure_is_aggregated_and_faults()
    {
        DynamicCleanupGate.ThrowOnCleanup = false;
        try
        {
            await using var harness = new Harness();
            harness.Registry.Define("probe", ControlledFailingCleanupSource, "owner", clientSource: ClientSource);
            await harness.Registry.RunAsync("probe");
            harness.Registry.Define("probe", ServiceSource("P2", 2), "owner", clientSource: ClientSource);
            var rejectV2 = true;
            harness.Registry.PublicationChanged += publication =>
            {
                if (publication.Published && publication.Version == 2 && rejectV2)
                {
                    rejectV2 = false;
                    throw new InvalidOperationException("candidate publication failed");
                }

                if (publication.Published && publication.Version == 1)
                {
                    DynamicCleanupGate.ThrowOnCleanup = true;
                    throw new InvalidOperationException("restore publication failed");
                }

                return ValueTask.CompletedTask;
            };

            var failure = await Assert.ThrowsAsync<AggregateException>(
                () => harness.Registry.RunAsync("probe").AsTask());

            Assert.Contains("candidate publication failed", failure.ToString(), StringComparison.Ordinal);
            Assert.Contains("restore publication failed", failure.ToString(), StringComparison.Ordinal);
            Assert.Contains("controlled cleanup integrity lost", failure.ToString(), StringComparison.Ordinal);
            var state = Assert.Single(harness.Registry.List());
            Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
            Assert.Equal(failure.Message, state.LastFailure?.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => harness.Registry.RunAsync("probe").AsTask());
        }
        finally
        {
            DynamicCleanupGate.ThrowOnCleanup = false;
        }
    }

    [Fact]
    public async Task Pending_package_does_not_lie_about_active_or_client_half()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", PendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");

        Assert.Equal(DynamicPackagePhase.Pending, Assert.Single(harness.Registry.List()).Phase);
        Assert.Equal(DynamicPackagePhase.Pending, Assert.Single(harness.Registry.List()).Phase);
        var publication = Assert.Single(harness.Publications);
        Assert.False(publication.Published);

        await harness.Registry.StopAsync("probe");
        Assert.Equal(2, harness.Publications.Count);
        Assert.False(harness.Publications[^1].Published);
    }

    [Fact]
    public async Task Client_half_publishes_only_on_authoritative_commit()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");

        var publication = Assert.Single(harness.Publications);
        Assert.True(publication.Published);
        Assert.Equal(1, publication.Version);

        // update 失败恢复后，client half 重新指向 old exact 版本。
        harness.Registry.Define("probe", SyncFailSource, "owner", clientSource: ClientSource);
        await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RunAsync("probe").AsTask());
        Assert.Equal(2, harness.Publications.Count);
        Assert.True(harness.Publications[^1].Published);
        Assert.Equal(1, harness.Publications[^1].Version);
    }

    [Fact]
    public async Task Concurrent_defines_allocate_unique_versions()
    {
        await using var harness = new Harness();
        var versions = new ConcurrentBag<int>();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            versions.Add(harness.Registry.Define("probe", ServiceSource("Px", 1), "owner"));
        })));

        Assert.Equal(Enumerable.Range(1, 12).ToHashSet(), versions.ToHashSet());
    }

    [Fact]
    public async Task Concurrent_run_and_stop_leave_a_single_verifiable_outcome()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
        {
            try
            {
                if (index % 2 == 0)
                {
                    await harness.Registry.RunAsync("probe");
                }
                else
                {
                    await harness.Registry.StopAsync("probe");
                }
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
            {
                // 线性化后的终态竞争按门语义落一个可验证结果；停止撤回 in-flight
                // run 的 OCE（main 的 ownership 语义）同样是可验证终态。
            }
        })));

        var state = Assert.Single(harness.Registry.List());
        Assert.True(
            state.Phase is DynamicPackagePhase.Active
                or DynamicPackagePhase.Stopped
                or DynamicPackagePhase.Failed,
            $"unexpected phase {state.Phase}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Twenty_updates_release_validation_and_candidate_alcs_on_undefine_or_dispose(bool dispose)
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await harness.Registry.RunAsync("probe");
        for (var version = 2; version <= 21; version++)
        {
            harness.Registry.Define("probe", ServiceSource($"P{version}", version), "owner");
            await harness.Registry.RunAsync("probe");
        }

        if (dispose)
        {
            await harness.Registry.DisposeAsync();
        }
        else
        {
            Assert.True(await harness.Registry.UndefineAsync("probe", "owner"));
            Assert.Empty(harness.Registry.List());
        }

        // 验证产物同样归 registry 负责，不能只统计 mount callback 看见的 candidate。
        var retired = harness.Registry.RetiredAssemblies;
        Assert.Equal(42, retired.Count);
        Assert.Equal(42, retired.Select(item => item.Generation).Distinct().Count());
        Assert.All(retired, item =>
        {
            Assert.Equal("probe", item.PackageId);
            Assert.True(item.UnloadRequested);
        });
        var contexts = retired.Select(item => item.Context).ToArray();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (contexts.All(weak => !weak.IsAlive))
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.All(contexts, weak => Assert.False(weak.IsAlive));
    }

    [Fact]
    public async Task Retained_dynamic_delegate_warns_with_exact_metadata_then_reclaims_after_release()
    {
        await using var context = new Context();
        var alarms = new List<(string Source, string Message)>();
        await context.Plugin(new LifecycleSupervisorPlugin()).Completion;
        var supervisor = context.Require<ILifecycleSupervisor>();
        await using var registry = new DynamicPackageRegistry(
            (_, script) => ValueTask.FromResult(context.Plugin(script.CreatePlugin())),
            lifecycleAlarm: (error, source, correlation) =>
            {
                alarms.Add((source, error.Message));
                context.Events.EmitContained(LifecycleEvents.Error, error, source, correlation);
            });
        registry.Define("retained", """
            public sealed class RetainedDelegate : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("dynamic-test/pin", new System.Action(() => { }));
            }
            """, "owner");
        Action? retained = null;
        using var pin = context.On<Action>("dynamic-test/pin", callback => retained = callback);
        await registry.RunAsync("retained");
        await registry.StopAsync("retained");
        Assert.NotNull(retained);
        var snapshot = registry.RetiredAssemblies;
        var artifact = snapshot.Single(entry => entry.Generation == 2);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.True(artifact.IsRetained);
        registry.CheckRetainedContexts(TimeSpan.Zero);
        Assert.Contains(alarms, alarm => alarm.Source == "dynamic-package:retained"
            && alarm.Message.Contains("generation 2", StringComparison.Ordinal));
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        Assert.All(supervisor.Snapshot().Incidents, incident => Assert.Equal(LifecycleSeverity.Faulted, incident.Severity));
        var incident = Assert.Single(supervisor.Snapshot().Incidents, item => item.ArtifactGeneration == 2);
        Assert.Equal("retained", incident.PackageId);
        Assert.Equal(artifact.Source, incident.ArtifactId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.RunAsync("retained").AsTask());
        var count = alarms.Count;
        registry.CheckRetainedContexts(TimeSpan.Zero);
        Assert.Equal(count, alarms.Count);
        retained = null;
        for (var attempt = 0; attempt < 12 && snapshot.Any(entry => entry.IsRetained); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(25);
        }
        Assert.All(snapshot, entry => Assert.False(entry.IsRetained));
        GC.KeepAlive(snapshot);
    }

    [Fact]
    public async Task Failed_candidate_and_restored_scripts_have_distinct_retirement_generations()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await harness.Registry.RunAsync("probe");
        harness.Registry.Define("probe", AsyncFailSource, "owner");
        await Assert.ThrowsAsync<PluginApplyException>(() => harness.Registry.RunAsync("probe").AsTask());
        Assert.Equal(4, harness.Registry.RetiredAssemblies.Count);
        await harness.Registry.StopAsync("probe");
        var retired = harness.Registry.RetiredAssemblies;
        Assert.Equal(5, retired.Count);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, retired.Select(entry => entry.Generation).Order());
    }

    [Fact]
    public async Task Dispose_aggregates_cleanup_failures_and_then_fails_fast()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", FailingCleanupSource, "owner");
        await harness.Registry.RunAsync("probe");

        var disposal = await Assert.ThrowsAnyAsync<AggregateException>(
            () => harness.Registry.DisposeAsync().AsTask());
        Assert.Contains("cleanup integrity lost", disposal.ToString(), StringComparison.Ordinal);
        Assert.NotEmpty(harness.Alarms);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => harness.Registry.RunAsync("probe").AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => harness.Registry.StopAsync("probe").AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => harness.Registry.RollbackAsync("probe").AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => harness.Registry.UndefineAsync("probe", "owner").AsTask());
        Assert.Throws<ObjectDisposedException>(
            () => harness.Registry.Define("probe", ServiceSource("Px", 1), "owner"));
        Assert.Throws<ObjectDisposedException>(() => harness.Registry.List());
    }

    [Fact]
    public async Task Undefine_failure_clears_removal_bookkeeping_allowing_retry_and_redefinition()
    {
        // #417：插件 cleanup 第一次失败 → UndefineAsync 抛错；cleanup 恢复正常后再次 UndefineAsync 成功，之后同 id 可以重新 Define/Run。
        try
        {
            await using var harness = new Harness();
            harness.Registry.Define("probe", ControlledFailingCleanupSource, "owner");
            await harness.Registry.RunAsync("probe");

            // 第一次 cleanup 失败
            DynamicCleanupGate.ThrowOnCleanup = true;
            var failure = await Assert.ThrowsAsync<AggregateException>(
                () => harness.Registry.UndefineAsync("probe", "owner").AsTask());
            Assert.Contains("controlled cleanup integrity lost", failure.ToString(), StringComparison.Ordinal);

            // 修复前：package.Removal 保持未清理的 faulted TaskCompletionSource，
            // 导致再次 UndefineAsync 永久 join 同一异常，且无法重新 Define/Run。
            // 修复后：package.Removal 被清理，恢复正常后重试 UndefineAsync 成功
            DynamicCleanupGate.ThrowOnCleanup = false;
            var removed = await harness.Registry.UndefineAsync("probe", "owner");
            Assert.True(removed);
            Assert.Empty(harness.Registry.List());

            // 之后同 id 可以重新 Define / Run
            harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
            await harness.Registry.RunAsync("probe");
            var state = Assert.Single(harness.Registry.List());
            Assert.Equal(DynamicPackagePhase.Active, state.Phase);
            Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);
        }
        finally
        {
            DynamicCleanupGate.ThrowOnCleanup = false;
        }
    }

    [Fact]
    public async Task State_matches_real_fiber_phase_and_stop_removes_effects()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner");
        await harness.Registry.RunAsync("probe");
        var active = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, active.Phase);
        Assert.NotNull(active.RunId);

        await harness.Registry.StopAsync("probe");
        await harness.Registry.StopAsync("probe");

        var stopped = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Stopped, stopped.Phase);
        Assert.Null(stopped.RunId);
        // run generation 的 effects 已全部消失。
        Assert.False(harness.Context.Has<IProbeValue>());

        // 再 run（restart）：state 回 Active。
        await harness.Registry.RunAsync("probe");
        Assert.Equal(DynamicPackagePhase.Active, Assert.Single(harness.Registry.List()).Phase);
    }
    [Fact]
    public async Task Publication_participant_failure_rolls_back_server_and_restores_v1()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);

        var failV2 = true;
        harness.Registry.PublicationChanged += publication =>
        {
            if (publication.Published && publication.Version == 2 && failV2)
            {
                throw new InvalidOperationException("client publish failed");
            }

            return ValueTask.CompletedTask;
        };
        harness.Registry.Define("probe", ServiceSource("P2", 2), "owner", clientSource: ClientSource);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());
        Assert.Contains("last-good version was restored", failure.Message, StringComparison.Ordinal);

        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, state.Phase);
        Assert.True(state.Running);
        Assert.NotNull(state.LastFailure);
        Assert.Equal(1, state.CurrentVersion);
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);
    }

    [Fact]
    public async Task Publication_prepare_failure_keeps_the_old_authority_snapshot()
    {
        await using var harness = new Harness();
        harness.Registry.Define(
            "probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        var old = Assert.Single(harness.Registry.List());

        DynamicPackageState? observedDuringPrepare = null;
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            prepare: publication =>
            {
                if (publication.Version == 2)
                {
                    observedDuringPrepare = Assert.Single(harness.Registry.List());
                    throw new InvalidOperationException("prepare rejected v2");
                }

                return ValueTask.CompletedTask;
            }));
        harness.Registry.Define(
            "probe", ServiceSource("P2", 2), "owner", clientSource: ClientSource);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.NotNull(observedDuringPrepare);
        Assert.Equal(old.CurrentVersion, observedDuringPrepare.CurrentVersion);
        Assert.Equal(old.RunId, observedDuringPrepare.RunId);
        Assert.Equal(old.Generation, observedDuringPrepare.Generation);
        Assert.Equal(old.Phase, observedDuringPrepare.Phase);
    }

    [Fact]
    public async Task Publication_prepare_failure_rolls_back_only_successfully_prepared_participants()
    {
        await using var harness = new Harness();
        var order = new List<string>();
        using var first = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            prepare: _ =>
            {
                order.Add("prepare:first");
                return ValueTask.CompletedTask;
            },
            rollback: _ =>
            {
                order.Add("rollback:first");
                return ValueTask.CompletedTask;
            }));
        using var second = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            prepare: _ =>
            {
                order.Add("prepare:second");
                throw new InvalidOperationException("prepare failed without side effects");
            },
            rollback: _ =>
            {
                order.Add("rollback:second");
                return ValueTask.CompletedTask;
            }));
        harness.Registry.Define(
            "probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Equal(["prepare:first", "prepare:second", "rollback:first"], order);
    }

    [Fact]
    public async Task Publication_transaction_rolls_back_every_prepared_participant_in_reverse()
    {
        await using var harness = new Harness();
        var order = new List<string>();
        using var first = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ =>
            {
                order.Add("commit:first");
                return ValueTask.CompletedTask;
            },
            rollback: _ =>
            {
                order.Add("rollback:first");
                return ValueTask.CompletedTask;
            }));
        using var second = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ =>
            {
                order.Add("commit:second");
                throw new InvalidOperationException("second commit failed after side effects");
            },
            rollback: _ =>
            {
                order.Add("rollback:second");
                return ValueTask.CompletedTask;
            }));
        using var third = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ =>
            {
                order.Add("commit:third");
                return ValueTask.CompletedTask;
            },
            rollback: _ =>
            {
                order.Add("rollback:third");
                return ValueTask.CompletedTask;
            }));
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("second commit failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            ["commit:first", "commit:second", "rollback:third", "rollback:second", "rollback:first"],
            order);
        Assert.Equal(DynamicPackagePhase.Failed, Assert.Single(harness.Registry.List()).Phase);
        Assert.False(harness.Context.Has<IProbeValue>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compensated_publication_failure_always_has_one_typed_incident(bool lastGood)
    {
        await using var harness = new Harness();
        await harness.Context.Plugin(new LifecycleSupervisorPlugin()).Completion;
        var supervisor = harness.Context.Require<ILifecycleSupervisor>();
        if (lastGood)
        {
            harness.Registry.Define("probe", ServiceSource("Good", 1), "owner", clientSource: ClientSource);
            await harness.Registry.RunAsync("probe");
        }
        var candidate = lastGood ? 2 : 1;
        var primary = new InvalidOperationException("publication primary");
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: publication => publication.Version == candidate && publication.Published
                ? ValueTask.FromException(primary) : ValueTask.CompletedTask));
        harness.Registry.Define("probe", ServiceSource("Candidate", 2), "owner", clientSource: ClientSource);
        var awaited = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Registry.RunAsync("probe").AsTask());
        Assert.Same(primary, lastGood ? awaited.InnerException : awaited);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(lastGood ? LifecycleSeverity.Recoverable : LifecycleSeverity.Degraded, incident.Severity);
        Assert.Equal("probe", incident.PackageId);
    }

    [Fact]
    public async Task Failed_dynamic_apply_and_package_report_are_one_incident()
    {
        await using var harness = new Harness();
        await harness.Context.Plugin(new LifecycleSupervisorPlugin()).Completion;
        var supervisor = harness.Context.Require<ILifecycleSupervisor>();
        harness.Registry.Define("probe", SyncFailSource, "owner");
        await Assert.ThrowsAsync<PluginApplyException>(() => harness.Registry.RunAsync("probe").AsTask());
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal("probe", incident.PackageId);
        Assert.NotNull(incident.FiberId);
    }

    [Fact]
    public async Task Failure_correlation_is_captured_before_completion_and_cleared_on_new_desired_generation()
    {
        await using var context = new Context();
        var primary = new InvalidOperationException("same exception, different activations");
        var fail = true;
        var handle = context.Plugin(Plugin.From(_ =>
        {
            if (fail) throw primary;
        }));
        var property = typeof(PluginHandle).GetProperty("FailureCorrelation");
        Assert.NotNull(property);
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        var first = Assert.IsType<LifecycleCorrelation>(property.GetValue(handle));
        Assert.Equal(handle.FiberId, first.Identity);
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.RestartAsync().AsTask());
        var second = Assert.IsType<LifecycleCorrelation>(property.GetValue(handle));
        Assert.NotEqual(first.IncidentId, second.IncidentId);
        Assert.True(second.Generation > first.Generation);
        fail = false;
        await handle.RestartAsync();
        Assert.Null(property.GetValue(handle));
        Assert.True(handle.IsActive);
        await handle.DisposeAsync();
        Assert.Null(property.GetValue(handle));
    }

    [Fact]
    public async Task Retention_fence_prevents_pending_handle_reactivation_and_active_publication()
    {
        await using var harness = new Harness();
        Action? pinned = null;
        using var pin = harness.Context.On<Action>("pin-retention", value => pinned = value);
        harness.Registry.Define("leak", """
            public sealed class Leak : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("pin-retention", new System.Action(() => {}));
            }
            """, "owner");
        await harness.Registry.RunAsync("leak");
        await harness.Registry.StopAsync("leak");
        harness.Registry.Define("pending", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("pending");
        Assert.True(harness.Handles["pending"].TryGetTarget(out var exact));
        harness.Registry.CheckRetainedContexts(TimeSpan.Zero);
        var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
        await gate.Completion;
        await exact!.AwaitSettledAsync();
        Assert.False(exact.IsActive);
        Assert.Equal(DynamicPackagePhase.Faulted, harness.Registry.List().Single(item => item.PluginId == "pending").Phase);
        Assert.DoesNotContain(harness.Publications, item => item.PluginId == "pending" && item.Published);
        Assert.NotNull(harness.Registry.List().Single(item => item.PluginId == "pending").LastFailure);
        await harness.Registry.StopAsync("pending");
        Assert.True(await harness.Registry.UndefineAsync("pending", "owner"));
        Assert.DoesNotContain(harness.Registry.List(), item => item.PluginId == "pending");
        pinned = null;
        await harness.Registry.DisposeAsync();
    }

    [Fact]
    public async Task Retention_fence_during_admitted_apply_prevents_client_commit_and_drains_exact_owner()
    {
        await using var context = new Context();
        Action? pinned = null;
        using var pin = context.On<Action>("pin-inflight", value => pinned = value);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = 0;
        PluginHandle? exact = null;
        await using var registry = new DynamicPackageRegistry((id, script) =>
        {
            if (id == "leak") return ValueTask.FromResult(context.Plugin(script.CreatePlugin()));
            exact = context.Plugin(Plugin.From(async owner =>
            {
                owner.OnDispose(() => Interlocked.Increment(ref cleaned));
                entered.SetResult();
                await release.Task;
                owner.Scope.Cancellation.ThrowIfCancellationRequested();
            }));
            return ValueTask.FromResult(exact);
        });
        var published = new List<DynamicPackagePublication>();
        registry.PublicationChanged += fact => { published.Add(fact); return ValueTask.CompletedTask; };
        registry.Define("leak", """
            public sealed class Leak : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("pin-inflight", new System.Action(() => {}));
            }
            """, "owner");
        await registry.RunAsync("leak");
        await registry.StopAsync("leak");
        registry.Define("candidate", ServiceSource("Candidate", 1), "owner", clientSource: ClientSource);
        var run = registry.RunAsync("candidate").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            registry.CheckRetainedContexts(TimeSpan.Zero);
            Assert.True(exact!.IsDisposed);
            Assert.False(run.IsCompleted);
            Assert.Equal(DynamicPackagePhase.Faulted, registry.List().Single(item => item.PluginId == "candidate").Phase);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        await registry.StopAsync("candidate");
        Assert.Equal(1, cleaned);
        Assert.DoesNotContain(published, item => item.Published);
        Assert.False(exact!.IsActive);
        GC.KeepAlive(pinned);
    }

    [Fact]
    public async Task Retention_fence_during_blocked_publication_commits_no_authority()
    {
        DynamicDisposeProbe.Reset();
        await using var context = new Context();
        Action? pinned = null;
        using var pin = context.On<Action>("pin-fence-publication", value => pinned = value);
        PluginHandle? exact = null;
        await using var registry = new DynamicPackageRegistry((id, script) =>
        {
            if (id == "leak")
            {
                return ValueTask.FromResult(context.Plugin(script.CreatePlugin()));
            }

            exact = context.Plugin(script.CreatePlugin());
            return ValueTask.FromResult(exact);
        });
        var published = new List<DynamicPackagePublication>();
        registry.PublicationChanged += fact => { published.Add(fact); return ValueTask.CompletedTask; };
        registry.Define("leak", """
            public sealed class Leak : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("pin-fence-publication", new System.Action(() => {}));
            }
            """, "owner");
        await registry.RunAsync("leak");
        await registry.StopAsync("leak");
        registry.Define("candidate", CountingServiceSource(1), "owner", clientSource: ClientSource);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var participant = registry.RegisterPublicationParticipant(new PublicationParticipant(
            prepare: publication =>
            {
                if (publication.PluginId == "candidate" && publication.Published)
                {
                    entered.TrySetResult();
                    return new ValueTask(release.Task);
                }

                return ValueTask.CompletedTask;
            }));

        var run = registry.RunAsync("candidate").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            registry.CheckRetainedContexts(TimeSpan.Zero);
            // fence 必须在 publication 窗口内仍能终止 live candidate 并同步暴露 Faulted。
            Assert.True(exact!.IsDisposed);
            Assert.Equal(DynamicPackagePhase.Faulted,
                registry.List().Single(item => item.PluginId == "candidate").Phase);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        var state = registry.List().Single(item => item.PluginId == "candidate");
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.False(state.Running);
        Assert.False(exact!.IsActive);
        Assert.Equal(1, Volatile.Read(ref DynamicDisposeProbe.Count));
        Assert.DoesNotContain(published, item => item.PluginId == "candidate" && item.Published);
        pinned = null;
    }

    [Fact]
    public async Task Retention_fence_during_restore_settle_never_commits_disposed_authority()
    {
        DynamicDisposeProbe.Reset();
        await using var context = new Context();
        Action? pinned = null;
        using var pin = context.On<Action>("pin-fence-restore", value => pinned = value);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modes = new Queue<string>();
        PluginHandle? exact = null;
        await using var registry = new DynamicPackageRegistry((id, script) =>
        {
            if (id == "leak")
            {
                return ValueTask.FromResult(context.Plugin(script.CreatePlugin()));
            }

            var mode = modes.Count > 0 ? modes.Dequeue() : "normal";
            exact = context.Plugin(Plugin.From(async owner =>
            {
                owner.OnDispose(() => System.Threading.Interlocked.Increment(ref DynamicDisposeProbe.Count));
                if (mode == "fail")
                {
                    throw new System.InvalidOperationException("candidate apply boom");
                }

                if (mode == "block")
                {
                    entered.TrySetResult();
                    await release.Task;
                    owner.Scope.Cancellation.ThrowIfCancellationRequested();
                }
            }));
            return ValueTask.FromResult(exact);
        });
        registry.Define("leak", """
            public sealed class Leak : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("pin-fence-restore", new System.Action(() => {}));
            }
            """, "owner");
        await registry.RunAsync("leak");
        await registry.StopAsync("leak");
        registry.Define("probe", """
            public sealed class Once : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context) { }
            }
            """, "owner", clientSource: ClientSource);
        await registry.RunAsync("probe");
        Assert.Equal(DynamicPackagePhase.Active, registry.List().Single(item => item.PluginId == "probe").Phase);
        registry.Define("probe", SyncFailSource, "owner", clientSource: ClientSource);
        modes.Enqueue("fail");
        modes.Enqueue("block");

        var run = registry.RunAsync("probe").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            registry.CheckRetainedContexts(TimeSpan.Zero);
            // fence 必须在 restore settle 期间终止被恢复的 handle 并同步暴露 Faulted。
            Assert.True(exact!.IsDisposed);
            Assert.Equal(DynamicPackagePhase.Faulted,
                registry.List().Single(item => item.PluginId == "probe").Phase);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        var state = registry.List().Single(item => item.PluginId == "probe");
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.False(state.Running);
        Assert.False(exact!.IsActive);
        // v1 首挂载、v2 失败 candidate、被终止的 restore handle 各清理恰好一次。
        Assert.Equal(3, Volatile.Read(ref DynamicDisposeProbe.Count));
        pinned = null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deferred_real_failed_fiber_uses_exact_correlation(bool cleanupFails)
    {
        // cleanupFails=true 会留下永久 cleanup 残留：harness 销毁必须如实失败，
        // 不能用 await using 静默吞掉。
        var harness = new Harness();
        try
        {
            await harness.Context.Plugin(new LifecycleSupervisorPlugin()).Completion;
            var supervisor = harness.Context.Require<ILifecycleSupervisor>();
            var source = $$"""
                public sealed class DeferredFailure : Cordis.IPlugin
                {
                    public System.Collections.Generic.IReadOnlyList<System.Type> Inject
                        => new[] { typeof(Cordis.Scripting.Tests.IDynamicActivationGate) };
                    public System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context context)
                    {
                        {{(cleanupFails ? "context.OnDispose(() => throw new System.InvalidOperationException(\"cleanup failure\"));" : "")}}
                        throw new System.InvalidOperationException("deferred failure");
                    }
                }
                """;
            harness.Registry.Define("probe", source, "owner", clientSource: ClientSource);
            await harness.Registry.RunAsync("probe");
            Assert.True(harness.Handles["probe"].TryGetTarget(out var handle));
            FiberStatusFact? failed = null;
            using var listener = harness.Context.On<FiberStatusFact>(FiberLifecycleEvents.Status,
                fact => { if (fact.FiberId == handle!.FiberId && fact.Phase == FiberPhase.Failed) failed = fact; });
            var retraction = ExpectPublicationAsync(harness.Registry,
                cleanupFails ? DynamicPackagePhase.Faulted : DynamicPackagePhase.Failed);
            var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
            await Assert.ThrowsAnyAsync<Exception>(() => gate.Completion);
            var withdrawn = await retraction;
            Assert.NotNull(failed);
            Assert.NotNull(failed.Correlation);
            var incident = Assert.Single(supervisor.Snapshot().Incidents);
            Assert.Equal(failed.Correlation.IncidentId, incident.CorrelationId);
            Assert.Equal(handle!.FiberId, incident.FiberId);
            Assert.Equal("probe", incident.PackageId);
            Assert.Equal(cleanupFails ? LifecycleSeverity.Faulted : LifecycleSeverity.Degraded, incident.Severity);
            Assert.False(withdrawn.Published);
        }
        finally
        {
            if (cleanupFails)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => harness.DisposeAsync().AsTask());
            }
            else
            {
                await harness.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Publication_failure_message_cannot_forge_compensation_loss()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: publication => publication.Version == 2
                ? ValueTask.FromException(new AggregateException(
                    "Dynamic package publication failed and compensation also failed.",
                    new InvalidOperationException("ordinary commit failure")))
                : ValueTask.CompletedTask));
        harness.Registry.Define("probe", ServiceSource("P2", 2), "owner", clientSource: ClientSource);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Registry.RunAsync("probe").AsTask());
        Assert.Equal(DynamicPackagePhase.Active, Assert.Single(harness.Registry.List()).Phase);
        Assert.Equal(1, harness.Context.Require<IProbeValue>().Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_stop_and_undefine_or_dispose_remove_exact_admitted_run_effects(bool dispose)
    {
        await using var context = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCount = 0;
        PluginHandle? exact = null;
        await using var registry = new DynamicPackageRegistry(async (_, script) =>
        {
            exact = context.Plugin(Plugin.From(async owner =>
            {
                owner.OnDispose(() => Interlocked.Increment(ref cleanupCount));
                entered.SetResult();
                await release.Task;
                owner.Plugin(script.CreatePlugin());
            }));
            await exact.Completion;
            return exact;
        });
        registry.Define("probe", ServiceSource("ConcurrentProbe", 1), "owner");
        var run = registry.RunAsync("probe").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = registry.StopAsync("probe").AsTask();
        var final = dispose ? registry.DisposeAsync().AsTask() : registry.UndefineAsync("probe", "owner").AsTask();
        Assert.False(run.IsCompleted);
        Assert.False(stop.IsCompleted);
        Assert.False(final.IsCompleted);
        Assert.Equal(0, cleanupCount);
        release.SetResult();
        // Stop/Undefine/Dispose 撤回 in-flight 事务的 publication 准入（agent-scoped
        // ownership 语义）：run 以撤回 OCE 结算，不报告成功；停止/删除/处置 join
        // 同一完整 drain 后完成，exact 运行效果被移除。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(stop, final).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cleanupCount);
        Assert.NotNull(exact);
        Assert.False(exact.IsActive);
        Assert.False(context.Has<IProbeValue>());
        Assert.Equal(2, registry.RetiredAssemblies.Count);
        if (!dispose) Assert.Empty(registry.List());
    }

    [Fact]
    public async Task Publication_compensation_and_candidate_cleanup_failures_are_both_preserved()
    {
        await using var harness = new Harness();
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ => throw new InvalidOperationException("commit failed after side effects"),
            rollback: _ => throw new InvalidOperationException("compensation failed")));
        harness.Registry.Define(
            "probe", FailingCleanupSource, "owner", clientSource: ClientSource);

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("commit failed after side effects", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("compensation failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("cleanup integrity lost", failure.ToString(), StringComparison.Ordinal);
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.Equal(failure.Message, state.LastFailure?.Message);
    }

    [Fact]
    public async Task Publication_compensation_failure_faults_and_aggregates()
    {
        await using var harness = new Harness();
        await harness.Context.Plugin(new LifecycleSupervisorPlugin()).Completion;
        var supervisor = harness.Context.Require<ILifecycleSupervisor>();
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ => throw new InvalidOperationException("commit failed after side effects"),
            rollback: _ => throw new InvalidOperationException("compensation failed")));
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        Assert.Contains("commit failed after side effects", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("compensation failed", failure.ToString(), StringComparison.Ordinal);
        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Faulted, state.Phase);
        Assert.Equal(failure.Message, state.LastFailure?.Message);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.Equal("probe", incident.PackageId);
        Assert.NotNull(incident.PackageGeneration);
        Assert.Null(incident.ArtifactGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Registry.RunAsync("probe").AsTask());
    }

    [Fact]
    public async Task Publication_commit_observes_immutable_committed_snapshot()
    {
        await using var harness = new Harness();
        DynamicPackageState? observed = null;
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: _ =>
            {
                observed = Assert.Single(harness.Registry.List());
                return ValueTask.CompletedTask;
            }));
        harness.Registry.Define("probe", ServiceSource("P1", 1), "owner", clientSource: ClientSource);

        var runId = await harness.Registry.RunAsync("probe");

        Assert.Equal(DynamicPackagePhase.Active, Assert.Single(harness.Registry.List()).Phase);
        Assert.NotNull(observed);
        Assert.Equal(DynamicPackagePhase.Active, observed.Phase);
        Assert.Equal(1, observed.CurrentVersion);
        Assert.Equal(runId, observed.RunId);
        Assert.Equal(1, observed.Generation);
    }

    [Fact]
    public async Task Pending_handle_transitions_publish_and_retract_exact_generation()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        Assert.Equal(DynamicPackagePhase.Pending, Assert.Single(harness.Registry.List()).Phase);
        Assert.False(Assert.Single(harness.Publications).Published);
        var activation = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Active);
        var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
        await gate.Completion;
        Assert.True(harness.Handles["probe"].TryGetTarget(out var handle));
        await handle.AwaitSettledAsync();
        var published = await activation;

        Assert.True(published.Published);
        Assert.Equal(1, published.Version);
        Assert.Equal(DynamicPackagePhase.Active, Assert.Single(harness.Registry.List()).Phase);

        var retraction = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Pending);
        await gate.DisposeAsync();
        var withdrawn = await retraction;

        Assert.False(withdrawn.Published);
        Assert.Equal(1, withdrawn.Version);
    }

    [Fact]
    public async Task Deferred_committed_failure_retracts_client_half_and_surfaces_detached_failure()
    {
        await using var harness = new Harness();
        harness.Registry.Define(
            "probe", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        Assert.True(harness.Handles["probe"].TryGetTarget(out var handle));

        var activation = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Active);
        var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
        await gate.Completion;
        await handle.AwaitSettledAsync();
        await activation;

        var failure = new InvalidOperationException("deferred boom");
        var retraction = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Failed);
        await harness.Context.Events.EmitAsync(
            FiberLifecycleEvents.Status,
            new FiberStatusFact
            {
                FiberId = handle.FiberId,
                PluginTypeName = "deferred-probe",
                Generation = long.MaxValue,
                Phase = FiberPhase.Failed,
                Failure = failure,
            });
        var withdrawn = await retraction;

        var state = Assert.Single(harness.Registry.List());
        Assert.False(state.Running);
        Assert.Equal("deferred boom", state.LastFailure?.Message);
        Assert.False(withdrawn.Published);
    }

    [Fact]
    public async Task Deferred_cleanup_integrity_failure_faults_and_retracts_client_half()
    {
        await using var harness = new Harness();
        harness.Registry.Define(
            "probe", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        Assert.True(harness.Handles["probe"].TryGetTarget(out var handle));

        var activation = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Active);
        var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
        await gate.Completion;
        await handle.AwaitSettledAsync();
        await activation;

        var failure = new PluginApplyException(
            new ActivationGateProvider(),
            new InvalidOperationException("deferred cleanup boom"),
            cleanupFailed: true);
        var retraction = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Faulted);
        await harness.Context.Events.EmitAsync(
            FiberLifecycleEvents.Status,
            new FiberStatusFact
            {
                FiberId = handle.FiberId,
                PluginTypeName = "deferred-cleanup-probe",
                Generation = long.MaxValue,
                Phase = FiberPhase.Failed,
                Failure = failure,
            });
        var withdrawn = await retraction;

        var state = Assert.Single(harness.Registry.List());
        Assert.False(state.Running);
        Assert.Contains("deferred cleanup boom", state.LastFailure?.Message, StringComparison.Ordinal);
        Assert.False(withdrawn.Published);
    }

    [Fact]
    public async Task Restored_pending_authority_retains_failure_and_later_publishes_client_source()
    {
        await using var harness = new Harness();
        harness.Registry.Define(
            "probe", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        harness.Registry.Define(
            "probe", SyncFailSource, "owner", clientSource: "export const rejected = true;");

        await Assert.ThrowsAsync<PluginApplyException>(
            () => harness.Registry.RunAsync("probe").AsTask());

        var restored = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Pending, restored.Phase);
        Assert.False(restored.Running);
        Assert.NotNull(restored.LastFailure);
        Assert.False(harness.Publications[^1].Published);
        Assert.Equal(ClientSource, harness.Publications[^1].ClientSource);

        var activation = ExpectPublicationAsync(harness.Registry, DynamicPackagePhase.Active);
        var gate = harness.Context.Provide<IDynamicActivationGate>(new ActivationGate());
        await gate.Completion;
        Assert.True(harness.Handles["probe"].TryGetTarget(out var handle));
        await handle.AwaitSettledAsync();
        var published = await activation;

        var active = Assert.Single(harness.Registry.List());
        Assert.True(active.Running);
        Assert.NotNull(active.LastFailure);
        Assert.True(published.Published);
        Assert.Equal(ClientSource, published.ClientSource);
    }

    [Fact]
    public async Task Stale_pending_handle_transition_cannot_take_over_new_generation()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", DynamicPendingSource, "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        var firstRunId = Assert.Single(harness.Registry.List()).RunId;
        harness.Registry.Define("probe", ServiceSource("P2", 2), "owner", clientSource: ClientSource);
        var secondRunId = await harness.Registry.RunAsync("probe");
        var publicationsBeforeGate = harness.Publications.Count;

        var provider = harness.Context.Plugin(new ActivationGateProvider());
        await provider.Completion;
        await provider.AwaitSettledAsync();
        await Task.Delay(50);

        var state = Assert.Single(harness.Registry.List());
        Assert.Equal(DynamicPackagePhase.Active, state.Phase);
        Assert.Equal(2, state.CurrentVersion);
        Assert.Equal(secondRunId, state.RunId);
        Assert.NotEqual(firstRunId, state.RunId);
        Assert.Equal(publicationsBeforeGate, harness.Publications.Count);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Alarm_callback_failure_cannot_replace_authoritative_lifecycle_failure()
    {
        await using var context = new Context();
        var registry = new DynamicPackageRegistry(
            (_, compiled) => ValueTask.FromResult(context.Plugin(compiled.CreatePlugin())),
            (_, _) => throw new InvalidOperationException("alarm callback failed"));
        registry.Define("probe", SyncFailSource, "owner");

        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => registry.RunAsync("probe").AsTask());

        Assert.Contains("apply boom", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("alarm callback failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(DynamicPackagePhase.Failed, Assert.Single(registry.List()).Phase);
        await registry.DisposeAsync();
    }

    [Fact]
    public async Task Metadata_reflects_agent_scoped_versions_and_run_state()
    {
        // dynamicCordisRunner/inventory 的注册表语义（Web.Client DynamicRunnerRemoteFace
        // 的投影输入）：agentId 参与所有权边界，Versions/Current/Next/Running/RunId
        // 与 List 的 authority 一致，不泄漏源码。
        await using var harness = new Harness();
        harness.Registry.Define("owned", ServiceSource("P1", 1), "owner", agentId: "session-id");
        var runId = await harness.Registry.RunAsync("owned");
        harness.Registry.Define("owned", ServiceSource("P2", 2), "owner", agentId: "session-id");
        harness.Registry.Define("pure-cordis", ServiceSource("P3", 3), "console");

        var owned = Assert.Single(harness.Registry.Metadata(), row => row.PluginId == "owned");
        Assert.Equal("owner", owned.OwnerKey);
        Assert.Equal("session-id", owned.AgentId);
        Assert.Equal([1, 2], owned.Versions);
        Assert.Equal(1, owned.CurrentVersion);
        Assert.Equal(2, owned.NextVersion);
        Assert.True(owned.Running);
        Assert.Equal(runId, owned.RunId);
        var cordisOnly = Assert.Single(harness.Registry.Metadata(), row => row.PluginId == "pure-cordis");
        Assert.Null(cordisOnly.AgentId);
        Assert.Null(cordisOnly.RunId);
        Assert.False(cordisOnly.Running);
        // agentId 不同的调用方不能追加同名包。
        Assert.Throws<UnauthorizedAccessException>(
            () => harness.Registry.Define("owned", ServiceSource("P4", 4), "owner", agentId: "session-b"));
    }

    private sealed class ActivationGate : IDynamicActivationGate;

    private sealed class ActivationGateProvider : Plugin
    {
        protected override void Apply(Context context)
            => context.Provide<IDynamicActivationGate>(new ActivationGate());
    }

    // S-5 / A-33. The registry publishes its snapshot before notifying the client.
    // Subscribe before triggering a transition. A previous receipt cannot satisfy this wait.
    private static async Task<DynamicPackagePublication> ExpectPublicationAsync(
        DynamicPackageRegistry registry, DynamicPackagePhase expected)
    {
        var next = new TaskCompletionSource<DynamicPackagePublication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask Capture(DynamicPackagePublication publication)
        {
            next.TrySetResult(publication);
            return ValueTask.CompletedTask;
        }

        registry.PublicationChanged += Capture;
        try
        {
            var publication = await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var state = Assert.Single(registry.List());
            Assert.Equal(expected, state.Phase);
            Assert.Equal(state.PluginId, publication.PluginId);
            Assert.Equal(state.CurrentVersion, publication.Version);
            Assert.Equal(state.RunId, publication.RunId);
            Assert.Equal(expected == DynamicPackagePhase.Active, publication.Published);
            return publication;
        }
        finally
        {
            registry.PublicationChanged -= Capture;
        }
    }

    [Fact]
    public async Task Concurrent_dispose_calls_share_the_same_cleanup_failure_outcome()
    {
        await using var harness = new Harness();
        harness.Registry.Define("probe", FailingCleanupSource, "owner");
        await harness.Registry.RunAsync("probe");

        var first = harness.Registry.DisposeAsync().AsTask();
        var second = harness.Registry.DisposeAsync().AsTask();
        var failures = new List<Exception>();
        foreach (var operation in new[] { first, second })
        {
            try
            {
                await operation;
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        Assert.Equal(2, failures.Count);
        Assert.Same(failures[0], failures[1]);
        Assert.Contains("cleanup integrity lost", failures[0].ToString(), StringComparison.Ordinal);
    }

    // #472：发起方在 _lifecycle 排队期取消只撤回自身等待——簿记是共享的，join 方
    // 必须观察到同一次真实 stop 结果而不是发起方的 OCE；簿记撤回后清理义务移交给
    // 后台 join，package 仍被真正停到 Stopped。
    // blocker 的 mount 挂起在事务线性化域内（_lifecycle 被 RunCoreAsync 持有），
    // 发起方（带取消令牌）与 join 方此时都停在排队阶段。
    [Fact]
    public async Task Stop_initiator_queue_cancel_hands_cleanup_to_joiners() // #472
    {
        await using var context = new Context();
        var mountEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registry = new DynamicPackageRegistry(async (_, script) =>
        {
            // blocker 的 mount 挂起在事务线性化域内：发起方与 join 方此时
            // 都停在 _lifecycle 排队阶段。
            var handle = context.Plugin(script.CreatePlugin());
            if (script.Assembly.FullName!.Contains("blocker", StringComparison.Ordinal))
            {
                mountEntered.SetResult();
                await releaseMount.Task;
            }
            return handle;
        });
        registry.Define("probe", ServiceSource("Probe", 1), "owner");
        await registry.RunAsync("probe");

        registry.Define("blocker", EmptySource("Blocker"), "owner");
        var blockerRun = registry.RunAsync("blocker").AsTask(); // mount 挂起 → _lifecycle 持有
        await mountEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource();
        var initiator = registry.StopAsync("probe", cts.Token).AsTask(); // 停在 _lifecycle 排队
        var joiner = registry.StopAsync("probe").AsTask();               // join 发起方的共享簿记
        await Task.Delay(50);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initiator.WaitAsync(TimeSpan.FromSeconds(5)));

        releaseMount.SetResult();
        await blockerRun.WaitAsync(TimeSpan.FromSeconds(5));

        await joiner.WaitAsync(TimeSpan.FromSeconds(5)); // join 方不得收到发起方的 OCE
        Assert.Equal(
            DynamicPackagePhase.Stopped,
            registry.List().Single(item => item.PluginId == "probe").Phase);
    }

    // Undefine 同规则：无 join 方彻底撤回簿记，有 join 方只移交，后台 join 完成
    // stop+remove 并把同一次真实 removal 结果结算到共享 TCS。
    [Fact]
    public async Task Undefine_initiator_queue_cancel_hands_removal_to_joiners() // #472
    {
        await using var context = new Context();
        var mountEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registry = new DynamicPackageRegistry(async (_, script) =>
        {
            var handle = context.Plugin(script.CreatePlugin());
            if (script.Assembly.FullName!.Contains("blocker", StringComparison.Ordinal))
            {
                mountEntered.SetResult();
                await releaseMount.Task;
            }
            return handle;
        });
        registry.Define("probe", ServiceSource("Probe", 1), "owner");

        registry.Define("blocker", EmptySource("Blocker"), "owner");
        var blockerRun = registry.RunAsync("blocker").AsTask(); // mount 挂起 → _lifecycle 持有
        await mountEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource();
        var initiator = registry.UndefineAsync("probe", "owner", cts.Token).AsTask();
        var joiner = registry.UndefineAsync("probe", "owner").AsTask(); // join Removal 簿记
        await Task.Delay(50);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => initiator.WaitAsync(TimeSpan.FromSeconds(5)));

        releaseMount.SetResult();
        await blockerRun.WaitAsync(TimeSpan.FromSeconds(5));

        // join 方收到同一次真实 removal 的结果（true），而不是发起方的 OCE；
        // 后台 join 完成清理并把 exact 定义移除。
        Assert.True(await joiner.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(registry.List(), item => item.PluginId == "probe");
    }

    // #473：ObserveStatusCoreAsync 在 _lifecycle 排队期间 fence 落下——取得域后
    // 锁内必须复检 _retentionFaulted/相位，陈旧读不得把 Faulted 覆盖回
    // Pending/Active，也不得提交 retraction publication。
    [Fact]
    public async Task Queued_status_fact_cannot_overwrite_retention_fence_terminal_phase() // #473
    {
        await using var context = new Context();
        Action? pinned = null;
        using var pin = context.On<Action>("pin-fence-observe", value => pinned = value);
        var publications = new List<DynamicPackagePublication>();
        var mountEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PluginHandle? probeHandle = null;
        await using var registry = new DynamicPackageRegistry(async (id, script) =>
        {
            var handle = context.Plugin(script.CreatePlugin());
            if (id == "probe") probeHandle = handle;
            if (id == "blocker")
            {
                mountEntered.SetResult();
                await releaseMount.Task;
            }
            return handle;
        });
        registry.PublicationChanged += fact => { publications.Add(fact); return ValueTask.CompletedTask; };
        registry.Define("leak", """
            public sealed class Leak : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                    => context.Events.EmitContained("pin-fence-observe", new System.Action(() => {}));
            }
            """, "owner");
        await registry.RunAsync("leak");
        await registry.StopAsync("leak");

        registry.Define("probe", ServiceSource("Probe", 1), "owner", clientSource: ClientSource);
        await registry.RunAsync("probe");
        Assert.Equal(
            DynamicPackagePhase.Active,
            registry.List().Single(item => item.PluginId == "probe").Phase);

        registry.Define("blocker", EmptySource("Blocker"), "owner");
        var blockerRun = registry.RunAsync("blocker").AsTask(); // mount 挂起 → _lifecycle 持有
        await mountEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // fact 进入 ObserveStatusCoreAsync 后停在 _lifecycle.WaitAsync（事务在途）。
        var observed = context.Events.EmitAsync(
            FiberLifecycleEvents.Status,
            new FiberStatusFact
            {
                FiberId = probeHandle!.FiberId,
                PluginTypeName = "probe",
                Generation = 1,
                Phase = FiberPhase.Unloading, // 权威状态机映射为 Pending
            }).AsTask();

        registry.CheckRetainedContexts(TimeSpan.Zero); // fence：probe → Faulted
        Assert.Equal(
            DynamicPackagePhase.Faulted,
            registry.List().Single(item => item.PluginId == "probe").Phase);

        releaseMount.SetResult();
        // fence 已在在途事务飞行中落下：blocker 的 run 必须失败（准入拒绝），
        // 且排队 fact 在它释放 _lifecycle 后处理。
        await Assert.ThrowsAnyAsync<Exception>(() => blockerRun.WaitAsync(TimeSpan.FromSeconds(5)));

        await observed.WaitAsync(TimeSpan.FromSeconds(5)); // 排队 fact 已处理完
        Assert.Equal(
            DynamicPackagePhase.Faulted,
            registry.List().Single(item => item.PluginId == "probe").Phase);
        Assert.DoesNotContain(
            publications,
            item => item.PluginId == "probe" && !item.Published);
        pinned = null;
    }


    [Fact]
    public async Task Published_candidate_failure_never_rewinds_or_reuses_the_committed_generation()
    {
        // formal: PluginLoading/DynamicPackages.lean（fixed_generation_strictly_increases）；
        // findings/pluginloading-dynamic-generation-rewind.md。
        await using var harness = new Harness();
        harness.Registry.Define("probe", ServiceSource("Good", 1), "owner", clientSource: ClientSource);
        await harness.Registry.RunAsync("probe");
        var lastGood = Assert.Single(harness.Registry.List());

        DynamicPackageState? candidateVisible = null;
        using var participant = harness.Registry.RegisterPublicationParticipant(new PublicationParticipant(
            commit: publication =>
            {
                if (publication.Version == 2 && publication.Published)
                {
                    // 候选权威已提交并可见：此刻的 generation 已对外发布。
                    candidateVisible = Assert.Single(harness.Registry.List());
                    return ValueTask.FromException(new InvalidOperationException("reject v2"));
                }

                return ValueTask.CompletedTask;
            }));
        harness.Registry.Define("probe", ServiceSource("Candidate", 2), "owner", clientSource: ClientSource);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Registry.RunAsync("probe").AsTask());

        var restored = Assert.Single(harness.Registry.List());
        Assert.NotNull(candidateVisible);
        Assert.Equal(2, candidateVisible.CurrentVersion);
        Assert.Equal(1, restored.CurrentVersion);
        Assert.Equal(DynamicPackagePhase.Active, restored.Phase);
        Assert.True(candidateVisible.Generation > lastGood.Generation);
        // 恢复出的 last-good 是另一次 exact 提交：不得复用已发布给候选的 generation。
        Assert.True(restored.Generation > candidateVisible.Generation,
            $"restored generation {restored.Generation} must exceed published candidate generation {candidateVisible.Generation}");
    }

    [Fact]
    public async Task Concurrent_snapshot_publishers_never_overwrite_a_newer_projection_with_a_stale_build()
    {
        // formal: PluginLoading/DynamicPackages.lean（atomic_publish_snapshot_current）；
        // findings/pluginloading-dynamic-snapshot-stale-overwrite.md。
        // 白盒：直接驱动 PublishSnapshot，模拟 Stop/Undefine 在 _lifecycle 之外与其它
        // 生命周期路径并发发布快照的真实交错。
        await using var harness = new Harness();
        harness.Registry.Define("probe", EmptySource("Snapshot1"), "owner");
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var registryType = typeof(DynamicPackageRegistry);
        var gate = registryType.GetField("_gate", flags)!.GetValue(harness.Registry)!;
        var packages = (System.Collections.IDictionary)registryType.GetField("_packages", flags)!
            .GetValue(harness.Registry)!;
        var package = packages["probe"]!;
        var phase = package.GetType().GetProperty("Phase")!;
        var publish = registryType.GetMethod("PublishSnapshot", flags)!.CreateDelegate<Action>(harness.Registry);

        using var stop = new CancellationTokenSource();
        var noise = Enumerable.Range(0, 3)
            .Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested) publish();
            }))
            .ToArray();
        try
        {
            for (var i = 0; i < 20_000; i++)
            {
                var expected = i % 2 == 0 ? DynamicPackagePhase.Stopped : DynamicPackagePhase.Defined;
                lock (gate)
                {
                    phase.SetValue(package, expected);
                }

                publish();
                // 本线程的发布已返回：之后任何写入都必须基于不早于本次变更的状态构建。
                Assert.Equal(expected, Assert.Single(harness.Registry.List()).Phase);
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(noise);
            lock (gate)
            {
                phase.SetValue(package, DynamicPackagePhase.Defined);
            }
        }
    }
}
