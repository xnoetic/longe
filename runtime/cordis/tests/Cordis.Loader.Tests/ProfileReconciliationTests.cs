using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>
/// #278：<see cref="ProfileReconciliation"/>（upstream reconcileProfilePatches）——
/// 未变的既有 inactive 只回诊断，新引入或 requiredIds 失败按 activationDiagnostic 拒绝。
/// </summary>
public class ProfileReconciliationTests
{
    private sealed class ValueOptions { public string Value { get; set; } = ""; }
    private interface IValue { string Text { get; } }
    private sealed record ValueService(string Text) : IValue;

    private static PluginCatalog Catalog()
    {
        var catalog = new PluginCatalog();
        catalog.Register<ValueOptions>("value", options => Plugin.From(
            (Func<Context, ValueTask>)(context =>
            {
                context.Provide<IValue>(new ValueService(options.Value));
                return ValueTask.CompletedTask;
            })));
        catalog.Register("failing", () => Plugin.From(_ =>
            throw new InvalidOperationException("candidate failed")));
        return catalog;
    }

    [Fact]
    public async Task Noop_patch_returns_preexisting_inactive_diagnostics_without_rejecting()
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: good, name: value, config: {value: ok}}, {id: broken, name: failing}]");
        var revision = mounted.Revision;

        // 'broken' was already inactive before the patch; an empty patch layer
        // introduces nothing — reconcile returns its diagnostic as a warning line.
        var diagnostics = await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, "patches: []", "longe", revision);

        var line = Assert.Single(diagnostics);
        Assert.Contains("broken", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Introduced_failure_rejects_with_activation_diagnostic()
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: good, name: value, config: {value: ok}}]");
        var revision = mounted.Revision;

        // Insert a brand-new failing row — not present in the previous inactive set.
        var patch = "patches:\n" +
            "  - insert:\n" +
            "      - { id: doomed, name: failing }\n";

        var failure = await Assert.ThrowsAsync<StartupException>(() =>
            ProfileReconciliation.ReconcileAsync(
                mounted, context, loader, patch, "longe", revision).AsTask());
        Assert.Contains("did not activate", failure.Message, StringComparison.Ordinal);
        Assert.Contains("doomed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Required_target_inactive_rejects_even_when_unchanged()
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: good, name: value, config: {value: ok}}, {id: target, name: failing}]");
        var revision = mounted.Revision;

        // 'target' was already inactive, but it is a required enablement target —
        // even an unchanged failure rejects when the id is explicit.
        await Assert.ThrowsAsync<StartupException>(() =>
            ProfileReconciliation.ReconcileAsync(
                mounted, context, loader, "patches: []", "longe", revision,
                new HashSet<string>(StringComparer.Ordinal) { "target" }).AsTask());
    }

    [Fact]
    public async Task Changed_row_that_now_activates_reports_no_introduced_failure()
    {
        await using var context = new Context();
        var catalog = Catalog();
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: good, name: value, config: {value: ok}}, {id: broken, name: failing}]");
        var revision = mounted.Revision;

        // Replace 'broken' with a working row — the previously-inactive entry is gone
        // and nothing new fails: reconcile succeeds with no introduced failure.
        var patch = "patches:\n" +
            "  - { id: broken, disabled: true }\n";

        var diagnostics = await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, patch, "longe", revision);
        Assert.DoesNotContain(diagnostics, line => line.Contains("broken", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unchanged_preexisting_mount_failure_survives_reconcile_with_original_error()
    {
        // 回归（formal/lean/findings/loader-carried-mount-failure.md）：未变的既有 mount
        // failure 不重挂，提交后也必须保留原始失败——修复前提交清空 MountFailures，行退化
        // 为通用 "failed to mount" 诊断，签名变化被判为新引入失败而拒绝 no-op reconcile。
        await using var context = new Context();
        var catalog = Catalog();
        catalog.Register("explode", () => throw new InvalidOperationException("factory exploded"));
        var loader = new CompositionLoader(catalog, _ => null, bestEffortStartup: true);
        var mounted = await loader.LoadAsync(context,
            "plugins: [{id: good, name: value, config: {value: ok}}, {id: broken, name: explode}]");
        Assert.True(mounted.MountFailures.ContainsKey("broken"));

        var first = await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, "patches: []", "longe", mounted.Revision);
        var second = await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader,
            "patches:\n  - { id: good, config: { value: changed } }\n", "longe", mounted.Revision);

        Assert.Contains(first, line => line.Contains("factory exploded", StringComparison.Ordinal));
        Assert.Contains(second, line => line.Contains("factory exploded", StringComparison.Ordinal));
        Assert.True(mounted.MountFailures.ContainsKey("broken"));

        // 行被改动（禁用）后旧失败不再保留，避免钉住旧插件程序集。
        await ProfileReconciliation.ReconcileAsync(
            mounted, context, loader, "patches:\n  - { id: broken, disabled: true }\n", "longe", mounted.Revision);
        Assert.Empty(mounted.MountFailures);
    }
}
