using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Loader;
using Cordis.Scripting;

namespace Cordis.Console;

/// <summary>场景运行器的一个内置脚本描述。</summary>
public sealed record ConsoleScenarioDescriptor(string Id, string Title, string Summary);

/// <summary>场景的一步：单调 seq + 标签 + 观察到的细节。</summary>
public sealed record ConsoleScenarioStep(int Seq, string Label, string Detail);

/// <summary>
/// 一次场景运行的完整报告：结构化步序与可导出的 ledger 证据。
/// <paramref name="Outcome"/> 为 <c>pass</c> / <c>fail</c> / <c>error</c>（脚本自身故障）。
/// </summary>
public sealed record ConsoleScenarioReport(
    string Id,
    string Outcome,
    long DurationMs,
    IReadOnlyList<ConsoleScenarioStep> Steps,
    JsonNode? Evidence);

/// <summary>
/// #196 场景运行器：把 v0.12 的失败模式做成一键脚本。每个场景在独立 scratch
/// <see cref="Context"/>（+ 独立组合/动态包 registry）上运行——不触碰承载 UI 的
/// 管理面，也不是 hostile-code sandbox。证据是场景自己收集的事实，不是产品 ledger。
/// </summary>
public static class ScenarioRunner
{
    /// <summary>内置场景清单（顺序即面板展示序）。</summary>
    public static IReadOnlyList<ConsoleScenarioDescriptor> Scenarios { get; } =
    [
        new("provider-flap", "Provider disappears → pending → returns → active",
            "A consumer fiber must drop to pending when its provider unloads and reactivate on return."),
        new("nested-apply-bubbles", "Nested apply failure must bubble",
            "A plugin mounting a failing child must see PluginApplyException; the same failure propagates through EmitAsync and is only contained by the contained channel."),
        new("alc-reclaim", "20 × define/run/stop reclaims every ALC",
            "Twenty dynamic-package lifecycles on a scratch registry must leave no retained assemblies after GC."),
        new("concurrent-patch", "Concurrent patch: exactly one commits",
            "Two applies on the same baseRevision must end exactly one completed and one conflict."),
    ];

