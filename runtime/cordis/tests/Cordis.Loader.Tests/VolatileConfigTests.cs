using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>
/// #348：volatile 配置引用——<see cref="VolatileRef{T}"/> 声明、行级 volatile-only
/// 提交（不经 remount）、<c>loader/volatile-update</c> 实例本地通知与三条
/// 更新路径的同一入口。
/// </summary>
public class VolatileConfigTests
{
    private sealed class SecretOptions
    {
        [Required(AllowEmptyStrings = false)]
        public string Name { get; set; } = "";

        public VolatileRef<string>? ApiKey { get; set; }
    }

    private sealed class SecretPlugin(SecretOptions options) : Plugin
    {
        /// <summary>The bound config instance this mount was created with.</summary>
        public SecretOptions Options { get; } = options;

        /// <summary>volatile-update 路径捕获；插件自身 ctx 注册的 listener。</summary>
        public TaskCompletionSource<IReadOnlyList<string[]>> CapturedPaths { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        protected override void Apply(Context context)
        {
            // 插件自身注册的 volatile-update listener：owner 即 fiber 激活 scope，
            // 是事件实例本地约束的判定对象。
            context.On<IReadOnlyList<string[]>>(
                CompositionUpdateEvents.VolatileUpdate,
                paths => CapturedPaths.TrySetResult(paths));
        }
    }

    private static (PluginCatalog Catalog, List<SecretPlugin> Mounts) CreateCatalog()
    {
        var mounts = new List<SecretPlugin>();
        var catalog = new PluginCatalog();
        catalog.Register<SecretOptions>("secret", options =>
        {
            var plugin = new SecretPlugin(options);
            mounts.Add(plugin);
            return plugin;
        });
        return (catalog, mounts);
    }

    private static VolatileRef<string> ApiKeyRef(PluginHandle handle)
        => ((SecretOptions)handle.Config!).ApiKey!;

    [Fact]
    public async Task Volatile_only_change_commits_into_live_reference_without_remount()
    {
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config:
                  name: svc
                  apiKey: old-key
            """);

        var handle = mounted.HandlesById["svc"];
        var reference = ApiKeyRef(handle);

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config:
                      name: svc
                      apiKey: new-key
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Completed, update.Outcome);
        // 行引用相同、IsActive 不翻转、引用 Get() 返回新值。
        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.True(handle.IsActive);
        Assert.Same(reference, ApiKeyRef(handle));
        Assert.Equal("new-key", reference.Get());
        Assert.Single(mounts); // 没有发生第二次 mount

        // loader/volatile-update 携带更新的属性路径，实例本地送达。
        var paths = await mounts[0].CapturedPaths.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var path = Assert.Single(paths);
        Assert.Equal(["ApiKey"], path);
    }

    [Fact]
    public async Task Ordinary_change_with_volatile_remounts_and_leaves_old_reference()
    {
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);

        var handle = mounted.HandlesById["svc"];
        var reference = ApiKeyRef(handle);

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config: {name: renamed, apiKey: new-key}
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Completed, update.Outcome);
        // 普通字段变化 → 行 remount：新 handle、旧引用不更新。
        var replaced = mounted.HandlesById["svc"];
        Assert.NotSame(handle, replaced);
        Assert.True(replaced.IsActive);
        Assert.Equal("old-key", reference.Get());
        Assert.Equal("new-key", ApiKeyRef(replaced).Get());
        Assert.Equal(2, mounts.Count);
        Assert.False(mounts[0].CapturedPaths.Task.IsCompleted);
    }

    [Fact]
    public async Task Invalid_volatile_candidate_keeps_raw_and_reference_and_reports_diagnostic()
    {
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);

        var handle = mounted.HandlesById["svc"];
        var reference = ApiKeyRef(handle);
        // internal/config 校验钩子否决候选：抛异常即无效。
        handle.ResolveConfig = _ => throw new InvalidOperationException("candidate rejected");

        var diagnostics = await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, """
            patches:
              - id: svc
                config: {name: svc, apiKey: new-key}
            """, "test", mounted.Revision);

        // 引用不变、行保留（未 remount）、reconcile 结果含诊断、raw 保留新值。
        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Equal("old-key", reference.Get());
        Assert.Single(mounts);
        Assert.Contains(diagnostics, line => line.Contains("svc", StringComparison.Ordinal));
        var spec = Assert.Single(mounted.Rows, row => row.Id == "svc");
        Assert.Contains("new-key", spec.ConfigYaml, StringComparison.Ordinal);
        Assert.False(mounts[0].CapturedPaths.Task.IsCompleted);
    }

    [Fact]
    public async Task Different_raw_form_with_same_values_does_not_remount()
    {
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config:
                  name: svc
                  apiKey: key
            """);

        var handle = mounted.HandlesById["svc"];

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config:
                      apiKey: key
                      name: svc
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Completed, update.Outcome);
        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Single(mounts);
    }

    [Fact]
    public void Two_volatile_references_compare_equal_regardless_of_snapshot()
    {
        var left = VolatileRef<string>.Create("a");
        var right = VolatileRef<string>.Create("b");
        Assert.True(left.Equals(right));
        Assert.True(left == right);
        Assert.False(left != right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        // 通用相等比较视两个引用相等，载荷与内层类型都不参与。
        Assert.True(left.Equals(VolatileRef<int>.Create(1)));
    }

    [Fact]
    public async Task Update_paths_commit_volatile_through_the_same_replace_entry()
    {
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);

        var handle = mounted.HandlesById["svc"];
        var reference = ApiKeyRef(handle);

        // 路径 2/3（reconcile / HMR 刷新共用）：同一 ReplaceCoreAsync 入口。
        await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, """
            patches:
              - id: svc
                config: {name: svc, apiKey: mid-key}
            """, "test", mounted.Revision);

        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Equal("mid-key", reference.Get());

        // 路径 1（patch apply / workbench）：ReplaceFromCurrentAsync 同一入口。
        await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config: {name: svc, apiKey: final-key}
                """),
            mounted.Revision);

        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Equal("final-key", reference.Get());
        Assert.Single(mounts);
    }

    [Fact]
    public async Task Volatile_update_does_not_emit_a_fiber_restart()
    {
        await using var context = new Context();
        var (catalog, _) = CreateCatalog();
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);

        var statuses = new List<FiberStatusFact>();
        using var subscription = context.On<FiberStatusFact>(
            FiberLifecycleEvents.Status,
            statuses.Add);

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config: {name: svc, apiKey: new-key}
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Completed, update.Outcome);
        // volatile-only 更新不产生 fiber 生命周期事件（fiber restart 通知）。
        await Task.Delay(50);
        Assert.Empty(statuses);
    }

    [Fact]
    public void Catalog_direct_create_materializes_declared_volatile_references() // #477
    {
        // catalog 直建（preset 行 / describe 探测）与组合行 BindConfig 同语义：
        // 声明了 VolatileRef<T> 但配置缺席的属性必须被补齐为引用而不是留 null。
        var (catalog, mounts) = CreateCatalog();
        var plugin = Assert.IsType<SecretPlugin>(
            catalog.Create("secret", JsonDocument.Parse("""{"name":"svc"}""").RootElement));

        Assert.Single(mounts);
        Assert.NotNull(plugin.Options.ApiKey);
        Assert.Null(plugin.Options.ApiKey!.Get());
    }

    [Fact]
    public async Task Rolled_back_update_leaves_volatile_reference_and_listeners_untouched()
    {
        // 回归（formal/lean/findings/loader-volatile-commit-before-linearization.md）：
        // 修复前 volatile 在 Started 之前就写入存活引用，候选回滚后引用仍是新值，而权威 YAML 已回到旧值。
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        catalog.Register("failing", () => Plugin.From(_ => throw new InvalidOperationException("apply failed")));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);
        var handle = mounted.HandlesById["svc"];
        var reference = ApiKeyRef(handle);

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config: {name: svc, apiKey: new-key}
                  - insert:
                      - {id: doomed, name: failing}
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.RolledBack, update.Outcome);
        Assert.Same(handle, mounted.HandlesById["svc"]);
        Assert.Contains("old-key", Assert.Single(mounted.Rows, row => row.Id == "svc").ConfigYaml, StringComparison.Ordinal);
        Assert.Equal("old-key", reference.Get());
        Assert.False(mounts[0].CapturedPaths.Task.IsCompleted);
    }

    [Fact]
    public async Task Rejected_update_leaves_volatile_reference_untouched()
    {
        // Rejected 承诺 "before mutation"：候选工厂失败时 volatile 引用不得被提前改写。
        await using var context = new Context();
        var (catalog, mounts) = CreateCatalog();
        catalog.Register("explode", () => throw new InvalidOperationException("factory exploded"));
        var loader = new CompositionLoader(catalog);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - id: svc
                name: secret
                config: {name: svc, apiKey: old-key}
            """);
        var reference = ApiKeyRef(mounted.HandlesById["svc"]);
        var revision = mounted.Revision;

        var update = await mounted.ReplaceFromCurrentAsync(
            current => loader.Render(current.Yaml, """
                patches:
                  - id: svc
                    config: {name: svc, apiKey: new-key}
                  - insert:
                      - {id: doomed, name: explode}
                """),
            mounted.Revision);

        Assert.Equal(CompositionUpdateOutcome.Rejected, update.Outcome);
        Assert.Equal(revision, mounted.Revision);
        Assert.Equal("old-key", reference.Get());
        Assert.False(mounts[0].CapturedPaths.Task.IsCompleted);
    }
}