    /// <summary>运行一个内置场景；未知 id 抛 <see cref="ArgumentException"/>。</summary>
    public static async ValueTask<ConsoleScenarioReport> RunAsync(string id, CancellationToken cancellation = default)
    {
        if (!Scenarios.Any(scenario => scenario.Id == id))
        {
            throw new ArgumentException($"Unknown scenario '{id}'.", nameof(id));
        }
        var steps = new List<ConsoleScenarioStep>();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var evidence = id switch
            {
                "provider-flap" => await ProviderFlap(steps, cancellation).ConfigureAwait(false),
                "nested-apply-bubbles" => await NestedApplyBubbles(steps, cancellation).ConfigureAwait(false),
                "alc-reclaim" => await AlcReclaim(steps, cancellation).ConfigureAwait(false),
                "concurrent-patch" => await ConcurrentPatch(steps, cancellation).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown scenario '{id}'.", nameof(id)),
            };
            var failed = steps.Any(step => step.Label.StartsWith("FAIL", StringComparison.Ordinal));
            return new ConsoleScenarioReport(
                id, failed ? "fail" : "pass", stopwatch.ElapsedMilliseconds, steps, evidence);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Step(steps, "ERROR", failure.Message);
            return new ConsoleScenarioReport(id, "error", stopwatch.ElapsedMilliseconds, steps, null);
        }
    }

    private static void Step(List<ConsoleScenarioStep> steps, string label, string detail)
        => steps.Add(new ConsoleScenarioStep(steps.Count + 1, label, detail));

    private static void AssertStep(List<ConsoleScenarioStep> steps, bool ok, string label, string detail)
        => Step(steps, ok ? label : $"FAIL {label}", detail);

    /// <summary>provider 卸载 → 注入者 pending → provider 回归 → 注入者重新 active。</summary>
    private static async Task<JsonNode?> ProviderFlap(List<ConsoleScenarioStep> steps, CancellationToken cancellation)
    {
        await using var context = new Context();
        var statuses = new List<JsonNode>();
        var statusGate = new object();
        context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            lock (statusGate)
            {
                statuses.Add(JsonSerializer.SerializeToNode(new
                {
                    fact.FiberId,
                    fact.Generation,
                    Phase = fact.Phase.ToString().ToLowerInvariant(),
                    Failure = fact.Failure?.Message,
                }, WireJson)!);
            }
        });
        var provider = context.Plugin(Plugin.From(
            ctx => ctx.Provide<IScenarioMarker>(new ScenarioMarker())));
        var consumer = context.Plugin(Plugin.From(
            _ => { }, typeof(IScenarioMarker)));
        await consumer.AwaitSettledAsync().ConfigureAwait(false);
        var consumerPhase = PhaseOf(context, consumer);
        AssertStep(steps, consumerPhase == "active", "consumer active",
            $"consumer phase={consumerPhase} with provider mounted");

        await provider.DisposeAsync().ConfigureAwait(false);
        consumerPhase = await WaitPhase(context, consumer, "pending", cancellation).ConfigureAwait(false);
        AssertStep(steps, consumerPhase == "pending", "consumer pending",
            $"consumer phase={consumerPhase} after provider unload");

        var returned = context.Plugin(Plugin.From(
            ctx => ctx.Provide<IScenarioMarker>(new ScenarioMarker())));
        await consumer.AwaitSettledAsync().ConfigureAwait(false);
        consumerPhase = PhaseOf(context, consumer);
        AssertStep(steps, consumerPhase == "active", "consumer active again",
            $"consumer phase={consumerPhase} after provider return");
        await returned.DisposeAsync().ConfigureAwait(false);

        JsonNode[] facts;
        lock (statusGate) { facts = [.. statuses]; }
        return new JsonObject { ["fiberStatus"] = new JsonArray(facts) };
    }

    /// <summary>嵌套 apply 失败必须冒泡到挂载者与普通派发；contained 通道才路由 internal/error。</summary>
    private static async Task<JsonNode?> NestedApplyBubbles(List<ConsoleScenarioStep> steps, CancellationToken cancellation)
    {
        await using var context = new Context();
        var containedErrors = new List<JsonNode>();
        context.On(LifecycleEvents.Error, args =>
        {
            containedErrors.Add(JsonSerializer.SerializeToNode(new
            {
                Message = args.Length > 0 && args[0] is Exception failure ? failure.Message : null,
                Source = args.Length > 1 ? args[1] as string : null,
            }, WireJson)!);
            return ValueTask.FromResult<object?>(null);
        });

        // 挂载层：apply 内部挂载失败 child，Completion 必须把 child 失败冒泡给父插件。
        var outer = context.Plugin(Plugin.From(async ctx =>
        {
            var child = ctx.Plugin(Plugin.From((Action<Context>)(
                _ => throw new InvalidOperationException("inner apply failed"))));
            await child.Completion.ConfigureAwait(false);
        }));
        string? applyFault = null;
        try
        {
            await outer.Completion.ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            applyFault = $"{failure.GetType().Name}: {failure.Message}";
        }
        AssertStep(steps, applyFault is not null && applyFault.Contains("inner apply failed", StringComparison.Ordinal),
            "nested apply failure bubbled", applyFault ?? "outer apply unexpectedly succeeded");

        // 派发层：listener 内挂载失败 child；EmitAsync 必须把失败抛回调用方。
        context.On("scenario/nested-mount", async () =>
        {
            var child = context.Plugin(Plugin.From((Action<Context>)(
                _ => throw new InvalidOperationException("dispatch-inner apply failed"))));
            await child.Completion.ConfigureAwait(false);
        });
        string? dispatchFault = null;
        try
        {
            await context.Events.EmitAsync("scenario/nested-mount").ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            dispatchFault = $"{failure.GetType().Name}: {failure.Message}";
        }
        AssertStep(steps, dispatchFault is not null,
            "dispatch propagates listener failure", dispatchFault ?? "emit unexpectedly succeeded");

        // contained 对比：同一失败经 EmitContained 不抛错，路由进 internal/error。
        var beforeErrors = containedErrors.Count;
        context.Events.EmitContained("scenario/nested-mount");
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (containedErrors.Count == beforeErrors && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, cancellation).ConfigureAwait(false);
        }
        AssertStep(steps, containedErrors.Count > beforeErrors, "contained routed to internal/error",
            containedErrors.Count > beforeErrors
                ? containedErrors[^1]["message"]?.GetValue<string>() ?? "routed"
                : "no internal/error observed within 5s");

        return new JsonObject
        {
            ["applyFault"] = applyFault,
            ["dispatchFault"] = dispatchFault,
            ["internalErrors"] = new JsonArray(containedErrors.ToArray()),
        };
    }

    /// <summary>20 轮 define/run/stop 后，退休 ALC 必须全部被 GC 回收。</summary>
    private static async Task<JsonNode?> AlcReclaim(List<ConsoleScenarioStep> steps, CancellationToken cancellation)
    {
        await using var context = new Context();
        var registry = new DynamicPackageRegistry(
            (_, compiled) => new ValueTask<PluginHandle>(context.Plugin(compiled.CreatePlugin())));
        try
        {
            for (var round = 1; round <= 20; round++)
            {
                var version = registry.Define("scenario-package", ScenarioPackageSource(round), "scenario-runner");
                var runId = await registry.RunAsync("scenario-package", cancellation).ConfigureAwait(false);
                await registry.StopAsync("scenario-package", cancellation).ConfigureAwait(false);
                Step(steps, $"round {round}", $"version={version} runId={runId} stopped");
            }

            for (var attempt = 1; attempt <= 5; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }

            var retired = registry.RetiredAssemblies;
            var retained = retired.Where(artifact => artifact.IsRetained).ToArray();
            AssertStep(steps, retained.Length == 0, "all ALCs reclaimed",
                retained.Length == 0
                    ? $"{retired.Count} retired artifacts, none retained"
                    : $"{retained.Length}/{retired.Count} artifacts still retained");
            return new JsonObject
            {
                ["retired"] = new JsonArray(retired.Select(artifact =>
                    (JsonNode)JsonSerializer.SerializeToNode(new
                    {
                        artifact.Source,
                        artifact.Generation,
                        artifact.RetiredAt,
                        Retained = artifact.IsRetained,
                    }, WireJson)!).ToArray()),
            };
        }
        finally
        {
            await registry.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>同一 baseRevision 上两个并发 apply：恰一个 completed、一个 conflict。</summary>
    private static async Task<JsonNode?> ConcurrentPatch(List<ConsoleScenarioStep> steps, CancellationToken cancellation)
    {
        var catalog = new PluginCatalog();
        catalog.Register("marker", () => Plugin.From(_ => { }));
        await using var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        var mounted = await loader.LoadAsync(context, "plugins: [{id: row-a, name: marker}]").ConfigureAwait(false);
        await using (mounted.ConfigureAwait(false))
        {
            management.Attach(mounted);
            var before = await management.GetStateAsync(cancellation).ConfigureAwait(false);
            var first = management.ApplyPatchAsync(
                "patches: [{id: row-a, disabled: true}]", before.Revision, cancellation).AsTask();
            var second = management.ApplyPatchAsync(
                "patches: [{id: row-a, disabled: false}]", before.Revision, cancellation).AsTask();
            var results = await Task.WhenAll(first, second).ConfigureAwait(false);
            var completed = results.Count(result => result.Completed);
            var conflicts = results.Count(result => result.Outcome == "conflict");
            AssertStep(steps, completed == 1 && conflicts == 1, "exactly one commit",
                $"outcomes: {string.Join(", ", results.Select(result =>
                    result.Failure is null ? result.Outcome : $"{result.Outcome}({result.Failure})"))}");
            return new JsonObject
            {
                ["baseRevision"] = before.Revision,
                ["outcomes"] = new JsonArray(results.Select(result =>
                    (JsonNode)JsonSerializer.SerializeToNode(new
                    {
                        result.Outcome,
                        result.Revision,
                        result.UpdateId,
                        result.Failure,
                    }, WireJson)!).ToArray()),
            };
        }
    }

    private static string PhaseOf(Context context, PluginHandle handle)
        => context.Registry.SnapshotRuntime().Fibers
            .FirstOrDefault(fiber => string.Equals(fiber.FiberId, handle.FiberId, StringComparison.Ordinal))
            ?.Phase.ToString().ToLowerInvariant() ?? "unknown";

    private static async Task<string> WaitPhase(
        Context context, PluginHandle handle, string phase, CancellationToken cancellation)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var observed = PhaseOf(context, handle);
            if (observed == phase) return observed;
            await Task.Delay(20, cancellation).ConfigureAwait(false);
        }
        return PhaseOf(context, handle);
    }

    private static string ScenarioPackageSource(int round) => $$"""
        using Cordis;
        public sealed class ScenarioPackage : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Effect(() => { }, "scenario-round-{{round}}");
            }
        }
        """;

    private interface IScenarioMarker;

    private sealed class ScenarioMarker : IScenarioMarker;

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
}
